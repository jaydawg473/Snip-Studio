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
        RecoverListLabels(result,source,runs,limits,Root,token);
    }

    // Windows tree labels are preceded by a dotted horizontal connector.
    // Find a repeated row and indentation pattern first. Do not remove any
    // character based on its spelling, including a real bullet or an "e".
    internal static void RecoverTreeLabels(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.HasUncertainClippedText || result.Lines.Count is < 5 or > 100 ||
            Math.Abs(result.TextAngle ?? 0) > 1 || source.Width is < 100 or > 4096) return;
        var lines = result.Lines.OrderBy(l => l.Bounds.Top).ToArray();
        static float Mid(TextLineRegion l) => l.Bounds.Y + l.Bounds.Height/2;
        float pitch = (Mid(lines[^1])-Mid(lines[0]))/(lines.Length-1);
        if (pitch is < 12 or > 56 || lines.Any(l => l.Bounds.Height < 6 || l.Bounds.Height >= pitch ||
            l.Bounds.Width > 1100 || l.Text.Length > 127 || !l.RecognitionClipBounds.IsEmpty ||
            !l.ExcludedGraphicBounds.IsEmpty || !string.IsNullOrEmpty(l.AlternativeSpelling) ||
            l.Words.Any(w => w.Footprint != null)) ||
            lines.Where((l,i) => Math.Abs(Mid(l)-Mid(lines[0])-i*pitch) > 3).Any()) return;

        var runs = new List<Strip>();
        var limits = new Dictionary<Strip,Rectangle>();
        int half = (int)(pitch*.45f);
        foreach (var row in lines)
        {
            token.ThrowIfCancellationRequested();
            int y = (int)Math.Round(Mid(row));
            int left = Math.Max(0,(int)row.Bounds.Left-16);
            int right = Math.Min(source.Width,(int)Math.Ceiling(row.Bounds.Right)+7);
            var band = Rectangle.FromLTRB(left,y-half,right,y+half+1);
            if (band.Top < 0 || band.Bottom > source.Height || band.Width < 15 || band.Height < 9 ||
                result.ProtectedGraphics.Any(p => p.IntersectsWith(band))) continue;
            var pixels = TextRecognition.ReadPixels(source,band);
            int P(int x,int v) => BitConverter.ToInt32(pixels,4*(v*band.Width+x));
            int start = -1, connectorY = 0;
            int max = Math.Min((int)(row.Bounds.Left-left+pitch),band.Width-8);
            for (int x=2; x<=max; x++)
            for (int v=half-2; v<=half+2; v++)
            {
                int paper=P(x+1,v), dot=P(x,v);
                if (paper>>24 != -1 || dot>>24 != -1 || dot == paper ||
                    P(x-1,v)!=paper || P(x-2,v)!=dot || P(x+2,v)!=paper ||
                    P(x,v-1)!=paper || P(x,v+1)!=paper || P(x-2,v-1)!=paper || P(x-2,v+1)!=paper ||
                    Math.Abs(((paper>>8)&255)-((dot>>8)&255))<40) continue;
                // Ignore intermediate dots. Require a continuous gutter
                // separating the connector from the actual label.
                if (P(x+3,v)!=paper || Enumerable.Range(0,band.Height).Any(k=>P(x+1,k)!=paper)) continue;
                start=x+1;
                connectorY=band.Top+v;
            }
            if (start < 0) continue;
            // The glyph midpoint can be a pixel lower than the branch.
            // Anchor the clip to the connector so a child guide starting
            // halfway to the next label never becomes part of this text.
            var box = Rectangle.FromLTRB(left+start,connectorY-half,right,connectorY+half+1);
            if (box.Top < 0 || box.Bottom > source.Height ||
                result.ProtectedGraphics.Any(p => p.IntersectsWith(box))) continue;
            if (Crop(source,row,box) is not { } run || run.W < 8 ||
                run.Area.Left-box.Left > 8 || Math.Abs(run.Area.Right-row.Bounds.Right)>4 ||
                result.Lines.Any(l=>l!=row && l.Bounds.IntersectsWith(box))) continue;
            runs.Add(run);
            limits.Add(run,box);
        }
        if (runs.Count < Math.Max(4,lines.Length*2/3) ||
            !limits.Values.GroupBy(r=>r.Left).Any(g=>g.Count()>=3)) return;
        RecoverListLabels(result,source,runs,limits,s=>s.Length>=2 && s.Any(char.IsLetterOrDigit),token);
    }

    private static void RecoverListLabels(TextRecognitionResult result, Bitmap source,
        List<Strip> runs, Dictionary<Strip,Rectangle> limits, Func<string,bool> eligible, CancellationToken token)
    {
        if (runs.Count < 3) return;
        using var canvas = new Bitmap(runs.Max(s=>s.W)+64, Cell);
        using var draw = Graphics.FromImage(canvas);
        using var fmt = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var font = runs.Where(s => eligible(s.Row.Text)).Take(5)
            .Select(s => FindCellFont(s, canvas, draw, token)).FirstOrDefault(f => f != null);
        if (font == null) return;
        var known = runs.Where(s => eligible(s.Row.Text) && Matches(s,s.Row.Text)).ToHashSet();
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
            var value = Decode(s, atlas, v => eligible(v) && Matches(s,v) &&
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
