using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using SnipStudio;

internal static partial class Program
{
    // Exercise only the in-memory paint routines. Never create a Form,
    // enumerate displays or read the desktop, pointer or clipboard.
    private static int RunCapturePaintSpeedChecks(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var rows = new List<object>();
        bool passed = true;
        foreach (int width in new[] { 1920, 3840 })
        {
            const int height = 1080;
            var area = new Rectangle(0, 0, width, height);
            using var input = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            var bits = input.LockBits(area, ImageLockMode.WriteOnly, input.PixelFormat);
            try
            {
                var row = new int[width];
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                        row[x] = ((x + y * 13) & 255) << 16 | ((x * 17 + y) & 255) << 8 | ((x * 7 + y * 37) & 255);
                    Marshal.Copy(row, 0, IntPtr.Add(bits.Scan0, y * bits.Stride), width);
                }
            }
            finally { input.UnlockBits(bits); }
            string sourceHash = CapturePaintHash(input);
            using var surface = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            var initial = new Rectangle(64, 74, width - 256, height - 236);
            var moved = new Rectangle(69, 71, initial.Width + 3, initial.Height + 4);
            foreach (bool dragging in new[] { false, true })
            {
                var times = new List<double>();
                var expected = CapturePaintReference(input, dragging ? moved : Rectangle.Empty);
                string actual = "";
                bool exact = true;
                for (int run = 0; run <= 7; run++)
                {
                    using (var g = Graphics.FromImage(surface))
                    {
                        if (dragging) CaptureOverlay.PaintFrozenDesktop(g, input, area, initial, null);
                        else g.Clear(Color.Magenta);
                        g.Flush(FlushIntention.Sync);
                        long start = Stopwatch.GetTimestamp();
                        if (dragging)
                        {
                            using var dirty = CaptureOverlay.CreateSelectionRepaintRegion(initial, moved);
                            dirty.Intersect(area);
                            Rectangle bounds = Rectangle.Ceiling(dirty.GetBounds(g));
                            g.SetClip(dirty, CombineMode.Intersect);
                            CaptureOverlay.PaintFrozenDesktop(g, input, bounds, moved, null);
                            g.ResetClip();
                        }
                        else CaptureOverlay.PaintFrozenDesktop(g, input, area, Rectangle.Empty, null);
                        g.Flush(FlushIntention.Sync);
                        times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    }
                    actual = CapturePaintHash(surface);
                    exact &= actual == expected;
                }
                exact &= CapturePaintHash(input) == sourceHash;
                passed &= exact;
                double median = times.Skip(1).Order().ElementAt(3);
                string name = dragging ? "dirty move" : "initial dim";
                rows.Add(new { name, width, height, firstMs = times[0], warmMedianMs = median,
                    warmMs = times.Skip(1).ToArray(), exact, sourceHash, expected, actual });
                Console.WriteLine(FormattableString.Invariant($"paint {width}x{height} {name} first={times[0]:F3} ms median={median:F3} ms exact={exact}"));
            }
        }
        File.WriteAllText(Path.Combine(outputDirectory, "capture-paint-speed.json"), JsonSerializer.Serialize(
            new { passed, scope = "Offscreen paint and flush only. No live capture, window creation or compositor wait.", rows },
            new JsonSerializerOptions { WriteIndented = true }));
        return passed ? 0 : 1;
    }

    // Frozen pre-optimization reference. Repaint the whole surface for both
    // scenarios so a missed dirty strip is distinguishable from a clean render.
    private static string CapturePaintReference(Bitmap input, Rectangle selection)
    {
        var area = new Rectangle(Point.Empty, input.Size);
        using var surface = new Bitmap(input.Width, input.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(surface))
        {
            var state = g.Save();
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(input, area, 0, 0, input.Width, input.Height, GraphicsUnit.Pixel);
            g.Restore(state);
            using var dimmed = new Region(area);
            if (!selection.IsEmpty) dimmed.Exclude(selection);
            using var brush = new SolidBrush(Color.FromArgb(112, 0, 0, 0));
            g.FillRegion(brush, dimmed);
            g.Flush(FlushIntention.Sync);
        }
        return CapturePaintHash(surface);
    }

    private static string CapturePaintHash(Bitmap image)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var area = new Rectangle(Point.Empty, image.Size);
        var data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[image.Width * 3];
            for (int y = 0; y < image.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                hash.AppendData(row);
            }
        }
        finally { image.UnlockBits(data); }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
