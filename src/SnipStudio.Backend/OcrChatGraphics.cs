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
