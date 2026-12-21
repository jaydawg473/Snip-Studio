#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Tinted rows in a log can have a one-pixel blended edge. Separate
    // the surrounding controls and verify every character on the body grid.
    private static bool TryInsetLog(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        int w=image.Width, h=image.Height;
        if (result.Lines.Count<10 || result.Lines.Count(l=>l.Text.Contains(':'))<4) return false;
        var pixels=WinUI.Backend.OcrMonospace.Green(image);
        byte At(int x,int y)=>pixels[y*w+x];
        int top=0, bottom=h;
        for (int y=1;y<h;y++)
        {
            if (At(w-1,y)==At(w-1,y-1)) continue;
            if (y>=16 && y<=Math.Min(120,h/4)) top=y;
            if (y>=h-Math.Min(72,h/6) && h-y>=16) bottom=y;
        }
        if (top==0 || bottom==h || bottom-top<100 || At(w-1,bottom)!=At(w-1,h-1)) return false;
        var captions=result.Lines.Where(l=>l.Bounds.Bottom<=top).OrderBy(l=>l.Bounds.Left).ToList();
        var footer=result.Lines.Where(l=>l.Bounds.Top>=bottom).OrderBy(l=>l.Bounds.Left).ToArray();
        if (captions.Count is <1 or >6 || footer.Length is <2 or >6 ||
            captions.Any(l=>Math.Abs(l.Bounds.Top-captions[0].Bounds.Top)>l.Bounds.Height*.6) ||
            result.Lines.Any(l=>l.Bounds.Top<top && l.Bounds.Bottom>top ||
                l.Bounds.Top<bottom && l.Bounds.Bottom>bottom)) return false;
        var body=new TextRecognitionResult { Available=true };
        body.Lines.AddRange(result.Lines.Where(l=>l.Bounds.Top>=top && l.Bounds.Bottom<=bottom));
        var runs=new List<Strip>();
        int start=-1, end=-1;
        for (int y=top;y<bottom+3;y++)
        {
            token.ThrowIfCancellationRequested();
            if (y<bottom)
            {
                byte paper=At(w-1,y);
                if (At(1,y)!=paper || At(2,y)!=paper) return false;
                for (int x=3;x<w-1;x++)
                {
                    if (At(x,y)==paper) continue;
                    if (start<0) start=y;
                    end=y;
                    break;
                }
            }
            if (start<0 || y-end<3) continue;
            // A selection fill may start or end a scanline earlier in
            // the inset than in the margin. Require one solid span
            // covering almost the full width and matching an adjacent row.
            if (start==end && start>top && start+1<bottom)
            {
                int x=1;
                byte margin=At(w-1,start), fill=At(w/2,start);
                while (x<w && At(x,start)==margin) x++;
                int first=x;
                while (x<w && At(x,start)==fill) x++;
                if (fill!=margin && x-first>=w*.9 &&
                    (fill==At(w-1,start+1) || fill==At(w-1,start-1)))
                {
                    while (x<w && At(x,start)==margin) x++;
                    if (x==w) { start=-1; continue; }
                }
            }
            if (end-start is <5 or >27 || start==top || end>=bottom-1 || runs.Count>=60 ||
                Crop(image,new TextLineRegion(),Rectangle.FromLTRB(1,start-1,w,end+2)) is not { } strip ||
                strip.Area.Top!=start || strip.Area.Bottom!=end+1 || strip.Area.Left<4 ||
                strip.Ink.Distinct().Take(9).Count()>8) return false;
            runs.Add(strip);
            start=-1;
        }
        if (runs.Count<5 || runs.Select(s=>s.Paper).Distinct().Count()>3 ||
            runs.Max(s=>s.Area.Left)-runs.Min(s=>s.Area.Left)>3) return false;
        using var format=StringFormat.GenericTypographic;
        format.FormatFlags|=StringFormatFlags.MeasureTrailingSpaces;
        var raster=new MonoRaster(w+64);
        var decoded=ScaledEditor(runs,format,raster,token,panelBody:body)
            ?? ScaledEditor(runs,format,raster,token,panelBody:body,fractionalSizes:true);
        if (decoded==null || decoded.Count!=runs.Count) return false;
        var lines=decoded.OrderBy(l=>l.Bounds.Top).ToList();
        // A repetitive status word can be tagged as a small icon. Only
        // reclaim marks contained by the same pixel-verified word in at
        // least three rows, with independent native support.
        var marks=new HashSet<RectangleF>();
        foreach (var mark in result.ProtectedGraphics)
        {
            if (mark.Bottom<=top) continue;
            if (mark.Top<top || mark.Bottom>bottom) return false;
            var word=lines.SelectMany(l=>l.Words).FirstOrDefault(word=>
                RectangleF.Inflate(word.Bounds,2,2).Contains(mark));
            if (word==null || word.Text.Length<3 ||
                lines.Count(l=>l.Words.Any(v=>v.Text==word.Text && Math.Abs(v.Bounds.Left-word.Bounds.Left)<2))<3 ||
                !body.Lines.Any(l=>l.Bounds.IntersectsWith(mark) && l.Text==word.Text)) return false;
            marks.Add(mark);
        }
        body.ProtectedGraphics.AddRange(marks);
        if (!CoversOriginal(body,lines,numericCells:marks)) return false;
        var labels=new List<Strip>();
        for (int i=0;i<footer.Length;i++)
        {
            int left=i==0 ? 2 : (int)((footer[i-1].Bounds.Right+footer[i].Bounds.Left)/2);
            int right=i+1==footer.Length ? w : (int)((footer[i].Bounds.Right+footer[i+1].Bounds.Left)/2);
            if (right-left<8 || right>w || left<1 || bottom+2>=h ||
                Crop(image,new TextLineRegion { Text=footer[i].Text },
                    Rectangle.FromLTRB(left,bottom+1,right,h)) is not { } label ||
                !label.Area.IntersectsWith(Rectangle.Ceiling(footer[i].Bounds))) return false;
            label.Row.Bounds=label.Area;
            labels.Add(label);
        }
        using var canvas=new Bitmap(w+64,Cell);
        using var g=Graphics.FromImage(canvas);
        var cells=labels.ToArray();
        if (!ReadProportionalCells(cells,cells,canvas,g,format,new WorkBudget(),token) ||
            cells.Any(s=>s.Row.Words.Count==0)) return false;
        token.ThrowIfCancellationRequested();
        result.Lines.Clear();
        result.Lines.AddRange(captions);
        result.Lines.AddRange(lines);
        result.Lines.AddRange(cells.Select(s=>s.Row));
        result.ProtectedGraphics.RemoveAll(marks.Contains);
        result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
        result.IsCodeLayout=false;
        return true;
    }
}
