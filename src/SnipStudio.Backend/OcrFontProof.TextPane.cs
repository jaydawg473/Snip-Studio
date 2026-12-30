#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A native diagnostic control can be surrounded by proportional labels
    // and buttons. Its grid is local to the control. Require an intact frame
    // before applying the full native-editor proof to its interior.
    internal static void RecoverTextPane(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count is < 4 or > 160 || Math.Abs(result.TextAngle ?? 0) > 1 ||
            image.Width is < 224 or > 2400 || image.Height is < 104 or > 1600) return;
        var anchors = result.Lines.Where(l => l.Bounds.Width >= 60 &&
            l.Text.IndexOfAny([':', '\\', ')', '(', ';', '=', '[', ']']) >= 0).ToArray();
        if (anchors.Length < 3) return;
        token.ThrowIfCancellationRequested();
        try
        {
            int width = image.Width, height = image.Height;
            var pixels = TextRecognition.ReadPixels(image);
            if (TryReadEditorBand(result,image,pixels,anchors,token)) return;
            int At(int x,int y) => BitConverter.ToInt32(pixels,4*(y*width+x));
            // The inner paper can occupy exactly the same area as a
            // failed stack of labels. Still try the true editor frame.
            var seen = new HashSet<(Rectangle Area,bool Framed)>();
            foreach (var anchor in anchors.OrderBy(l => l.Bounds.Top))
            {
                token.ThrowIfCancellationRequested();
                int x = (int)anchor.Bounds.Left;
                if (x < 2 || x+180 >= width || anchor.Bounds.Top >= height) continue;
                int first = (int)anchor.Bounds.Top-1;
                for (int y = first; y >= Math.Max(1,first-32); y--)
                {
                    int border = At(x,y);
                    if (border != At(x+180,y) || border == At(x,y+1) && border == At(x,y-1)) continue;
                    int left = x, right = x+1;
                    while (left > 0 && At(left-1,y) == border) left--;
                    while (right < width && At(right,y) == border) right++;
                    if (right-left < 222 || x-left > 32 || left == 0 || right == width) continue;
                    int bottom = y+1;
                    while (bottom < height && At(left,bottom) == border && At(right-1,bottom) == border) bottom++;
                    if (bottom-y < 48 || bottom == height ||
                        !Enumerable.Range(left+1,right-left-2).All(k => At(k,bottom-1) == border)) continue;
                    if (border == At(x,y+1))
                    {
                        var panel = Rectangle.FromLTRB(left,y,right,bottom);
                        if (!seen.Add((panel,false))) continue;
                        if (seen.Count > 4) return;
                        if (ReadLabelPane(result,image,pixels,panel,border,token)) return;
                        continue;
                    }
                    if (bottom-y < 102) continue;
                    var frame = Rectangle.FromLTRB(left+1,y+1,right-1,bottom-1);
                    if (!seen.Add((frame,true))) continue;
                    if (seen.Count > 4) return;

                    // A vertical scrollbar occupies a narrow strip just
                    // inside the border. Never trim a native text column.
                    int paper = At(frame.Left,frame.Top);
                    int end = frame.Left;
                    while (end < frame.Right && At(end,frame.Top+1) == paper) end++;
                    if (end-frame.Left < 220 || end < frame.Right && frame.Right-end is < 8 or > 36) continue;
                    // Native controls with both scrollbars leave a paper
                    // inset around the tracks. Require matching thickness,
                    // shade and an uninterrupted rail before cropping it.
                    int floor = frame.Bottom;
                    if (end < frame.Right)
                    {
                        int track = At(end,frame.Top+1);
                        int rail = frame.Bottom-(frame.Right-end);
                        if (At(frame.Left+1,frame.Bottom-2) == track &&
                            Enumerable.Range(frame.Left+1,frame.Width-2).All(k => At(k,rail) == track) &&
                            Enumerable.Range(rail,frame.Bottom-rail-1).All(k => At(frame.Left+1,k) == track))
                        {
                            floor = rail;
                            // The square where the rails meet can project
                            // one pixel above and to the left of the rails.
                            if (At(end-1,rail-1) == track &&
                                Enumerable.Range(frame.Left,end-1-frame.Left).All(k => At(k,rail-1) == paper))
                                floor--;
                        }
                    }
                    var pane = Rectangle.FromLTRB(frame.Left,frame.Top,end,floor);
                    // The inset scroll control has a one-pixel paper rim
                    // followed by the native edit area's inner margin.
                    int clip = end < frame.Right && At(frame.Right-1,frame.Top+1) == paper &&
                        At(frame.Left,frame.Top+1) == paper ? 2 : 0;
                    if (TryReadTextPane(result,image,frame,pane,clip,token)) return;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ExternalException)
        {
            // A missing font or unsupported bitmap leaves the native read intact.
        }
    }

    private static bool TryReadTextPane(TextRecognitionResult result,Bitmap image,Rectangle frame,
        Rectangle pane,int clip,CancellationToken token)
    {
        var lines = result.Lines.Where(l => l.Bounds.IntersectsWith(frame)).ToArray();
        if (lines.Length < 4 || lines.Any(l => !pane.Contains(Rectangle.Ceiling(l.Bounds)) ||
            !l.ExcludedGraphicBounds.IsEmpty || l.Words.Any(w => w.Footprint != null)) ||
            result.ProtectedGraphics.Any(p => p.IntersectsWith(frame))) return false;
        int index = result.Lines.IndexOf(lines[0]);
        if (!result.Lines.GetRange(index,lines.Length).SequenceEqual(lines)) return false;
        RectangleF Offset(RectangleF box,int sign) =>
            new(box.X+sign*pane.X,box.Y+sign*pane.Y,box.Width,box.Height);
        var local = new TextRecognitionResult { Available = true };
        foreach (var line in lines)
        {
            var copy = new TextLineRegion { Text = line.Text, Bounds = Offset(line.Bounds,-1) };
            foreach (var word in line.Words)
                copy.Words.Add(new TextWordRegion { Text = word.Text, Bounds = Offset(word.Bounds,-1) });
            local.Lines.Add(copy);
        }
        using var crop = image.Clone(pane,PixelFormat.Format32bppArgb);
        if (!TryNativeEditor(local,crop,token) && !TryPackedTextPane(local,crop,clip,token)) return false;
        foreach (var line in local.Lines)
        {
            line.Bounds = Offset(line.Bounds,1);
            foreach (var word in line.Words) word.Bounds = Offset(word.Bounds,1);
        }
        // Recheck the original clips before touching any source rows.
        var original = new TextRecognitionResult();
        original.Lines.AddRange(lines);
        if (!CoversOriginal(original,local.Lines)) return false;
        token.ThrowIfCancellationRequested();
        result.Lines.RemoveRange(index,lines.Length);
        result.Lines.InsertRange(index,local.Lines);
        result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
        return true;
    }

    // Descenders in a compact fixed-pitch control can touch the next
    // baseline without a blank scanline. Use OCR only to propose the row
    // spacing. The measured font and every glyph still have to match.
    private static bool TryPackedTextPane(TextRecognitionResult local,Bitmap crop,int clip,CancellationToken token)
    {
        var tops = local.Lines.Select(l => l.Bounds.Top).Order().ToArray();
        if (tops.Length is < 4 or > 64) return false;
        int step = (int)Math.Round((tops[^1]-tops[0])/(tops.Length-1));
        if (step is < 8 or > 32 || step*tops.Length > crop.Height ||
            tops.Where((y,i) => Math.Abs(y-tops[0]-step*i) > 2).Any()) return false;
        int top = (int)Math.Ceiling(tops[0]);
        for (int offset = top; offset >= Math.Max(0,top-3); offset--)
        {
            token.ThrowIfCancellationRequested();
            if (TryNativeEditor(local,crop,token,step,offset,clip)) return true;
        }
        return false;
    }

    // A stack of labels can look like a multiline control, but the
    // spacing between labels is independent of the actual font height.
    // Preserve the surrounding UI and verify the entire panel, including
    // every margin and inter-word gap, before changing any text.
    private static bool ReadLabelPane(TextRecognitionResult result,Bitmap source,byte[] pixels,
        Rectangle panel,int paper,CancellationToken token)
    {
        if (panel.Width > 1280 || panel.Height > 380 || (uint)paper >> 24 != 255 ||
            result.ProtectedGraphics.Any(p=>p.IntersectsWith(panel))) return false;
        var original = result.Lines.Where(l=>l.Bounds.IntersectsWith(panel)).ToArray();
        if (original.Length is < 3 or > 20 || original.Any(l=>!panel.Contains(Rectangle.Ceiling(l.Bounds)) ||
            !l.ExcludedGraphicBounds.IsEmpty || l.Words.Any(w=>w.Footprint!=null))) return false;
        // A neighboring column may alternate with these lines in the
        // selected reading order. Never move its contents across the panel.
        int index=result.Lines.IndexOf(original[0]);
        if (!result.Lines.GetRange(index,original.Length).SequenceEqual(original)) return false;
        var rows = new List<RectangleF>();
        foreach (var line in original.OrderBy(l=>l.Bounds.Top))
        {
            if (rows.Count>0 && line.Bounds.Top<rows[^1].Top+rows[^1].Height*.5)
                rows[^1]=RectangleF.Union(rows[^1],line.Bounds);
            else rows.Add(line.Bounds);
        }
        if (rows.Count is < 3 or > 12 || rows.Max(r=>r.Left)-rows.Min(r=>r.Left)>4 ||
            rows.Count(r=>r.Width>=90)<3) return false;
        var strips=new List<(Rectangle Box,Strip Run)>();
        int start=panel.Top;
        for (int i=0;i<rows.Count;i++)
        {
            int end=i==rows.Count-1 ? panel.Bottom : (int)((rows[i].Bottom+rows[i+1].Top)/2);
            var box=Rectangle.FromLTRB(panel.Left,start,panel.Right,end);
            if (box.Height is < 10 or > 90 ||
                Crop(source,new TextLineRegion(),box) is not { } run ||
                run.Area.Left-panel.Left<3 || run.H is < 6 or > 24) return false;
            strips.Add((box,run));
            start=end;
        }
        int margin=strips.Min(s=>s.Run.Area.Left);
        int tallest=strips.Max(s=>s.Run.H);
        double estimate=rows.Sum(r=>r.Width)/Math.Max(1,original.Sum(l=>l.Text.Length));
        using var canvas=new Bitmap(95*Cell,Cell);
        using var draw=Graphics.FromImage(canvas);
        using var format=(StringFormat)StringFormat.GenericDefault.Clone();
        draw.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
        var atlas=new byte[checked(4*canvas.Width*canvas.Height)];
        var atlasRegion=new Rectangle(Point.Empty,canvas.Size);
        int attempts=0;
        foreach (int size in Enumerable.Range(10,17).OrderBy(n=>Math.Abs(n-tallest*1.3)))
        foreach (string family in new[]{"Courier New","Consolas","Cascadia Mono","Lucida Console"})
        {
            token.ThrowIfCancellationRequested();
            using var font=new Font(family,size,GraphicsUnit.Pixel);
            if (font.Name!=family) continue;
            // GenericDefault adds leading below the em box. Using just
            // Font.GetHeight can clip the underscore into a blank cell.
            var cell=draw.MeasureString("M",font,4096,format);
            float pitch=draw.MeasureString("MM",font,4096,format).Width-cell.Width;
            int inner=(int)Math.Floor(pitch)-3, height=(int)Math.Ceiling(cell.Height);
            if (inner<4 || Math.Abs(pitch-estimate)>1 || height<tallest || height>Cell-2*Pad) continue;
            if (++attempts>8) return false;
            var key=new char[inner*height];
            string Mask(byte[] data,int width,int x0,int y0,int background)
            {
                int k=0;
                for (int y=y0;y<y0+height;y++)
                for (int x=x0+1;x<=x0+inner;x++)
                    key[k++]=(char)EditorCoverage(data,4*(y*width+x),background);
                return new string(key);
            }
            // ClearType shifts coverage as the fractional advance
            // accumulates. Never choose arbitrarily on a mask collision.
            var letters=new Dictionary<string,char>(StringComparer.Ordinal);
            for (int phase=-4;phase<=4;phase++)
            {
                token.ThrowIfCancellationRequested();
                draw.Clear(Color.White);
                for (int i=0;i<95;i++)
                    draw.DrawString(((char)(i+32)).ToString(),font,Brushes.Black,
                        i*Cell+Pad-(int)Math.Ceiling(size/6f)+phase/6f,Pad,format);
                draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                TextRecognition.CopyPixels(canvas,atlasRegion,atlas);
                for (int i=0;i<95;i++)
                {
                    string mask=Mask(atlas,canvas.Width,i*Cell+Pad,Pad,0xffffff);
                    char c=(char)(i+32);
                    letters[mask]=letters.TryGetValue(mask,out char other) && c!=other ? '\0' : c;
                }
            }
            int alternatives=12;
            for (int origin=margin+1;origin>=Math.Max(panel.Left+2,margin-2);origin--)
            {
                var lines=new List<TextLineRegion>();
                foreach (var (box,run) in strips)
                {
                    token.ThrowIfCancellationRequested();
                    int count=(int)Math.Ceiling((run.Area.Right-origin-1)/pitch);
                    if (count is < 5 or > 160 || origin+(int)Math.Round((count-1)*pitch)+inner>=box.Right) break;
                    var chars=new char[count];
                    for (int y0=run.Area.Top;y0>=Math.Max(box.Top,run.Area.Bottom-height);y0--)
                    {
                        if (y0+height>box.Bottom) continue;
                        int i=0,adjusted=0;
                        for (;i<count;i++)
                        {
                            int x=origin+(int)Math.Round(i*pitch);
                            string mask=Mask(pixels,source.Width,x,y0,paper);
                            if (!letters.TryGetValue(mask,out chars[i]) && i>=1 && adjusted<4 && alternatives>0)
                            {
                                adjusted++;
                                alternatives--;
                                chars[i]=ProposePaneGlyph(letters,mask);
                            }
                            if (chars[i]=='\0') break;
                        }
                        if (i<count || chars[0]==' ' || chars[^1]==' ') continue;
                        string text=new(chars);
                        if (text.Contains("  ",StringComparison.Ordinal)) continue;
                        var pen=PaneInk(pixels,source.Width,run);
                        if (!VerifyNativeInk(source,run,text,font,canvas,draw,box,pen,format:format) &&
                            !ReplayPaneLabel(pixels,source.Width,box,text,font,pen,paper,origin,y0,format,pitch)) continue;
                        if (Words(run,text,font,draw,format,inkWidth:s=>(int)Math.Round((s.Length+.5)*pitch))
                                is not { Count: >0 } words) continue;
                        var line=new TextLineRegion { Text=text,Bounds=run.Area };
                        line.Words.AddRange(words);
                        lines.Add(line);
                        break;
                    }
                    if (lines.Count==0 || !box.Contains(Rectangle.Ceiling(lines[^1].Bounds))) break;
                }
                if (lines.Count!=rows.Count) continue;
                var before=new TextRecognitionResult();
                before.Lines.AddRange(original);
                if (!CoversOriginal(before,lines)) continue;
                token.ThrowIfCancellationRequested();
                result.Lines.RemoveRange(index,original.Length);
                result.Lines.InsertRange(index,lines);
                result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
                return true;
            }
        }
        return false;
    }

    // A subpixel fringe can change a channel on up to three edge pixels.
    // This proposes candidates only. The entire line must independently
    // pass the color checks, including every separator and margin.
    internal static char ProposePaneGlyph(Dictionary<string,char> letters,string mask)
    {
        char winner='\0';
        foreach (var (key,value) in letters)
        {
            if (key.Length!=mask.Length) continue;
            int diff=0;
            for (int i=0;i<key.Length && diff<=3;i++)
            {
                uint change=(uint)(mask[i]^key[i]);
                if (change==0) continue;
                if (!System.Numerics.BitOperations.IsPow2(change)) { diff=4; break; }
                diff++;
            }
            if (diff>3) continue;
            if (value is '\0' or ' ' || winner!='\0' && winner!=value) return '\0';
            winner=value;
        }
        return winner;
    }

    // A WinForms label can use a point font on a 24-bit surface, or a
    // pixel font on ARGB. Preserve its origin and check all four channels.
    private static bool ReplayPaneLabel(byte[] pixels,int width,Rectangle box,string text,Font font,
        Color pen,int paper,int origin,int top,StringFormat format,float pitch)
    {
        int x=origin-box.Left-(int)Math.Ceiling(font.Size/6f);
        if (x<0 || top<box.Top || top>=box.Bottom) return false;
        using var brush=new SolidBrush(pen);
        foreach (bool pointFont in new[]{true,false})
        {
            using var surface=new Bitmap(box.Width,box.Height,pointFont
                ? PixelFormat.Format24bppRgb : PixelFormat.Format32bppArgb);
            using var g=Graphics.FromImage(surface);
            using var face=pointFont ? new Font(font.Name,font.Size*72f/g.DpiY,GraphicsUnit.Point)
                : (Font)font.Clone();
            if (!pointFont) g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
            if (x+g.MeasureString(text,face,4096,format).Width>box.Width) continue;
            g.Clear(Color.FromArgb(paper));
            g.DrawString(text,face,brush,x,top-box.Top,format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            var rendered=TextRecognition.ReadPixels(surface);
            if (MatchPanePixels(pixels,width,box,rendered,text,paper,origin,pitch)) return true;
        }
        return false;
    }

    // On Windows, starting the same font with a different glyph cache can
    // shift the subpixel edge of a diagonal along the ClearType ramp. A changed
    // color alone is never evidence of this. Require the actual raster's
    // channel palette, paired fringes on an alphabetic stroke, and exact
    // paper, alpha, punctuation, digits and all other pixels.
    internal static bool MatchPanePixels(byte[] image,int stride,Rectangle box,byte[] raster,
        string text,int paper,int origin,float pitch)
    {
        var differences=new List<(int X,int Y,int Glyph)>();
        for (int y=0;y<box.Height;y++)
        {
            var row=image.AsSpan(4*((box.Top+y)*stride+box.Left),4*box.Width);
            var check=raster.AsSpan(4*y*box.Width,4*box.Width);
            if (row.SequenceEqual(check)) continue;
            for (int x=0;x<box.Width;x++)
            {
                int at=4*x;
                int a=BitConverter.ToInt32(row.Slice(at,4));
                int b=BitConverter.ToInt32(check.Slice(at,4));
                if (a==b) continue;
                int glyph=(int)Math.Floor((x+box.Left-origin)/pitch);
                if (differences.Count>=Math.Min(24,text.Length/3) || (a>>>24)!=255 || (b>>>24)!=255 ||
                    a==paper || b==paper || (uint)glyph>=text.Length ||
                    !char.IsAsciiLetter(text[glyph])) return false;
                int peak=0;
                for (int c=0;c<3;c++) peak=Math.Max(peak,Math.Abs(row[at+c]-check[at+c]));
                if (peak is < 12 or > 64) return false;
                differences.Add((x,y,glyph));
            }
        }
        if (differences.Count==0) return true;
        if (differences.Count<2) return false;
        foreach (var d in differences)
        {
            if (!differences.Any(p=>p.Glyph==d.Glyph && p!=d &&
                Math.Abs(p.X-d.X)<=1 && Math.Abs(p.Y-d.Y)<=2)) return false;
        }
        // Isolated changes and altered stroke interiors cannot be explained
        // by the antialiasing ramp of the very same rendered label.
        Span<byte> levels=stackalloc byte[3*256];
        levels.Clear();
        for (int i=0;i<raster.Length;i+=4)
            for (int c=0;c<3;c++) levels[c*256+raster[i+c]]=1;
        bool usedEndpoint=false;
        foreach (var d in differences)
        {
            int a=4*((box.Top+d.Y)*stride+box.Left+d.X), b=4*(d.Y*box.Width+d.X);
            for (int c=0;c<3;c++)
            {
                int value=image[a+c], expected=raster[b+c];
                if (value==expected) continue;
                if (levels[c*256+value]==0) return false;
                int between=0;
                for (int k=Math.Min(value,expected)+3;k<Math.Max(value,expected)-2;k++)
                    if (levels[c*256+k]!=0) between++;
                if (between==0) continue;
                // A clipped channel can skip the last intermediate level. Require
                // another edge of the same letter to move in the same direction.
                if (between!=1 || usedEndpoint || Math.Max(value,expected)!=255) return false;
                bool supported=false;
                foreach (var other in differences)
                {
                    if (other==d || other.Glyph!=d.Glyph) continue;
                    int actual=image[4*((box.Top+other.Y)*stride+box.Left+other.X)+c];
                    int reference=raster[4*(other.Y*box.Width+other.X)+c];
                    if ((actual-reference)*(value-expected)>0) { supported=true; break; }
                }
                if (!supported) return false;
                usedEndpoint=true;
            }
        }
        return true;
    }

    private static Color PaneInk(byte[] pixels,int width,Strip run)
    {
        var counts=new Dictionary<int,int>();
        for (int y=run.Area.Top;y<run.Area.Bottom;y++)
        for (int x=run.Area.Left;x<run.Area.Right;x++)
        {
            int i=4*(y*width+x);
            if (Math.Abs(pixels[i+1]-run.Pen)>2) continue;
            int color=BitConverter.ToInt32(pixels,i);
            counts[color]=counts.GetValueOrDefault(color)+1;
        }
        return Color.FromArgb(counts.MaxBy(k=>k.Value).Key);
    }
}
