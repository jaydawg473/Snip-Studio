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
    // A themed dialog can use a different text rasterizer for the footer.
    // Locate closed button frames independently of any OCR hint, then require
    // a complete, unambiguous render of the centered monochrome caption.
    private static void RecoverButtonLabels(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.DetectedGrid != null || result.IsCodeLayout || result.Lines.Count is < 2 or > 40 ||
            source.Width is < 64 or > 3200 || source.Height < 48) return;
        int width = source.Width, height = Math.Min(source.Height, 144);
        int offset = source.Height - height;
        var pixels = TextRecognition.ReadPixels(source, new Rectangle(0, offset, width, height));
        byte At(int x, int y) => pixels[4 * (y * width + x) + 1];
        var captions = new List<Strip>();
        for (int y = 0; y <= height - 20; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                byte border = At(x,y);
                if (border > 150) continue;
                int left = x;
                while (x+1 < width && At(x+1,y) == border) x++;
                int right = x;
                if (right-left is < 43 or > 319 || At(left+5,y+4) < border+60) continue;
                int bottom = y;
                while (bottom+1 < height && bottom-y < 72 && At(left,bottom+1) == border &&
                    At(right,bottom+1) == border) bottom++;
                if (bottom-y is < 19 or >= 72 || right-left < (bottom-y)*1.4 ||
                    height-bottom > (bottom-y)*2 ||
                    !Enumerable.Range(left,right-left+1).All(i => At(i,bottom) == border)) continue;
                // Inset past the beveled corners and keep edits inside the frame.
                var box = Rectangle.FromLTRB(left+4,offset+y+4,right-3,offset+bottom-3);
                if (result.Lines.Any(l => l.Bounds.IntersectsWith(box) || l.ExcludedGraphicBounds.IntersectsWith(box)) ||
                    result.ProtectedGraphics.Any(r => r.IntersectsWith(box)) ||
                    captions.Any(s => s.Area.IntersectsWith(box))) continue;
                var row = new TextLineRegion { Text = "", RecognitionClipBounds = box };
                if (Crop(source,row,box) is not { } strip || strip.W < 9 || strip.H < 7 ||
                    strip.Paper - strip.Pen < 90 || strip.Ink.Any(v => v != strip.Paper && v != strip.Pen) ||
                    Math.Abs(strip.Area.Left + strip.Area.Right - box.Left - box.Right) > 8 ||
                    Math.Abs(strip.Area.Top + strip.Area.Bottom - box.Top - box.Bottom) > box.Height/3) continue;
                captions.Add(strip);
                if (captions.Count > 6) return;
            }
        }
        if (captions.Count == 0) return;
        const TextRenderingHint mode = TextRenderingHint.SingleBitPerPixelGridFit;
        using var fmt = (StringFormat)StringFormat.GenericTypographic.Clone();
        fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var standard = StringFormat.GenericDefault;
        using var canvas = new Bitmap(captions.Max(s => s.W)+64,Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = mode;
        var atlases = new Dictionary<(int,byte,byte),Atlas>();
        var budget = new WorkBudget();
        var recovered = new List<TextLineRegion>();
        foreach (var strip in captions)
        {
            using var brush = new SolidBrush(Gray(strip.Pen));
            foreach (int size in Enumerable.Range(10,17).OrderBy(n => Math.Abs(n-strip.H*1.25)))
            {
                token.ThrowIfCancellationRequested();
                if (budget.Exhausted || strip.H < size*.55 || strip.H > size*1.15) continue;
                using var font = new Font("Segoe UI",size,GraphicsUnit.Pixel);
                var key = (size,strip.Paper,strip.Pen);
                if (!atlases.TryGetValue(key,out var atlas))
                {
                    if (atlases.Count >= 24) continue;
                    atlas = MakeAtlas(font,mode,strip.Paper,brush,fmt);
                    atlases.Add(key,atlas);
                }
                bool Matches(string text, StringFormat layout)
                {
                    g.Clear(Gray(strip.Paper));
                    g.DrawString(text,font,brush,Pad,Pad,layout);
                    g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                    var rendered = TextRecognition.ReadPixels(canvas);
                    var area = Bounds(rendered,canvas.Width,0,canvas.Width,strip.Paper);
                    if (area.Size != strip.Area.Size || area.Right >= canvas.Width-1 || area.Bottom >= Cell-1)
                        return false;
                    for (int y = 0; y < strip.H; y++)
                    for (int x = 0; x < strip.W; x++)
                        if (rendered[4*((area.Y+y)*canvas.Width+area.X+x)+1] != strip.Ink[y*strip.W+x])
                            return false;
                    return true;
                }
                // The default layout includes a fractional side bearing that
                // can shift individual letters relative to typographic layout.
                string? value = Decode(strip,atlas,s => Matches(s,fmt) || Matches(s,standard),budget,token);
                if (value == null || budget.Exhausted || value.Count(char.IsLetter) < 2 ||
                    Words(strip,value,font,g,fmt) is not { Count: > 0 } words) continue;
                strip.Row.Text = value;
                strip.Row.Bounds = strip.Area;
                strip.Row.Words.AddRange(words);
                recovered.Add(strip.Row);
                break;
            }
        }
        token.ThrowIfCancellationRequested();
        if (recovered.Count == 0) return;
        result.Lines.AddRange(recovered);
        result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
    }
}
