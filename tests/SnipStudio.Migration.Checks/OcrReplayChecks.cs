using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text.Json;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    // Use the previous engine's actual text and geometry. Neither the reference
    // transcript nor the old warnings should be inputs to the image comparison.
    private sealed record ReplayWord(string Text, RectangleF Bounds);
    private sealed record ReplayLimits(RectangleF RecognitionClipBounds, RectangleF ExcludedGraphicBounds);
    private sealed record ReplayFrame(string Name, string InputFileName, string InputSHA256, long InputBytes,
        int Width, int Height, bool Available, string Language, double? TextAngle, bool WasResized,
        bool CodeLayout, bool DialogLayout, bool GridDetected, string[] ActualLines, RectangleF[] LineBounds,
        ReplayLimits[] RegionLimits, ReplayWord[][] WordBounds, RectangleF[] ProtectedGraphics);

    private static async Task<int> RunOcrReplayAsync(string report, string input, string output)
    {
        try
        {
            report = LocalPath(report);
            input = LocalPath(input);
            output = LocalPath(output);
            if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
                throw new IOException("Use a new empty replay directory.");

            var file = new FileInfo(report);
            if (file.Length is < 1 or > 32 * 1024 * 1024)
                throw new InvalidDataException("Invalid OCR fixture report size.");
            using var json = JsonDocument.Parse(File.ReadAllBytes(report));
            var fixtures = json.RootElement.GetProperty("Fixtures");
            if (fixtures.GetArrayLength() is < 1 or > 64)
                throw new InvalidDataException("Supply between 1 and 64 completed OCR fixtures.");

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var results = new List<object>();
            foreach (var saved in fixtures.EnumerateArray())
            {
                var frame = saved.Deserialize<ReplayFrame>() ?? throw new InvalidDataException("Empty fixture.");
                if (string.IsNullOrWhiteSpace(frame.Name) || !names.Add(frame.Name) ||
                    string.IsNullOrWhiteSpace(frame.InputFileName) ||
                    frame.InputFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    !frame.InputFileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Each fixture requires a unique name and a local PNG leaf name.");
                var imageFile = new FileInfo(LocalPath(Path.Combine(input, frame.InputFileName)));
                if (frame.InputBytes is < 1 or > 128L * 1024 * 1024 || imageFile.Length != frame.InputBytes)
                    throw new InvalidDataException("Fixture size mismatch.");
                byte[] bytes = File.ReadAllBytes(imageFile.FullName);
                string digest = Convert.ToHexString(SHA256.HashData(bytes));
                if (!digest.Equals(frame.InputSHA256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Fixture SHA-256 mismatch.");
                using var stream = new MemoryStream(bytes, writable: false);
                using var png = new Bitmap(stream);
                if (png.RawFormat.Guid != ImageFormat.Png.Guid || png.Width != frame.Width ||
                    png.Height != frame.Height || (long)png.Width * png.Height > 16_777_216)
                    throw new InvalidDataException("Unexpected fixture image format or dimensions.");

                using var bitmap = png.Clone(new Rectangle(Point.Empty, png.Size), PixelFormat.Format32bppArgb);
                var result = RestoreReplayFrame(frame);
                var timer = System.Diagnostics.Stopwatch.StartNew();
                await OfflineOcrEngine.CheckFinalImageAsync(result, bitmap, CancellationToken.None);
                timer.Stop();
                using var session = new EditorSession();
                session.OpenImageBytes(bytes);
                var baseline = session.GetCaptureBaseline();
                var snapshot = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, result);
                results.Add(new
                {
                    frame.Name, InputSHA256 = digest, frame.GridDetected,
                    ReviewMilliseconds = timer.Elapsed.TotalMilliseconds, result.Message,
                    ActualLines = snapshot.Lines.Select(line => line.Text).ToArray(),
                    snapshot.UncertainCharacters, snapshot.PossibleMissingText
                });
            }
            // A missing or invalid input never produces a partial evidence file.
            var evidence = new
            {
                CheckedUtc = DateTimeOffset.UtcNow,
                Scope = "Replayed saved OCR lines and word rectangles against verified PNGs. Old reports omit grid edges, glyph footprints and worker alternatives. Warning accuracy must be scored separately.",
                Fixtures = results
            };
            byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(evidence, new JsonSerializerOptions { WriteIndented = true });
            Directory.CreateDirectory(output);
            using var destination = new FileStream(Path.Combine(output, "replay.json"), FileMode.CreateNew, FileAccess.Write);
            destination.Write(serialized);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"OCR replay failed ({error.GetType().Name}): {error.Message}");
            return 1;
        }

        static string LocalPath(string path)
        {
            string full = Path.GetFullPath(path);
            if (!Path.IsPathFullyQualified(path) || full.StartsWith(@"\\", StringComparison.Ordinal))
                throw new ArgumentException("Use absolute local paths for OCR replay.");
            if ((File.Exists(full) || Directory.Exists(full)) && File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Use regular files and directories for OCR replay.");
            return full;
        }
    }

    private static TextRecognitionResult RestoreReplayFrame(ReplayFrame frame)
    {
        if (!frame.Available || frame.ActualLines is not { Length: <= 4096 } ||
            frame.LineBounds?.Length != frame.ActualLines.Length || frame.WordBounds?.Length != frame.ActualLines.Length ||
            frame.RegionLimits?.Length != frame.ActualLines.Length || frame.ProtectedGraphics == null)
            throw new InvalidDataException("Incomplete OCR line geometry.");
        var result = new TextRecognitionResult
        {
            Available = true, Language = frame.Language, TextAngle = frame.TextAngle,
            WasResized = frame.WasResized, IsCodeLayout = frame.CodeLayout, IsCaptionedDialog = frame.DialogLayout,
            Text = string.Join(Environment.NewLine, frame.ActualLines)
        };
        result.ProtectedGraphics.AddRange(frame.ProtectedGraphics);
        for (int i = 0; i < frame.ActualLines.Length; i++)
        {
            var line = new TextLineRegion
            {
                Text = frame.ActualLines[i], Bounds = frame.LineBounds[i],
                RecognitionClipBounds = frame.RegionLimits[i].RecognitionClipBounds,
                ExcludedGraphicBounds = frame.RegionLimits[i].ExcludedGraphicBounds
            };
            foreach (var word in frame.WordBounds[i])
                line.Words.Add(new TextWordRegion { Text = word.Text, Bounds = word.Bounds });
            result.Lines.Add(line);
        }
        return result;
    }
}
