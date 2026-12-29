using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using SnipStudio;
using SnipStudio.WinUI.Backend;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

internal static partial class Program
{
    // Opt in with --recording-media --output <empty directory>. All inputs are generated
    // in memory, with no screen, device, clipboard, playback or user file access.
    private static int RunRecordingMediaChecks(string outputDir)
    {
        string output = Path.GetFullPath(outputDir);
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
        {
            Console.Error.WriteLine("Use an empty recording media evidence directory.");
            return 2;
        }
        Directory.CreateDirectory(output);
        int before = assertions;
        var observed = new List<object> { SampleMemory("Before media checks") };
        var clock = Stopwatch.StartNew();
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        string? failure = null;
        try
        {
            Task.Run(() => CheckRecordingMediaAsync(output, observed, budget.Token)).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            failure = error.ToString();
            Console.Error.WriteLine(failure);
        }
        observed.Add(SampleMemory("After media checks"));
        using var process = Process.GetCurrentProcess();
        string report = JsonSerializer.Serialize(new
        {
            CheckedUtc = DateTimeOffset.UtcNow, Passed = failure is null, Failure = failure,
            Assertions = assertions - before, ElapsedMilliseconds = clock.Elapsed.TotalMilliseconds,
            PeakWorkingSetBytes = process.PeakWorkingSet64,
            Scope = "Offline generated frames and PCM through the production MP4 writer. Media time is synthetic. Throughput excludes live acquisition, playback and verification.",
            Observed = observed
        }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(output, "recording-media.json"), report);
        Console.WriteLine(report);
        return failure is null ? 0 : 1;
    }

    private sealed record RecordingWorkload(int Width, int Height, int Fps, int Seconds, bool Audio, int Runs);

    private static async Task CheckRecordingMediaAsync(string output, List<object> observed, CancellationToken budget)
    {
        await CheckRecordingMediaLifecycleAsync(output, budget).ConfigureAwait(false);
        observed.Add(new { RecorderLifecycle = "Passed" });
        RecordingWorkload[] cases =
        [
            new(320, 180, 15, 3, false, 3),
            new(1280, 720, 15, 3, true, 3),
            new(1280, 720, 15, 6, true, 3),
            new(1920, 1080, 30, 3, true, 3),
            new(640, 360, 15, 60, true, 1)
        ];
        foreach (var spec in cases)
        {
            string label = $"{spec.Width}x{spec.Height}-{spec.Fps}fps-{spec.Seconds}s";
            var elapsed = new List<double>();
            for (int run = 1; run <= spec.Runs; run++)
            {
                budget.ThrowIfCancellationRequested();
                string path = Path.Combine(output, $"{label}-{run}.mp4");
                observed.Add(new { File = Path.GetFileName(path), Run = run, Workload = spec });
                double ms = WriteGeneratedClip(path, spec, observed, budget);
                var verification = Stopwatch.StartNew();
                var metadata = await VideoReviewService.InspectAsync(path, budget).ConfigureAwait(false);
                observed.Add(new { metadata.Width, metadata.Height, metadata.FramesPerSecond, metadata.HasAudio,
                    DurationMs = metadata.Duration.TotalMilliseconds, Bytes = new FileInfo(path).Length, SHA256 = VideoSmokeHash(path) });
                Check(metadata.Width == spec.Width && metadata.Height == spec.Height && metadata.FramesPerSecond == spec.Fps &&
                    metadata.HasAudio == spec.Audio, $"{label} retained the exact video format and stream selection");
                Check(Math.Abs(metadata.Duration.TotalSeconds - spec.Seconds) < .1, $"{label} duration includes no lost or extra segment");
                await CheckGeneratedFramesAsync(path, spec, budget).ConfigureAwait(false);
                if (spec.Audio) await CheckGeneratedAudioAsync(path, spec.Seconds, observed, budget).ConfigureAwait(false);
                observed.Add(new { VerificationMs = verification.Elapsed.TotalMilliseconds, Memory = SampleMemory(label) });
                elapsed.Add(ms);
            }
            elapsed.Sort();
            observed.Add(new { Workload = spec, MedianEncodeMs = elapsed[elapsed.Count / 2], MinMs = elapsed[0], MaxMs = elapsed[^1] });
        }
    }

