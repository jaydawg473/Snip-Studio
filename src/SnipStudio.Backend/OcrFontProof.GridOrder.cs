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
    // When native OCR returns columns, look for physical horizontal rules.
    // Unlike density heuristics this also works for a rarely populated column
    // and for consistently spaced, high-DPI rows using different typefaces.
    private static bool TryReadAlignedRows(TextRecognitionResult result, Bitmap source, byte[] pixels,
        CancellationToken token)
    {
        int w=source.Width,h=source.Height;
        if(w<300 || h<100 || result.Lines.Count<14 || result.DetectedGrid!=null ||
            result.ProtectedGraphics.Count!=0 ||
            result.Lines.Any(l=>l.Words.Count==0 || !l.ExcludedGraphicBounds.IsEmpty ||
                !l.RecognitionClipBounds.IsEmpty || l.Text.Length is 0 or >100) ||
            !result.Lines.Zip(result.Lines.Skip(1)).Any(p=>p.First.Bounds.Top>p.Second.Bounds.Bottom)) return false;
        int Pixel(int x,int y)=>BitConverter.ToInt32(pixels,4*(y*w+x));
        var ys=new List<int>{-1};
        for(int y=1;y<h-1;y++)
        {
            int ink=Pixel(1,y);
            if(ink==Pixel(1,y-1) || ink==Pixel(1,y+1) || ink!=Pixel(w-2,y)) continue;
            int x=2;
            while(x<w-1 && Pixel(x,y)==ink) x++;
            if(x==w-1) ys.Add(y);
        }
        if(ys.Count is <5 or >45 || ys[^1]!=h-2) return false;
        int pitch=ys[2]-ys[1];
        if(pitch is <18 or >96 || Math.Abs(ys[1]+1-pitch)>pitch/3 ||
            ys.Skip(2).Where((edge,i)=>Math.Abs(edge-ys[i+1]-pitch)>1).Any()) return false;
        var header=result.Lines.Where(l=>l.Bounds.Bottom<ys[1]).OrderBy(l=>l.Bounds.Left).ToArray();
        int columns=header.Length;
        if(columns is <3 or >12 || columns*(ys.Count-1)>180 ||
            header.Any(l=>!l.Text.Any(char.IsLetter)) ||
            header.Zip(header.Skip(1)).Any(p=>p.First.Bounds.Right+6>p.Second.Bounds.Left)) return false;

        // Detect real continuous dividers first. Without them, require
        // repeated left edges and a gutter before every heading.
        var xs=new List<int>();
        int rule=Pixel(1,ys[1]);
        for(int x=1;x<w-1;x++)
        {
            if(Pixel(x,1)!=rule || Pixel(x,h-3)!=rule) continue;
            int y=2;
            while(y<h-2 && Pixel(x,y)==rule) y++;
            if(y==h-2) xs.Add(x);
        }
        bool ruled=xs.Count!=0;
        if(ruled)
        {
            if(xs.Count!=columns || xs[^1]!=w-2) return false;
            xs.Insert(0,0);
            ys[0]=0;
        }
        else
        {
            xs.Add(-1);
            foreach(var heading in header.Skip(1)) xs.Add((int)heading.Bounds.Left-Math.Max(6,pitch/6));
            xs.Add(w);
        }
        if(xs.Zip(xs.Skip(1),(a,b)=>b-a).Any(n=>n is <24 or >640)) return false;
        var grid=new OcrGridRecovery.Grid(xs.ToArray(),ys.ToArray());
        var cells=new List<(int Row,int Column,Strip Strip,bool Missing)>();
        var used=new HashSet<TextLineRegion>();
        for(int row=0;row<ys.Count-1;row++)
        for(int column=0;column<columns;column++)
        {
            token.ThrowIfCancellationRequested();
            Rectangle box=grid.Cell(column,row);
            var native=result.Lines.Where(l=>l.Bounds.IntersectsWith(box)).Take(2).ToArray();
            if(native.Length>1 || native.Length==1 && (!used.Add(native[0]) ||
                !((RectangleF)box).Contains(native[0].Bounds) ||
                !ruled && Math.Abs(native[0].Bounds.Left-header[column].Bounds.Left)>5)) return false;
            // A focused cell can have a second rectangular outline.
            // Trim only complete, solid rings and preserve them in the source.
            if(ruled)
            {
                for(int ring=0;ring<3;ring++)
                {
                    int edge=Pixel(box.Left,box.Top);
                    if(edge==Pixel(box.Left+4,box.Top+4) ||
                        !Enumerable.Range(box.Left,box.Width).All(x=>
                            Pixel(x,box.Top)==edge && Pixel(x,box.Bottom-1)==edge) ||
                        !Enumerable.Range(box.Top,box.Height).All(y=>
                            Pixel(box.Left,y)==edge && Pixel(box.Right-1,y)==edge)) break;
                    box.Inflate(-1,-1);
                }
            }
            // Crop finds runs using green. Any other color outside the
            // verified ink may be text that the first read didn't see.
            int paper = Pixel(box.Left, box.Top);
            if ((paper >>> 24) != 255) return false;
            bool ClearOutside(Rectangle ink)
            {
                for (int y = box.Top; y < box.Bottom; y++)
                for (int x = box.Left; x < box.Right + (!ruled && box.Right < w ? 1 : 0); x++)
                    if (!ink.Contains(x, y) && Pixel(x, y) != paper) return false;
                return true;
            }
            var line=new TextLineRegion{Text=native.FirstOrDefault()?.Text ?? "",RecognitionClipBounds=box};
            if(Crop(source,line,box) is not { } strip)
            {
                if(row==0 || native.Length!=0 || !ClearOutside(Rectangle.Empty)) return false;
                continue;
            }
            if(strip.Area.Left<2 || strip.W>600 || !ClearOutside(strip.Area) ||
                native.Length==1 && !RectangleF.Inflate(native[0].Bounds,3,3).Contains(strip.Area) ||
                native.Length==0 && (row==0 || strip.W>strip.H*4 ||
                    !ruled && Math.Abs(strip.Area.Left-header[column].Bounds.Left)>5)) return false;
            cells.Add((row,column,strip,native.Length==0));
        }
        if(used.Count!=result.Lines.Count || cells.Count-used.Count>6 ||
            cells.GroupBy(c=>c.Row).Count(g=>g.Count()>=2)!=ys.Count-1) return false;

        using var canvas=new Bitmap(672,64);
        using var g=Graphics.FromImage(canvas);
        g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
        using var format=CreateProofFormat(StringFormatFlags.NoWrap);
        int renders=680;
        bool Matches(Strip s,string text,Font font)
        {
            token.ThrowIfCancellationRequested();
            if(--renders<0 || Math.Abs(g.MeasureString(text,font,2048,format).Width-s.W)>10) return false;
            int pos=Array.IndexOf(s.Ink,s.Pen);
            if(pos<0) return false;
            int fg=Pixel(s.Area.Left+pos%s.W,s.Area.Top+pos/s.W);
            using var brush=new SolidBrush(Color.FromArgb(fg));
            g.Clear(Color.FromArgb(Pixel(s.Area.Left-2,s.Area.Top)));
            g.DrawString(text,font,brush,Pad,Pad,format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            int stride=s.W+32;
            var buffer=TextRecognition.ReadPixels(canvas,new Rectangle(0,0,stride,canvas.Height));
            var ink=Bounds(buffer,stride,0,stride,s.Paper);
            if(ink.Size!=s.Area.Size || ink.Right==stride || ink.Bottom==canvas.Height) return false;
            for(int y=0;y<s.H;y++)
            for(int x=0;x<s.W;x++)
                if(BitConverter.ToInt32(buffer,4*((ink.Top+y)*stride+ink.Left+x))!=
                    Pixel(s.Area.Left+x,s.Area.Top+y)) return false;
            return true;
        }
        var faces=new List<(string Family,FontStyle Style,int Size)>();
        var budget=new WorkBudget();
        foreach(var group in cells.GroupBy(c=>c.Row==0 ? -1 : c.Column))
        {
            var seeds=group.Where(c=>!c.Missing).Select(c=>c.Strip).OrderByDescending(s=>s.W).ToArray();
            if(seeds.Length<2) return false;
            double estimate=seeds.Average(s=>s.H)*1.35;
            var styles=group.Key<0 ? new[]{FontStyle.Bold,FontStyle.Regular} : new[]{FontStyle.Regular};
            var choices=from size in Enumerable.Range(10,27).OrderBy(n=>Math.Abs(n-estimate)).Take(16)
                        from style in styles
                        from family in new[]{"Segoe UI","Calibri","Segoe UI Semibold","Consolas","Tahoma","Arial"}
                        select (Family:family,Style:style,Size:size);
            bool complete=false;
            foreach(var face in faces.Concat(choices).Distinct())
            {
                if(renders<=0) return false;
                using var font=new Font(face.Family,face.Size,face.Style,GraphicsUnit.Pixel);
                if(!seeds.All(s=>Matches(s,s.Row.Text,font))) continue;
                var verified=new List<(Strip S,string Value,List<TextWordRegion> Words)>();
                foreach(var cell in group)
                {
                    var s=cell.Strip;
                    string? value=s.Row.Text;
                    if(cell.Missing)
                    {
                        if(face.Size>31 || !seeds.Any(peer=>peer.Row.Text.Length<=5 &&
                            peer.Row.Text.All(char.IsAsciiLetterOrDigit))) break;
                        using var pen=new SolidBrush(Gray(s.Pen));
                        var atlas=MakeAtlas(font,g.TextRenderingHint,s.Paper,pen,format);
                        value=Decode(s,atlas,t=>t.Length<=5 && t.All(char.IsAsciiLetterOrDigit) &&
                            Matches(s,t,font),budget,token);
                    }
                    if(value==null || budget.Exhausted || renders<0 ||
                        Words(s,value,font,g,format) is not {Count:>0} words) break;
                    verified.Add((s,value,words));
                }
                if(verified.Count!=group.Count()) continue;
                foreach(var (s,value,words) in verified)
                {
                    s.Row.Text=value;
                    s.Row.Bounds=s.Area;
                    s.Row.Words.AddRange(words);
                }
                faces.Add(face);
                complete=true;
                break;
            }
            if(!complete) return false;
        }
        token.ThrowIfCancellationRequested();
        result.Lines.Clear();
        result.Lines.AddRange(cells.Select(c=>c.Strip.Row));
        result.DetectedGrid=grid;
        result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
        return true;
    }
}
