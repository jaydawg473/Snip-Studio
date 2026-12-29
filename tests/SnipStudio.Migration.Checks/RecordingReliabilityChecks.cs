using System.Drawing;
using System.Windows.Forms;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    // No desktop pixels or audio devices are read by these checks.
    private static async Task CheckRecordingReliabilityAsync(string output)
    {
        CheckRecordingPcm();
        string directory = Directory.CreateDirectory(Path.Combine(output, "recorder-start")).FullName;
        string path = Path.Combine(directory, "existing.mp4");
        byte[] original = [9, 4, 1, 2];
        File.WriteAllBytes(path, original);
        var options = new ScreenRecordingOptions { RecordMicrophone = false, RecordSystemAudio = false, IncludeCursor = false };
        var region = new Rectangle(SystemInformation.VirtualScreen.Location, new Size(64, 64));
        Thread? pending = null;
        int frames = 0, notifications = 0;
        using var recorder = new ScreenRecorder((_, _, _) => frames++, worker => pending = worker);
        recorder.StatusChanged += (_, state) => { if (state.IsRecording) notifications++; };
        foreach (bool dispose in new[] { false, true })
        {
            Task startup = recorder.StartAsync(region, path, options);
            Expect<InvalidOperationException>(() => recorder.StartAsync(region, path, options),
                "A second start cannot steal the pending recording");
            if (dispose) recorder.Dispose();
            Task stopping = recorder.StopAsync();
            Check(!stopping.IsCompleted && ReferenceEquals(stopping, recorder.StopAsync()),
                "Repeated stop awaits the same worker, even during startup");
            pending!.Start();
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            Check(startup.IsCanceled && recorder.Error == null && recorder.DestinationPath == null,
                "A stopped startup reports cancellation and no saved file");
            Check(frames == 0 && notifications == 0 && !recorder.IsRecording && recorder.Duration == TimeSpan.Zero,
                "A canceled recording does not capture a frame or signal an active session");
            Check(File.ReadAllBytes(path).SequenceEqual(original) && !Directory.EnumerateFiles(directory, ".snip-recording-*").Any(),
                "Cancel before encoder creation preserves an approved destination and leaves no staging file");
        }
        Expect<ObjectDisposedException>(() => recorder.StartAsync(region, path, options), "Disposal prevents later recording attempts");
        await CheckRecordingControllerRecoveryAsync(directory, region);
    }

    private static async Task CheckRecordingControllerRecoveryAsync(string directory, Rectangle region)
    {
        string path = Path.Combine(directory, "aborted-start.mp4");
        var timeout = TimeSpan.FromSeconds(5);
        var area = new RecordingRegion(region.X, region.Y, region.Width, region.Height);
        var options = new RecordingSettings(Microphone: false, SystemAudio: false, IncludeCursor: false);
        int frames = 0, statuses = 0;
        var workerReady = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var controller = new RecordingController(() =>
            new ScreenRecorder((_, _, _) => frames++, worker => workerReady.SetResult(worker)));
        controller.StatusChanged += (_, _) => statuses++;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var cancellation = new CancellationTokenSource();
            Task startup = controller.StartAsync(area, path, options, cancellation.Token);
            Thread worker = await workerReady.Task.WaitAsync(timeout);
            cancellation.Cancel();
            await ExpectAsync<OperationCanceledException>(() => startup.WaitAsync(timeout),
                "Startup cancellation returns promptly while native initialization is pending");
            Task<string?> cleanup = controller.StopAsync();
            Check(controller.IsActive && !cleanup.IsCompleted, "Controls stay busy while the native worker is still owned");
            await ExpectAsync<InvalidOperationException>(() => controller.StartAsync(area, path, options),
                "A canceled but unfinished recorder still owns the session");
            worker.Start();
            Check(await cleanup.WaitAsync(timeout) is null && !controller.IsActive && controller.DestinationPath == null,
                "The failed-start observer receives a release signal so Start can be re-enabled and retried");
            workerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Check(statuses == 0 && frames == 0 && !File.Exists(path),
            "Startup can unwind without an active-recording event or a video to review");
    }

    private static void CheckRecordingPcm()
    {
        static byte[] Samples(params short[] values) => values.SelectMany(value => BitConverter.GetBytes(value)).ToArray();
        byte[] mic = Samples(-32768, 32767, 101, -102, 32767, -32768);
        byte[] system = Samples(-32768, 32767, -100, 99, -32768, 32767);
        byte[] expected = Samples(-32768, 32767, 0, -1, 0, 0);
        Check(ReferenceEquals(AudioCaptureMixer.MixOwnedPcm16(mic, null!, mic.Length), mic) &&
            ReferenceEquals(AudioCaptureMixer.MixOwnedPcm16(null!, system, system.Length), system),
            "A lone device passes its exact samples through without a second allocation");
        byte[] mixed = AudioCaptureMixer.MixOwnedPcm16(mic, system, mic.Length);
        Check(ReferenceEquals(mixed, mic) && mixed.SequenceEqual(expected),
            "Signed stereo mixing reuses the private buffer and handles extreme and opposite signs without clipping");
        Check(AudioCaptureMixer.MixOwnedPcm16(null!, null!, 4).SequenceEqual(new byte[4]), "A missing packet yields silence");
        Expect<ArgumentException>(() => AudioCaptureMixer.MixOwnedPcm16(mic, new byte[2], mic.Length),
            "A truncated second stream is rejected before modifying the first");
        Expect<ArgumentOutOfRangeException>(() => AudioCaptureMixer.MixOwnedPcm16(mic, null!, 3), "A partial PCM sample is invalid");
        Check(mic.SequenceEqual(expected), "Failed mixing leaves the first source intact");
    }

    // Invoked by the signed offline media checks. The real encoder only receives
    // generated frames and a deterministic audio clock.
    private static async Task CheckRecordingMediaLifecycleAsync(string output, CancellationToken budget)
    {
        string directory = Directory.CreateDirectory(Path.Combine(output, "recorder-lifecycle")).FullName;
        var options = new ScreenRecordingOptions { RecordMicrophone = true, RecordSystemAudio = false, IncludeCursor = false, FramesPerSecond = 10 };
        var region = new Rectangle(SystemInformation.VirtualScreen.Location, new Size(160, 96));
        var timeout = TimeSpan.FromSeconds(12);
        await CheckFirstRecordingFrameAsync(directory, region, budget).ConfigureAwait(false);
        string original = Path.Combine(directory, "startup-canceled.mp4");
        File.WriteAllText(original, "preserve this file");
        var delayed = new ControlledRecordingAudio();
        int frames = 0, notifications = 0;
        using (var recorder = new ScreenRecorder((_, _, _) => frames++, worker => worker.Start(), _ => delayed))
        {
            recorder.StatusChanged += (_, state) => { if (state.IsRecording) notifications++; };
            delayed.OnStart = () => { _ = recorder.StopAsync(); };
            Task startup = recorder.StartAsync(region, original, options);
            await ExpectAsync<OperationCanceledException>(() => startup.WaitAsync(timeout, budget),
                "Stop while opening an audio device cancels startup").ConfigureAwait(false);
            await recorder.StopAsync().WaitAsync(timeout, budget).ConfigureAwait(false);
            Check(startup.IsCanceled && delayed.Disposed && frames == 0 && notifications == 0,
                "Canceled device startup releases the source without capturing a frame or announcing recording");
            Check(File.ReadAllText(original) == "preserve this file" && !Directory.EnumerateFiles(directory, ".snip-recording-*").Any(),
                "Stop during device startup cleans the temporary MP4 and preserves the original destination");
        }

        string destination = Path.Combine(directory, "delayed-encode.mp4");
        var audio = new ControlledRecordingAudio { FailOnDispose = true };
        var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action? requestStop = null;
        using var active = new ScreenRecorder((bitmap, _, _) =>
        {
            using Graphics g = Graphics.FromImage(bitmap);
            g.Clear(Color.CadetBlue);
            audio.Duration = TimeSpan.FromMilliseconds(++frames * 100);
            if (frames != 5) return;
            requestStop!();
            // Simulate a stalled final capture returning long after the stop click.
            audio.Duration = TimeSpan.FromSeconds(2);
            stopRequested.TrySetResult();
        }, worker => worker.Start(), _ => audio);
        requestStop = () => { _ = active.StopAsync(); };
        try
        {
            await active.StartAsync(region, destination, options).WaitAsync(timeout, budget).ConfigureAwait(false);
            await stopRequested.Task.WaitAsync(timeout, budget).ConfigureAwait(false);
        }
        finally { await active.StopAsync().WaitAsync(timeout, budget).ConfigureAwait(false); }
        Check(frames == 5 && active.Duration == TimeSpan.FromMilliseconds(500) && audio.ReadCount == 24000,
            "A stalled frame never drains audio beyond the stop click at 500 ms");
        Check(audio.Stopped && audio.Disposed && active.Error == null &&
            active.AudioWarning?.Contains("Synthetic release failure", StringComparison.Ordinal) == true,
            "A device disposal exception leaves a usable completed recording and a warning");
        var metadata = await VideoReviewService.InspectAsync(destination, budget).ConfigureAwait(false);
        Check(metadata.HasAudio && metadata.Duration.TotalMilliseconds is >= 450 and <= 650,
            "Windows reads the finalized half-second MP4 without the synthetic 1.5-second audio tail");
    }

    private static async Task CheckFirstRecordingFrameAsync(string directory, Rectangle region, CancellationToken budget)
    {
        var options = new ScreenRecordingOptions { RecordMicrophone = false, RecordSystemAudio = false, IncludeCursor = false, FramesPerSecond = 5 };
        var timeout = TimeSpan.FromSeconds(12);
        string original = Path.Combine(directory, "cancel-first-frame.mp4");
        byte[] preserve = [6, 3, 8, 7];
        File.WriteAllBytes(original, preserve);
        foreach (bool duringCapture in new[] { false, true })
        {
            int prepared = 0, captured = 0, announcements = 0;
            Action stop = null!;
            using var recorder = new ScreenRecorder((_, _, _) =>
            {
                captured++;
                if (duringCapture) stop();
            });
            stop = () => { _ = recorder.StopAsync(); };
            options.BeforeFrameCapture = () =>
            {
                prepared++;
                if (!duringCapture) stop();
            };
            recorder.StatusChanged += (_, _) => announcements++;
            Task startup = recorder.StartAsync(region, original, options);
            await ExpectAsync<OperationCanceledException>(() => startup.WaitAsync(timeout, budget),
                "Stop before first-frame acceptance cancels startup").ConfigureAwait(false);
            await recorder.StopAsync().WaitAsync(timeout, budget).ConfigureAwait(false);
            Check(prepared == 1 && captured == (duringCapture ? 1 : 0) && announcements == 0,
                "Stopping in frame preparation prevents acquisition and stopping during acquisition prevents publication");
            Check(startup.IsCanceled && recorder.DestinationPath == null && recorder.Duration == TimeSpan.Zero &&
                File.ReadAllBytes(original).SequenceEqual(preserve) && !Directory.EnumerateFiles(directory, ".snip-recording-*").Any(),
                "Canceled first-frame work leaves no elapsed time, staging file, or changes to an approved destination");
        }

        options.BeforeFrameCapture = null;
        foreach (bool stopOnStatus in new[] { false, true })
        {
            string path = Path.Combine(directory, stopOnStatus ? "stop-on-status.mp4" : "stop-on-ready.mp4");
            int captured = 0, firstAnnouncement = -1;
            using var recorder = new ScreenRecorder((frame, _, _) =>
            {
                using Graphics g = Graphics.FromImage(frame);
                g.Clear(Color.Blue);
                captured++;
            });
            recorder.StatusChanged += (sender, status) =>
            {
                if (!status.IsRecording || firstAnnouncement != -1) return;
                firstAnnouncement = captured;
                if (stopOnStatus) _ = recorder.StopAsync();
            };
            await recorder.StartAsync(region, path, options).WaitAsync(timeout, budget).ConfigureAwait(false);
            int onReady = Volatile.Read(ref captured);
            await recorder.StopAsync().WaitAsync(timeout, budget).ConfigureAwait(false);
            Check(onReady >= 1 && firstAnnouncement == 1 && (!stopOnStatus || captured == 1),
                "Successful startup and the first active notification both require an accepted frame");
            var metadata = await VideoReviewService.InspectAsync(path, budget).ConfigureAwait(false);
            Check(metadata.Duration > TimeSpan.Zero && !metadata.HasAudio &&
                metadata.Width == region.Width && metadata.Height == region.Height,
                "An immediate stop after a successful start still produces a readable synthetic MP4");
            using var decoded = await VideoTrimService.ReadPreviewFrameInfoAsync(path, TimeSpan.Zero, region.Size, budget)
                .ConfigureAwait(false);
            Color center = decoded.Image.GetPixel(decoded.Image.Width / 2, decoded.Image.Height / 2);
            Check(center.B > 180 && center.R < 70 && center.G < 70,
                "Windows decodes the frame captured before the stop notification");
        }
    }

    private sealed class ControlledRecordingAudio : IRecordingAudio
    {
        public Exception? Error => null;
        public string Status => "Simulated capture source";
        public TimeSpan Duration { get; set; }
        internal int ReadCount { get; private set; }
        internal bool Stopped { get; private set; }
        internal bool Disposed { get; private set; }
        internal bool FailOnDispose { get; init; }
        internal Action? OnStart { get; set; }
        public void Start() => OnStart?.Invoke();
        public void Stop() => Stopped = true;
        public byte[] ReadFrames(int count)
        {
            ReadCount += count;
            return new byte[checked(count * 4)];
        }
        public void Dispose()
        {
            Disposed = true;
            if (FailOnDispose) throw new IOException("Synthetic release failure");
        }
    }
}
