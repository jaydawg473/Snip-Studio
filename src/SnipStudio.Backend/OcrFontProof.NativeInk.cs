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
        StringFormat? format = null)
    {
        var box = Rectangle.Round(limits);
        if (box != limits || !new Rectangle(Point.Empty,source.Size).Contains(box) ||
            box.Width is < 1 or > 1280 || box.Height is < 1 or > 90 || !box.Contains(s.Area) ||
            s.Area.Left <= box.Left || s.W + 2*Pad >= canvas.Width) return false;
        byte[] row = TextRecognition.ReadPixels(source,box);
        int paper = BitConverter.ToInt32(row,4*((s.Area.Y-box.Y)*box.Width));
        var bg = Color.FromArgb(paper);
        if (bg.A != 255 || bg.G != s.Paper) return false;
        int red = bg.R, blue = bg.B;
        for (int i = 0; i < row.Length; i += 4)
        {
            if (row[i+3] != 255) return false;
            if (Math.Abs(row[i]-bg.B) > Math.Abs(blue-bg.B)) blue = row[i];
            if (Math.Abs(row[i+2]-bg.R) > Math.Abs(red-bg.R)) red = row[i+2];
        }
        var color = pen ?? Color.FromArgb(red,s.Pen,blue);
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
            var rendered = TextRecognition.ReadPixels(canvas,new Rectangle(0,0,width,Cell));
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
            for (int y=0; y<box.Height; y++)
            for (int x=0; x<box.Width; x++)
            {
                int u=x+dx, v=y+dy;
                int expected = (uint)u < width && (uint)v < Cell
                    ? BitConverter.ToInt32(rendered,4*(v*width+u)) : paper;
                if (BitConverter.ToInt32(row,4*(y*box.Width+x)) != expected) return false;
            }
            // Fail also when any part of the rendered glyph falls outside its crop.
            for (int v=0; v<Cell; v++)
            for (int u=0; u<width; u++)
                if (((uint)(u-dx) >= box.Width || (uint)(v-dy) >= box.Height) &&
                    BitConverter.ToInt32(rendered,4*(v*width+u)) != paper) return false;
            return true;
        }
    }
}
