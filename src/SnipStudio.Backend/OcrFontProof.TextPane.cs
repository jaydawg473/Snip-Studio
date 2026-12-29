#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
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
            int At(int x,int y) => BitConverter.ToInt32(pixels,4*(y*width+x));
            var seen = new HashSet<Rectangle>();
            foreach (var anchor in anchors.OrderBy(l => l.Bounds.Top))
            {
                token.ThrowIfCancellationRequested();
                int x = (int)anchor.Bounds.Left;
                if (x < 2 || x+180 >= width || anchor.Bounds.Top >= height) continue;
                int first = (int)anchor.Bounds.Top-1;
                for (int y = first; y >= Math.Max(1,first-32); y--)
                {
                    int border = At(x,y);
                    if (border == At(x,y+1) || border != At(x+180,y)) continue;
                    int left = x, right = x+1;
                    while (left > 0 && At(left-1,y) == border) left--;
                    while (right < width && At(right,y) == border) right++;
                    if (right-left < 222 || x-left > 32 || left == 0 || right == width) continue;
                    int bottom = y+1;
                    while (bottom < height && At(left,bottom) == border && At(right-1,bottom) == border) bottom++;
                    if (bottom-y < 102 || bottom == height ||
                        !Enumerable.Range(left+1,right-left-2).All(k => At(k,bottom-1) == border)) continue;
                    var frame = Rectangle.FromLTRB(left+1,y+1,right-1,bottom-1);
                    if (!seen.Add(frame)) continue;
                    if (seen.Count > 4) return;

                    // A vertical scrollbar occupies a narrow strip just
                    // inside the border. Never trim a native text column.
                    int paper = At(frame.Left,frame.Top);
                    int end = frame.Left;
                    while (end < frame.Right && At(end,frame.Top+1) == paper) end++;
                    if (end-frame.Left < 220 || end < frame.Right && frame.Right-end is < 8 or > 36) continue;
                    var pane = Rectangle.FromLTRB(frame.Left,frame.Top,end,frame.Bottom);
                    if (TryReadTextPane(result,image,frame,pane,token)) return;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ExternalException)
        {
            // A missing font or unsupported bitmap leaves the native read intact.
        }
    }

    private static bool TryReadTextPane(TextRecognitionResult result,Bitmap image,Rectangle frame,
        Rectangle pane,CancellationToken token)
    {
        var lines = result.Lines.Where(l => l.Bounds.IntersectsWith(frame)).ToArray();
        if (lines.Length < 4 || lines.Any(l => !pane.Contains(Rectangle.Ceiling(l.Bounds)) ||
            !l.ExcludedGraphicBounds.IsEmpty || l.Words.Any(w => w.Footprint != null)) ||
            result.ProtectedGraphics.Any(p => p.IntersectsWith(frame))) return false;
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
        if (!TryNativeEditor(local,crop,token)) return false;
        foreach (var line in local.Lines)
        {
            line.Bounds = Offset(line.Bounds,1);
            foreach (var word in line.Words) word.Bounds = Offset(word.Bounds,1);
        }
        // Recheck the original clips before touching any source rows.
        var original = new TextRecognitionResult();
        original.Lines.AddRange(lines);
        if (!CoversOriginal(original,local.Lines)) return false;
        int index = result.Lines.IndexOf(lines[0]);
        token.ThrowIfCancellationRequested();
        result.Lines.RemoveAll(lines.Contains);
        result.Lines.InsertRange(index,local.Lines);
        result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
        return true;
    }
}
