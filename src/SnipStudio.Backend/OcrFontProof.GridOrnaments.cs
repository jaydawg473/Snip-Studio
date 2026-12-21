#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Sort chevrons and status ticks are drawn separately from their labels.
    // Test an isolated component at the appropriate cell margin. Require
    // diagonal strokes joining at the low point, and keep its entire fringe
    // outside the edit clip, including faint antialiasing.
    private sealed class GridOrnaments(byte[] pixels,int width)
    {
        private readonly List<(Rectangle Clip,Rectangle Mark,bool Header)> marks=new();

        private int Pixel(int x,int y) => BitConverter.ToInt32(pixels,4*(y*width+x));

        public Rectangle Trim(Rectangle box,int row)
        {
            bool header=row==0;
            if(box.Width<40 || box.Height<14) return box;
            int paper=Pixel(box.Left,box.Top);
            int X(int offset) => header ? box.Right-1-offset : box.Left+offset;
            bool Blank(int offset)
            {
                for(int y=box.Top;y<box.Bottom;y++)
                    if(Pixel(X(offset),y)!=paper) return false;
                return true;
            }
            int start=0;
            while(start<18 && Blank(start)) start++;
            if(start is <3 or >=18) return box;
            int end=start;
            while(end<box.Width-6 && end-start<25 && !Blank(end)) end++;
            if(end-start is <9 or >24 || !Blank(end) || !Blank(end+1) || !Blank(end+2)) return box;
            int left=Math.Min(X(start),X(end-1)), right=left+end-start;
            if(!TryStroke(box,paper,left,right,header,out var mark)) return box;
            var clip=header ? Rectangle.FromLTRB(box.Left,box.Top,left-1,box.Bottom)
                            : Rectangle.FromLTRB(right+1,box.Top,box.Right,box.Bottom);
            marks.Add((clip,mark,header));
            return clip;
        }

        private bool TryStroke(Rectangle box,int paper,int left,int right,bool header,out Rectangle mark)
        {
            mark=Rectangle.Empty;
            int top=box.Bottom,bottom=box.Top;
            int center=header ? (left+right-1)/2 : left+(right-left)*2/5;
            int green=(paper>>8)&255;
            for(int x=left;x<right;x++)
            {
                int first=box.Bottom,last=box.Top,peak=0,peakY=0;
                for(int y=box.Top;y<box.Bottom;y++)
                {
                    int c=Pixel(x,y);
                    if(c==paper) continue;
                    int g=(c>>8)&255;
                    // A status tick must be coloured on both strokes.
                    if(!header && (g<=((c>>16)&255) || g<=(c&255))) return false;
                    int weight=Math.Abs(g-green);
                    if(weight>peak) { peak=weight;peakY=y; }
                    first=Math.Min(first,y);
                    last=y;
                }
                if(last-first>5 || peak==0) return false;
                top=Math.Min(top,first);
                bottom=Math.Max(bottom,last+1);
                if(x==left || x==right-1) continue;
                int target=(box.Top+box.Bottom)/2+(right-left)/4-Math.Abs(x-center);
                if(peak<25 || Math.Abs(peakY-target)>2) return false;
            }
            int h=bottom-top,w=right-left;
            if(top<=box.Top || bottom>=box.Bottom || Math.Abs(top+bottom-box.Top-box.Bottom)>4 ||
                (header ? Math.Abs(h*2-w)>4 : h*2<w+2 || h>w)) return false;
            mark=Rectangle.FromLTRB(left,top,right,bottom);
            return true;
        }

        public bool Bind(TextLineRegion[] lines,TextRecognitionResult result,HashSet<RectangleF>? labels=null)
        {
            if(marks.Count(m=>m.Header)>1) return false;
            var ticks=marks.Where(m=>!m.Header).ToArray();
            if(ticks.Length>0 && (ticks.Length<3 || ticks.Any(t=>t.Mark.Left!=ticks[0].Mark.Left ||
                t.Mark.Size!=ticks[0].Mark.Size))) return false;
            foreach(var (clip,mark,header) in marks)
            {
                var label=lines.FirstOrDefault(l=>l.RecognitionClipBounds==clip);
                if(label==null || !label.ExcludedGraphicBounds.IsEmpty) return false;
                if(header && (label.Bounds.Right>mark.Left-6 ||
                    result.Lines.Any(l=>l.Bounds.IntersectsWith(mark)))) return false;
                if(!header && result.Lines.SelectMany(l=>l.Words).Any(w=>w.Bounds.IntersectsWith(mark) &&
                    (w.Text.Length!=1 || !Rectangle.Inflate(mark,2,2).Contains(Rectangle.Round(w.Bounds))))) return false;
                label.ExcludedGraphicBounds=mark;
            }
            // A short parenthesized unit can be classified as the following
            // heading's icon. Require the entire verified heading, the exact
            // final word rectangle and the independent native word at that
            // position. Only release a mark from an adjacent heading.
            if(labels!=null && marks.Any(m=>m.Header))
            {
                int top=marks.First(m=>m.Header).Clip.Top;
                foreach(var heading in lines.Where(l=>l.RecognitionClipBounds.Top==top && l.Words.Count>=2))
                {
                    var unit=heading.Words[^1];
                    if(unit.Text.Length is <3 or >8 || unit.Text[0]!='(' || unit.Text[^1]!=')' ||
                        !unit.Text[1..^1].All(char.IsLetter) || unit.Bounds.Right!=heading.Bounds.Right) continue;
                    var next=lines.FirstOrDefault(l=>l.RecognitionClipBounds.Top==top &&
                        l.RecognitionClipBounds.Left>=heading.RecognitionClipBounds.Right);
                    if(next==null || !result.Lines.Any(l=>l.ExcludedGraphicBounds==unit.Bounds &&
                        l.Bounds.IntersectsWith(next.Bounds))) continue;
                    if(result.Lines.Any(l=>l.Text==heading.Text && l.Words.Count==heading.Words.Count &&
                        l.Words[^1].Text==unit.Text && Math.Abs(l.Words[^1].Bounds.Left-unit.Bounds.Left)<=1 &&
                        Math.Abs(l.Words[^1].Bounds.Top-unit.Bounds.Top)<=1 &&
                        Math.Abs(l.Words[^1].Bounds.Right-unit.Bounds.Right)<=1 &&
                        Math.Abs(l.Words[^1].Bounds.Bottom-unit.Bounds.Bottom)<=1)) labels.Add(unit.Bounds);
                }
            }
            return true;
        }

        public void Protect(TextRecognitionResult result)
        {
            foreach(var item in marks)
                if(!result.ProtectedGraphics.Contains(item.Mark)) result.ProtectedGraphics.Add(item.Mark);
        }
    }
}
