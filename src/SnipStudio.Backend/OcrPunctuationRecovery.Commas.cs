using System;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrPunctuationRecovery
{
    // Only compare the two full-image reads. Neither grammar nor a
    // dictionary is evidence for punctuation in a captured identifier.
    internal static int RecoverCommas(Bitmap image, TextRecognitionResult primary, TextRecognitionResult native,
        CancellationToken token)
    {
        if (!native.Available || Math.Abs(native.TextAngle ?? 0) > 2 ||
            primary.Lines.Count > 256 || native.Lines.Count > 256) return 0;
        int changes = 0;
        foreach (var line in primary.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Words.Count is < 3 or > 128 || !line.RecognitionClipBounds.IsEmpty) continue;
            foreach (var other in native.Lines)
            {
                if (other.Text.Length != line.Text.Length + 1 ||
                    Math.Abs(line.Bounds.Left - other.Bounds.Left) > 3 ||
                    Math.Abs(line.Bounds.Top - other.Bounds.Top) > 3 ||
                    Math.Abs(line.Bounds.Right - other.Bounds.Right) > 3) continue;
                int i = 0;
                while (i < line.Text.Length && line.Text[i] == other.Text[i]) i++;
                if (i < 2 || i >= line.Text.Length || line.Text[i] != ' ' || other.Text[i] != ',' ||
                    !char.IsLetter(line.Text[i - 1]) || other.Text.Remove(i, 1) != line.Text) continue;
                int start = line.Text.LastIndexOf(' ', i - 1) + 1;
                string value = line.Text[start..i];
                if (value.Length < 2 || !value.All(char.IsLetter) ||
                    line.Words.Count(w => w.Text == value) != 1) continue;
                var word = line.Words.First(w => w.Text == value);
                if (!other.Words.Any(w => w.Text == value + "," &&
                    Math.Abs(w.Bounds.Left - word.Bounds.Left) <= 2 &&
                    Math.Abs(w.Bounds.Right - word.Bounds.Right) <= 3) ||
                    !HasCommaTail(image, word.Bounds)) continue;
                word.Text += ",";
                line.Text = other.Text;
                changes++;
                primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(row => row.Text));
                break;
            }
        }
        return changes;
    }

    private static bool HasCommaTail(Bitmap image, RectangleF box)
    {
        int x = (int)Math.Ceiling(box.Right), y = (int)Math.Round(box.Bottom);
        if (box.Height is < 8 or > 18 || x < 6 || x >= image.Width || y < 4 || y >= image.Height) return false;
        // Require ink that slopes down to the left within the OCR box
        // and whitespace below. Do not enlarge the word into adjacent ink.
        for (int col = x - 3; col <= x - 2; col++)
            if (image.GetPixel(col, y - 1).G < 170 && image.GetPixel(col + 1, y - 3).G < 170 &&
                image.GetPixel(col, y - 3).G > 200 && image.GetPixel(col + 1, y - 1).G > 190 &&
                image.GetPixel(col, y).G > 230 && image.GetPixel(col + 1, y - 4).G > 230) return true;
        return false;
    }
}
