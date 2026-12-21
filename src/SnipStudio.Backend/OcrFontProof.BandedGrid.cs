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
    internal static bool TryVerifyPanel(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.Lines.Count is < 3 or > 160) return false;
        try
        {
            if (TryReadBandedGrid(result, source, token)) return true;
            return TryReadMonoRows(result, source, token);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            System.Runtime.InteropServices.ExternalException)
        {
            return false;
        }
    }

    // A list can have alternating backgrounds but dividers only in the
    // heading. Confirm the full grid before using a divider below it.
    private static bool TryReadBandedGrid(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        int width=source.Width, height=source.Height;
        if (width<220 || height<80 || width>2800 || height>1800 || result.Lines.Count<10 ||
            result.IsCodeLayout || Math.Abs(result.TextAngle ?? 0)>1 ||
            result.ProtectedGraphics.Count>0 || result.Lines.Any(l=>l.Words.Any(w=>w.Footprint!=null))) return false;
        var pixels=TextRecognition.ReadPixels(source);
        byte Shade(int x,int y) => pixels[(y*width+x)*4+1];
        int[] counts=new int[256];
        var bands=new List<(int Top,int Bottom,int Color)>();
        for(int y=0;y<height;y++)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(counts);
            int color=0;
            for(int x=0;x<width;x++)
            {
                byte v=Shade(x,y);
                if (++counts[v]>counts[color]) color=v;
            }
            if(counts[color]<width/2) return false;
            if(bands.Count>0 && bands[^1].Color==color) bands[^1]=(bands[^1].Top,y+1,color);
            else bands.Add((y,y+1,color));
        }
        bands.RemoveAll(b=>b.Bottom-b.Top<4);
        if(bands.Count is <4 or >64 || bands[0].Top>4 || height-bands[^1].Bottom>4) return false;
        var head=bands[0];
        int pitch=bands[1].Bottom-bands[1].Top;
        if(pitch is <16 or >64 || bands.Any(b=>Math.Abs(b.Bottom-b.Top-pitch)>3)) return false;
        var edges=new List<int>{-1};
        for(int x=0;x<width;x++)
        {
            byte color=Shade(x,head.Top+1);
            if(color==head.Color || Shade(x,head.Bottom-2)!=color) continue;
            if(!Enumerable.Range(head.Top+1,head.Bottom-head.Top-2).All(y=>Shade(x,y)==color)) continue;
            if(x==edges[^1]+1) edges[^1]=x;
            else edges.Add(x);
        }
        if(width-edges[^1]>4) edges.Add(width);
        if(edges.Count is <4 or >17 || (edges.Count-1)*bands.Count>240 ||
            edges.Zip(edges.Skip(1),(x,y)=>y-x).Any(size=>size is <24 or >900)) return false;
        var grid=new OcrGridRecovery.Grid(edges.ToArray(),bands.Select(b=>b.Top-1).Append(height).ToArray());
        var cells=new List<Strip>();
        for(int row=0;row<bands.Count;row++)
        for(int col=0;col<edges.Count-1;col++)
        {
            token.ThrowIfCancellationRequested();
            var b=bands[row];
            int left=edges[col]+1, right=edges[col+1];
            while(left<right && Shade(left,b.Top+1)!=b.Color) left++;
            while(right>left && Shade(right-1,b.Top+1)!=b.Color) right--;
            if(left>edges[col]+4 || right<edges[col+1]-3) return false;
            var box=Rectangle.FromLTRB(left,b.Top+1,right,b.Bottom-1);
            var existing=result.Lines.Where(l=>box.IntersectsWith(Rectangle.Round(l.Bounds)))
                .OrderBy(l=>l.Bounds.Left).Select(l=>l.Text);
            var line=new TextLineRegion { Text=string.Join(" ",existing),RecognitionClipBounds=box };
            if(Crop(source,line,box) is { } strip) cells.Add(strip);
            else
            {
                if(row==0) return false;
                int first = 4*(box.Top*width+left);
                for(int y=box.Top;y<box.Bottom;y++)
                for(int x=left;x<right;x++)
                {
                    int i = 4*(y*width+x);
                    if(pixels[i+3]!=255 || pixels[i]!=pixels[first] || pixels[i+1]!=b.Color ||
                        pixels[i+2]!=pixels[first+2]) return false;
                }
            }
        }
        if(cells.Count<bands.Count*2) return false;
        using var canvas=new Bitmap(928,Cell);
        using var g=Graphics.FromImage(canvas);
        using var fmt=StringFormat.GenericTypographic;
        fmt.FormatFlags|=StringFormatFlags.MeasureTrailingSpaces;
        var budget=new WorkBudget();
        foreach(var group in cells.GroupBy(c=>c.Area.Top<head.Bottom))
        {
            var samples=group.Where(c=>c.Row.Text.Length>=3).Take(5).ToArray();
            if(samples.Length==0) return false;
            using var face=IdentifyBandedFont(samples,canvas,g,token);
            if(face==null) return false;
            var maps=new Dictionary<(byte,byte),Atlas>();
            int Pair(char a,char b) => CellWidth(g,string.Concat(a,b),face)-
                CellWidth(g,a.ToString(),face)-CellWidth(g,b.ToString(),face);
            foreach(var cell in group)
            {
                token.ThrowIfCancellationRequested();
                foreach(var s in Tones(cell,TextRenderingHint.ClearTypeGridFit))
                {
                    bool Matches(string text) => CellMatches(s,text,face,canvas,g);
                    string? text=s.Row.Text;
                    if(text.Length==0 || !Matches(text))
                    {
                        if(!maps.TryGetValue((s.Paper,s.Pen),out var atlas))
                        {
                            if(maps.Count>=20) return false;
                            using var pen=new SolidBrush(Gray(s.Pen));
                            atlas=MakeAtlas(face,TextRenderingHint.SystemDefault,s.Paper,pen,fmt,true);
                            maps.Add((s.Paper,s.Pen),atlas);
                        }
                        text=Decode(s,atlas,value=>Matches(value) &&
                            (!atlas.IdenticalStems || KeepsIdenticalLetters(value,s.Row.Text)),budget,token,Pair);
                    }
                    if(text==null || Words(s,text,face,g,fmt,true) is not {Count:>0} words) continue;
                    s.Row.Text=text;
                    s.Row.Bounds=s.Area;
                    s.Row.Words.AddRange(words);
                    break;
                }
                if(cell.Row.Words.Count==0 || budget.Exhausted) return false;
            }
        }
        var lines=cells.Select(c=>c.Row).ToArray();
        if(!CoversOriginal(result,lines)) return false;
        token.ThrowIfCancellationRequested();
        result.Lines.Clear();
        result.Lines.AddRange(lines);
        result.DetectedGrid=grid;
        result.Text=string.Join(Environment.NewLine,lines.Select(l=>l.Text));
        return true;
    }

    private static Font? IdentifyBandedFont(Strip[] samples, Bitmap canvas, Graphics g, CancellationToken token)
    {
        double size=samples.Average(s=>s.H)*1.24;
        foreach(int px in Enumerable.Range(10,19).OrderBy(n=>Math.Abs(n-size)))
        foreach(var name in new[]{"Segoe UI","Arial","Calibri","Consolas","Tahoma"})
        foreach(var style in new[]{FontStyle.Regular,FontStyle.Bold})
        {
            token.ThrowIfCancellationRequested();
            using var face=new Font(name,px,style,GraphicsUnit.Pixel);
            foreach(var item in samples)
            {
                if(Math.Abs(CellWidth(g,item.Row.Text,face)-item.W)>6) continue;
                foreach(var s in Tones(item,TextRenderingHint.ClearTypeGridFit))
                    if(CellMatches(s,s.Row.Text,face,canvas,g)) return (Font)face.Clone();
            }
        }
        return null;
    }
}
