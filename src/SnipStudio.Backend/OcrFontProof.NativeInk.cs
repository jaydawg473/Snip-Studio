#nullable enable
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A green-channel match locates the typeface cheaply, but can miss
    // saturated ink. Before changing text, verify the full row including
    // ClearType edges, all spaces and the original left and right margins.
    private static bool VerifyNativeInk(Bitmap source, Strip s, string text, Font font,
        Bitmap canvas, Graphics g, RectangleF limits, Color? pen = null, bool header = false,
        StringFormat? format = null, int sharedInitial = 0)
        => PrepareNativeInk(source, s, canvas, limits, pen) is { } prepared &&
            VerifyPreparedInk(prepared, text, font, g, header, format, sharedInitial);

    // Only the source is invariant across spelling, font and layout attempts.
    // Keep the crop local to its strip and the canvas whose width was checked.
    private readonly record struct NativeInkSource(Strip Run, Bitmap Canvas, Rectangle Box,
        byte[] Pixels, Color Background, Color Pen, byte[] Rendered);

    private static NativeInkSource? PrepareNativeInk(Bitmap source, Strip s, Bitmap canvas,
        RectangleF limits, Color? pen = null)
    {
        var box = Rectangle.Round(limits);
        if (box != limits || !new Rectangle(Point.Empty,source.Size).Contains(box) ||
            box.Width is < 1 or > 1280 || box.Height is < 1 or > 90 || !box.Contains(s.Area) ||
            s.Area.Left <= box.Left || s.W + 2*Pad >= canvas.Width) return null;
        byte[] row = TextRecognition.ReadPixels(source,box);
        int paper = BitConverter.ToInt32(row,4*((s.Area.Y-box.Y)*box.Width));
        var bg = Color.FromArgb(paper);
        if (bg.A != 255 || bg.G != s.Paper) return null;
        int red = bg.R, blue = bg.B;
        for (int i = 0; i < row.Length; i += 4)
        {
            if (row[i+3] != 255) return null;
            if (Math.Abs(row[i]-bg.B) > Math.Abs(blue-bg.B)) blue = row[i];
            if (Math.Abs(row[i+2]-bg.R) > Math.Abs(red-bg.R)) red = row[i+2];
        }
        var color = pen ?? Color.FromArgb(red,s.Pen,blue);
        // Local to this crop and its graphics context. CopyPixels replaces
        // every byte on each attempt, including after a failed layout.
        int width = Math.Min(canvas.Width, s.W + 2 * Pad + 8);
        return new NativeInkSource(s, canvas, box, row, bg, color, new byte[width * Cell * 4]);
    }

    private static bool VerifyPreparedInk(NativeInkSource prepared, string text, Font font,
        Graphics g, bool header = false, StringFormat? format = null, int sharedInitial = 0)
    {
        var (s, canvas, box, row, bg, color, rendered) = prepared;
        int paper = bg.ToArgb();
        g.Clear(bg);
        if (format!=null)
        {
            using var brush=new SolidBrush(color);
            g.DrawString(text,font,brush,Pad,Pad,format);
            return MatchesRow();
        }
        DrawCell(g,text,font,Pad,color,bg);
        if (MatchesRow()) return true;
        // Windows list headers can constrain the first glyph to the text
        // rectangle. Let GDI apply that clip, then recheck every ARGB pixel.
        if (!header) return false;
        g.Clear(bg);
        TextRenderer.DrawText(g,text,font,new Rectangle(Pad,Pad,canvas.Width-Pad,Cell-Pad),color,bg,CellFlags);
        return MatchesRow();

        bool MatchesRow()
        {
            g.Flush(FlushIntention.Sync);
            int width = Math.Min(canvas.Width,s.W+2*Pad+8);
            TextRecognition.CopyPixels(canvas, new Rectangle(0, 0, width, Cell), rendered);
            var ink = Bounds(rendered,width,0,width,s.Paper);
            // Windows can draw one extra solid pen pixel at the end
            // of a continuous underline. Only remove that terminal
            // pixel, never a glyph, and still compare the whole crop.
            if (format!=null && font.Underline && ink.Width==s.W+1 && ink.Height==s.H)
            {
                for (int y=s.H-1;y>=s.H*2/3;y--)
                {
                    if (s.Ink.AsSpan(y*s.W,s.W).IndexOfAnyExcept(s.Pen)>=0) continue;
                    int end=4*((ink.Top+y)*width+ink.Right-1);
                    if (BitConverter.ToInt32(rendered,end)!=color.ToArgb()) return false;
                    BitConverter.TryWriteBytes(rendered.AsSpan(end,4),paper);
                    ink=Bounds(rendered,width,0,width,s.Paper);
                    break;
                }
            }
            if (ink.Size != s.Area.Size) return false;
            int dx = ink.Left - (s.Area.Left-box.Left), dy = ink.Top - (s.Area.Top-box.Top);
            bool comparedRest=false;
            for (int y=0; !comparedRest && y<box.Height; y++)
            for (int x=0; x<box.Width; x++)
            {
                int u=x+dx, v=y+dy;
                int expected = (uint)u < width && (uint)v < Cell
                    ? BitConverter.ToInt32(rendered,4*(v*width+u)) : paper;
                int index=y*box.Width+x;
                if (BitConverter.ToInt32(row,4*index)==expected) continue;
                if (sharedInitial==0 || !MatchesInitialEdge(row,box,s.Area,sharedInitial,
                    rendered,width,dx,dy,paper,index)) return false;
                comparedRest=true;
                break;
            }
            // Fail also when any part of the rendered glyph falls outside its crop.
            for (int v=0; v<Cell; v++)
            for (int u=0; u<width; u++)
                if (((uint)(u-dx) >= box.Width || (uint)(v-dy) >= box.Height) &&
                    BitConverter.ToInt32(rendered,4*(v*width+u)) != paper) return false;
            return true;
        }
    }

    // One sloped edge can round one coverage level differently across
    // adjacent scanlines. A moved sample changes three consecutive RGB
    // subpixels in a single direction. An unpaired channel, a changed
    // margin or any difference past the witnessed initial vetoes the word.
    private static bool MatchesInitialEdge(byte[] row,Rectangle box,Rectangle area,int sharedInitial,
        byte[] rendered,int width,int dx,int dy,int paper,int start)
    {
        var shades=new System.Collections.Generic.SortedSet<byte>();
        for (int i=0;i<rendered.Length;i+=4)
        {
            for (int ch=0;ch<3;ch++) shades.Add(rendered[i+ch]);
            if (shades.Count>7) return false;
        }
        if (shades.Count!=7 || shades.Min!=0 || shades.Max!=255) return false;
        var levels=System.Linq.Enumerable.ToArray(shades);
        int step=0, count=0, lastY=-1, lastX=-1;
        for (int i=start;i<row.Length/4;i++)
        {
            int x=i%box.Width,y=i/box.Width;
            int u=x+dx,v=y+dy;
            int expected=(uint)u<width && (uint)v<Cell ?
                BitConverter.ToInt32(rendered,4*(v*width+u)) : paper;
            if (BitConverter.ToInt32(row,4*i)==expected) continue;
            if (x+box.Left<=area.Left || x+box.Left>=area.Left+sharedInitial ||
                y+box.Top<=area.Top || y+box.Top>=area.Bottom-1 || (uint)u>=width || (uint)v>=Cell)
                return false;
            for (int ch=2;ch>=0;ch--)
            {
                int a=row[4*i+ch], b=rendered[4*(v*width+u)+ch];
                if (a==b) continue;
                int p=Array.IndexOf(levels,(byte)a), q=Array.IndexOf(levels,(byte)b);
                if (p<0 || q<0 || Math.Abs(p-q)!=1 || count>=9) return false;
                int subpixel=3*x+2-ch;
                if (count==0) step=p-q;
                else if (step!=p-q || (count%3==0 ?
                    y!=lastY+1 || Math.Abs(subpixel-(lastX-2))>3 :
                    y!=lastY || subpixel!=lastX+1)) return false;
                count++;
                lastX=subpixel;
                lastY=y;
            }
        }
        return count is 3 or 6 or 9;
    }
}
