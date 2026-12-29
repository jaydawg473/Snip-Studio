using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    // Opt in with --recording-export-speed --output <empty directory>.
    private static int RunRecordingExportSpeedChecks(string outputDir)
    {
        string output = Path.GetFullPath(outputDir);
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
        {
            Console.Error.WriteLine("Use an empty recording export evidence directory.");
            return 2;
        }
        Directory.CreateDirectory(output);
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var observed = new List<object>();
        int before = assertions;
        string? failure = null;
        try
        {
            Task.Run(() => CheckRecordingExportSpeedAsync(output, observed, budget.Token)).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            failure = error.ToString();
            Console.Error.WriteLine(failure);
        }
        string report = JsonSerializer.Serialize(new
        {
            CheckedUtc = DateTimeOffset.UtcNow, Passed = failure is null, Failure = failure, Assertions = assertions - before,
            Scope = "One second of labeled 1080p30 video and generated stereo pulses exported to 720p15. A 1 MiB MP4 free box enables the export planner, so file size is not a compression benchmark. All verification follows the timed exports.",
            Observed = observed
        }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(output, "recording-export-speed.json"), report);
        Console.WriteLine(report);
        return failure is null ? 0 : 1;
    }

    private static void CheckExportBorders()
    {
        using var frame = new Bitmap(192, 108, PixelFormat.Format32bppRgb);
        using var resized = new Bitmap(128, 72, PixelFormat.Format32bppRgb);
        using var scaler = Graphics.FromImage(resized);
        using var sampling = VideoTrimService.CreateExportSampling(scaler);
        // The output must retain the entire solid field, including corners,
        // regardless of the edge pixels left by the preceding frame.
        foreach (var color in new[] { Color.White, Color.Black, Color.White })
        {
            using (var source = Graphics.FromImage(frame)) source.Clear(color);
            VideoTrimService.ScaleExportFrame(scaler, frame, resized.Size, sampling);
            scaler.Flush();
            int errors = 0;
            for (int y = 0; y < resized.Height; ++y)
                for (int x = 0; x < resized.Width; ++x)
                    if (resized.GetPixel(x, y).ToArgb() != color.ToArgb()) ++errors;
            Check(errors == 0, $"A scaled {color.Name} frame has no history or dark border, got {errors} bad pixels");
        }
    }

    private static async Task CheckRecordingExportSpeedAsync(string output, List<object> observed, CancellationToken budget)
    {
        CheckExportBorders();
        string source = Path.Combine(output, "numbered-1080p30.mp4");
        WriteNumberedRecording(source, budget);
        string hash = VideoSmokeHash(source);
        var original = await VideoReviewService.InspectAsync(source, budget).ConfigureAwait(false);
        Check(original.Width == 1920 && original.Height == 1080 && original.FramesPerSecond == 30 && original.HasAudio &&
            Math.Abs(original.Duration.TotalSeconds - 1) < .1, "Source contains one second of 1080p30 with audio");
        CheckRecordingTracks(source, 30);
        var plan = VideoTrimService.CreateExportPlan(original, new FileInfo(source).Length, VideoExportPreset.Balanced720p, 0);
        Check(plan.Width == 1280 && plan.Height == 720 && plan.FramesPerSecond == 15 && plan.HasAudio,
            "Balanced export selects 720p15 with audio");
        using var process = Process.GetCurrentProcess();
        observed.Add(new { SourceHash = hash, SourceBytes = plan.SourceBytes, BeforeExportPeakBytes = process.PeakWorkingSet64 });

        var files = new List<string>();
        var warmMs = new List<double>();
        var warmAllocated = new List<long>();
        for (int run = 0; run <= 5; run++)
        {
            string destination = Path.Combine(output, $"export-{run}.mp4");
            budget.ThrowIfCancellationRequested();
            int collections = GC.CollectionCount(2);
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            var result = await VideoReviewService.ExportAsync(source, destination, plan, budget).ConfigureAwait(false);
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            process.Refresh();
            observed.Add(new { Run = run, FirstExport = run == 0, ExportMs = ms, AllocatedBytes = bytes,
                Gen2Collections = GC.CollectionCount(2) - collections, ProcessPeakBytes = process.PeakWorkingSet64, result.Bytes });
            Check(result.Path == destination && result.Bytes == new FileInfo(destination).Length && result.Bytes > 0 &&
                result.Bytes < plan.SourceBytes, "Export publishes a smaller MP4 at its requested destination");
            files.Add(destination);
            if (run == 0) continue;
            warmMs.Add(ms);
            warmAllocated.Add(bytes);
        }
        warmMs.Sort();
        warmAllocated.Sort();
        observed.Add(new { WarmRuns = warmMs.Count, MedianMs = warmMs[2], MedianAllocatedBytes = warmAllocated[2] });
        Check(VideoSmokeHash(source) == hash, "All exports preserve the original recording");
        foreach (string file in files)
        {
            var metadata = await VideoReviewService.InspectAsync(file, budget).ConfigureAwait(false);
            observed.Add(new { File = Path.GetFileName(file), metadata.Width, metadata.Height,
                metadata.FramesPerSecond, metadata.HasAudio, DurationMs = metadata.Duration.TotalMilliseconds });
            Check(metadata.Width == 1280 && metadata.Height == 720 && metadata.FramesPerSecond == 15 && metadata.HasAudio &&
                Math.Abs(metadata.Duration.TotalSeconds - 1) < .1, "Decoded export is one second of 720p15 with audio");
            CheckRecordingTracks(file, 15);
            var ids = new List<int>();
            for (int index = 0; index < 15; index++)
            {
                var position = TimeSpan.FromSeconds((index + .5) / 15);
                using var frame = await VideoTrimService.ReadPreviewFrameInfoAsync(file, position, new Size(320, 180), budget)
                    .ConfigureAwait(false);
                int id = ReadRecordingFrameId(frame.Image);
                ids.Add(id);
                Check(id == 2 * index && Math.Abs(frame.Timestamp.TotalSeconds - index / 15.0) < .005,
                    $"Output frame {index} retains source ID {2 * index} at its expected time, got {id} at {frame.Timestamp}");
            }
            observed.Add(new { DecodedIds = ids });
            await CheckGeneratedAudioAsync(file, 1, observed, budget).ConfigureAwait(false);
        }
        process.Refresh();
        observed.Add(new { AfterVerificationPeakBytes = process.PeakWorkingSet64 });
    }

    private static void WriteNumberedRecording(string path, CancellationToken budget)
    {
        // A 3 ms early boundary puts each 15 fps output instant inside the
        // even-numbered frame despite MP4 timescale rounding at 30 fps.
        static long VideoTime(int i) => Math.Max(0, i * TimeSpan.TicksPerSecond / 30 - 3 * TimeSpan.TicksPerMillisecond);
        using Bitmap frame = new(1920, 1080, PixelFormat.Format32bppRgb);
        using (var writer = new MediaFoundationVideoWriter(path, frame.Width, frame.Height, 30, true))
        {
            byte[] pcm = new byte[1600 * 4];
            for (int i = 0; i < 30; i++)
            {
                budget.ThrowIfCancellationRequested();
                using (var g = Graphics.FromImage(frame))
                {
                    g.Clear(Color.Navy);
                    for (int bit = 0; bit < 5; bit++)
                    {
                        bool on = (i & (1 << bit)) != 0;
                        g.FillRectangle(on ? Brushes.White : Brushes.Black, bit * 384, 0, 384, 540);
                        g.FillRectangle(on ? Brushes.Black : Brushes.White, bit * 384, 540, 384, 540);
                    }
                }
                writer.WriteVideo(frame, VideoTime(i), VideoTime(i + 1) - VideoTime(i));
                for (int s = 0; s < 1600; s++)
                {
                    int sample = i * 1600 + s;
                    double amplitude = sample is >= 12000 and < 36000 ? 10000 : 0;
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(s * 4), (short)(amplitude * Math.Sin(Math.Tau * sample / 120)));
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(s * 4 + 2), (short)(amplitude * Math.Sin(Math.Tau * sample / 60)));
                }
                long at = i * TimeSpan.TicksPerSecond / 30;
                writer.WriteAudio(pcm, at, (i + 1) * TimeSpan.TicksPerSecond / 30 - at);
            }
            writer.Complete();
        }
        byte[] padding = new byte[1024 * 1024];
        BinaryPrimitives.WriteInt32BigEndian(padding, padding.Length);
        "free"u8.CopyTo(padding.AsSpan(4));
        using var file = File.Open(path, FileMode.Append, FileAccess.Write, FileShare.None);
        file.Write(padding);
    }

    private static int ReadRecordingFrameId(Bitmap image)
    {
        int id = 0;
        for (int bit = 0; bit < 5; bit++)
        {
            int x = image.Width * (2 * bit + 1) / 10;
            int top = image.GetPixel(x, image.Height / 4).R;
            int bottom = image.GetPixel(x, image.Height * 3 / 4).R;
            Check(Math.Abs(top - bottom) > 180, "The decoded frame label retains complementary light and dark bars");
            if (top > bottom) id |= 1 << bit;
        }
        return id;
    }

    // Inspect the generated MP4's actual sample tables. Seeking alone can miss extra
    // frames or silently repeat a previous frame if the video ended before the audio.
    private static void CheckRecordingTracks(string path, int frames)
    {
        byte[] data = File.ReadAllBytes(path);
        int Number(int offset) => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset, 4));
        string Type(int offset) => Encoding.ASCII.GetString(data, offset, 4);
        IEnumerable<(int Start, int End)> Boxes((int Start, int End) parent, string type)
        {
            for (int at = parent.Start; at < parent.End;)
            {
                int size = Number(at), header = 8;
                if (size == 1)
                {
                    size = checked((int)BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(at + 8, 8)));
                    header = 16;
                }
                if (size < header || size > parent.End - at) throw new InvalidDataException("Invalid MP4 box boundary");
                if (Type(at + 4) == type) yield return (at + header, at + size);
                at += size;
            }
        }
        var movie = Boxes((0, data.Length), "moov").Single();
        var tracks = new Dictionary<string, int>();
        foreach (var track in Boxes(movie, "trak"))
        {
            var media = Boxes(track, "mdia").Single();
            var info = Boxes(media, "minf").Single();
            var table = Boxes(info, "stbl").Single();
            var descriptions = Boxes(table, "stsd").Single();
            var sizes = Boxes(table, "stsz").Single();
            tracks.Add(Type(descriptions.Start + 12), Number(sizes.Start + 8));
        }
        Check(tracks.Count == 2 && tracks.GetValueOrDefault("avc1") == frames && tracks.GetValueOrDefault("mp4a") > 0,
            $"MP4 contains exactly {frames} H.264 frames and a nonempty AAC stream");
    }
}
