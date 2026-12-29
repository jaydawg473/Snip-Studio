#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    private static bool DottedNumber(string value) =>
        value.Length is >= 3 and <= 24 && value.Contains('.') &&
        value.Split('.').All(s => s.Length > 0 && s.All(char.IsAsciiDigit));

    // The provider can miss a point touching a digit or insert a space
    // before an extension. Generate alternatives only. The caller must
    // verify the entire cell, preserving the original when it matches.
    private static IEnumerable<string> VersionPunctuation(string value)
    {
        if (DottedNumber(value))
        {
            for (int i = 1; i < value.Length; i++)
                if (char.IsAsciiDigit(value[i - 1]) && char.IsAsciiDigit(value[i]))
                    yield return value.Insert(i, ".");
        }
        else if (value.Length is >= 4 and <= 96)
        {
            int dot = value.LastIndexOf('.');
            if (dot > 1 && value[dot - 1] == ' ' && char.IsAsciiLetterOrDigit(value[dot - 2]) &&
                value.Length - dot is >= 2 and <= 11 && value[(dot + 1)..].All(char.IsAsciiLetterOrDigit))
                yield return value.Remove(dot - 1, 1);
        }
    }

    // A version is often absent for most files and a directory has no
    // size. Unlike a dense table, prove all leading columns, the right
    // edge of each amount and the left edge of each dotted identifier.
    private static void ReviewVersionCells(TextRecognitionResult result, Bitmap source,
        List<TextLineRegion> header, List<TextLineRegion>[] body, float pitch, CancellationToken token)
    {
        int leading = header.Count - 2;
        if (leading < 2 || body.Length > 64) return;
        var ids = new List<TextLineRegion>();
        var amounts = new List<TextLineRegion>();
        foreach (var row in body)
        {
            for (int i = 0; i < leading; i++)
                if (Math.Abs(row[i].Bounds.Left - header[i].Bounds.Left) > 4) return;
            if (row.Skip(1).Any(l => Math.Abs(l.Bounds.Top + l.Bounds.Height / 2 -
                row[0].Bounds.Top - row[0].Bounds.Height / 2) > pitch * .2f)) return;
            int next = leading;
            if (next < row.Count && StorageSize.IsMatch(row[next].Text) &&
                Math.Abs(row[next].Bounds.Right - header[^2].Bounds.Right) <= 4)
                amounts.Add(row[next++]);
            if (next < row.Count && DottedNumber(row[next].Text) &&
                Math.Abs(row[next].Bounds.Left - header[^1].Bounds.Left) <= 4)
                ids.Add(row[next++]);
            if (next != row.Count) return;
        }
        if (ids.Count < 3 || amounts.Count < 4 || amounts.Count * 2 < body.Length) return;
        var ordered = header.Concat(body.SelectMany(row => row)).ToArray();
        if (ordered.Length != result.Lines.Count || ordered.Distinct().Count() != ordered.Length) return;
        result.Lines.Clear();
        result.Lines.AddRange(ordered);
        result.Text = string.Join(Environment.NewLine, ordered.Select(l => l.Text));

        Strip? Read(TextLineRegion line)
        {
            var box = Rectangle.Ceiling(RectangleF.Inflate(line.Bounds, 4, 4));
            if (box.Width > 650 || box.Height > 40 || box.Left < 2 ||
                !new Rectangle(Point.Empty, source.Size).Contains(box) ||
                result.ProtectedGraphics.Any(mark => mark.IntersectsWith(box)) ||
                ordered.Any(l => l != line && l.Bounds.IntersectsWith(box) ||
                    l.ExcludedGraphicBounds.IntersectsWith(box))) return null;
            return Crop(source, line, box);
        }
        var targets = ids.Concat(body.Select(row => row[0]))
            .Where(l => VersionPunctuation(l.Text).Any()).Select(Read).OfType<Strip>().ToArray();
        if (targets.Length == 0) return;
        var samples = ids.DistinctBy(l => l.Text).Take(4).Concat(amounts.Take(2))
            .Select(Read).OfType<Strip>().ToArray();
        if (samples.Length == 0) return;
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var canvas = new Bitmap(1024, Cell);
        using var g = Graphics.FromImage(canvas);
        int renders = 400;
        double guess = samples.Average(s => s.H) * 1.25;
        foreach (int px in Enumerable.Range(10, 17).OrderBy(n => Math.Abs(n - guess)).Take(8))
        foreach (string family in new[] { "Segoe UI", "Tahoma", "Arial", "Calibri", "Consolas" })
        {
            using var font = new Font(family, px, GraphicsUnit.Pixel);
            foreach (var hint in new[] { TextRenderingHint.ClearTypeGridFit, TextRenderingHint.AntiAliasGridFit })
            {
                g.TextRenderingHint = hint;
                bool Matches(Strip s, string value)
                {
                    token.ThrowIfCancellationRequested();
                    return --renders >= 0 && VerifyCellColors(source, s, value, font, canvas, g, format);
                }
                if (renders <= 0) return;
                if (!samples.Any(s => Matches(s, s.Row.Text))) continue;
                foreach (var strip in targets)
                {
                    var line = strip.Row;
                    if (Matches(strip, line.Text)) continue;
                    var matches = VersionPunctuation(line.Text).Where(v => Matches(strip, v)).Take(2).ToArray();
                    if (renders < 0 || matches.Length != 1 ||
                        Words(strip, matches[0], font, g, format) is not { Count: > 0 } words) continue;
                    line.Text = matches[0];
                    line.Bounds = strip.Area;
                    line.Words.Clear();
                    line.Words.AddRange(words);
                }
                result.Text = string.Join(Environment.NewLine, ordered.Select(l => l.Text));
                return;
            }
        }
    }
}
