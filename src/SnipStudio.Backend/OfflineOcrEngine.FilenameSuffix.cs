#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using NativeResult = SnipStudio.TextRecognitionResult;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    private readonly record struct DllGlyphs(int Width, int Height, string Mask);

    internal static int RecoverVerifiedDllSuffixes(NativeResult primary, Size size, byte[] gray, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!primary.Available || primary.Lines.Count is < 2 or > 256 || !ValidEdgeRaster(size, gray) ||
            !(Math.Abs(primary.TextAngle.GetValueOrDefault()) <= .25)) return 0;

        var references = new HashSet<DllGlyphs>();
        var candidates = new List<(global::SnipStudio.TextLineRegion Line, global::SnipStudio.TextWordRegion Word, DllGlyphs Glyphs)>();
        foreach (var line in primary.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Words.Count == 0) continue;
            var word = line.Words[^1];
            string text = word.Text;
            if (text.Length < 5 || !char.IsLetterOrDigit(text[^5]) ||
                !line.Text.EndsWith(text, StringComparison.Ordinal)) continue;
            bool reference = text.EndsWith(".dll", StringComparison.Ordinal);
            if (!reference && !text.EndsWith(".dII", StringComparison.Ordinal)) continue;

            RectangleF frame = new(Point.Empty, size);
            if (!Valid(word.Bounds, frame) || word.Bounds.Height is < 7 or > 26) continue;
            int right = (int)Math.Ceiling(word.Bounds.Right);
            Rectangle crop = Rectangle.FromLTRB((int)Math.Max(Math.Floor(word.Bounds.Left), right - 32),
                (int)Math.Floor(word.Bounds.Top), right, (int)Math.Ceiling(word.Bounds.Bottom));
            if (crop.Width < 9 || line.ExcludedGraphicBounds.IntersectsWith(crop) ||
                primary.ProtectedGraphics.Exists(graphic => graphic.IntersectsWith(crop)) ||
                ReadDllGlyphs(crop, size.Width, gray) is not DllGlyphs glyphs) continue;

            if (reference) references.Add(glyphs);
            else candidates.Add((line, word, glyphs));
        }

        // Reuse an observed, correctly read extension only for a pixel-for-pixel
        // match of the final four glyphs. File stems and unrelated capital I's
        // keep their recognized spelling.
        token.ThrowIfCancellationRequested();
        int recovered = 0;
        foreach (var (line, word, glyphs) in candidates)
        {
            if (!references.Contains(glyphs)) continue;
            word.Text = word.Text[..^4] + ".dll";
            line.Text = line.Text[..^4] + ".dll";
            recovered++;
        }
        if (recovered != 0)
        {
            primary.Text = string.Join(Environment.NewLine, primary.Lines.ConvertAll(line => line.Text));
            primary.RecoveryPasses++;
        }
        return recovered;
    }

    private static DllGlyphs? ReadDllGlyphs(Rectangle crop, int stride, byte[] gray)
    {
        // A dense tail can contain more ink than background. Sample towards
        // the lighter end to account for the current row's background shade.
        Span<byte> pixels = stackalloc byte[32 * 28];
        int length = 0;
        for (int y = crop.Top; y < crop.Bottom; y++)
        {
            gray.AsSpan(y * stride + crop.Left, crop.Width).CopyTo(pixels[length..]);
            length += crop.Width;
        }
        pixels[..length].Sort();
        int background = pixels[length * 3 / 4];
        if (background < 170) return null;

        var runs = new List<Rectangle>();
        for (int x = crop.Left; x < crop.Right; x++)
        {
            int top = crop.Bottom, bottom = crop.Top;
            for (int y = crop.Top; y < crop.Bottom; y++)
            {
                if (background - gray[y * stride + x] < 105) continue;
                top = Math.Min(top, y);
                bottom = y + 1;
            }
            if (bottom <= top) continue;
            var column = Rectangle.FromLTRB(x, top, x + 1, bottom);
            if (runs.Count > 0 && runs[^1].Right == x) runs[^1] = Rectangle.Union(runs[^1], column);
            else runs.Add(column);
        }
        if (runs.Count < 4) return null;
        Rectangle period = runs[^4], d = runs[^3], first = runs[^2], last = runs[^1];
        if (period.Left <= crop.Left || period.Width > 4 || period.Height > 3 ||
            first.Height < 7 || first.Width > 4 || last.Size != first.Size ||
            last.Top != first.Top || d.Bottom != last.Bottom ||
            Math.Abs(period.Bottom - last.Bottom) > 1 || last.Right < crop.Right - 3 ||
            d.Left - period.Right > 5 || first.Left - d.Right > 5 || last.Left - first.Right > 5) return null;

        var bounds = Rectangle.Union(period, Rectangle.Union(d, Rectangle.Union(first, last)));
        if (bounds.Width > 24) return null;
        Span<char> mask = stackalloc char[bounds.Width * bounds.Height];
        int index = 0;
        for (int y = bounds.Top; y < bounds.Bottom; y++)
        {
            for (int x = bounds.Left; x < bounds.Right; x++)
            {
                int contrast = background - gray[y * stride + x];
                mask[index++] = contrast >= 105 ? '2' : contrast >= 65 ? '1' : '0';
            }
        }
        return new DllGlyphs(bounds.Width, bounds.Height, new string(mask));
    }
}
