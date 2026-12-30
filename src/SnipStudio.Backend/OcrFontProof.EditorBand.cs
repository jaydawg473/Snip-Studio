#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Text;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A full-width editor can have separate header and status controls.
    // Locate its paper on both edges and leave those controls untouched.
    // The common advance belongs to the font, but each indented row has
    // its own origin and color. Every row must replay in full before commit.
    private static bool TryReadEditorBand(TextRecognitionResult result,Bitmap image,byte[] pixels,
        TextLineRegion[] anchors,CancellationToken token)
    {
        int width=image.Width;
        if (width>1280 || result.IsCaptionedDialog) return false;
        int Edge(int x,int y) => BitConverter.ToInt32(pixels,4*(y*width+x));
        for (int y=1;y<image.Height;)
        {
            token.ThrowIfCancellationRequested();
            int top=y, paper=Edge(0,y++);
            if (paper==Edge(0,top-1) || paper!=Edge(width-1,top) || (paper>>>24)!=255) continue;
            while (y<image.Height && Edge(0,y)==paper && Edge(width-1,y)==paper) y++;
            if (y==image.Height || y-top<72 || Edge(0,y)==paper) continue;
            var band=Rectangle.FromLTRB(0,top,width,y);
            if (anchors.Count(l=>band.Contains(Rectangle.Ceiling(l.Bounds)))<3 ||
                result.ProtectedGraphics.Any(p=>p.IntersectsWith(band))) continue;
            var original=result.Lines.Where(l=>l.Bounds.IntersectsWith(band)).ToArray();
            if (original.Length is <4 or >64 || original.Any(l=>!band.Contains(Rectangle.Ceiling(l.Bounds)) ||
                !l.ExcludedGraphicBounds.IsEmpty || !l.RecognitionClipBounds.IsEmpty ||
                !string.IsNullOrEmpty(l.AlternativeSpelling) || l.Words.Count==0 ||
                l.Words.Any(w=>w.Footprint!=null || w.Text.Length is <1 or >160 ||
                    w.Text.Any(c=>c<'!' || c>'~') || !band.Contains(Rectangle.Ceiling(w.Bounds))))) continue;
            int index=result.Lines.IndexOf(original[0]);
            if (!result.Lines.GetRange(index,original.Length).SequenceEqual(original)) continue;
            var rows=new List<(RectangleF Bounds,List<TextWordRegion> Words)>();
            foreach (var line in original)
            {
                if (rows.Count!=0 && line.Bounds.Top<rows[^1].Bounds.Bottom-rows[^1].Bounds.Height*.5f)
                {
                    var last=rows[^1];
                    if (line.Bounds.Left<last.Bounds.Right || line.Bounds.Top<last.Bounds.Top-4) return false;
                    rows[^1]=(RectangleF.Union(last.Bounds,line.Bounds),last.Words);
                }
                else rows.Add((line.Bounds,new()));
                rows[^1].Words.AddRange(line.Words);
            }
            if (rows.Count<4 || rows.All(r=>r.Words.Count<2)) continue;
            var strips=new List<(Rectangle Box,Strip Run,List<TextWordRegion> Tokens)>();
            int start=band.Top;
            for (int i=0;i<rows.Count;i++)
            {
                int end=i+1==rows.Count ? band.Bottom : (int)((rows[i].Bounds.Bottom+rows[i+1].Bounds.Top)/2);
                var box=Rectangle.FromLTRB(0,start,width,end);
                if (box.Height is <10 or >90 || !band.Contains(box) ||
                    Crop(image,new(),box) is not { } run || run.H is <6 or >26 ||
                    !rows[i].Bounds.IntersectsWith(run.Area)) return false;
                strips.Add((box,run,rows[i].Words));
                start=end;
            }

            // Word centers are less sensitive to punctuation side bearings
            // than a gap test. They only propose cell indices. The complete
            // source image, including every space, determines acceptance.
            double estimate=strips.Sum(s=>s.Run.W)/(double)strips.Sum(s=>s.Tokens.Sum(w=>w.Text.Length+1)-1);
            // SystemDefault on a bitmap depends on the host's drawing
            // settings. Fix the ClearType raster and compare all channels.
            using var canvas=new Bitmap(width+Cell,Cell);
            using var draw=Graphics.FromImage(canvas);
            draw.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
            using var format=(StringFormat)StringFormat.GenericDefault.Clone();
            foreach (int size in Enumerable.Range(10,17).OrderBy(n=>Math.Abs(n*.57-estimate)))
            foreach (string family in new[]{"Consolas","Cascadia Mono","Courier New","Lucida Console"})
            {
                token.ThrowIfCancellationRequested();
                using var font=new Font(family,size,GraphicsUnit.Pixel);
                if (font.Name!=family) continue;
                var cell=draw.MeasureString("M",font,4096,format);
                float pitch=draw.MeasureString("MM",font,4096,format).Width-cell.Width;
                if (pitch<5 || Math.Abs(estimate-pitch)>1 || cell.Height>Cell-2*Pad) continue;
                var lines=new List<TextLineRegion>();
                foreach (var (box,run,tokens) in strips)
                {
                    token.ThrowIfCancellationRequested();
                    if (ProposeEditorRow(tokens,pitch) is not { } value ||
                        draw.MeasureString(value,font,4096,format).Width>run.W+Pad+8 ||
                        !VerifyNativeInk(image,run,value,font,canvas,draw,box,format:format) ||
                        Words(run,value,font,draw,format,inkWidth:s=>(int)Math.Round((s.Length+.5)*pitch))
                            is not { Count: >0 } words) break;
                    var line=new TextLineRegion { Text=value,Bounds=run.Area };
                    line.Words.AddRange(words);
                    lines.Add(line);
                }
                if (lines.Count!=rows.Count) continue;
                if (lines.Select(l=>l.Text).SequenceEqual(original.Select(l=>l.Text))) return false;
                var before=new TextRecognitionResult();
                before.Lines.AddRange(original);
                if (!CoversOriginal(before,lines)) return false;
                token.ThrowIfCancellationRequested();
                result.Lines.RemoveRange(index,original.Length);
                result.Lines.InsertRange(index,lines);
                result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
                return true;
            }
        }
        return false;
    }

    private static string? ProposeEditorRow(List<TextWordRegion> words,float pitch)
    {
        float Start(TextWordRegion w) => w.Bounds.Left+(w.Bounds.Width-w.Text.Length*pitch)/2;
        float origin=Start(words[0]);
        var text=new StringBuilder();
        foreach (var word in words)
        {
            int cell=(int)Math.Round((Start(word)-origin)/pitch);
            if (cell<text.Length || cell>text.Length+1 || cell+word.Text.Length>160) return null;
            if (cell>text.Length) text.Append(' ');
            bool stroke=word.Text is "I" or "l" or "1" && word.Bounds.Width<pitch*.5f &&
                word.Bounds.Height>pitch*1.4f;
            text.Append(stroke ? "|" : word.Text);
        }
        return text.ToString();
    }
}
