using System;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static class OcrChatGraphics
{
    // A linked document often has a small folded-page icon in front of
    // the first word. Exclude it from editing only if its outline is intact.
    internal static void Protect(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.DetectedGrid != null || result.Lines.Count > 256 ||
            Math.Abs(result.TextAngle ?? 0) > 1) return;
        foreach (var row in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (row.Words.Count is < 2 or > 128 || !row.ExcludedGraphicBounds.IsEmpty ||
                !row.RecognitionClipBounds.IsEmpty || result.ProtectedGraphics.Count >= 512) continue;
            var icon = row.Words[0];
            var next = row.Words[1];
            if (icon.Text.Length is < 1 or > 2 || next.Text.Length < 2 ||
                next.Bounds.Left - icon.Bounds.Right is < 2 or > 15 ||
                icon.Bounds.Width is < 9 or > 24 || icon.Bounds.Height is < 10 or > 26 ||
                icon.Bounds.Width / icon.Bounds.Height is < .7f or > 1.1f ||
                !row.Text.StartsWith(icon.Text + " ", StringComparison.Ordinal) ||
                !IsDocument(source, Rectangle.Round(icon.Bounds))) continue;
            row.ExcludedGraphicBounds = icon.Bounds;
            result.ProtectedGraphics.Add(icon.Bounds);
            row.Words.RemoveAt(0);
            row.Bounds = row.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
            row.Text = row.Text[icon.Text.Length..].TrimStart();
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }

    // Repeated avatar discs may be emitted as isolated O or zero rows.
    // Require neighboring sender labels and the actual filled silhouette.
    // A hollow glyph or a single colored marker remains selectable.
    internal static void ProtectAvatars(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.IsCodeLayout || result.Lines.Count is < 4 or > 256) return;
        OcrFontProof.RecoverChatThread(result, source, token);
        var marks = result.Lines.Where(l =>
            l.Text is "O" or "o" or "0" or "●" && l.Words.Count == 1 &&
            l.Bounds.Width is >= 16 and <= 84 && Math.Abs(l.Bounds.Width - l.Bounds.Height) <= 3 &&
            l.Bounds.Right < source.Width * .3 && l.ExcludedGraphicBounds.IsEmpty &&
            l.RecognitionClipBounds.IsEmpty && l.Words[0].Footprint == null)
            .Where(l => result.Lines.Any(next => next.Text.Length >= 2 &&
                next.Bounds.Left - l.Bounds.Right >= 3 && next.Bounds.Left - l.Bounds.Right <= l.Bounds.Width &&
                Math.Abs(next.Bounds.Top - l.Bounds.Top) < l.Bounds.Height * .4 &&
                next.Bounds.Height < l.Bounds.Height * .75))
            .Where(l => IsSolidDisc(source, l.Bounds)).ToArray();
        foreach (var mark in marks)
        {
            token.ThrowIfCancellationRequested();
            if (result.ProtectedGraphics.Count >= 512) break;
            if (!marks.Any(peer => peer != mark &&
                Math.Abs(peer.Bounds.Top - mark.Bounds.Top) > mark.Bounds.Height &&
                Math.Abs(peer.Bounds.Left - mark.Bounds.Left) <= 2 &&
                Math.Abs(peer.Bounds.Width - mark.Bounds.Width) <= 2)) continue;
            result.Lines.Remove(mark);
            result.ProtectedGraphics.Add(mark.Bounds);
        }
        if (marks.Length >= 2) result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }

    private static bool IsSolidDisc(Bitmap source, RectangleF bounds)
    {
        var area = Rectangle.Inflate(Rectangle.Round(bounds), 2, 2);
        if (!new Rectangle(Point.Empty, source.Size).Contains(area)) return false;
        var pixels = TextRecognition.ReadPixels(source, area);
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * area.Width + x));
        int paper = At(0, 0);
        int fill = At(area.Width / 2, area.Height / 2);
        var color = Color.FromArgb(fill);
        if ((paper >>> 24) != 255 || color.A != 255 || color.GetSaturation() < .15f ||
            Math.Abs(((paper >> 8) & 255) - color.G) < 24) return false;
        float radius = (bounds.Width + bounds.Height) / 4;
        float cx = bounds.Left + bounds.Width / 2 - area.Left;
        float cy = bounds.Top + bounds.Height / 2 - area.Top;
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++)
        {
            float dx = x + .5f - cx, dy = y + .5f - cy;
            float distance = dx * dx + dy * dy;
            int pixel = At(x, y);
            if (distance < (radius - 2) * (radius - 2) && pixel != fill ||
                distance > (radius + 2) * (radius + 2) && pixel != paper) return false;
        }
        return true;
    }

    private static bool IsDocument(Bitmap source, Rectangle box)
    {
        if (!new Rectangle(Point.Empty, source.Size).Contains(box)) return false;
        var pixels = TextRecognition.ReadPixels(source, box);
        int w = box.Width, h = box.Height;
        bool Blue(int x, int y)
        {
            int i = (y * w + x) * 4;
            return pixels[i + 3] == 255 && pixels[i] - pixels[i + 2] > 32;
        }
        for (int y = 2; y < h - 2; y++)
        {
            if (!Blue(0, y) && !Blue(1, y)) return false;
            if (y > h / 3 && !Blue(w - 1, y) && !Blue(w - 2, y)) return false;
            if (y < h / 2) continue;
            for (int x = 2; x < w - 2; x++)
                if (Blue(x, y)) return false;
        }
        for (int x = 2; x < w - 2; x++)
        {
            if (!Blue(x, h - 1) && !Blue(x, h - 2)) return false;
            if (x <= w / 2 && !Blue(x, 0) && !Blue(x, 1)) return false;
        }
        if (Blue(w - 1, 0) || Blue(w - 2, 0)) return false;
        // Look for the inner L of the folded corner, including its diagonal.
        for (int x = w / 2; x < w - 3; x++)
        for (int y = 3; y <= h / 2; y++)
        {
            if (Blue(x, y) && Blue(x, y - 1) && Blue(x, y - 2) &&
                Blue(x + 1, y) && Blue(x + 2, y) && Blue(x + 2, y - 2)) return true;
        }
        return false;
    }
}
