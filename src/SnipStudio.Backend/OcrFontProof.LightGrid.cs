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
    // Light DataGridView separators may be too pale for the general OCR
    // grid detector. Only replace a complete, flat, single-font table when
    // every nonempty cell renders back to the observed glyphs.
    private static bool TryReadLightGrid(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        int width = source.Width, height = source.Height;
        if (result.DetectedGrid != null || result.ProtectedGraphics.Count != 0 ||
            result.Lines.Count < 12 || width < 240 || height < 90 || (long)width*height > 1500000 ||
            result.Lines.Any(l => !l.ExcludedGraphicBounds.IsEmpty || !l.RecognitionClipBounds.IsEmpty ||
                l.Words.Any(w => w.Footprint != null))) return false;

        var bytes = TextRecognition.ReadPixels(source);
        var vertical = new int[width];
        var horizontal = new int[height];
        int lightRules = 0;
        for (int y=0; y<height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x=0; x<width; x++)
            {
                int i = (y*width+x)*4;
                if (bytes[i+3] != 255) return false;
                int green = bytes[i+1];
                if (green > 222 || Math.Abs(bytes[i]-green)>18 || Math.Abs(bytes[i+2]-green)>18) continue;
                vertical[x]++;
                horizontal[y]++;
                if (green >= 170) lightRules++;
            }
        }
        if (lightRules < 2*(width+height)) return false;

        static int[] Borders(int[] coverage, int length)
        {
            var edges = new List<int> { -1 };
            for (int i=0; i<coverage.Length; i++)
            {
                if (coverage[i]*5 < length*4) continue;
                if (i == edges[^1]+1) edges[^1] = i;
                else edges.Add(i);
            }
            if (coverage.Length-edges[^1] > 1) edges.Add(coverage.Length);
            return edges.ToArray();
        }

        var xs = Borders(vertical,height);
        var ys = Borders(horizontal,width);
        if (xs.Length is < 4 or > 17 || ys.Length is < 5 or > 65 ||
            (xs.Length-1)*(ys.Length-1) > 256 ||
            xs.Zip(xs.Skip(1),(a,b) => b-a).Any(n => n is < 20 or > 768) ||
            ys.Zip(ys.Skip(1),(a,b) => b-a).Any(n => n is < 13 or > 48)) return false;
        var grid = new OcrGridRecovery.Grid(xs,ys);
        var strips = new List<Strip>();
        for (int row=0; row<ys.Length-1; row++)
        for (int col=0; col<xs.Length-1; col++)
        {
            token.ThrowIfCancellationRequested();
            var box = grid.Cell(col,row);
            // Native header bevels can extend the frame by a pixel. Trim
            // only a continuous top-left edge with a brighter inner face.
            if (row == 0 && col == 0 && box.Left <= 2)
            {
                int corner = (box.Top*width+box.Left)*4+1;
                int shade = bytes[corner];
                if (shade < bytes[corner+4*width+4] && shade == bytes[corner+4] &&
                    Enumerable.Range(1,box.Height-1).All(dy => bytes[corner+dy*width*4] == shade))
                    box = Rectangle.FromLTRB(box.Left+1,box.Top,box.Right,box.Bottom);
            }
            var hint = result.Lines.FirstOrDefault(l => ((RectangleF)box).Contains(l.Bounds));
            var line = new TextLineRegion { Text = hint?.Text ?? "", RecognitionClipBounds = box };
            if (Crop(source,line,box) is { } strip) strips.Add(strip);
            else
            {
                // No interpreted blank if there is a clipped mark, a graphic
                // or any other unexplained ink inside this cell.
                int first = 4*(box.Top*width+box.Left);
                for (int y=box.Top; y<box.Bottom; y++)
                for (int x=box.Left; x<box.Right; x++)
                {
                    int offset=4*(y*width+x);
                    if (bytes[first]!=bytes[offset] || bytes[first+1]!=bytes[offset+1] ||
                        bytes[first+2]!=bytes[offset+2]) return false;
                }
            }
        }
        if (strips.Count < result.Lines.Count || strips.Count < (xs.Length-1)*(ys.Length-1)/2 ||
            result.Lines.Any(l => !strips.Any(s => l.Bounds.IntersectsWith(s.Area)))) return false;
        using var canvas = new Bitmap(832,Cell);
        using var g = Graphics.FromImage(canvas);
        using var fmt = (StringFormat)StringFormat.GenericTypographic.Clone();
        fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var face = strips.Where(s => s.Row.Text.Length >= 4).Take(3)
            .Select(s => FindCellFont(s,canvas,g,token)).FirstOrDefault(f => f != null);
        if (face == null) return false;
        var budget = new WorkBudget();
        var atlases = new Dictionary<(byte,byte),Atlas>();
        int Pair(char a,char b) => CellWidth(g,string.Concat(a,b),face) -
            CellWidth(g,a.ToString(),face) - CellWidth(g,b.ToString(),face);
        foreach (var strip in strips)
        {
            token.ThrowIfCancellationRequested();
            var line = strip.Row;
            bool Matches(string value) => CellMatches(strip,value,face,canvas,g);
            if (line.Text.Length == 0 || !Matches(line.Text))
            {
                if (!atlases.TryGetValue((strip.Paper,strip.Pen),out var atlas))
                {
                    if (atlases.Count >= 8) return false;
                    using var pen = new SolidBrush(Gray(strip.Pen));
                    atlas = MakeAtlas(face,TextRenderingHint.SystemDefault,strip.Paper,pen,fmt,true);
                    atlases.Add((strip.Paper,strip.Pen),atlas);
                }
                var value = Decode(strip,atlas,t => Matches(t) &&
                    (!atlas.IdenticalStems || KeepsIdenticalLetters(t,line.Text)),budget,token,Pair);
                if (value == null || budget.Exhausted) return false;
                line.Text = value;
            }
            if (strip.Area.Left < 2 || !VerifyCellColors(source,strip,line.Text,face,canvas,g) ||
                Words(strip,line.Text,face,g,fmt,true) is not { Count: > 0 } words) return false;
            line.Bounds = strip.Area;
            line.Words.AddRange(words);
        }
        token.ThrowIfCancellationRequested();
        result.Lines.Clear();
        result.Lines.AddRange(strips.Select(s => s.Row));
        result.DetectedGrid = grid;
        result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
        return true;
    }
}
