#nullable enable
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Unlike an embedded text pane, a standalone Windows edit control
    // has its one-pixel frame exactly at the image edges. Recognize the
    // frame and its inset rail, then reuse the full native text proof.
    internal static bool TryCodePanel(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        int w = source.Width, h = source.Height;
        if (w < 224 || h < 104 || result.Lines.Count < 4 || result.HasUncertainClippedText ||
            result.ProtectedGraphics.Count != 0) return false;
        int At(int x, int y) => source.GetPixel(x, y).ToArgb();
        int border = At(0, 0), paper = At(1, 1);
        if (border == paper || (uint)border >> 24 != 255 || (uint)paper >> 24 != 255 ||
            At(w - 1, h - 1) != border || At(w - 2, h - 2) != paper || At(2, 2) != paper)
            return false;
        token.ThrowIfCancellationRequested();
        int right = w - 2;
        while (right > w - 42 && At(right - 1, 2) != paper) right--;
        if (right < 221 || w - 2 - right is < 8 or > 36) return false;
        int rail = At(right, 2);
        if ((uint)rail >> 24 != 255 || rail == border) return false;
        for (int x = 1; x < w - 1; x++)
            if (At(x, 0) != border || At(x, h - 1) != border ||
                At(x, 1) != paper || At(x, h - 2) != paper) return false;
        for (int y = 1; y < h - 1; y++)
        {
            if (At(0, y) != border || At(w - 1, y) != border ||
                At(1, y) != paper || At(w - 2, y) != paper) return false;
            if (y > 1 && y < h - 2 && (At(right, y) != rail || At(w - 3, y) != rail)) return false;
        }
        var pane = Rectangle.FromLTRB(1, 1, right, h - 1);
        if (result.Lines.Any(line => !pane.Contains(Rectangle.Ceiling(line.Bounds)))) return false;
        return TryReadTextPane(result, source, new Rectangle(Point.Empty, source.Size), pane, 0, token);
    }
}
