#nullable enable
using System;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A path rejected by both recognizers can leave two independent prose
    // fragments. Require proof of the entire line including the spacing on
    // either side. Offer any single indistinguishable stem for review.
    internal static void ReviewInlinePathGap(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.HasUncertainClippedText || result.Lines.Count is < 2 or > 256 ||
            !(Math.Abs(result.TextAngle ?? 0) <= 1)) return;
        var budget = new WorkBudget();
        int attempts = 0;
        for (int i = 1; i < result.Lines.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var left = result.Lines[i-1];
            var right = result.Lines[i];
            if (!Eligible(left) || !Eligible(right) ||
                Math.Abs(left.Bounds.Top - right.Bounds.Top) > 3 ||
                right.Bounds.Left - left.Bounds.Right is < 32 or > 480) continue;
            var full = RectangleF.Union(left.Bounds, right.Bounds);
            var box = Rectangle.Inflate(Rectangle.Round(full), 2, 1);
            var gap = Rectangle.FromLTRB((int)Math.Ceiling(left.Bounds.Right)+1, box.Top,
                (int)Math.Floor(right.Bounds.Left)-1, box.Bottom);
            var prefix = Rectangle.FromLTRB(box.Left, box.Top, gap.Left, box.Bottom);
            if (box.Width > 1200 || prefix.Width < 15 || !new Rectangle(Point.Empty, source.Size).Contains(box) ||
                result.ProtectedGraphics.Any(p => p.IntersectsWith(box)) ||
                result.Lines.Any(l => l != left && l != right && l.Bounds.IntersectsWith(box)) ||
                Crop(source, left, gap) is not { } missing || missing.H < 7 ||
                Crop(source, left, prefix) is not { } start ||
                Crop(source, left, box) is not { } row || !row.Area.Contains(missing.Area) ||
                start.Paper != missing.Paper || row.Paper != missing.Paper || start.Pen != missing.Pen) continue;
            if (++attempts > 4 || budget.Exhausted) return;
            using var canvas = new Bitmap(row.W + 64, Cell);
            using var draw = Graphics.FromImage(canvas);
            using var face = FindCellFont(start, canvas, draw, token);
            if (face == null) continue;
            using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
            using var brush = new SolidBrush(Gray(missing.Pen));
            var atlas = MakeAtlas(face, TextRenderingHint.SystemDefault, missing.Paper, brush, format, gdi: true);
            string Join(string path) => left.Text + " " + path + " " + right.Text;
            bool Valid(string path) => DrivePath(path) && path.Length <= 80 && !path.Contains(' ');
            string? alternate = null;
            bool Matches(string path)
            {
                if (!Valid(path) || !VerifyUnkernedLine(source, row, box, Join(path), face, canvas, draw))
                    return false;
                // When a single stem inside a lowercase run is visually identical
                // in both readings, retain both pixel proofs for copy review.
                int at = path.IndexOf('I');
                if (!atlas.IdenticalStems || at <= 0 || at >= path.Length - 1 ||
                    !char.IsAsciiLetterLower(path[at-1]) || !char.IsAsciiLetterLower(path[at+1]) ||
                    path.Count(c => c is 'I' or 'l') != 1) return true;
                string other = path.Replace('I','l');
                if (!VerifyUnkernedLine(source, row, box, Join(other), face, canvas, draw)) return true;
                alternate = path;
                return false;
            }
            var decoded = Decode(missing, atlas, Matches, budget, token, static (_, _) => 0);
            if (decoded == null && !budget.Exhausted)
            {
                alternate = null;
                int Pair(char a, char b) => CellWidth(draw, string.Concat(a,b), face) -
                    CellWidth(draw, a.ToString(), face) - CellWidth(draw, b.ToString(), face);
                decoded = Decode(missing, atlas, path => Valid(path) &&
                    VerifyNativeInk(source, row, Join(path), face, canvas, draw, box), budget, token, Pair);
            }
            if (decoded == null || budget.Exhausted) continue;
            token.ThrowIfCancellationRequested();
            if (alternate != null && alternate.Replace('I','l') == decoded)
                left.AlternativeSpelling = Join(alternate);
            left.Text = Join(decoded);
            left.Bounds = full;
            left.Words.Add(new TextWordRegion { Text = decoded, Bounds = missing.Area });
            left.Words.AddRange(right.Words);
            result.Lines.RemoveAt(i);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }

        static bool Eligible(TextLineRegion l) => l.Words.Count is >= 1 and <= 24 &&
            l.Text.Length is >= 3 and <= 100 && l.Bounds.Height is >= 7 and <= 25 &&
            l.RecognitionClipBounds.IsEmpty && l.ExcludedGraphicBounds.IsEmpty &&
            string.IsNullOrEmpty(l.AlternativeSpelling) && l.Words.All(w => w.Footprint == null) &&
            l.Text == string.Join(" ", l.Words.Select(w => w.Text));
    }

    // RichEdit can lay out text with integral, unkerned character advances.
    // Split only at kerned pairs. Render runs separately so a background
    // fill cannot erase the preceding glyph's overhang.
    private static bool VerifyUnkernedLine(Bitmap source, Strip row, Rectangle box, string text,
        Font face, Bitmap canvas, Graphics draw)
    {
        var paper = source.GetPixel(box.Left, box.Top);
        var pixels = TextRecognition.ReadPixels(source, box);
        int r = paper.R, b = paper.B;
        for (int p = 0; p < pixels.Length; p += 4)
        {
            if (Math.Abs(pixels[p]-paper.B) > Math.Abs(b-paper.B)) b = pixels[p];
            if (Math.Abs(pixels[p+2]-paper.R) > Math.Abs(r-paper.R)) r = pixels[p+2];
        }
        var ink = Color.FromArgb(r, row.Pen, b);
        int width = canvas.Width, origin = Pad, start = 0;
        int bg = paper.ToArgb();
        var composed = new int[width*Cell];
        Array.Fill(composed, bg);
        for (int i = 1; i <= text.Length; i++)
        {
            if (i < text.Length && CellWidth(draw, text.Substring(i-1, 2), face) ==
                CellWidth(draw, text[i-1].ToString(), face) + CellWidth(draw, text[i].ToString(), face)) continue;
            string run = text[start..i];
            draw.Clear(paper);
            DrawCell(draw, run, face, Pad, ink, paper);
            draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            var data = TextRecognition.ReadPixels(canvas);
            int advance = CellWidth(draw, run, face);
            if (origin + advance >= width - Pad) return false;
            for (int p = 0; p < composed.Length; p++)
            {
                int color = BitConverter.ToInt32(data, p*4);
                if (color == bg) continue;
                int at = p + origin - Pad;
                if (p%width + origin - Pad >= width || composed[at] != bg) return false;
                composed[at] = color;
            }
            origin += advance;
            start = i;
        }
        int x0 = width, y0 = Cell;
        for (int p = 0; p < composed.Length; p++)
            if (((composed[p] >> 8) & 255) != paper.G)
            {
                x0 = Math.Min(x0, p%width);
                y0 = Math.Min(y0, p/width);
            }
        int dx = row.Area.Left - box.Left - x0, dy = row.Area.Top - box.Top - y0;
        var expected = new int[box.Width*box.Height];
        Array.Fill(expected, bg);
        for (int p = 0; p < composed.Length; p++)
        {
            if (composed[p] == bg) continue;
            int x = p%width + dx, y = p/width + dy;
            if ((uint)x >= box.Width || (uint)y >= box.Height) return false;
            expected[y*box.Width+x] = composed[p];
        }
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte,int>(pixels.AsSpan()).SequenceEqual(expected);
    }
}
