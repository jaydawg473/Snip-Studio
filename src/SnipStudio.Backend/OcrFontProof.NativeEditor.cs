#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Windows can omit the short left-hand message on a status bar.
    // The remaining labels establish the font. Require a reconstruction
    // of the entire bar, including gaps and ClearType overhangs.
    internal static void RecoverEditorStatus(TextRecognitionResult result,Bitmap source,CancellationToken token)
    {
        int w=source.Width,h=source.Height;
        if (w is <220 or >2400 || h<100 || result.DetectedGrid!=null ||
            result.Lines.Count is <5 or >160) return;
        Color paper=source.GetPixel(0,h-1);
        if (paper.A!=255 || source.GetPixel(w-1,h-1)!=paper) return;
        int top=h-1;
        while (top>h-48 && source.GetPixel(0,top-1)==paper) top--;
        var bar=new Rectangle(0,top,w,h-top);
        if (bar.Height is <16 or >=48 || result.ProtectedGraphics.Any(r=>r.IntersectsWith(bar))) return;
        var labels=result.Lines.Where(l=>l.Bounds.Bottom>top).OrderBy(l=>l.Bounds.Left).ToArray();
        if (labels.Length is <2 or >6 || !result.Lines.TakeLast(labels.Length).SequenceEqual(labels) ||
            labels[0].Bounds.Left<w/4 || labels.Any(l=>!bar.Contains(Rectangle.Ceiling(l.Bounds)) ||
                l.Text.Length is <2 or >40 || !l.ExcludedGraphicBounds.IsEmpty ||
                !l.RecognitionClipBounds.IsEmpty || l.Words.Any(x=>x.Footprint!=null))) return;
        token.ThrowIfCancellationRequested();
        var cuts=new List<int> { 0,(int)labels[0].Bounds.Left-5 };
        for (int i=1;i<labels.Length;i++)
        {
            if (labels[i].Bounds.Left-labels[i-1].Bounds.Right<8) return;
            cuts.Add((int)((labels[i-1].Bounds.Right+labels[i].Bounds.Left)/2));
        }
        cuts.Add(w);
        var runs=new List<Strip>();
        for (int i=0;i+1<cuts.Count;i++)
        {
            var box=Rectangle.FromLTRB(cuts[i],top,cuts[i+1],h);
            var line=i==0 ? new TextLineRegion() : labels[i-1];
            if (box.Width<8 || Crop(source,line,box) is not { } run ||
                run.Paper!=paper.G || run.W>240 || run.H>22 ||
                i>0 && !RectangleF.Inflate(line.Bounds,3,3).Contains(run.Area)) return;
            runs.Add(run);
        }
        var gap=runs[0];
        if (gap.Area.Left>bar.Height*2 || gap.W is <8 or >120 || gap.Area.Right+bar.Height>cuts[1] ||
            runs.Any(s=>s.Pen!=gap.Pen || Math.Abs(s.Area.Top-gap.Area.Top)>5)) return;
        var pixels=TextRecognition.ReadPixels(source,bar);
        int red=paper.R,blue=paper.B;
        for (int i=0;i<pixels.Length;i+=4)
        {
            if (pixels[i+3]!=255) return;
            if (Math.Abs(pixels[i]-paper.B)>Math.Abs(blue-paper.B)) blue=pixels[i];
            if (Math.Abs(pixels[i+2]-paper.R)>Math.Abs(red-paper.R)) red=pixels[i+2];
        }
        using var brush=new SolidBrush(Color.FromArgb(red,gap.Pen,blue));
        using var gray=new SolidBrush(Gray(gap.Pen));
        using var canvas=new Bitmap(runs.Max(s=>s.W)+48,Cell);
        using var g=Graphics.FromImage(canvas);
        using var fmt=CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var standard=(StringFormat)StringFormat.GenericDefault.Clone();
        var budget=new WorkBudget();
        foreach (int size in Enumerable.Range(10,14).OrderBy(n=>Math.Abs(n-gap.H*1.1)).Take(7))
        foreach (string family in new[]{"Segoe UI","Tahoma","Arial","Calibri"})
        foreach (var mode in new[]{TextRenderingHint.ClearTypeGridFit,TextRenderingHint.AntiAliasGridFit})
        {
            token.ThrowIfCancellationRequested();
            using var face=new Font(family,size,GraphicsUnit.Pixel);
            g.TextRenderingHint=mode;
            bool Matches(int index,string text)
            {
                var run=runs[index];
                g.Clear(paper);
                g.DrawString(text,face,brush,Pad,Pad,standard);
                g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                int width=canvas.Width;
                var rendered=TextRecognition.ReadPixels(canvas);
                var ink=Bounds(rendered,width,0,width,gap.Paper);
                if (ink.Size!=run.Area.Size || ink.Right>=width-1 || ink.Bottom>=Cell-1) return false;
                var actual=MemoryMarshal.Cast<byte,int>(pixels.AsSpan());
                var expected=MemoryMarshal.Cast<byte,int>(rendered.AsSpan());
                for (int y=0;y<bar.Height;y++)
                for (int x=cuts[index];x<cuts[index+1];x++)
                {
                    int rx=x-run.Area.Left+ink.Left,ry=y+top-run.Area.Top+ink.Top;
                    int value=rx>=0 && rx<width && ry>=0 && ry<Cell ? expected[ry*width+rx] : paper.ToArgb();
                    if (actual[y*w+x]!=value) return false;
                }
                return true;
            }
            if (!labels.Select((line,i)=>Matches(i+1,line.Text)).All(ok=>ok)) continue;
            var atlas=MakeAtlas(face,mode,gap.Paper,gray,fmt);
            string? text=Decode(gap,atlas,value=>Matches(0,value),budget,token);
            if (budget.Exhausted || text is not { Length:>=2 and <=18 } || !text.All(char.IsAsciiLetter)) return;
            token.ThrowIfCancellationRequested();
            gap.Row.Text=text;
            gap.Row.Bounds=gap.Area;
            gap.Row.Words.Add(new TextWordRegion { Text=text,Bounds=gap.Area });
            result.Lines.Insert(result.Lines.IndexOf(labels[0]),gap.Row);
            result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
            return;
        }
    }

    // A native editor can change brushes inside a word. Compare the
    // support of each ClearType channel independently, so syntax colors
    // do not need to be guessed. GDI can round a channel one level past
    // its original background even where that channel has no coverage.
    private static byte EditorCoverage(byte[] p,int i,int paper)
    {
        int mask=0;
        for (int c=0;c<3;c++)
            if (Math.Abs(p[i+c]-((paper>>(8*c))&255))>2) mask|=1<<c;
        return (byte)mask;
    }

    private static bool TryNativeEditor(TextRecognitionResult result,Bitmap image,CancellationToken token,
        int paneStep=0,int paneOffset=0,int paneClipLeft=0,bool allowListGap=false)
    {
        int width=image.Width,height=image.Height;
        if (width<220 || height<100 || result.Lines.Count<4 ||
            paneStep!=0 && (paneStep is <8 or >32 || paneOffset<0 || paneOffset>=height) ||
            paneClipLeft!=0 && (paneStep==0 || paneClipLeft<2 || paneClipLeft>=width)) return false;
        // A native editor may fill the crop with no title or scrollbar.
        // In that case require an uninterrupted paper border and code
        // punctuation on multiple rows before trying the shared grid.
        int title=image.GetPixel(0,0).ToArgb(),right=width;
        while (right>width-48 && image.GetPixel(right-1,0).ToArgb()!=title) right--;
        bool borderless=right==width;
        int top=0,begin=0,bottom=height;
        TextLineRegion[] headers=[],footers=[];
        bool framed=borderless && FindEditorPane(image,out begin,out top,out right,out bottom);
        if (paneStep>0 && (!borderless || framed)) return false;
        if (framed)
        {
            if (result.Lines.Any(l=>l.Bounds.Top<top && l.Bounds.Bottom>top ||
                l.Bounds.Top<bottom && l.Bounds.Bottom>bottom ||
                l.Bounds.Top>=top && l.Bounds.Bottom<=bottom && l.Bounds.Right>right)) return false;
        }
        else if (borderless)
        {
            top=begin=0; right=width; bottom=height;
            if (paneStep==0 && result.Lines.Count(HasCodePunctuation)<2 ||
                image.GetPixel(0,height-1).ToArgb()!=title || image.GetPixel(width-1,height-1).ToArgb()!=title)
                return false;
        }
        else
        {
            // A distinct title bar ends at the same right rail as the editor.
            // Never remove a content column to get a matching text viewport.
            if (width-right is <8 or >=48 || result.Lines.Any(l=>l.Bounds.Right>right)) return false;
            top=1;
            while (top<Math.Min(120,height/3) && image.GetPixel(0,top).ToArgb()==title) top++;
            if (top<16 || top>=Math.Min(120,height/3)) return false;
            headers=result.Lines.Where(l=>l.Bounds.Bottom<=top).OrderBy(l=>l.Bounds.Left).ToArray();
            if (headers.Length is <1 or >4 || result.Lines.Any(l=>l.Bounds.Top<top && l.Bounds.Bottom>top) ||
                headers.Any(l=>string.IsNullOrWhiteSpace(l.Text) || l.Words.Any(w=>w.Bounds.Bottom>top))) return false;
        }
        var p=TextRecognition.ReadPixels(image);
        // The native glyph masks assume an opaque capture. Check the
        // whole viewport, including paper, title and scrollbar, before
        // discarding alpha or treating an RGB match as blank space.
        for (int y=0;y<height;y++)
        {
            token.ThrowIfCancellationRequested();
            for (int i=4*y*width+3;i<4*(y+1)*width;i+=4)
                if (p[i]!=255) return false;
        }
        int Rgb(int x,int y)
        {
            int i=4*(width*y+x);
            return p[i]|p[i+1]<<8|p[i+2]<<16;
        }
        int paper=Rgb(begin,top),rail=Rgb(width-1,0),edge=borderless ? 0 : Rgb(right,0);
        // A leading quote can make the provider protect empty margin.
        // Preserve the exclusion only when every marked pixel is paper.
        if (borderless && !framed)
        foreach (var graphic in result.ProtectedGraphics)
        {
            var mark=Rectangle.Ceiling(graphic);
            if (mark.Left!=0 || mark.Width>32 || mark.Top<0 || mark.Bottom>height ||
                !result.Lines.Any(l=>l.ExcludedGraphicBounds==graphic)) return false;
            for (int y=mark.Top;y<mark.Bottom;y++)
            for (int x=0;x<mark.Right;x++)
                if (Rgb(x,y)!=paper) return false;
        }
        var masks=new byte[width*height];
        var bands=new List<Rectangle>();
        // Two blank scanlines can precede either a compact text row
        // or a detached underscore. Keep the usual three-line gap
        // unless the next four scanlines all contain ink.
        bool BeginsTextRow(int first)
        {
            if (first+4>bottom) return false;
            for (int y=first;y<first+4;y++)
            {
                token.ThrowIfCancellationRequested();
                int x=begin+1;
                while (x<right-1 && Rgb(x,y)==paper) x++;
                if (x==right-1) return false;
            }
            return true;
        }
        int start=-1,last=-1,left=right,end=0;
        for (int y=framed ? top : 0;y<bottom;y++)
        {
            token.ThrowIfCancellationRequested();
            if (!borderless && (Rgb(right,y)!=edge || Rgb(width-1,y)!=rail || Rgb(right+1,y)!=rail)) return false;
            if (y<top)
            {
                for (int x=0;x<right;x++)
                    if (Rgb(x,y)!=(title&0xffffff) && !headers.Any(l=>
                        RectangleF.Inflate(l.Bounds,3,3).Contains(x,y))) return false;
                continue;
            }
            if (Rgb(begin,y)!=paper || Rgb(right-1,y)!=paper) return false;
            for (int x=begin+1;x<right-1;x++)
            {
                if (Rgb(x,y)==paper) continue;
                if (borderless && (y==top || y==bottom-1)) return false;
                int index=y*width+x;
                masks[index]=EditorCoverage(p,index*4,paper);
                if (masks[index]==0) return false;
                if (start<0) start=y;
                last=y;
                left=Math.Min(left,x);
                end=Math.Max(end,x+1);
            }
            // In an independently located text control, actual row
            // boundaries can be known even without a blank scanline.
            if (start<0) continue;
            // At the end of the pane two clear scanlines finish the
            // last row. Elsewhere a detached underscore can follow them.
            bool atBoundary=paneStep>0 ? (y-paneOffset+1)%paneStep==0 :
                y-last>=3 || y-last==2 && last-start>=4 && (y+1==bottom || BeginsTextRow(y+1));
            if (!atBoundary) continue;
            if (last-start is <4 or >28 || bands.Count>=64) return false;
            bands.Add(Rectangle.FromLTRB(left,start,end,last+1));
            start=-1;
            left=right;
            end=0;
        }
        if (start>=0 || bands.Count<4 || bands.Count(b=>b.Width>=60)<3) return false;
        var native=new TextRecognitionResult();
        native.Lines.AddRange(result.Lines.Where(l=>l.Bounds.Top>=top && l.Bounds.Bottom<=bottom));
        native.ProtectedGraphics.AddRange(result.ProtectedGraphics);
        if (native.Lines.Count<3) return false;
        // A paper-only margin can extend into the bounding rectangle
        // of the preceding row, even though no ink overlaps. Limit that
        // padding to the owning row in the staged copy. Keep the regular
        // coverage and protected-graphic checks for every replacement.
        if (borderless && !framed)
        for (int i=0;i<native.ProtectedGraphics.Count;i++)
        {
            var mark=native.ProtectedGraphics[i];
            if (!bands.Any(b=>mark.IntersectsWith(b))) continue;
            int index=native.Lines.FindIndex(l=>l.ExcludedGraphicBounds==mark);
            if (index<0) return false;
            var line=native.Lines[index];
            var band=bands.FirstOrDefault(b=>line.Bounds.IntersectsWith(b));
            if (band.IsEmpty || mark.IntersectsWith(band)) return false;
            var trimmed=RectangleF.Intersect(mark,new RectangleF(0,band.Top,width,band.Height));
            if (trimmed.IsEmpty) return false;
            var staged=new TextLineRegion { Bounds=line.Bounds,Text=line.Text,
                RecognitionClipBounds=line.RecognitionClipBounds,ExcludedGraphicBounds=trimmed };
            staged.Words.AddRange(line.Words);
            native.Lines[index]=staged;
            native.ProtectedGraphics[i]=trimmed;
        }

        // Use the same advance and line height for the entire viewport.
        // Empty lines affect the baseline spacing but are not OCR rows.
        int tallest=bands.Max(b=>b.Height),margin=bands.Min(b=>b.Left);
        if (margin<paneClipLeft) return false;
        using var canvas=new Bitmap(Math.Max(95*Cell,width+48),Cell);
        using var g=Graphics.FromImage(canvas);
        var budget=new MonoRaster(canvas.Width);
        foreach (int size in Enumerable.Range(12,16).OrderBy(v=>Math.Abs(v-tallest-2)))
        foreach (string name in new[]{"Consolas","Cascadia Mono","Lucida Console","Courier New"})
        {
            token.ThrowIfCancellationRequested();
            using var font=new Font(name,size,GraphicsUnit.Pixel);
            if (font.Name!=name) continue;
            var measure=TextRenderer.MeasureText(g,"M",font,Size.Empty,CellFlags);
            int pitch=measure.Width;
            if (pitch is <7 or >20 || measure.Height<tallest || measure.Height>Cell-2*Pad ||
                paneStep>0 && measure.Height!=paneStep || CellWidth(g,"iW ",font)!=3*pitch) continue;
            // A rich edit control can omit some of the font's leading.
            // More than one step can fit the observed rectangles. Only
            // accept a shared grid after proving every glyph on it.
            byte[]? atlas=null;
            int maxLeading=paneStep>0 ? 0 : Math.Min(4,measure.Height-tallest);
            for (int leading=0;leading<=maxLeading;leading++)
            {
                int step=measure.Height-leading;
                var offsets=new List<int>();
                for (int y=bands[0].Top;y>=Math.Max(top,bands[0].Bottom-step);y--)
                {
                    if (paneStep>0 && (y-paneOffset)%paneStep!=0) continue;
                    int next=y;
                    foreach (var band in bands)
                    {
                        int row=y+(band.Top-y)/step*step;
                        if (row<next || band.Bottom>row+step || row+step>bottom) { next=-1; break; }
                        next=row+step;
                    }
                    if (next>0) offsets.Add(y);
                }
                if (offsets.Count==0) continue;
                if (atlas==null)
                {
                    if (!budget.Reserve(95*Cell)) return false;
                    g.Clear(Color.White);
                    for (int i=0;i<95;i++)
                        DrawCell(g,((char)(i+32)).ToString(),font,i*Cell+Pad,Color.Black,Color.White);
                    g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                    atlas=TextRecognition.ReadPixels(canvas);
                }
                var letters=new Dictionary<string,char>(StringComparer.Ordinal);
                // One column on each side can overlap a neighbour. These
                // edges are checked below by rendering the complete line.
                var key=new char[(pitch-2)*step];
                for (int i=0;i<95;i++)
                {
                    int k=0;
                    for (int y=0;y<step;y++)
                    for (int x=1;x<pitch-1;x++)
                        key[k++]=(char)EditorCoverage(atlas,4*((Pad+leading+y)*canvas.Width+i*Cell+Pad+x),0xffffff);
                    if (!letters.TryAdd(new string(key),(char)(i+32))) break;
                }
                if (letters.Count!=95) continue;

                foreach (int y0 in offsets)
                for (int origin=margin+1;origin>=Math.Max(2,margin-pitch+1);origin--)
                {
                    if (paneClipLeft!=0 && origin!=paneClipLeft) continue;
                    token.ThrowIfCancellationRequested();
                    var lines=new List<TextLineRegion>();
                    foreach (var band in bands)
                    {
                        int y0Row=y0+(band.Top-y0)/step*step;
                        int count=(band.Right-origin+pitch-2)/pitch;
                        if (count is <1 or >200 || origin+count*pitch+2>right) break;
                        var chars=new char[count];
                        int column=0;
                        for (;column<count;column++)
                        {
                            int k=0;
                            for (int y=0;y<step;y++)
                            for (int x=1;x<pitch-1;x++)
                                key[k++]=(char)masks[(y0Row+y)*width+origin+column*pitch+x];
                            if (!letters.TryGetValue(new string(key),out chars[column])) break;
                        }
                        if (column<count || chars[^1]==' ') break;
                        string text=new(chars),content=text.TrimStart(' ');
                        // A repeated horizontal gap can be a table gutter.
                        int gap = content.IndexOf("  ", StringComparison.Ordinal);
                        if (gap >= 0)
                        {
                            if (!allowListGap || lines.Any(l => l.Text.TrimStart(' ').Contains("  ", StringComparison.Ordinal))) break;
                            int endGap = gap + 2;
                            while (endGap < content.Length && content[endGap] == ' ') endGap++;
                            if (endGap - gap > 4 || content.IndexOf("  ", endGap, StringComparison.Ordinal) >= 0) break;
                        }
                        int span=count*pitch+2*Pad;
                        if (!budget.Reserve(span)) return false;
                        g.Clear(Color.White);
                        if (paneClipLeft==0) DrawCell(g,text,font,Pad,Color.Black,Color.White);
                        else
                        {
                            // Reproduce the edit control's measured clip.
                            // GDI can otherwise paint a subpixel fringe
                            // before column zero. Compare the gutter too.
                            g.SetClip(new Rectangle(Pad,0,span-Pad,Cell));
                            try
                            {
                                TextRenderer.DrawText(g,text,font,new Point(Pad,Pad),Color.Black,Color.White,
                                    CellFlags|TextFormatFlags.PreserveGraphicsClipping);
                            }
                            finally { g.ResetClip(); }
                        }
                        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                        var proof=TextRecognition.ReadPixels(canvas,new Rectangle(0,0,span,Cell));
                        bool exact=true;
                        // Prove the full font cell, including the leading.
                        // Trimming may never discard any rendered stroke.
                        for (int y=-leading;exact && y<step;y++)
                        for (int x=-2;x<count*pitch+2;x++)
                            if (EditorCoverage(proof,4*((Pad+leading+y)*span+x+Pad),0xffffff)!=
                                (y<0 ? 0 : masks[(y0Row+y)*width+origin+x])) { exact=false; break; }
                        if (!exact) break;
                        var line=new TextLineRegion { Text=text,Bounds=band };
                        int index=text.Length-content.Length;
                        foreach (string word in content.Split(' '))
                        {
                            if (word.Length == 0) { index++; continue; }
                            int x0=Math.Max(band.Left,origin+index*pitch-1);
                            int x1=Math.Min(band.Right,origin+(index+word.Length)*pitch+1);
                            int a=x1,b=x0,c=band.Bottom,d=band.Top;
                            for (int y=band.Top;y<band.Bottom;y++)
                            for (int x=x0;x<x1;x++)
                                if (masks[y*width+x]!=0)
                                {
                                    a=Math.Min(a,x); b=Math.Max(b,x+1);
                                    c=Math.Min(c,y); d=Math.Max(d,y+1);
                                }
                            if (b<=a) return false;
                            line.Words.Add(new TextWordRegion { Text=word,Bounds=Rectangle.FromLTRB(a,c,b,d) });
                            index+=word.Length+1;
                        }
                        lines.Add(line);
                    }
                    if (lines.Count!=bands.Count || lines.Count(l=>l.Text[0]!=' ')<2 ||
                        borderless && paneStep==0 && lines.Count(HasCodePunctuation)<2 ||
                        lines.Count(l=>l.Text.IndexOfAny([';', '(', '{', '=', ':', '[', '$', '"', '_'])>=0)<2 ||
                        !CoversOriginal(native,lines)) continue;
                    if (framed && !ReadEditorBars(result,image,top,bottom,token,out headers,out footers))
                        return false;
                    token.ThrowIfCancellationRequested();
                    if (framed) result.ProtectedGraphics.RemoveAll(mark=>headers.Concat(footers)
                        .Any(l=>RectangleF.Inflate(l.Bounds,2,2).Contains(mark)));
                    else if (borderless)
                        for (int i=0;i<native.ProtectedGraphics.Count;i++)
                            result.ProtectedGraphics[i]=native.ProtectedGraphics[i];
                    result.Lines.Clear();
                    result.Lines.AddRange(headers);
                    result.Lines.AddRange(lines);
                    result.Lines.AddRange(footers);
                    result.IsCodeLayout=false;
                    result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
                    return true;
                }
            }
        }
        return false;

        static bool HasCodePunctuation(TextLineRegion line) =>
            line.Text.IndexOfAny([';', '(', ')', '{', '}', '[', ']', '='])>=0;
    }
}
