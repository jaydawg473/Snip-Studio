#nullable enable
using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnipStudio;

internal static class OcrIdentifierGlyphs
{
    // A suffix that looks like a number is only a reason to inspect pixels.
    // Require a complete isolated token match, including its prefix and all
    // surrounding whitespace. A matching letter O always vetoes a change.
    internal static void Recover(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.IsCodeLayout || result.Lines.Count > 256 ||
            Math.Abs(result.TextAngle ?? 0) > .25) return;
        int remaining = 8;
        var frame = new Rectangle(Point.Empty, source.Size);
        foreach (var row in result.Lines)
        {
            if (remaining == 0) break;
            string text = row.Text;
            if (text.Length is < 5 or > 24 || !text.EndsWith("-O", StringComparison.Ordinal) ||
                !char.IsAsciiDigit(text[^3]) || !text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                row.Words.Count != 1 || row.Words[0].Text != text ||
                row.Bounds.Width is < 26 or > 360 || row.Bounds.Height is < 7 or > 26 ||
                !frame.Contains(Rectangle.Ceiling(row.Bounds))) continue;
            Rectangle area = Rectangle.Inflate(Rectangle.Round(row.Bounds), 4, 4);
            if (!frame.Contains(area) || row.ExcludedGraphicBounds.IntersectsWith(area) ||
                !row.RecognitionClipBounds.IsEmpty && !row.RecognitionClipBounds.Contains(area) ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(area))) continue;
            remaining--;
            string candidate = text[..^1] + "0";
            try
            {
                if (OcrPrintedToken.Match(source, area, text, [candidate], token) != candidate) continue;
            }
            catch (Exception ex) when (ex is ArgumentException or ExternalException) { continue; }
            token.ThrowIfCancellationRequested();
            row.Words[0].Text = row.Text = candidate;
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }
}
