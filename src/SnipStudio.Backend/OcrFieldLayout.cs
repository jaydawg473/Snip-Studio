#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio.WinUI.Backend;

// A field can be returned as a single OCR line with a long run of spaces.
// Separate the original words only when a second field corroborates the
// layout and the source pixels confirm an empty gutter between the runs.
internal static class OcrFieldLayout
{
    private sealed record Field(TextLineRegion Original, TextLineRegion Label, TextLineRegion Value);

    internal static int Separate(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count is < 2 or > 512 || Math.Abs(result.TextAngle ?? 0) > 1)
            return 0;

        var fields = new List<Field>();
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (FindField(line, source, result.ProtectedGraphics) is { } field)
                fields.Add(field);
        }
        if (fields.Count < 2) return 0;

        var split = new Dictionary<TextLineRegion, Field>();
        foreach (var f in fields)
        {
            token.ThrowIfCancellationRequested();
            if (fields.Any(other => other != f && Related(f, other))) split[f.Original] = f;
        }
        if (split.Count == 0) return 0;
        var output = new List<TextLineRegion>(result.Lines.Count + split.Count);
        foreach (var line in result.Lines)
        {
            if (split.TryGetValue(line, out var field))
            {
                output.Add(field.Label);
                output.Add(field.Value);
            }
            else output.Add(line);
        }
        token.ThrowIfCancellationRequested();
        result.Lines.Clear();
        result.Lines.AddRange(output);
        result.Text = string.Join(Environment.NewLine, output.Select(l => l.Text));
        return split.Count;
    }

    private static bool Related(Field a, Field b)
    {
        RectangleF left = a.Original.Bounds, right = b.Original.Bounds;
        float h = Math.Max(left.Height, right.Height);
        if (Math.Min(left.Height, right.Height) < h * .6f) return false;
        float dy = Math.Abs((left.Top + left.Bottom - right.Top - right.Bottom) / 2);
        // Horizontal fields, or a vertical stack of aligned labels and values.
        if (dy < h * .35f) return left.Right + h < right.Left || right.Right + h < left.Left;
        return dy >= h && dy < 6 * h &&
            Math.Min(Math.Abs(a.Label.Bounds.Left - b.Label.Bounds.Left),
                Math.Abs(a.Label.Bounds.Right - b.Label.Bounds.Right)) <= h * .35f &&
            Math.Abs(a.Value.Bounds.Left - b.Value.Bounds.Left) <= h * .4f;
    }

    private static Field? FindField(TextLineRegion line, Bitmap source, List<RectangleF> graphics)
    {
        if (line.Words.Count is < 2 or > 48 || line.Text.Length is < 5 or > 300 ||
            line.Bounds.Height is < 6 or > 64 || !line.RecognitionClipBounds.IsEmpty ||
            !line.ExcludedGraphicBounds.IsEmpty || line.Text[0] == ' ') return null;
        int colon = line.Text.IndexOf(':');
        if (colon is < 1 or > 32 || !line.Text[..colon].All(c => char.IsLetter(c) || c is ' ' or '-') ||
            !char.IsLetter(line.Text[0])) return null;
        int start = colon + 1;
        while (start < line.Text.Length && line.Text[start] == ' ') start++;
        if (start == line.Text.Length || start - colon < 3) return null;
        int cursor = 0, boundary = -1;
        var label = new TextLineRegion { Text = line.Text[..(colon+1)] };
        var value = new TextLineRegion { Text = line.Text[start..] };
        for (int i = 0; i < line.Words.Count; i++)
        {
            var word = line.Words[i];
            if (word.Footprint != null || string.IsNullOrEmpty(word.Text) ||
                !new RectangleF(0, 0, source.Width, source.Height).Contains(word.Bounds) ||
                word.Bounds.Width <= 0 || word.Bounds.Height <= 0) return null;
            while (cursor < line.Text.Length && line.Text[cursor] == ' ') cursor++;
            if (!line.Text.AsSpan(cursor).StartsWith(word.Text, StringComparison.Ordinal)) return null;
            if (cursor == start) boundary = i;
            var part = boundary < 0 ? label : value;
            part.Bounds = part.Words.Count == 0 ? word.Bounds : RectangleF.Union(part.Bounds, word.Bounds);
            part.Words.Add(word);
            cursor += word.Text.Length;
        }
        if (boundary < 1 || cursor != line.Text.Length) return null;
        var l = label.Bounds;
        var r = value.Bounds;
        float gap = r.Left - l.Right;
        if (gap < Math.Max(8, Math.Max(l.Height, r.Height) * 1.1f) || gap > 1024 ||
            Math.Min(l.Bottom, r.Bottom) - Math.Max(l.Top, r.Top) < Math.Min(l.Height, r.Height) * .6f)
            return null;
        var gutter = Rectangle.FromLTRB((int)Math.Ceiling(l.Right) + 2, (int)Math.Floor(Math.Min(l.Top, r.Top)),
            (int)Math.Floor(r.Left) - 2, (int)Math.Ceiling(Math.Max(l.Bottom, r.Bottom)));
        if (gutter.Width < 3 || gutter.Height > 80 || graphics.Any(g => g.IntersectsWith(gutter))) return null;
        byte[] pixels = TextRecognition.ReadPixels(source, gutter);
        for (int i = 0; i < pixels.Length; i += 4)
            if (pixels[i+3] != 255 || pixels[i] != pixels[0] || pixels[i+1] != pixels[1] ||
                pixels[i+2] != pixels[2]) return null;
        return new Field(line, label, value);
    }
}
