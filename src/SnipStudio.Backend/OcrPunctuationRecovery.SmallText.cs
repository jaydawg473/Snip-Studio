#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace SnipStudio;

internal static partial class OcrPunctuationRecovery
{
    private static readonly string[] SmallTextFontFamilies =
    [
        "Segoe UI", "Segoe UI Variable Text", "Segoe UI Variable Small", "Arial", "Calibri", "Tahoma",
        "Verdana", "Arial Nova", "Microsoft Sans Serif", "Inter", "Roboto", "Trebuchet MS", "Consolas"
    ];

    private static readonly double[] SmallTextInkFloors = [0, .04, .09, .16];
    private const double SmallTextProjectionInk = .12;

    private sealed record ColorInk(double[] Values, int Width, int Height, Rectangle Bounds, double Energy)
    {
        internal double At(int x, int y, int component) =>
            (uint)x < (uint)Width && (uint)y < (uint)Height ? Values[(y * Width + x) * 3 + component] : 0;

        internal Ink ToGray()
        {
            var pixels = new double[Width * Height];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = (Values[3 * i] + 2 * Values[3 * i + 1] + Values[3 * i + 2]) / 4;
            return new Ink(pixels, Width, Height, Bounds, 1, 0);
        }
    }

    private static bool TryAnchorSmallSegoeText(Bitmap source, List<Anchor> anchors, GlyphCanvas canvas,
        CancellationToken token)
    {
        if (anchors.Count != 3 || anchors.Any(a => a.Text.Length < 4 || a.Ink.Bounds.Height is < 7 or > 14)) return false;
        var observed = new List<ColorInk>(3);
        foreach (Anchor anchor in anchors)
        {
            ColorInk? ink = ReadSmallTextColorInk(source, anchor.Crop, token);
            if (ink == null) return false;
            observed.Add(ink);
        }

        double best = 1.0, bestOther = 1.0;
        int bestSize = 0;
        bool bestIsSegoe = false;
        foreach (string name in SmallTextFontFamilies)
        {
            if (!canvas.InstalledFonts.Contains(name)) continue;
            bool seg = name.StartsWith("Segoe UI", StringComparison.Ordinal);
            using var family = new FontFamily(name);
            if (!family.IsStyleAvailable(FontStyle.Regular)) continue;
            for (int size = 10; size <= 17; size++)
            {
                token.ThrowIfCancellationRequested();
                using var font = new Font(family, size, FontStyle.Regular, GraphicsUnit.Pixel);
                double error = 0;
                for (int index = 0; index < anchors.Count; index++)
                    error += MatchSmallTextAnchor(observed[index], canvas.DrawSmallTextAnchor(anchors[index].Text, font, token));
                error /= anchors.Count;
                if (!seg) bestOther = Math.Min(bestOther, error);
                if (error >= best) continue;
                best = error;
                bestSize = size;
                bestIsSegoe = seg;
            }
        }

        // Treat Segoe variants as aliases. Require independent unquoted
        // letters to fit this physical size and leave a gap to all rivals.
        return bestIsSegoe && bestSize is 13 or 14 && best <= .132 && bestOther - best >= .018;
    }

    private static bool HasSupportedSmallTextBody(ColorInk source, string original, GlyphCanvas canvas,
        CancellationToken token)
    {
        int mark = Array.FindIndex(original.ToCharArray(), IsStraightMark);
        if (mark < 0) return false;
        Rectangle aperture = FindQuoteAperture(source.ToGray(), original, mark);
        if (aperture.IsEmpty) return false;

        // Match all surrounding letters. Comparing only the lower half can
        // confuse italic text with the regular font used elsewhere on its row.
        string[] variants = Forms(original);
        double supported = 1.0, rival = 1.0;
        foreach (string name in SmallTextFontFamilies)
        {
            if (!canvas.InstalledFonts.Contains(name)) continue;
            bool seg = name.StartsWith("Segoe UI", StringComparison.Ordinal);
            using var family = new FontFamily(name);
            foreach (FontStyle style in SmallTextRivalStyles)
            {
                if (!family.IsStyleAvailable(style)) continue;
                for (int size = 10; size <= 17; size++)
                {
                    token.ThrowIfCancellationRequested();
                    using var font = new Font(family, size, style, GraphicsUnit.Pixel);
                    foreach (string variant in variants)
                    {
                        ColorInk? model = canvas.DrawSmallTextAnchor(variant, font, token);
                        if (model == null) continue;
                        Rectangle modelAperture = FindQuoteAperture(model.ToGray(), variant, mark);
                        if (modelAperture.IsEmpty) continue;
                        double error = MatchSmallTextAnchor(source, model, aperture, modelAperture, .20);
                        if (seg && style == FontStyle.Regular && size is 13 or 14) supported = Math.Min(supported, error);
                        else rival = Math.Min(rival, error);
                    }
                }
            }
        }
        return supported <= .19 && rival - supported >= .006;
    }

