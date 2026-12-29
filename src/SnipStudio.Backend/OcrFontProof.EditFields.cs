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
    // A form can lose a whole path or the last symbols in a combo box.
    // Locate the framed edits from their labels, including frames in an OCR
    // gap. An intact sibling value establishes the native face independently.
    internal static void RecoverEditFields(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        int w = source.Width, h = source.Height;
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.HasUncertainClippedText || !(Math.Abs(result.TextAngle ?? 0) <= 1) ||
            lines.Count is < 3 or > 60 || (long)w*h > 4_000_000 ||
            lines.Any(l => !new RectangleF(0,0,w,h).Contains(l.Bounds) ||
                l.Words.Any(word => word.Footprint != null))) return;

        static float Center(TextLineRegion line) => line.Bounds.Top + line.Bounds.Height / 2;
        byte[]? pixels = null;
        int Pixel(int x, int y) => BitConverter.ToInt32(pixels!, 4 * (y*w+x));
        var fields = new List<(TextLineRegion Label, Strip Run, Rectangle Box)>();
        foreach (var label in lines)
        {
            token.ThrowIfCancellationRequested();
            var r = label.Bounds;
            if (r.Height is < 6 or > 28 || !label.Text.Any(char.IsLetter)) continue;
            var next = lines.Where(l => l.Bounds.Left > r.Right &&
                Math.Abs(Center(l)-Center(label)) <= .45 * Math.Min(r.Height,l.Bounds.Height))
                .MinBy(l => l.Bounds.Left);
            if (next == null) continue;
            pixels ??= TextRecognition.ReadPixels(source);
            int cy = (int)Center(label);
            for (int x = (int)Math.Ceiling(r.Right)+1; x < Math.Min(next.Bounds.Left,r.Right+8*r.Height) && x+4<w; x++)
            {
                int edge = Pixel(x,cy);
                if (edge == Pixel(x-1,cy) || edge == Pixel(x+1,cy)) continue;
                int a = cy, b = cy;
                while (a>0 && cy-a<28 && Pixel(x,a-1)==edge) a--;
                while (b+1<h && b-cy<28 && Pixel(x,b+1)==edge) b++;
                if (b-a<12 || b-a>48 || Math.Abs(a+b-2*cy)>6) continue;
                // Native controls have square or slightly rounded corners.
                int cut = 0;
                while (cut<=2 && a>cut && b+cut+1<h &&
                    (Pixel(x+3,a-cut)!=edge || Pixel(x+3,b+cut)!=edge)) cut++;
                if (cut>2 || a<=cut || b+cut+1>=h) continue;
                int top=a-cut, bottom=b+cut, right=x+3;
                while (right+1<w && right-x<1200 &&
                    Pixel(right+1,top)==edge && Pixel(right+1,bottom)==edge) right++;
                right += cut;
                if (right>=w-1 || right-x<3*(bottom-top) || right-x>=1200 ||
                    Enumerable.Range(a,b-a+1).Any(y => Pixel(right,y)!=edge)) continue;
                var outer = Rectangle.FromLTRB(x,top,right+1,bottom+1);
                var box = Rectangle.FromLTRB(x+1,top+2,right,bottom-1);
                if (fields.Any(f => f.Box.IntersectsWith(outer)) ||
                    result.ProtectedGraphics.Any(p => p.IntersectsWith(outer)) ||
                    lines.Any(l => l.ExcludedGraphicBounds.IntersectsWith(outer) ||
                        l != next && l.Bounds.IntersectsWith(outer))) continue;
                if (next.Bounds.Left < outer.Right && (!((RectangleF)box).Contains(next.Bounds) ||
                    !next.RecognitionClipBounds.IsEmpty || !next.ExcludedGraphicBounds.IsEmpty ||
                    !string.IsNullOrEmpty(next.AlternativeSpelling))) continue;
                var row = next.Bounds.Left >= outer.Right ? new TextLineRegion() : next;
                box = ExcludeDropArrow(box, Pixel);
                if (Crop(source,row,box) is not { } run || run.H is < 7 or > 26 ||
                    run.Area.Left-box.Left > run.H || Math.Abs(run.Area.Top+run.H/2-cy)>4 ||
                    !row.Bounds.IsEmpty && !RectangleF.Inflate(run.Area,3,3).Contains(row.Bounds)) continue;
                fields.Add((label,run,box));
                if (fields.Count>12) return;
                break;
            }
        }
        if (fields.Count<2) return;
        var targets = fields.Where(f => f.Run.Row.Bounds.IsEmpty ||
            f.Run.Area.Right-f.Run.Row.Bounds.Right >= 3).ToArray();
        if (targets.Length is < 1 or > 6) return;
        using var canvas = new Bitmap(fields.Max(f => f.Run.W)+64, Cell);
        using var g = Graphics.FromImage(canvas);
        using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var face = fields.Except(targets).Where(f => f.Run.Row.Text.Length is >= 3 and <= 60)
            .Take(3).Select(f => FindCellFont(f.Run,canvas,g,token)).FirstOrDefault(font => font!=null);
        if (face == null) return;
        int Pair(char a,char b) => CellWidth(g,string.Concat(a,b),face) -
            CellWidth(g,a.ToString(),face) - CellWidth(g,b.ToString(),face);
        var budget = new WorkBudget();
        var changes = new List<(TextLineRegion After, Strip Run, Rectangle Box, string Text, List<TextWordRegion> Words)>();
        foreach (var (label,run,box) in targets)
        {
            token.ThrowIfCancellationRequested();
            using var brush = new SolidBrush(Gray(run.Pen));
            var atlas = MakeAtlas(face,TextRenderingHint.SystemDefault,run.Paper,brush,format,gdi:true);
            bool Matches(string text) => (run.Row.Bounds.IsEmpty ?
                DrivePath(text) || text.StartsWith(@"\\",StringComparison.Ordinal) :
                text.StartsWith(run.Row.Text,StringComparison.Ordinal)) &&
                VerifyNativeInk(source,run,text,face,canvas,g,box);
            var value = Decode(run,atlas,Matches,budget,token,Pair);
            if (budget.Exhausted) return;
            if (value != null && value != run.Row.Text &&
                Words(run,value,face,g,format,gdi:true) is { Count: > 0 } words)
                changes.Add((label,run,box,value,words));
        }
        if (changes.Count==0) return;
        // A group of independently framed edits on separate rows is also
        // evidence of a dialog when the footer has rounded button corners.
        bool dialog = fields.Count>=3 && fields.Any(f => f.Box.Bottom < fields.Max(a => a.Box.Top)) ||
            HasFlatButtonRow(lines,source,token);
        token.ThrowIfCancellationRequested();
        foreach (var (label,run,box,text,words) in changes)
        {
            var line = run.Row;
            if (line.Bounds.IsEmpty) lines.Insert(lines.IndexOf(label)+1,line);
            line.Text = text;
            line.Bounds = run.Area;
            line.RecognitionClipBounds = box;
            line.Words.Clear();
            line.Words.AddRange(words);
        }
        if (dialog) OrderCaptionedDialog(result,source);
        result.Text = string.Join(Environment.NewLine,lines.Select(l => l.Text));
    }

    // Isolate only a small symmetric chevron with an empty gutter on
    // both sides. All remaining space participates in the color proof.
    private static Rectangle ExcludeDropArrow(Rectangle box, Func<int,int,int> pixel)
    {
        int paper = pixel(box.Left,box.Top);
        bool Blank(int x) => Enumerable.Range(box.Top,box.Height).All(y => pixel(x,y)==paper);
        int end=box.Right;
        while (end>box.Right-box.Height && Blank(end-1)) end--;
        int start=end;
        while (start>box.Right-box.Height && !Blank(start-1)) start--;
        if (end-start<5 || end-start>box.Height*.7 || end==box.Right || start==box.Right-box.Height ||
            !Enumerable.Range(start-box.Height/2,box.Height/2).All(Blank)) return box;
        int rows=0, previous=-1;
        for (int y=box.Top;y<box.Bottom;y++)
        {
            int l=start, r=end;
            while (l<r && pixel(l,y)==paper) l++;
            while (r>l && pixel(r-1,y)==paper) r--;
            if (l==r) continue;
            if (l+r!=start+end || l<previous || Math.Abs(2*y-box.Top-box.Bottom)>box.Height*.6) return box;
            previous=l;
            rows++;
        }
        return rows>=3 && rows<=box.Height/2 && previous>start ?
            Rectangle.FromLTRB(box.Left,box.Top,start-1,box.Bottom) : box;
    }
}
