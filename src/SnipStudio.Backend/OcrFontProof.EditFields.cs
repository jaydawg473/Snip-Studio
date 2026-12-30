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
    // A form can lose a whole value or merge a slash into the next letter.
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
        var fields = new List<(TextLineRegion Label, Strip Run, Rectangle Box, bool DropDown)>();
        foreach (var label in lines)
        {
            token.ThrowIfCancellationRequested();
            var r = label.Bounds;
            if (r.Height is < 6 or > 28 || !label.Text.Any(char.IsLetter)) continue;
            var next = lines.Where(l => l.Bounds.Left > r.Right &&
                Math.Abs(Center(l)-Center(label)) <= .45 * Math.Min(r.Height,l.Bounds.Height))
                .MinBy(l => l.Bounds.Left);
            // A short, isolated number can disappear entirely. Search beyond
            // the usual label gutter only as far as an observed value column.
            // A frame still has to surround every candidate independently.
            float limit = Math.Min(next?.Bounds.Left ?? w, r.Right+24*r.Height);
            if (next == null)
            {
                var peer = lines.Where(l => l.Bounds.Left > r.Right && l.Bounds.Left <= limit &&
                    Math.Abs(Center(l)-Center(label)) > r.Height &&
                    Math.Abs(Center(l)-Center(label)) <= 8*r.Height).MinBy(l => l.Bounds.Left);
                if (peer == null) continue;
                limit = peer.Bounds.Left;
            }
            pixels ??= TextRecognition.ReadPixels(source);
            int cy = (int)Center(label);
            for (int x = (int)Math.Ceiling(r.Right)+1; x < limit && x+4<w; x++)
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
                if (next != null && next.Bounds.Left < outer.Right && (!((RectangleF)box).Contains(next.Bounds) ||
                    !next.RecognitionClipBounds.IsEmpty || !next.ExcludedGraphicBounds.IsEmpty ||
                    !string.IsNullOrEmpty(next.AlternativeSpelling))) continue;
                var row = next == null || next.Bounds.Left >= outer.Right ? new TextLineRegion() : next;
                box = ExcludeDropArrow(box, Pixel);
                if (Crop(source,row,box) is not { } run || run.H is < 7 or > 26 ||
                    run.Area.Left-box.Left > run.H || Math.Abs(run.Area.Top+run.H/2-cy)>4 ||
                    !row.Bounds.IsEmpty && !RectangleF.Inflate(run.Area,3,3).Contains(row.Bounds)) continue;
                fields.Add((label,run,box,box.Right<right));
                if (fields.Count>12) return;
                break;
            }
        }
        if (fields.Count<2) return;
        // The OCR provider may read labels down one column and then all
        // the values down the next, even when every word was correct.
        // Detect the form from its physical frames, independently of
        // whether any spelling later changes.
        bool multipleRows=fields.Count>=3 && fields.Min(f=>f.Box.Bottom)<fields.Max(f=>f.Box.Top);
        int rowLimit=multipleRows && fields.Any(f=>f.DropDown) ? 5 : 4;
        if (multipleRows && lines.Zip(lines.Skip(1)).Any(p=>p.First.Bounds.Top>p.Second.Bounds.Bottom))
        {
            token.ThrowIfCancellationRequested();
            OrderCaptionedDialog(result,source,maxRowItems:rowLimit);
            result.Text=string.Join(Environment.NewLine,lines.Select(l=>l.Text));
        }
        using var canvas = new Bitmap(fields.Max(f => f.Run.W)+64, Cell);
        using var g = Graphics.FromImage(canvas);
        using var format = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var face = fields.Where(f => !f.Run.Row.Bounds.IsEmpty &&
                f.Run.Row.Text.Length is >= 3 and <= 60 && Math.Abs(f.Run.Area.Right-f.Run.Row.Bounds.Right)<3)
            .OrderBy(f => f.Run.W).Take(3).Select(f => EditFont(f.Run,f.Box)).FirstOrDefault(font => font!=null);
        if (face == null) return;
        var targets = fields.Where(f => f.Run.Row.Bounds.IsEmpty ||
            !MatchesField(f.Run,f.Box,f.Run.Row.Text,face)).ToArray();
        if (targets.Length is < 1 or > 6) return;
        int Pair(char a,char b) => CellWidth(g,string.Concat(a,b),face) -
            CellWidth(g,a.ToString(),face) - CellWidth(g,b.ToString(),face);
        var budget = new WorkBudget();
        var changes = new List<(TextLineRegion After, Strip Run, Rectangle Box, string Text, List<TextWordRegion> Words)>();
        foreach (var (label,run,box,dropDown) in targets)
        {
            token.ThrowIfCancellationRequested();
            using var brush = new SolidBrush(Gray(run.Pen));
            var atlas = MakeAtlas(face,TextRenderingHint.SystemDefault,run.Paper,brush,format,gdi:true);
            if (run.Area.Left-box.Left<=2) atlas = IncludeInsetGlyphs(atlas,run);
            // Require matching peers before supplying an omitted number.
            // Decode the actual ink, including leading zeroes, rather than
            // trusting an OCR retry that may include a vertical frame edge.
            bool aligned = run.Row.Bounds.IsEmpty && multipleRows && fields.Count(f =>
                !f.Run.Row.Bounds.IsEmpty && f.Box.Left == box.Left && f.Box.Right == box.Right &&
                f.Box.Height == box.Height && f.Run.Paper == run.Paper &&
                MatchesField(f.Run,f.Box,f.Run.Row.Text,face)) >= 2;
            bool Matches(string text) => (run.Row.Bounds.IsEmpty ?
                aligned && text.Length is >= 1 and <= 16 && text.All(char.IsAsciiDigit) ||
                dropDown && text.Any(char.IsLetterOrDigit) || DrivePath(text) ||
                    text.StartsWith(@"\\",StringComparison.Ordinal) :
                text.StartsWith(run.Row.Text,StringComparison.Ordinal) || text.Contains('\\')) &&
                MatchesField(run,box,text,face);
            var value = Decode(run,atlas,Matches,budget,token,Pair);
            if (budget.Exhausted) return;
            if (value != null && value != run.Row.Text &&
                Words(run,value,face,g,format,gdi:true) is { Count: > 0 } words)
                changes.Add((label,run,box,value,words));
        }
        if (changes.Count==0) return;
        // A group of independently framed edits on separate rows is also
        // evidence of a dialog when the footer has rounded button corners.
        bool dialog = multipleRows || HasFlatButtonRow(lines,source,token);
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
        if (dialog) OrderCaptionedDialog(result,source,maxRowItems:rowLimit);
        result.Text = string.Join(Environment.NewLine,lines.Select(l => l.Text));

        bool MatchesField(Strip s, Rectangle clip, string text, Font font) =>
            Math.Abs(CellWidth(g,text,font)-s.W)<=6 &&
            VerifyNativeInk(source,s,text,font,canvas,g,clip,header: s.Area.Left-clip.Left<=2);

        Font? EditFont(Strip s, Rectangle box)
        {
            foreach (int px in Enumerable.Range(10,16).OrderBy(n=>Math.Abs(n*.8-s.H)))
            foreach (string family in new[]{"Segoe UI","Tahoma","Arial","Calibri"})
            {
                token.ThrowIfCancellationRequested();
                using var font = new Font(family,px,GraphicsUnit.Pixel);
                if (MatchesField(s,box,s.Row.Text,font)) return (Font)font.Clone();
            }
            return null;
        }
    }

    // A rectangular GDI draw can clip the one-pixel negative left bearing
    // at the text inset. Offer a clipped shape only when its first column
    // fits the observed left edge. The final rectangular draw must still
    // match every original pixel, including both margins and all spaces.
    private static Atlas IncludeInsetGlyphs(Atlas atlas, Strip run)
    {
        var glyphs = atlas.Glyphs.ToList();
        foreach (var glyph in atlas.Glyphs)
        {
            var box = glyph.Box;
            if (box.Left != -1 || glyph.Anchor==0 || box.Width<3 || box.Width-1>run.W || box.Height>run.H)
                continue;
            int top=0;
            while (top<run.H && run.Ink[top*run.W+glyph.Anchor-1]==run.Paper) top++;
            int dy=top-glyph.First;
            if (dy<0 || dy+box.Height>run.H) continue;
            int y=0;
            while (y<box.Height && run.Ink[(y+dy)*run.W]==glyph.Mask[y*box.Width+1]) y++;
            if (y!=box.Height) continue;
            int width=box.Width-1;
            var mask=new byte[width*box.Height];
            for (y=0;y<box.Height;y++)
                Array.Copy(glyph.Mask,y*box.Width+1,mask,y*width,width);
            glyphs.Add(glyph with { Box=new Rectangle(0,box.Y,width,box.Height),
                Anchor=glyph.Anchor-1, Mask=mask });
        }
        return glyphs.Count==atlas.Glyphs.Length ? atlas : new Atlas(glyphs.ToArray(),atlas.Space);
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
        int rows=0, previous=-1, lastY=-1;
        for (int y=box.Top;y<box.Bottom;y++)
        {
            int l=start, r=end;
            while (l<r && pixel(l,y)==paper) l++;
            while (r>l && pixel(r-1,y)==paper) r--;
            if (l==r) continue;
            if (l+r!=start+end || l<previous || Math.Abs(2*y-box.Top-box.Bottom)>box.Height*.6 ||
                rows>0 && y!=lastY+1) return box;
            int strokes=0;
            for (int x=l;x<r;x++)
            {
                int color=pixel(x,y);
                if ((color>>>24)!=255) return box;
                if (color!=paper && (x==l || pixel(x-1,y)==paper) && ++strokes>2) return box;
            }
            lastY=y;
            previous=l;
            rows++;
        }
        return rows>=3 && rows<=box.Height/2 && previous>start ?
            Rectangle.FromLTRB(box.Left,box.Top,start-1,box.Bottom) : box;
    }
}
