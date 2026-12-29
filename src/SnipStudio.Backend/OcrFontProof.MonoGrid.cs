#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A scroll track beside a ruled grid is not an extra column. Locate
    // the data area from the header background, then require continuous
    // vertical rules and matching horizontal rules across the body.
    private static bool TryReadMonoGrid(TextRecognitionResult result, Bitmap source, byte[] pixels,
        List<(int Top,int Bottom,int Color)> bands, CancellationToken token)
    {
        if (bands.Count<5 || bands.Any(b=>b.Color>=128)) return false;
        int width=source.Width;
        byte Shade(int x,int y) => pixels[4*(y*width+x)+1];
        int ColorAt(int x,int y) => BitConverter.ToInt32(pixels,4*(y*width+x));

        var head=bands[0];
        int left=0,right=width;
        while (left<right && Shade(left,head.Top)!=head.Color) left++;
        while (right>left && Shade(right-1,head.Top)!=head.Color) right--;
        if (left>32 || width-right>32 || right-left<180) return false;
        if (width-right>=5 && !IsGridScrollbar(pixels,width,right,head.Top,bands[^1].Bottom,token)) return false;
        if (left>=5)
            for (int x=0;x<left;x++)
            for (int y=head.Top+1;y<bands[^1].Bottom;y++)
                if (ColorAt(x,y)!=ColorAt(x,head.Top)) return false;
        var edges=new List<int>{left-1};
        for (int x=left;x<right;x++)
        {
            if (Shade(x,head.Top)==head.Color) continue;
            int rule=ColorAt(x,head.Top);
            for (int y=head.Top+1;y<bands[^1].Bottom;y++)
                if (ColorAt(x,y)!=rule) return false;
            if (x-edges[^1]<24) return false;
            edges.Add(x);
        }
        edges.Add(right);
        int columns=edges.Count-1;
        if (columns is <3 or >16 || right-edges[^2]<24 || columns*bands.Count>240) return false;
        int ruled=0;
        for (int i=1;i<bands.Count-1;i++)
        {
            token.ThrowIfCancellationRequested();
            var band=bands[i];
            if (bands[i+1].Top==band.Bottom) continue;
            if (bands[i+1].Top!=band.Bottom+1) return false;
            // Leave room for a narrow vertical selection bar at the edge.
            int rule=ColorAt(edges[1],band.Bottom);
            for (int x=left+4;x<right;x++)
                if (ColorAt(x,band.Bottom)!=rule) return false;
            ruled++;
        }
        if (ruled<bands.Count-3) return false;
        var cells=new List<Strip>();
        var accents=new List<RectangleF>();
        for (int row=0;row<bands.Count;row++)
        {
            token.ThrowIfCancellationRequested();
            var b=bands[row];
            int before=cells.Count;
            for (int col=0;col<columns;col++)
            {
                int x0=edges[col]+1, x1=edges[col+1];
                if (col==0 && row>0 && Shade(x0,b.Top)!=b.Color)
                {
                    int bar=ColorAt(x0,b.Top);
                    int start=x0;
                    while (x0<x1 && ColorAt(x0,b.Top)==bar)
                    {
                        if (x0-start>=4) return false;
                        for (int y=b.Top+1;y<b.Bottom;y++)
                            if (ColorAt(x0,y)!=bar) return false;
                        x0++;
                    }
                    accents.Add(Rectangle.FromLTRB(start,b.Top,x0,b.Bottom));
                }
                if (x1-x0<16 || Shade(x0,b.Top)!=b.Color) return false;
                int paper=ColorAt(x0,b.Top);
                var box=Rectangle.FromLTRB(x0,b.Top,x1,b.Bottom);
                // Verify blank cells and margins in color. Do not silently
                // drop a colored mark which shares the paper's green level.
                bool occupied=false;
                for (int y=b.Top;y<b.Bottom;y++)
                for (int x=x0;x<x1;x++)
                {
                    if (ColorAt(x,y)==paper) continue;
                    if (x==x0 || x==x1-1 || y==b.Top || y==b.Bottom-1) return false;
                    occupied=true;
                }
                if (!occupied)
                {
                    if (row==0) return false;
                    continue;
                }
                var line=new TextLineRegion { RecognitionClipBounds=box };
                if (Crop(source,line,box) is not { } s || s.Paper!=b.Color || s.Pen<=s.Paper) return false;
                cells.Add(s);
            }
            if (cells.Count-before<2) return false;
        }
        using var format=(StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags|=StringFormatFlags.MeasureTrailingSpaces;
        var raster=new MonoRaster(width+64);
        var lines=ReadMonoGridCells(cells,columns,format,raster,token);
        if (lines==null || !CoversOriginal(result,lines)) return false;

        var grid=new OcrGridRecovery.Grid(edges.ToArray(),
            bands.Select(b=>b.Top-1).Append(bands[^1].Bottom).ToArray());
        token.ThrowIfCancellationRequested();
        foreach (var bar in accents)
            if (!result.ProtectedGraphics.Contains(bar)) result.ProtectedGraphics.Add(bar);
        result.Lines.Clear();
        result.Lines.AddRange(lines);
        result.DetectedGrid=grid;
        result.Text=string.Join(Environment.NewLine,lines.Select(l=>l.Text));
        return true;
    }

    private static List<TextLineRegion>? ReadMonoGridCells(List<Strip> cells,int columns,StringFormat format,
        MonoRaster raster,CancellationToken token)
    {
        using var canvas=new Bitmap(96,Cell);
        using var g=Graphics.FromImage(canvas);
        double estimate=cells.Max(s=>s.H)*1.1;
        foreach (int size in Enumerable.Range(12,16).OrderBy(n=>Math.Abs(n-estimate)).Take(4))
        foreach (string family in new[] { "Consolas","Cascadia Mono","Lucida Console" })
        foreach (var style in new[] { FontStyle.Bold,FontStyle.Regular })
        {
            token.ThrowIfCancellationRequested();
            using var heading=new Font(family,size,style,GraphicsUnit.Pixel);
            using var body=new Font(family,size,GraphicsUnit.Pixel);
            if (body.Name!=family || heading.Name!=family) continue;
            float pitch=g.MeasureString("M",body,4096,format).Width;
            var maps=new Dictionary<(byte Paper,byte Pen,FontStyle Style),List<PhaseGlyph>>();
            var output=new List<TextLineRegion>();
            var variations=new List<EdgeShade>();
            var rows=new HashSet<int>();
            for (int i=0;i<cells.Count;i++)
            {
                var cell=cells[i];
                var font=i<columns ? heading : body;
                var key=(cell.Paper,cell.Pen,font.Style);
                if (!maps.TryGetValue(key,out var glyphs))
                {
                    glyphs=PhaseAlphabet(cell,font,format,raster,token);
                    if (glyphs==null) return null;
                    maps.Add(key,glyphs);
                }
                int previous=variations.Count;
                if (PhaseLine(cell,glyphs,pitch,token,i<columns ? null : variations) is not { } decoded) break;
                var line=decoded.Line;
                line.RecognitionClipBounds=cell.Row.RecognitionClipBounds;
                if (variations.Count!=previous) rows.Add((int)line.RecognitionClipBounds.Top);
                output.Add(line);
            }
            if (output.Count!=cells.Count) continue;
            // As in the editor, accept a ClearType edge rounding difference
            // only with independent evidence at multiple subpixel positions
            // on at least three rows. Digits and punctuation stay exact.
            if (variations.Count>0 && (rows.Count<3 ||
                variations.Select(e=>(e.Letter,e.X,e.Y,e.Direction)).Distinct().Count()!=1 ||
                variations.Select(e=>e.Bearing).Distinct().Count()<2)) continue;
            return output;
        }
        return null;
    }
}
