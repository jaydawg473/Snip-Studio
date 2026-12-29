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
    // The native provider collapses runs of spaces. A wide, empty interval
    // between two known words only nominates a boundary. Keep all spelling
    // and geometry. Allow slight edge-rendering differences only on ink,
    // never in the paper between words.
    private static void RecoverInternalGaps(TextRecognitionResult result, Bitmap source,
        List<Strip> strips, StringFormat format, CancellationToken token)
    {
        if (result.DetectedGrid != null) return;
        int probes = 0, renders = 0;
        using var sample = new Bitmap(96, Cell);
        using var probe = Graphics.FromImage(sample);
        foreach (var s in strips)
        {
            token.ThrowIfCancellationRequested();
            var line = s.Row;
            var words = line.Words;
            if (words.Count is < 2 or > 24 || s.Area.Left<1 || !line.RecognitionClipBounds.IsEmpty ||
                s.W is < 30 or > 900 || s.H is < 7 or > 24 ||
                words.Any(w => w.Text.Length == 0 || w.Text.Any(char.IsWhiteSpace)) ||
                line.Text != string.Join(" ", words.Select(w => w.Text))) continue;
            int index = 0, split = -1, largest = 0, second = 0;
            for (int i = 1; i < words.Count; i++)
            {
                index += words[i-1].Text.Length + 1;
                var left = words[i-1].Bounds.Right;
                var right = words[i].Bounds.Left;
                int x = (int)((left + right) / 2) - s.Area.Left;
                if (right - left < 4 || x <= 0 || x >= s.W-1) continue;
                bool Empty(int col)
                {
                    for (int y = 0; y < s.H; y++)
                        if (s.Ink[y*s.W+col] != s.Paper) return false;
                    return true;
                }
                int a = x, b = x;
                while (a > 0 && Empty(a-1)) a--;
                while (b < s.W && Empty(b)) b++;
                if (b-a > largest) { second = largest; largest = b-a; split = index; }
                else second = Math.Max(second, b-a);
            }
            if (largest < Math.Max(7, s.H/2) || largest < second+2 || largest > 40) continue;
            var paper = source.GetPixel(s.Area.Left-1, s.Area.Top);
            if (paper.A != 255 || paper.G != s.Paper) continue;
            var pixels = TextRecognition.ReadPixels(source, s.Area);
            int red = paper.R, blue = paper.B;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (Math.Abs(pixels[i]-paper.B) > Math.Abs(blue-paper.B)) blue = pixels[i];
                if (Math.Abs(pixels[i+2]-paper.R) > Math.Abs(red-paper.R)) red = pixels[i+2];
            }
            using var brush = new SolidBrush(Color.FromArgb(red,s.Pen,blue));
            using var canvas = new Bitmap(s.W+64, Cell);
            using var g = Graphics.FromImage(canvas);
            string? chosen = null;
            bool disputed = false;
            foreach (int half in Enumerable.Range(20,33).Where(n => s.H >= n*.27 && s.H <= n*.6))
            foreach (string family in new[] { "Segoe UI", "Calibri", "Arial", "Tahoma" })
            foreach (var style in new[] { FontStyle.Regular, FontStyle.Bold })
            {
                if (disputed) break;
                token.ThrowIfCancellationRequested();
                using var font = new Font(family,half/2f,style,GraphicsUnit.Pixel);
                foreach (var mode in new[] { TextRenderingHint.ClearTypeGridFit,
                             TextRenderingHint.AntiAliasGridFit, TextRenderingHint.SystemDefault })
                {
                    bool gdi = mode == TextRenderingHint.SystemDefault;
                    if (gdi && half%2 != 0) continue;
                    if (++probes > 3600) return;
                    g.TextRenderingHint = probe.TextRenderingHint = mode;
                    var face = new DesktopFace(family,half/2f,style,gdi,false);
                    if (!HasAnchor(s,line.Text,font,face,sample,probe,format)) continue;
                    for (int extra = 0; extra <= 7; extra++)
                    {
                        if (++renders > 320) return;
                        string value = line.Text.Insert(split,new string(' ',extra));
                        g.Clear(paper);
                        if (gdi) DrawCell(g,value,font,Pad,brush.Color,paper);
                        else g.DrawString(value,font,brush,Pad,Pad,format);
                        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                        var bytes = TextRecognition.ReadPixels(canvas);
                        var box = Bounds(bytes,canvas.Width,0,canvas.Width,s.Paper);
                        if (box.Size != s.Area.Size || box.Right >= canvas.Width-1 || box.Bottom >= Cell-1) continue;
                        int differences=0;
                        for(int y=0;y<s.H && differences<=4;y++)
                        {
                            int offset=4*((y+box.Top)*canvas.Width+box.Left);
                            for(int x=0;x<4*s.W;x++)
                            {
                                byte original=pixels[4*y*s.W+x], drawn=bytes[offset+x];
                                int delta=Math.Abs(drawn-original);
                                if(delta==0) continue;
                                int bg=(x%4) switch { 0=>paper.B, 1=>paper.G, 2=>paper.R, _=>255 };
                                // ClearType hinting can redistribute coverage
                                // on a few channels. The ink footprint and
                                // every inter-word boundary must stay exact.
                                if(delta>48 || original==bg || drawn==bg || ++differences>4)
                                {
                                    differences=5;
                                    break;
                                }
                            }
                        }
                        if(differences>4) continue;
                        if (extra == 0 || chosen != null && chosen != value) { disputed = true; break; }
                        chosen = value;
                    }
                    if (disputed) break;
                }
            }
            if (chosen == null || disputed) continue;
            line.Text = chosen;
            result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
        }
    }
}
