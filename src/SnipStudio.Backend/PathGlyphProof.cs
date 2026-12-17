#nullable enable
using System;
using System.Drawing;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnipStudio;

internal static class PathGlyphProof
{
    // At small sizes a capital I and a lowercase l can be equally tall.
    // Their advance widths and the following punctuation may still differ.
    internal static string Verify(Bitmap source, RectangleF bounds, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(path) || path.Length is < 12 or > 200 ||
            !path.Contains(@":\", StringComparison.Ordinal) ||
            !float.IsFinite(bounds.X) || !float.IsFinite(bounds.Y) ||
            !float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height) ||
            bounds.Width is < 75 or > 1150 || bounds.Height is < 7 or > 26 ||
            !new RectangleF(0, 0, source.Width, source.Height).Contains(bounds)) return path;

        int position = -1;
        for (int i = 1; i < path.Length - 1; i++)
        {
            if (path[i] != 'l' || !char.IsAsciiLetterUpper(path[i - 1]) ||
                path[i + 1] is not ('.' or '\\' or '-' or '_')) continue;
            if (position >= 0) return path;
            position = i;
        }
        if (position < 0) return path;

        var area = Rectangle.FromLTRB((int)Math.Floor(bounds.Left) - 5, (int)Math.Floor(bounds.Top) - 2,
            (int)Math.Ceiling(bounds.Right) + 5, (int)Math.Ceiling(bounds.Bottom) + 2);
        if (!new Rectangle(Point.Empty, source.Size).Contains(area)) return path;
        try
        {
            var observed = Profile(source, area, token);
            if (observed == null) return path;
            string candidate = path[..position] + "I" + path[(position + 1)..];
            using var model = new Bitmap(area.Width + 12, 52);
            using var graphics = Graphics.FromImage(model);
            using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
            format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
            double originalBest = 1, candidateBest = 1;
            for (int height = 9; height <= 32; height++)
            {
                token.ThrowIfCancellationRequested();
                using var font = new Font("Segoe UI", height, FontStyle.Regular, GraphicsUnit.Pixel);
                foreach (var mode in new[] { TextRenderingHint.AntiAlias, TextRenderingHint.AntiAliasGridFit, TextRenderingHint.ClearTypeGridFit })
                {
                    graphics.TextRenderingHint = mode;
                    if (Math.Abs(graphics.MeasureString(candidate, font, 2048, format).Width - bounds.Width) > 6) continue;
                    int stem = 6 + (int)Math.Round(graphics.MeasureString(path[..position], font, 2048, format).Width);
                    if (stem < 15 || stem + 13 >= area.Width) continue;
                    double[]? Render(string value)
                    {
                        graphics.Clear(Color.White);
                        graphics.DrawString(value, font, Brushes.Gray, 6, 2, format);
                        return Profile(model, new Rectangle(0, 0, model.Width, model.Height), token);
                    }
                    var prior = Render(path);
                    var next = Render(candidate);
                    if (prior == null || next == null) continue;
                    // Require a single alignment for the entire path and the stem.
                    // An equally plausible rendering of the original vetoes a change.
                    for (int shift = 0; shift <= 5; shift++)
                    {
                        double original = Error(observed, prior, shift, 0, observed.Length);
                        double changed = Error(observed, next, shift, 0, observed.Length);
                        originalBest = Math.Min(originalBest, original);
                        if (changed >= .115 || changed >= candidateBest) continue;
                        int start = stem - shift - 6, end = stem - shift + 12;
                        double local = Error(observed, next, shift, start, end);
                        double oldStem = Error(observed, prior, shift, start, end);
                        if (local < .05 && oldStem > local + (changed < .001 ? .04 : .065) && oldStem > local * 4)
                            candidateBest = changed;
                    }
                }
            }
            return candidateBest + .045 < originalBest && candidateBest * 1.7 < originalBest ? candidate : path;
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException)
        {
            return path;
        }
    }


    // Very small clipped paths may end in a single OCR dash or a pair of
    // quotes. Accept an ellipsis only with a near-exact local raster match.
    internal static string VerifyClipping(Bitmap source, RectangleF bounds, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (path.Length is < 16 or > 200 || !path.Contains(@":\", StringComparison.Ordinal) ||
            bounds.Width is < 75 or > 1150 || bounds.Height is < 7 or > 26 ||
            !(path.EndsWith(".-", StringComparison.Ordinal) || path.EndsWith("„.", StringComparison.Ordinal))) return path;
        try
        {
            return CompareClipping(source, bounds, path, token);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException)
        {
            return path;
        }
    }

    private static string CompareClipping(Bitmap source, RectangleF bounds, string path, CancellationToken token)
    {
        string replacement = path[..^2] + "...";
        int start = path.Length - 2;
        // A stray angle bracket is illegal in a Windows filename. Test
        // whether the diagonals really are an x. Never infer missing digits.
        int bracket = replacement.LastIndexOfAny(['<', '>']);
        if (bracket >= 0 && bracket >= start - 4)
        {
            replacement = replacement[..bracket] + "x" + replacement[(bracket + 1)..];
            start = bracket;
        }
        var area = Rectangle.Inflate(Rectangle.Ceiling(bounds), 5, 2);
        if (!new Rectangle(Point.Empty, source.Size).Contains(area)) return path;
        var observed = Profile(source, area, token);
        if (observed == null) return path;
        using var model = new Bitmap(area.Width + 24, 52);
        using var graphics = Graphics.FromImage(model);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        foreach (var mode in new[] { TextRenderingHint.ClearTypeGridFit, TextRenderingHint.AntiAlias })
        for (int height = 9; height <= 32; height++)
        {
            token.ThrowIfCancellationRequested();
            graphics.TextRenderingHint = mode;
            using var font = new Font("Segoe UI", height, FontStyle.Regular, GraphicsUnit.Pixel);
            if (Math.Abs(graphics.MeasureString(replacement, font, 2048, format).Width - bounds.Width) > 6) continue;
            int suffix = 8 + (int)Math.Round(graphics.MeasureString(path[..start], font, 2048, format).Width);
            if (suffix < 16 || suffix >= area.Width - 2) continue;
            double[]? Render(string text)
            {
                graphics.Clear(Color.White);
                graphics.DrawString(text, font, Brushes.Gray, 8, 2, format);
                return Profile(model, new Rectangle(0, 0, model.Width, model.Height), token);
            }
            var prior = Render(path);
            var next = Render(replacement);
            if (prior == null || next == null) continue;
            double bestOriginal = 1, bestLocal = 1;
            for (int shift = 0; shift <= 8; shift++)
            {
                int left = suffix - shift - 3;
                // A locally similar dash cannot veto a match if that shift
                // misaligns the entire drive and directory prefix.
                if (Error(observed, prior, shift, 0, observed.Length) < .1)
                    bestOriginal = Math.Min(bestOriginal, Error(observed, prior, shift, left, observed.Length));
                if (Error(observed, next, shift, 0, observed.Length) < .1)
                    bestLocal = Math.Min(bestLocal, Error(observed, next, shift, left, observed.Length));
            }
            if (bestLocal < .015 && bestOriginal > bestLocal + .12) return replacement;
        }
        return path;
    }

    private static double[]? Profile(Bitmap image, Rectangle area, CancellationToken token)
    {
        var columns = new double[area.Width];
        int darkest = 255;
        var pixels = TextRecognition.ReadPixels(image, area);
        for (int y = 0; y < area.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < area.Width; x++)
            {
                int i = (y * area.Width + x) * 4;
                if (pixels[i + 3] != 255) return null;
                int green = pixels[i + 1];
                darkest = Math.Min(darkest, green);
                columns[x] += Math.Max(0, 251 - green);
            }
        }
        if (darkest > 210) return null;
        for (int x = 0; x < columns.Length; x++) columns[x] /= 251 - darkest;
        return columns;
    }

    private static double Error(double[] observed, double[] rendered, int shift, int start, int end)
    {
        double residual = 0, energy = 0;
        for (int x = start; x < end; x++)
        {
            double a = observed[x], b = rendered[x + shift];
            residual += (a - b) * (a - b);
            energy += a * a + b * b;
        }
        return energy > 0 ? residual / energy : 1;
    }
}
