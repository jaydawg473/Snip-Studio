using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SnipStudio.WinUI.Backend;

// Proposes a bottom edge for review inside an already validated pane. This
// estimates visible text bands only, not whether the document has ended.
internal static class VisibleTextExtent
{
    internal static int FindBottom(Bitmap image, int originalHeight)
    {
        ArgumentNullException.ThrowIfNull(image);
        int width = image.Width, height = image.Height;
        if (originalHeight < 1 || originalHeight > height)
            throw new ArgumentOutOfRangeException(nameof(originalHeight));
        if (height == originalHeight || width < 12 ||
            width > ScrollingStitchSession.MaximumWidth || height > ScrollingStitchSession.MaximumHeight ||
            (long)width * height > ScrollingStitchSession.MaximumPixels) return originalHeight;

        // Include enough context to recognize a line bisected by the selection.
        // Keep two scanlines, irrespective of the size of the visible pane.
        const int maxBand = 100;
        int start = Math.Max(0, originalHeight - maxBand);
        var bounds = new Rectangle(0, start, width, height - start);
        int[] row = new int[width], previous = new int[width];
        int first = 0, last = 0, hits = 0, bottom = originalHeight, limit = height;
        int footerZone = height - Math.Min(180, height / 4);
        int previousRule = -height;
        // Native captures are usually RGB. Avoid converting the entire pane to
        // ARGB just to inspect channels that are already in the same positions.
        var format = image.PixelFormat == PixelFormat.Format32bppRgb ? PixelFormat.Format32bppRgb : PixelFormat.Format32bppArgb;
        var bits = image.LockBits(bounds, ImageLockMode.ReadOnly, format);
        try
        {
            for (int y = start; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(bits.Scan0, checked((y - start) * bits.Stride)), row, 0, width);
                // A broad divider near the bottom often starts a status bar
                // or chat composer. Repeating rules can belong to a table.
                if (y > start && HasDivider(row, previous))
                {
                    if (y >= originalHeight && y >= footerZone && y - previousRule > 60)
                    {
                        limit = y;
                        break;
                    }
                    previousRule = y;
                }
                if (HasStrokes(row))
                {
                    if (hits == 0) first = y;
                    last = y;
                    hits++;
                }
                else if (hits != 0 && y - last > 2) FinishBand();
                (row, previous) = (previous, row);
            }
        }
        finally { image.UnlockBits(bits); }
        FinishBand();
        return Math.Min(limit, bottom);

        void FinishBand()
        {
            int band = last - first + 1;
            if (hits >= 4 && band <= maxBand && last >= originalHeight)
                bottom = last + 1 + Math.Clamp(band / 2, 6, 16);
            hits = 0;
        }
    }

    private static bool HasDivider(int[] row, int[] previous)
    {
        int votes = 0, samples = 0;
        bool nearLeft = false, nearRight = false;
        int step = Math.Max(1, row.Length / 96);
        for (int x = 0; x < row.Length; x += step)
        {
            if (Contrasts(row[x], previous[x], 16))
            {
                votes++;
                nearLeft |= x < row.Length / 12;
                nearRight |= x >= row.Length - row.Length / 12;
            }
            samples++;
        }
        // A wide, left- or right-aligned message is still content. A footer
        // rule should span the pane, including both margins.
        return nearLeft && nearRight && votes * 10 >= samples * 9;
    }

    // Repeated short transitions in a local span work for either polarity.
    // A single edge, cursor or pair of widely spaced borders is insufficient.
    private static bool HasStrokes(int[] row)
    {
        int count = 0, start = 0;
        for (int x = 1; x < row.Length; x++)
        {
            if (!Contrasts(row[x - 1], row[x], 28)) continue;
            if (count == 0 || x - start > 96)
            {
                start = x;
                count = 0;
            }
            if (++count >= 6 && x - start >= 10) return true;
        }
        return false;
    }

    private static bool Contrasts(int a, int b, int threshold) => a != b &&
        (Math.Abs((a & 255) - (b & 255)) >= threshold ||
         Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255)) >= threshold ||
         Math.Abs(((a >> 16) & 255) - ((b >> 16) & 255)) >= threshold);
}
