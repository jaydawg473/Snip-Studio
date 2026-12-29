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
    // A native list may be only one scan line taller than its text. Discover
    // the empty scan lines from the image, independently of the OCR boxes and
    // of any selection bar. Keep each row's own foreground and background.
    internal static void RecoverNativePaths(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.HasUncertainClippedText || result.Lines.Count is < 3 or > 160 ||
            Math.Abs(result.TextAngle ?? 0) > 1 || source.Width is < 80 or > 4096) return;

        static bool Root(string text) => DrivePath(text) || text.StartsWith(@"\\", StringComparison.Ordinal);
        var names = result.Lines.Where(l => l.Text.Length is >= 7 and <= 127 &&
            (Root(l.Text) || char.IsAsciiLetter(l.Text[0]) && l.Text[1] == ':') &&
            l.Bounds.Height is >= 7 and <= 26 && l.Bounds.Width is >= 42 and <= 1140 &&
            l.RecognitionClipBounds.IsEmpty && l.ExcludedGraphicBounds.IsEmpty &&
            string.IsNullOrEmpty(l.AlternativeSpelling) && l.Words.All(w => w.Footprint == null)).ToArray();
        if (names.Length is < 3 or > 60 || names.Count(l => Root(l.Text)) < 2 ||
            !names.Any(l => !l.Text.EndsWith('\\'))) return;
        int left = (int)names.Min(l => l.Bounds.Left) - 2;
        int right = Math.Min(source.Width, (int)Math.Ceiling(names.Max(l => l.Bounds.Right)) + 40);
        if (left < 0 || right <= left || right - left > 1240 || names.Any(l => l.Bounds.Left - left > 5)) return;

        var runs = new List<Strip>();
        var limits = new Dictionary<Strip,Rectangle>();
        foreach (var row in names.OrderBy(l => l.Bounds.Top))
        {
            token.ThrowIfCancellationRequested();
            int mid = (int)(row.Bounds.Top + row.Bounds.Height / 2);
            var box = Rectangle.FromLTRB(left, Math.Max(0, mid - 23), right, Math.Min(source.Height, mid + 24));
            if (mid <= box.Top || mid >= box.Bottom - 1) continue;
            int center = mid - box.Top;
            var pixels = TextRecognition.ReadPixels(source, box);
            bool Empty(int y)
            {
                int pos = y * box.Width * 4;
                int color = BitConverter.ToInt32(pixels, pos);
                for (int x = 1; x < box.Width; x++)
                    if (BitConverter.ToInt32(pixels, pos + 4*x) != color) return false;
                return true;
            }
            if (Empty(center)) continue;
            int top = center-1, end = center+1;
            while (top >= 0 && !Empty(top)) top--;
            while (end < box.Height && !Empty(end)) end++;
            if (top < 0 || end == box.Height || end-top > 31) continue;
            box = Rectangle.FromLTRB(left, box.Top + top, right, box.Top + end + 1);
            if (Crop(source, row, box) is not { } run || Math.Abs(run.Area.X-row.Bounds.X) > 3 ||
                Math.Abs(run.Area.Right - row.Bounds.Right) > run.H * 2 ||
                result.Lines.Any(l => l != row && l.Bounds.IntersectsWith(run.Area)) ||
                result.ProtectedGraphics.Any(r => r.IntersectsWith(box))) continue;
            // The two blank delimiters may already be part of a selected
            // neighbor. Never give its contrasting background to the editor.
            int paper = BitConverter.ToInt32(pixels, center * box.Width * 4);
            int first = box.Top, last = box.Bottom;
            if (BitConverter.ToInt32(pixels, top * box.Width * 4) != paper) first++;
            if (BitConverter.ToInt32(pixels, end * box.Width * 4) != paper) last--;
            limits.Add(run, Rectangle.FromLTRB(left,first,right,last));
            runs.Add(run);
        }
        if (runs.Count < 3) return;

        using var canvas = new Bitmap(right - left + 64, Cell);
        using var draw = Graphics.FromImage(canvas);
        using var fmt = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var font = runs.Where(s => Root(s.Row.Text)).Take(5)
            .Select(s => FindCellFont(s, canvas, draw, token)).FirstOrDefault(f => f != null);
        if (font == null) return;
        var known = runs.Where(s => Root(s.Row.Text) && Matches(s,s.Row.Text)).ToHashSet();
        if (known.Count < 2) return;

        var widths = new Dictionary<(char,char),int>();
        int Pair(char a, char b)
        {
            if (!widths.TryGetValue((a,b),out int delta))
            {
                delta = CellWidth(draw, string.Concat(a,b), font) - CellWidth(draw, a.ToString(), font)
                    - CellWidth(draw, b.ToString(), font);
                widths.Add((a,b), delta);
            }
            return delta;
        }
        var budget = new WorkBudget();
        var atlases = new Dictionary<(byte,byte),Atlas>();
        var changes = new List<(Strip Run,string Value,List<TextWordRegion> Words)>();
        foreach (var s in runs)
        {
            token.ThrowIfCancellationRequested();
            if (budget.Exhausted) break;
            if (known.Contains(s)) continue;
            if (!atlases.TryGetValue((s.Paper,s.Pen), out var atlas))
            {
                if (atlases.Count >= 4) continue;
                using var brush = new SolidBrush(Gray(s.Pen));
                atlas = MakeAtlas(font, TextRenderingHint.SystemDefault, s.Paper, brush, fmt, gdi:true);
                atlases.Add((s.Paper,s.Pen),atlas);
            }
            var value = Decode(s, atlas, v => Root(v) && Matches(s,v) &&
                (!atlas.IdenticalStems || KeepsIdenticalLetters(v,s.Row.Text)), budget,token,Pair);
            if (budget.Exhausted) break;
            if (value != null && value != s.Row.Text &&
                Words(s,value,font,draw,fmt,gdi:true) is { Count: > 0 } words)
                changes.Add((s,value,words));
        }
        token.ThrowIfCancellationRequested();
        if (changes.Count == 0) return;
        foreach (var (run,value,words) in changes)
        {
            run.Row.Bounds = run.Area;
            run.Row.RecognitionClipBounds = limits[run];
            run.Row.Text = value;
            run.Row.Words.Clear();
            run.Row.Words.AddRange(words);
        }
        result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));

        bool Matches(Strip run,string value) => CellMatches(run,value,font,canvas,draw) &&
            VerifyNativeInk(source,run,value,font,canvas,draw,limits[run]);
    }
}