    private static readonly FontStyle[] SmallTextRivalStyles = [FontStyle.Regular, FontStyle.Italic];

    private static double MatchSmallTextAnchor(ColorInk source, ColorInk? model,
        Rectangle sourceMask = default, Rectangle modelMask = default, double cutoff = 1.0)
    {
        bool mask = !sourceMask.IsEmpty;
        if (model == null || Math.Abs(source.Bounds.Width - model.Bounds.Width) > Math.Max(mask ? 6 : 7, source.Width * .22) ||
            Math.Abs(source.Bounds.Height - model.Bounds.Height) > (mask ? 4 : 5)) return 1.0;
        int xOrigin = source.Bounds.Left - model.Bounds.Left;
        int yOrigin = source.Bounds.Bottom - model.Bounds.Bottom;
        double best = cutoff;
        // Masking can only lower the denominator. Once the accumulated
        // squared difference exceeds best times this upper bound, the
        // remaining pixels cannot bring the normalized score below best.
        double energyBound = (source.Energy + model.Energy) * 1.000001;
        int search = mask ? 6 : 2;
        for (int dx = xOrigin - search; dx <= xOrigin + search; dx++)
            for (int dy = yOrigin - 2; dy <= yOrigin + 2; dy++)
            {
                int left = Math.Min(source.Bounds.Left, model.Bounds.Left + dx) - 1;
                int right = Math.Max(source.Bounds.Right, model.Bounds.Right + dx);
                int top = Math.Min(source.Bounds.Top, model.Bounds.Top + dy) - 1;
                int bottom = Math.Max(source.Bounds.Bottom, model.Bounds.Bottom + dy);
                double energy = 0, error = 0;
                double limit = best * energyBound;
                for (int y = top; y <= bottom && error <= limit; y++)
                    for (int x = left; x <= right; x++)
                    {
                        if (mask && (sourceMask.Contains(x, y) || modelMask.Contains(x - dx, y - dy))) continue;
                        for (int c = 0; c < 3; c++)
                        {
                            double a = source.At(x, y, c);
                            double b = model.At(x - dx, y - dy, c);
                            double delta = a - b;
                            error += delta * delta;
                            energy += a * a + b * b;
                        }
                    }
                if (error <= limit && energy > 0) best = Math.Min(best, error / energy);
            }
        return best;
    }

    private static ColorInk? ReadSmallTextColorInk(Bitmap image, Rectangle crop, CancellationToken token)
    {
        var values = new double[crop.Width * crop.Height * 3];
        List<byte>[] edges = [[], [], []];
        var row = new byte[crop.Width * 4];
        BitmapData data = image.LockBits(crop, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < crop.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                for (int x = 0; x < crop.Width; x++)
                {
                    if (row[x * 4 + 3] != 255) return null;
                    for (int c = 0; c < 3; c++)
                    {
                        byte value = row[x * 4 + c];
                        values[(y * crop.Width + x) * 3 + c] = value;
                        if (x == 0 || y == 0 || x == crop.Width - 1 || y == crop.Height - 1)
                            edges[c].Add(value);
                    }
                }
            }
        }
        finally { image.UnlockBits(data); }

