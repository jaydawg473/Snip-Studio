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
    // a complete, unambiguous render of the centered caption.
    internal static void RecoverButtonLabels(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.DetectedGrid != null || result.IsCodeLayout || result.Lines.Count is < 2 or > 40 ||
            source.Width is < 64 or > 3200 || source.Height < 48) return;
        token.ThrowIfCancellationRequested();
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
                int left = x;
                while (x+1 < width && At(x+1,y) == border) x++;
                int right = x;
                if (right-left is < 43 or > 319 || Math.Abs(At(left+5,y+4)-border) < 60) continue;
                int bottom = y;
                while (bottom+1 < height && bottom-y < 72 && At(left,bottom+1) == border &&
                    At(right,bottom+1) == border) bottom++;
                if (bottom-y is < 19 or >= 72 || right-left < (bottom-y)*1.4 ||
                    height-bottom > (bottom-y)*2 ||
                    !Enumerable.Range(left,right-left+1).All(i => At(i,bottom) == border)) continue;
                // Inset past the beveled corners and keep edits inside the frame.
                var box = Rectangle.FromLTRB(left+4,offset+y+4,right-3,offset+bottom-3);
                if (result.Lines.Any(l => l.Bounds.IntersectsWith(box) || l.ExcludedGraphicBounds.IntersectsWith(box) ||
                    (l.RecognitionClipBounds != new RectangleF(PointF.Empty, source.Size) &&
                     l.RecognitionClipBounds.IntersectsWith(box))) ||
                    result.ProtectedGraphics.Any(r => r.IntersectsWith(box)) ||
                    captions.Any(s => s.Area.IntersectsWith(box))) continue;
                var row = new TextLineRegion { Text = "", RecognitionClipBounds = box };
                if (Crop(source,row,box) is not { } strip || strip.W < 9 || strip.H < 7 ||
                    Math.Abs(strip.Paper - strip.Pen) < 90 ||
                    Math.Abs(strip.Area.Left + strip.Area.Right - box.Left - box.Right) > 8 ||
                    Math.Abs(strip.Area.Top + strip.Area.Bottom - box.Top - box.Bottom) > box.Height/3) continue;
                captions.Add(strip);
                if (captions.Count > 6) return;
            }
        }
        if (captions.Count == 0) return;
        using var fmt = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var standard = StringFormat.GenericDefault;
        using var canvas = new Bitmap(captions.Max(s => s.W)+64,Cell);
        using var g = Graphics.FromImage(canvas);
        var atlases = new Dictionary<(int,byte,byte,TextRenderingHint),Atlas>();
        var buffer = new AtlasBuffer();
        var budget = new WorkBudget();
        var recovered = new List<TextLineRegion>();
        foreach (var strip in captions)
        {
            var inset = Rectangle.Round(strip.Row.RecognitionClipBounds);
            var background = source.GetPixel(inset.Left, inset.Top + inset.Height/2);
            bool shaded = strip.Ink.Any(v => v != strip.Paper && v != strip.Pen);
            var mode = shaded ? TextRenderingHint.ClearTypeGridFit : TextRenderingHint.SingleBitPerPixelGridFit;
            g.TextRenderingHint = mode;
            TextLineRegion? winner = null;
            using var brush = new SolidBrush(Gray(strip.Pen));
            foreach (int size in Enumerable.Range(10,17).OrderBy(n => Math.Abs(n-strip.H*1.25)))
            {
                token.ThrowIfCancellationRequested();
                if (budget.Exhausted || strip.H < size*.55 || strip.H > size*1.15) continue;
                using var font = new Font("Segoe UI",size,GraphicsUnit.Pixel);
                var key = (size,strip.Paper,strip.Pen,mode);
                if (!atlases.TryGetValue(key,out var atlas))
                {
                    if (atlases.Count >= 24) { winner = null; break; }
                    atlas = MakeAtlas(font,mode,strip.Paper,brush,fmt,buffer:buffer);
                    atlases.Add(key,atlas);
                }
                bool Matches(string text, StringFormat layout)
                {
                    g.Clear(background);
                    g.DrawString(text,font,brush,Pad,Pad,layout);
                    g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                    var rendered = TextRecognition.ReadPixels(canvas);
                    var area = Bounds(rendered,canvas.Width,0,canvas.Width,strip.Paper);
                    if (area.Size != strip.Area.Size || area.Right >= canvas.Width-1 || area.Bottom >= Cell-1)
                        return false;
                    if (shaded || strip.Pen > strip.Paper || background.ToArgb() != Gray(strip.Paper).ToArgb())
                    {
                        // The green mask locates glyphs. Check every channel
                        // through the whole inset, including ClearType fringes
                        // and blank margins where an icon could be hiding.
                        var box = Rectangle.Round(strip.Row.RecognitionClipBounds);
                        int paper = background.ToArgb();
                        for (int y = box.Top; y < box.Bottom; y++)
                        for (int x = box.Left; x < box.Right; x++)
                        {
                            int u = x - strip.Area.X + area.X, v = y - strip.Area.Y + area.Y;
                            int expected = (uint)u < canvas.Width && (uint)v < Cell
                                ? BitConverter.ToInt32(rendered,4*(v*canvas.Width+u)) : paper;
                            if (BitConverter.ToInt32(pixels,4*((y-offset)*width+x)) != expected) return false;
                        }
                        return true;
                    }
                    for (int y = 0; y < strip.H; y++)
                    for (int x = 0; x < strip.W; x++)
                        if (rendered[4*((area.Y+y)*canvas.Width+area.X+x)+1] != strip.Ink[y*strip.W+x])
                            return false;
                    return true;
                }
                // The default layout includes a fractional side bearing that
                // can shift individual letters relative to typographic layout.
                bool matched = false;
                string? value = Decode(strip,atlas,s =>
                {
                    if (!Matches(s,fmt) && !Matches(s,standard)) return false;
                    matched = true;
                    return true;
                },budget,token);
                if (budget.Exhausted || matched && value == null) { winner = null; break; }
                if (value == null) continue;
                if (winner != null && winner.Text != value || value.Count(char.IsLetter) < 2 ||
                    Words(strip,value,font,g,fmt) is not { Count: > 0 } words) { winner = null; break; }
                winner = new TextLineRegion { Text = value, Bounds = strip.Area,
                    RecognitionClipBounds = strip.Row.RecognitionClipBounds };
                winner.Words.AddRange(words);
                if (!shaded) break;
            }
            if (winner != null) recovered.Add(winner);
        }
        token.ThrowIfCancellationRequested();
        if (recovered.Count == 0) return;
        result.Lines.AddRange(recovered);
        result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
    }
}