    // Keep the writer, all its COM calls and disposal on the same thread.
    private static double WriteGeneratedClip(string path, RecordingWorkload spec, List<object> observed, CancellationToken budget)
    {
        int w = spec.Width, h = spec.Height, count = spec.Seconds * spec.Fps;
        using Bitmap frame = new(w, h, PixelFormat.Format32bppRgb);
        byte[] audio = new byte[48000 / spec.Fps * 4];
        var timer = Stopwatch.StartNew();
        using var writer = new MediaFoundationVideoWriter(path, w, h, spec.Fps, spec.Audio);
        double startup = timer.Elapsed.TotalMilliseconds;
        timer.Stop();
        using (Bitmap wrongSize = new(2, 2))
            Expect<ArgumentException>(() => writer.WriteVideo(wrongSize, 0, 1), "Reject a mismatched frame before encoding");
        Expect<ArgumentOutOfRangeException>(() => writer.WriteVideo(frame, -1, 1), "Reject a negative timestamp");
        Expect<ArgumentOutOfRangeException>(() => writer.WriteVideo(frame, 0, 0), "Reject a zero duration");
        if (spec.Audio)
            Expect<ArgumentException>(() => writer.WriteAudio(new byte[3], 0, 1), "Reject a truncated stereo sample");
        else
            Expect<InvalidOperationException>(() => writer.WriteAudio(audio, 0, 1), "Reject audio on a silent recording");
        Check(writer.VideoSampleCount == 0, "Rejected samples leave the writer usable and empty");
        timer.Start();
        for (int i = 0; i < count; i++)
        {
            budget.ThrowIfCancellationRequested();
            long at = i * TimeSpan.TicksPerSecond / spec.Fps;
            long duration = (i + 1) * TimeSpan.TicksPerSecond / spec.Fps - at;
            using (Graphics graphics = Graphics.FromImage(frame))
            {
                graphics.Clear(Color.Black);
                graphics.FillRectangle(Brushes.Red, 0, 0, w / 8, h / 4);
                graphics.FillRectangle(Brushes.Lime, 0, h * 3 / 4, w / 8, h / 4);
                graphics.FillRectangle(Brushes.Blue, w / 8 + i * w / (2 * count), h / 3, w / 8, h / 3);
                if (i % spec.Fps * 4 >= spec.Fps && i % spec.Fps * 4 < 3 * spec.Fps)
                    graphics.FillRectangle(Brushes.White, w * 7 / 8, 0, w / 8, h);
            }
            writer.WriteVideo(frame, at, duration);
            if (!spec.Audio) continue;
            for (int s = 0; s < audio.Length / 4; s++)
            {
                int phase = (i * (audio.Length / 4) + s) % 48000;
                double amplitude = phase is >= 12000 and < 36000 ? 10000 : 0;
                BinaryPrimitives.WriteInt16LittleEndian(audio.AsSpan(s * 4), (short)(amplitude * Math.Sin(Math.Tau * phase / 120)));
                BinaryPrimitives.WriteInt16LittleEndian(audio.AsSpan(s * 4 + 2), (short)(amplitude * Math.Sin(Math.Tau * phase / 60)));
            }
            writer.WriteAudio(audio, at, duration);
        }
        double submitted = timer.Elapsed.TotalMilliseconds;
        writer.Complete();
        timer.Stop();
        double total = timer.Elapsed.TotalMilliseconds;
        observed.Add(new { StartupMs = startup, GenerateAndSubmitMs = submitted - startup, FinalizeMs = total - submitted,
            EncodeMs = total, Frames = writer.VideoSampleCount, FramesPerSecond = count * 1000.0 / total });
        writer.Complete();
        Expect<InvalidOperationException>(() => writer.WriteVideo(frame, 0, 1), "Finalization closes the video stream");
        Check(writer.VideoSampleCount == count, "Each valid input frame was submitted once");
        return total;
    }

    private static async Task CheckGeneratedFramesAsync(string path, RecordingWorkload spec, CancellationToken budget)
    {
        Size bounds = new(640, 360);
        await ExpectAsync<OperationCanceledException>(() => VideoTrimService.ReadPreviewFrameInfoAsync(path,
            TimeSpan.Zero, bounds, new CancellationToken(true)), "Canceled preview does not consume the decoder slot");
        foreach (double at in new[] { .1, .5, spec.Seconds / 2.0, spec.Seconds - .5, spec.Seconds - .1 })
        {
            using var frame = await VideoTrimService.ReadPreviewFrameInfoAsync(path, TimeSpan.FromSeconds(at), bounds, budget).ConfigureAwait(false);
            double time = frame.Timestamp.TotalSeconds;
            Check(Math.Abs(time - at) <= 1.0 / spec.Fps + .01, $"Video sample at {at}s is within one frame");
            Bitmap image = frame.Image;
            int w = image.Width, h = image.Height;
            Color top = image.GetPixel(w / 16, h / 8), bottom = image.GetPixel(w / 16, h * 7 / 8);
            Check(top.R > 160 && top.G < 100 && bottom.G > 130 && bottom.R < 100, $"Video orientation is correct at {at}s");
            int x = (int)(w * (3.0 / 16 + time / (2 * spec.Seconds)));
            Color bar = image.GetPixel(x, h / 2);
            Check(bar.B > 150 && bar.R < 100 && image.GetPixel(x - w / 9, h / 2).B < 100 &&
                image.GetPixel(x + w / 9, h / 2).B < 100, $"Moving bar position follows the timeline at {at}s");
            int level = image.GetPixel(w * 15 / 16, h / 2).R;
            Check(time % 1 is >= .25 and < .75 ? level > 200 : level < 50, $"Visual pulse follows the test signal at {at}s");
        }
    }