        var background = new byte[3];
        for (int c = 0; c < 3; c++)
        {
            edges[c].Sort();
            background[c] = edges[c][edges[c].Count / 2];
        }
        // This model is only calibrated on dark ink on an opaque light surface.
        if (background.Min() < 215 || background.Max() - background.Min() > 5) return null;
        double peak = 0;
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = Math.Max(0, background[i % 3] - values[i]);
            peak = Math.Max(peak, values[i]);
        }
        if (peak < 30) return null;

        int left = crop.Width, right = -1, top = crop.Height, bottom = -1;
        double energy = 0;
        for (int y = 0; y < crop.Height; y++)
            for (int x = 0; x < crop.Width; x++)
            {
                bool ink = false;
                for (int c = 0; c < 3; c++)
                {
                    int i = (y * crop.Width + x) * 3 + c;
                    values[i] /= peak;
                    energy += values[i] * values[i];
                    ink |= values[i] >= SmallTextProjectionInk;
                }
                if (!ink) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
            }
        return right < left || bottom < top
            ? null
            : new ColorInk(values, crop.Width, crop.Height, Rectangle.FromLTRB(left, top, right + 1, bottom + 1), energy);
    }

    private static string? ReadSmallTextPunctuation(Ink source, string original)
    {
        // This mode sees one existing mark only. Original character position
        // identifies its raster aperture and never votes for an orientation.
        int mark = -1;
        for (int i = 0; i < original.Length; i++)
        {
            if (!IsMark(original[i])) continue;
            if (mark >= 0 || !IsStraightMark(original[i])) return null;
            mark = i;
        }
        if (mark < 0) return null;
        bool isDouble = IsDoubleQuote(original[mark]);
        Rectangle aperture = FindQuoteAperture(source, original, mark);
        if (aperture.IsEmpty) return null;
        char inferred = ClassifySmallQuote(source.Pixels, source.Width, source.Height, aperture, isDouble);
        return inferred == '\0' || inferred == original[mark] ? null : original[..mark] + inferred + original[(mark + 1)..];
    }

    private static bool IsDoubleQuote(char mark) => mark is '\u0022' or '\u201c' or '\u201d';

    private static Rectangle FindQuoteAperture(Ink source, string word, int mark)
    {
        bool isDouble = IsDoubleQuote(word[mark]);
        if (mark == 0 || mark == word.Length - 1) return FindEdgeQuote(source, mark != 0, isDouble);
        return isDouble ? Rectangle.Empty : FindInteriorApostrophe(source);
    }

    private static List<Rectangle> FindColumnRuns(Ink source, int height, double limit)
    {
        var runs = new List<Rectangle>();
        int start = -1, highest = height, lowest = -1;
        for (int x = 0; x <= source.Width; x++)
        {
            int top = height, bottom = -1;
            if (x < source.Width)
                for (int y = 0; y < height; y++)
                    if (source.At(x, y) >= limit)
                    {
                        top = Math.Min(top, y);
                        bottom = Math.Max(bottom, y);
                    }
            if (bottom >= 0)
            {
                if (start < 0) start = x;
                highest = Math.Min(highest, top);
                lowest = Math.Max(lowest, bottom);
            }
            else if (start >= 0)
            {
                runs.Add(Rectangle.FromLTRB(start, highest, x, lowest + 1));
                start = -1;
                highest = height;
                lowest = -1;
            }
        }
        return runs;
    }

    private static Rectangle FindEdgeQuote(Ink source, bool trailing, bool isDouble)
    {
        foreach (double limit in new[] { .12, .18, .24 })
        {
            List<Rectangle> runs = FindColumnRuns(source, source.Height, limit);
            if (runs.Count < 2) continue;
            if (trailing) runs.Reverse();
            Rectangle first = runs[0], next = runs[1];
            int tall = runs.Max(run => run.Height);
            if (first.Height > Math.Max(3, (int)Math.Ceiling(tall * .42))) continue;
            if (isDouble && Math.Abs(next.Top - first.Top) <= 1 && Math.Abs(next.Bottom - first.Bottom) <= 1 &&
                Math.Max(first.Left, next.Left) - Math.Min(first.Right, next.Right) <= 2)
                first = Rectangle.Union(first, next);
            return Rectangle.FromLTRB(Math.Max(0, first.Left - 1), first.Top,
                Math.Min(source.Width, first.Right + 1), first.Bottom);
        }
        return Rectangle.Empty;
    }

    private static Rectangle FindInteriorApostrophe(Ink source)
    {
        List<Rectangle> runs = FindColumnRuns(source, source.Height, SmallTextProjectionInk);
        if (runs.Count == 0) return Rectangle.Empty;
        List<Rectangle> isolated = runs.FindAll(run => run.Height == 3 && run.Width <= 3);
        if (isolated.Count == 1) return isolated[0];

        int start = runs[0].Left, end = runs[^1].Right, top = runs.Min(run => run.Top);
        List<Rectangle> raised = FindColumnRuns(source, Math.Min(source.Height, top + 3), SmallTextProjectionInk);
        isolated = raised.FindAll(run => run.Height == 3 && run.Width <= 3 && run.Left > start &&
            run.Right < end - 1 && !HasInkBelow(source, run));
        return isolated.Count == 1 ? isolated[0] : Rectangle.Empty;
    }

    internal static bool LeansLeft(double[] pixels, int width, int height, Rectangle stroke)
    {
        if (stroke.Height != 3 || stroke.Width is < 2 or > 3 || stroke.Top > 3 ||
            stroke.Left <= 0 || stroke.Right >= width || stroke.Bottom >= height ||
            stroke.Top < 0 || pixels.Length != (long)width * height) return false;
        double first = 0, prior = 0;
        for (int y = stroke.Top; y < stroke.Bottom; y++)
        {
            double mass = 0, moment = 0;
            for (int x = stroke.Left; x < stroke.Right; x++)
            {
                double value = pixels[y * width + x];
                moment += x * value;
                mass += value;
            }
            if (mass is < .48 or > 1.45) return false;
            double center = moment / mass;
            if (y == stroke.Top) first = center;
            else if (prior - center < .085) return false;
            prior = center;
        }
        return first - prior is >= .44 and <= 1.15;
    }

    private static bool HasInkBelow(Ink source, Rectangle rect)
    {
        for (int y = rect.Bottom; y < source.Height; y++)
            for (int x = rect.Left; x < rect.Right; x++)
                if (source.At(x, y) >= SmallTextProjectionInk) return true;
        return false;
    }

    internal static char ClassifySmallQuote(double[] pixels, int width, int height, Rectangle aperture, bool isDouble)
    {
        if (width < 1 || height < 1 || pixels.Length != (long)width * height ||
            aperture.Height < 2 || aperture.Width < 1 ||
            !new Rectangle(0, 0, width, height).Contains(aperture)) return '\0';
        bool opens = true, closes = true, straight = true;
        foreach (double floor in SmallTextInkFloors)
        {
            double firstMass = 0, lastMass = 0, firstCenter = 0, lastCenter = 0, mass = 0;
            for (int y = aperture.Top; y < aperture.Bottom; y++)
                for (int x = aperture.Left; x < aperture.Right; x++)
                {
                    double ink = Math.Max(0, pixels[y * width + x] - floor);
                    mass += ink;
                    if (y == aperture.Top)
                    {
                        firstMass += ink;
                        firstCenter += ink * x;
                    }
                    if (y == aperture.Bottom - 1)
                    {
                        lastMass += ink;
                        lastCenter += ink * x;
                    }
                }
            if (firstMass == 0 || lastMass == 0) return '\0';
            double tilt = Math.Abs(lastCenter / lastMass - firstCenter / firstMass);
            double taper = (lastMass - firstMass) / mass;
            opens &= tilt >= .35 && taper >= .055;
            closes &= tilt >= .35 && taper <= -.055;
            straight &= tilt <= .13 && Math.Abs(taper) <= .025;
        }
        if (opens) return isDouble ? '\u201c' : '\u2018';
        if (closes) return isDouble ? '\u201d' : '\u2019';
        if (straight) return isDouble ? '\u0022' : '\u0027';
        return '\0';
    }
}
