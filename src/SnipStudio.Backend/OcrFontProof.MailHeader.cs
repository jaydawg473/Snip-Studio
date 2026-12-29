#nullable enable
using System;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Address detection can return the angle-bracketed mailbox separately.
    // Keep the clickable word and its original bounds, joining only a normal
    // space on the same baseline. Never bridge a rule or a field gutter.
    internal static void JoinMailHeader(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.HasUncertainClippedText || Math.Abs(result.TextAngle ?? 0) > 1) return;
        var lines = result.Lines;
        for (int i = 1; i < lines.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var address = lines[i];
            var text = address.Text;
            if (text.Length is < 5 or > 256 || text[0] != '<' || text[^1] != '>' ||
                !text.Contains('@') || !System.Net.Mail.MailAddress.TryCreate(text[1..^1], out var parsed) ||
                parsed.Address != text[1..^1] || address.Words.Count != 1) continue;
            var prefix = lines[i-1];
            int colon = prefix.Text.IndexOf(':');
            if (colon is < 1 or > 20 || prefix.Text.Length > 128 || prefix.Text.Length <= colon+2 ||
                prefix.Text[colon+1] != ' ' || !prefix.Text[..colon].All(c => char.IsLetter(c) || c == '-') ||
                !char.IsLetterOrDigit(prefix.Text[^1]) || prefix.Text.Contains('@') ||
                !Safe(address) || !Safe(prefix)) continue;
            RectangleF a = prefix.Bounds, b = address.Bounds, merged = RectangleF.Union(a,b);
            float h = Math.Min(a.Height,b.Height);
            if (h is < 6 or > 48 || merged.Height > h*1.35f || b.Left-a.Right < 1 ||
                b.Left-a.Right > h*.85f || !new RectangleF(0,0,source.Width,source.Height).Contains(merged) ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(merged)) ||
                lines.Any(l => l != address && l != prefix && l.Bounds.IntersectsWith(merged))) continue;
            var gap = Rectangle.FromLTRB((int)Math.Ceiling(a.Right), (int)Math.Floor(merged.Top),
                (int)b.Left, (int)Math.Ceiling(merged.Bottom));
            if (gap.Width < 3) continue;
            var pixels = TextRecognition.ReadPixels(source, gap);
            if (!ClearGap(pixels,gap.Width,gap.Height)) continue;
            // A second read often gives just the mailbox a tight crop. Keep
            // all of its outer limits, only adding the proven text to its left.
            if (!address.RecognitionClipBounds.IsEmpty)
            {
                var clip = address.RecognitionClipBounds;
                if (!clip.Contains(b) || clip.Left < gap.Left || clip.Top > merged.Top ||
                    clip.Bottom < merged.Bottom || clip.Left > gap.Right) continue;
                prefix.RecognitionClipBounds = RectangleF.FromLTRB(Math.Max(0,a.Left-2),
                    clip.Top,clip.Right,clip.Bottom);
            }
            prefix.Text += " " + text;
            prefix.Bounds = merged;
            prefix.Words.AddRange(address.Words);
            lines.RemoveAt(i--);
            result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
        }

        static bool Safe(TextLineRegion l) => l.ExcludedGraphicBounds.IsEmpty &&
            (l.RecognitionClipBounds.IsEmpty || l.Text[0]=='<') && string.IsNullOrEmpty(l.AlternativeSpelling) &&
            l.Words.Count > 0 && l.Words.All(w => w.Footprint == null && l.Bounds.Contains(w.Bounds)) &&
            string.Join(" ",l.Words.Select(w => w.Text)) == l.Text;
        static bool ClearGap(byte[] bytes, int width, int height)
        {
            int paper = BitConverter.ToInt32(bytes,4);
            if (paper >> 24 != -1) return false;
            int fringe = 0;
            for (int y=0; y<height; y++)
            for (int x=0; x<width; x++)
            {
                int pixel = BitConverter.ToInt32(bytes,4*(y*width+x));
                if (pixel == paper) continue;
                if (pixel >> 24 != -1 || x != 0 && x != width-1 || ++fringe > height/4) return false;
            }
            return true;
        }
    }
}