    // An audio track flag cannot detect silence, swapped channels or drift. Decode the
    // finished MP4 through the Windows transcoder and measure the actual stereo waveform.
    private static async Task CheckGeneratedAudioAsync(string path, int seconds, List<object> observed, CancellationToken budget)
    {
        string wave = Path.ChangeExtension(path, ".wav");
        using (File.Open(wave, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        var input = await StorageFile.GetFileFromPathAsync(path).AsTask(budget).ConfigureAwait(false);
        var output = await StorageFile.GetFileFromPathAsync(wave).AsTask(budget).ConfigureAwait(false);
        var profile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.High);
        profile.Audio = AudioEncodingProperties.CreatePcm(48000, 2, 16);
        var prepared = await new MediaTranscoder().PrepareFileTranscodeAsync(input, output, profile).AsTask(budget).ConfigureAwait(false);
        if (!prepared.CanTranscode) throw new InvalidOperationException("Windows could not decode the test audio to PCM: " + prepared.FailureReason);
        await prepared.TranscodeAsync().AsTask(budget).ConfigureAwait(false);
        using BinaryReader reader = new(File.OpenRead(wave));
        Stream stream = reader.BaseStream;
        Check(reader.ReadUInt32() == 0x46464952 && reader.ReadUInt32() + 8L == stream.Length && reader.ReadUInt32() == 0x45564157,
            "Decoded PCM has a complete RIFF WAVE header");
        bool stereo = false;
        while (stream.Position + 8 <= stream.Length)
        {
            uint id = reader.ReadUInt32(), size = reader.ReadUInt32();
            long end = stream.Position + size;
            Check(end <= stream.Length, "WAVE chunk fits within the decoded audio file");
            if (id == 0x20746D66 && size >= 16) // fmt
                stereo = reader.ReadUInt16() is 1 or 0xfffe && reader.ReadUInt16() == 2 && reader.ReadUInt32() == 48000 &&
                    reader.ReadUInt32() == 192000 && reader.ReadUInt16() == 4 && reader.ReadUInt16() == 16;
            if (id == 0x61746164) // data
            {
                Check(stereo && size % 4 == 0 && Math.Abs(size / 192000.0 - seconds) < .1,
                    "Decoded stereo PCM16 matches video length within 100 ms including AAC padding");
                int minOffset = int.MaxValue, maxOffset = int.MinValue;
                for (int second = 0; second < seconds; second++)
                {
                    budget.ThrowIfCancellationRequested();
                    int left = 0, right = 0, onset = -1;
                    bool armedLeft = true, armedRight = true;
                    for (int sample = 0; sample < 48000 && stream.Position < end; sample++)
                    {
                        int l = reader.ReadInt16(), r = reader.ReadInt16();
                        if (onset < 0 && Math.Max(Math.Abs(l), Math.Abs(r)) > 2000) onset = sample;
                        if (sample < 19200 || sample >= 28800) continue;
                        if (l < -2000) armedLeft = true;
                        if (r < -2000) armedRight = true;
                        if (armedLeft && l > 2000) { left++; armedLeft = false; }
                        if (armedRight && r > 2000) { right++; armedRight = false; }
                    }
                    Check(Math.Abs(left - 80) <= 2 && Math.Abs(right - 160) <= 2, $"Second {second} retains 400 Hz left and 800 Hz right");
                    int offset = onset - 12000;
                    Check(Math.Abs(offset) < 4800, $"Second {second} audio pulse starts within 100 ms of the visual pulse schedule");
                    minOffset = Math.Min(minOffset, offset);
                    maxOffset = Math.Max(maxOffset, offset);
                }
                observed.Add(new { DecodedAudioMs = size / 192.0, MinOnsetOffsetMs = minOffset / 48.0, MaxOnsetOffsetMs = maxOffset / 48.0 });
                Check(maxOffset - minOffset < 1200, "Pulse alignment drifts by less than 25 ms over the recording");
                return;
            }
            stream.Position = end + (size & 1);
        }
        throw new InvalidDataException("Decoded recording did not contain WAVE data.");
    }
}
