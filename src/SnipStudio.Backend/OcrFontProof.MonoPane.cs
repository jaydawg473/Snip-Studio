#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    private static bool IsTabSymbol(TextLineRegion line, Rectangle mark, bool plus = false)
    {
        if (plus ? line.Text != "+" : line.Text is not ("x" or "X" or "×")) return false;
        var padded = RectangleF.Inflate(mark, 2, 2);
        return line.Words.Count <= 1 && padded.Contains(line.Bounds) &&
            RectangleF.Inflate(line.Bounds, 2, 2).Contains(mark) &&
            line.Words.All(word => word.Text == line.Text && padded.Contains(word.Bounds));
    }

    // Band discovery looks at green. Check the actual RGB backgrounds before
    // accepting a complete read, including rows the native reader omitted.
    private static bool ClearPaneBackground(Bitmap image, int top, List<Strip> runs,
        List<Rectangle>? guides, CancellationToken token)
    {
        int w = image.Width;
        var pixels = TextRecognition.ReadPixels(image, Rectangle.FromLTRB(0, top, w, image.Height));
        for (int y = top; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int start = 4 * (y - top) * w;
            int left = BitConverter.ToInt32(pixels, start);
            int right = BitConverter.ToInt32(pixels, start + 4 * (w - 1));
            if ((left >>> 24) != 255 || (right >>> 24) != 255 || guides == null && left != right) return false;
            var strip = runs.FirstOrDefault(r => r.Area.Top <= y && y < r.Area.Bottom);
            var area = strip?.Area ?? Rectangle.Empty;
            for (int x = 0; x < w; x++)
            {
                if (area.Contains(x, y)) continue;
                int pixel = BitConverter.ToInt32(pixels, start + 4 * x);
                if (pixel == left || pixel == right) continue;
                // ClearType can extend one red or blue subpixel beyond
                // the green bounds, directly beside an actual ink pixel.
                if (guides != null && strip != null && (x == area.Right || x == area.Left - 1))
                {
                    int neighbor = x == area.Right ? x - 1 : x + 1;
                    int fringeMask = x == area.Right ? 0xFF0000 : 0x0000FF;
                    if (pixels[start + 4 * neighbor + 1] != strip.Paper &&
                        ((pixel ^ right) & ~fringeMask) == 0) continue;
                }
                if (guides == null || !guides.Any(r => r.Contains(x, y))) return false;
            }
        }
        return true;
    }

    // Editors may position text after an indent guide independently of
    // the advance of a space in the font. Read each run at its actual
    // origin instead of inventing padding to reach a shared tab stop.
    private static bool TryGuidedPane(TextRecognitionResult result, Bitmap image, byte[] pixels,
        CancellationToken token)
    {
        int w = image.Width, h = image.Height;
        if (w < 220 || h < 120 || result.Lines.Count < 5) return false;
        byte At(int x,int y) => pixels[y*w+x];
        byte header = At(w-1,0);
        int top = 0;
        while (top < Math.Min(h/3,120) && At(w-1,top) == header) top++;
        if (top < 18 || top == Math.Min(h/3,120)) return false;
        byte tab = At(0,top-1);
        if (tab == header || tab != At(0,top)) return false;
        int end = 0;
        while (end < w && At(end,top-1) == tab) end++;
        if (end < 60 || end >= w-20 || result.Lines.Any(l => l.Bounds.Top < top && l.Bounds.Bottom > top))
            return false;
        int start = 0;
        while (start < top/4 && At(0,start) != tab)
        {
            if (pixels.AsSpan(start*w,end).IndexOfAnyExcept(At(0,start)) >= 0) return false;
            start++;
        }
        for (int y = 0; y < top; y++)
            if (pixels.AsSpan(y*w+end,w-end).IndexOfAnyExcept(header) >= 0) return false;

        // Keep the title but exclude the independently drawn close glyph.
        // An 'x' in a filename must not itself be treated as a button.
        bool Blank(int x)
        {
            for (int y = start; y < top; y++) if (At(x,y) != tab) return false;
            return true;
        }
        int right = end;
        while (right > 0 && Blank(right-1)) right--;
        int left = right;
        while (left > 0 && !Blank(left-1)) left--;
        int gap = left;
        while (gap > 0 && Blank(gap-1)) gap--;
        if (gap < 8 || right-left is < 7 or > 26 || left-gap < right-left || right == end ||
            Crop(image,new(),Rectangle.FromLTRB(left-1,start,right+1,top)) is not { } cross ||
            !IsPaneClose(cross)) return false;
        var labels = result.Lines.Where(l => l.Bounds.Bottom <= top).OrderBy(l => l.Bounds.Left).ToArray();
        if (labels.Length is < 1 or > 2 || labels[0].Bounds.Right >= left ||
            labels.Length == 2 && !IsTabSymbol(labels[1], cross.Area)) return false;
        var title = new TextLineRegion { Text = labels[0].Text };
        if (title.Text.Length is < 2 or > 100 ||
            Crop(image,title,Rectangle.FromLTRB(0,start,left,top)) is not { } label ||
            !label.Area.IntersectsWith(Rectangle.Ceiling(labels[0].Bounds))) return false;

        // A short guide can be a single line high, including its leading.
        // Mask only isolated, straight strokes for band discovery. Verify
        // later that no masked pixel was inside a recovered text box.
        var bands = (byte[])pixels.Clone();
        Array.Fill(bands,tab,0,top*w);
        var guides = new List<Rectangle>();
        for (int x = 1; x < w/3; x++)
        {
            token.ThrowIfCancellationRequested();
            for (int y = top; y < h;)
            {
                int first = y++;
                byte color = At(x,first);
                while (y < h && At(x,y) == color) y++;
                if (y-first < 24 || color == At(x-1,first) || Math.Abs(color-At(x-1,first)) > 80) continue;
                int j = first;
                while (j < y && At(x-1,j) == At(x+1,j) && At(x-1,j) != color) j++;
                if (j != y) continue;
                if (guides.Count >= 128) return false;
                guides.Add(new Rectangle(x,first,1,y-first));
                for (j = first; j < y; j++) bands[j*w+x] = At(x-1,j);
            }
        }
        if (guides.Count < 2 || !guides.Any(r => r.Height > (h-top)/2)) return false;
        var behind = new Dictionary<Strip,List<MonoGuide>>();
        var runs = MonoStrips(image,bands,behind,token);
        if (runs == null || runs.Count < 4 || behind.Values.Any(g => g.Count != 0) ||
            runs.Any(s => guides.Any(r => s.Area.IntersectsWith(r))) ||
            !guides.Any(r => runs.Any(s => s.Area.Left > r.Right && s.Area.Top >= r.Top && s.Area.Bottom <= r.Bottom) &&
                runs.Any(s => s.Area.Left <= r.Right))) return false;
        using var fmt = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var canvas = new Bitmap(w+64,Cell);
        using var graphics = Graphics.FromImage(canvas);
        if (!ClearPaneBackground(image, top, runs, guides, token) ||
            PanelWords(label,canvas,graphics,fmt,token) is not { Count: > 0 } words) return false;
        title.Bounds = label.Area;
        title.Words.AddRange(words);
        var body = new TextRecognitionResult();
        body.Lines.AddRange(result.Lines.Where(l => l.Bounds.Top >= top));
        body.ProtectedGraphics.AddRange(result.ProtectedGraphics);
        var read = ScaledEditor(runs,fmt,new MonoRaster(canvas.Width),token,independentCells:true);
        if (read == null || !CoversOriginal(body,read)) return false;
        token.ThrowIfCancellationRequested();
        result.Lines.Clear();
        result.Lines.Add(title);
        result.Lines.AddRange(read);
        if (!result.ProtectedGraphics.Contains(cross.Area)) result.ProtectedGraphics.Add(cross.Area);
        foreach (var guide in guides)
            if (!result.ProtectedGraphics.Contains(guide)) result.ProtectedGraphics.Add(guide);
        result.IsCodeLayout = false;
        result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
        return true;
    }

    private static bool IsPaneClose(Strip s)
    {
        if (Math.Abs(s.W-s.H) > 1) return false;
        for (int y = 0; y < s.H; y++)
        {
            bool falling = false, rising = false;
            for (int x = 0; x < s.W; x++)
            {
                if (s.Ink[y*s.W+x] == s.Paper) continue;
                bool a = Math.Abs(y-x) <= 2, b = Math.Abs(y+x-s.W+1) <= 2;
                if (!a && !b) return false;
                falling |= a;
                rising |= b;
            }
            if (!falling || !rising) return false;
        }
        return true;
    }
}
