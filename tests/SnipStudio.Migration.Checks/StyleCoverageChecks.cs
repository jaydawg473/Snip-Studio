using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using SnipStudio;

internal static partial class Program
{
    private static void CheckStyleCoverage()
    {
        // Each possible RGB sum, including subpixel antialiasing where
        // the three channels differ. Compare with the original projection.
        using var bitmap = new Bitmap(766, 3, PixelFormat.Format24bppRgb);
        for (int sum = 0; sum <= 765; sum++)
        {
            int r = Math.Min(sum, 255), g = Math.Clamp(sum - 255, 0, 255), b = Math.Max(sum - 510, 0);
            bitmap.SetPixel(sum, 0, Color.FromArgb(r, g, b));
            bitmap.SetPixel(sum, 1, Color.FromArgb(g, b, r));
            bitmap.SetPixel(sum, 2, Color.FromArgb(b, r, g));
        }
        var read = typeof(SourceTextMatcher).GetMethod("ReadCoverage", BindingFlags.NonPublic | BindingFlags.Static)!;
        foreach (var (ink, paper) in new[] { (Color.Black, Color.White), (Color.White, Color.Black),
            (Color.DarkBlue, Color.LightGray), (Color.Gray, Color.Gray) })
        {
            var raster = read.Invoke(null, [bitmap, ink, paper, CancellationToken.None])!;
            var values = (byte[])raster.GetType().GetField("Values", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(raster)!;
            int r = ink.R - paper.R, g = ink.G - paper.G, b = ink.B - paper.B;
            double denominator = Math.Max(1, r * r + g * g + b * b);
            var bounds = Rectangle.Empty;
            var expected = new byte[bitmap.Width * bitmap.Height];
            for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
            {
                Color c = bitmap.GetPixel(x, y);
                double projected = ((c.R - paper.R) * r + (c.G - paper.G) * g + (c.B - paper.B) * b) / denominator;
                byte value = (byte)Math.Clamp(Math.Round(projected * 255), 0, 255);
                expected[y * bitmap.Width + x] = value;
                if (value < 42) continue;
                var dot = new Rectangle(x, y, 1, 1);
                bounds = bounds.IsEmpty ? dot : Rectangle.Union(bounds, dot);
            }
            Check(values.SequenceEqual(expected) && bounds.Equals(raster.GetType()
                .GetField("Ink", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(raster)),
                $"All coverage bytes and ink bounds match for {ink} over {paper}");
        }

        var faint = Enumerable.Repeat((byte)1, 3060).ToArray();
        Check(!SourceTextMatcher.HasEnoughInk(faint, default) &&
            SourceTextMatcher.HasEnoughInk([.. faint, 1], default) &&
            !SourceTextMatcher.HasEnoughInk(new byte[4097], default) &&
            SourceTextMatcher.HasEnoughInk(Enumerable.Repeat((byte)255, 12).ToArray(), default),
            "The ink gate preserves the floating-point boundary and solid-pixel threshold");
        bool canceled = false;
        try { SourceTextMatcher.HasEnoughInk(faint, new CancellationToken(true)); }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled, "Canceled ink analysis stops before scanning the source");
    }
}
