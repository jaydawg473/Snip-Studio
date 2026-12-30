#nullable enable
using System;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Native Windows OCR sometimes leaves an ink-filled hole between
    // consecutive words. Decode the hole separately, then require the
    // complete line, including both spaces, to reproduce all ARGB pixels.
    internal static void RecoverMissingWord(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.HasUncertainClippedText || result.Lines.Count > 256 || !(Math.Abs(result.TextAngle ?? 0) <= 1)) return;
        int attempts = 0;
        var budget = new WorkBudget();
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            var words = line.Words;
            if (line.Bounds.Width > 1024 || line.Bounds.Height is < 7 or > 26 ||
                words.Count is < 3 or > 24 || line.Text.Length is < 8 or > 128 ||
                !line.RecognitionClipBounds.IsEmpty || !line.ExcludedGraphicBounds.IsEmpty ||
                !string.IsNullOrEmpty(line.AlternativeSpelling) ||
                words.Any(w => w.Footprint != null || !line.Bounds.Contains(w.Bounds)) ||
                line.Text != string.Join(" ", words.Select(w => w.Text))) continue;
            var gaps = Enumerable.Range(1, words.Count - 1)
                .Where(i => words[i].Bounds.Left - words[i-1].Bounds.Right >= line.Bounds.Height * 1.6).ToArray();
            if (gaps.Length != 1) continue;
            int index = gaps[0];
            var box = Rectangle.Inflate(Rectangle.Round(line.Bounds), 2, 2);
            var gap = Rectangle.FromLTRB((int)Math.Ceiling(words[index-1].Bounds.Right)+1, box.Top,
                (int)Math.Floor(words[index].Bounds.Left)-1, box.Bottom);
            if (gap.Width is < 10 or > 180 || !new Rectangle(Point.Empty, source.Size).Contains(box) ||
                result.ProtectedGraphics.Any(p => p.IntersectsWith(box)) ||
                result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) ||
                Crop(source, line, gap) is not { } missing || missing.H < 6 ||
                Crop(source, line, box) is not { } row || row.Paper != missing.Paper ||
                !row.Area.Contains(missing.Area)) continue;
            if (++attempts > 4 || budget.Exhausted) return;
            using var canvas = new Bitmap(row.W + 64, Cell);
            using var draw = Graphics.FromImage(canvas);
            using var sample = new Bitmap(96, Cell);
            using var probe = Graphics.FromImage(sample);
            draw.TextRenderingHint = probe.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var normal = StringFormat.GenericDefault;
            using var tight = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
            using var ink = new SolidBrush(Gray(missing.Pen));
            string? chosen = null;
            var original = words.Select(w => w.Text).ToList();
            original.Insert(index, "");
            foreach (int points in Enumerable.Range(8, 10))
            foreach (string name in new[] { "Segoe UI", "Tahoma", "Arial", "Calibri" })
            {
                token.ThrowIfCancellationRequested();
                using var font = new Font(name, points, GraphicsUnit.Point);
                if (!HasAnchor(row, line.Text, font, new DesktopFace(name, points, FontStyle.Regular,
                    false, false, true), sample, probe, tight)) continue;
                var atlas = MakeAtlas(font, draw.TextRenderingHint, missing.Paper, ink, tight);
                string? proof = null;
                bool Verify(string word)
                {
                    if (word.Length is < 2 or > 32 || !word.All(char.IsAsciiLetterOrDigit)) return false;
                    original[index] = word;
                    string candidate = string.Join(" ", original);
                    bool Matches(string value) => VerifyNativeInk(source, row, value, font, canvas, draw, box, format: normal);
                    if (Matches(candidate)) { proof = candidate; return true; }

                    // A neighbouring short ID may also confuse 1 and a stem.
                    // Never edit the ID unless a single change proves the entire line.
                    int offset = 0;
                    string? corrected = null;
                    for (int j = 0; j < original.Count; j++)
                    {
                        var part = original[j];
                        if (j != index && part.Length is >= 2 and <= 5 && char.IsAsciiLetterUpper(part[0]) &&
                            part[^1] is 'I' or 'l')
                        {
                            string alternate = candidate[..(offset + part.Length - 1)] + '1' + candidate[(offset + part.Length)..];
                            if (Matches(alternate))
                            {
                                if (corrected != null) return false;
                                corrected = alternate;
                            }
                        }
                        offset += part.Length + 1;
                    }
                    proof = corrected;
                    return corrected != null;
                }
                if (Decode(missing, atlas, Verify, budget, token) is not string found || !Verify(found)) continue;
                if (chosen != null && chosen != proof) return;
                chosen = proof;
            }
            if (chosen == null || budget.Exhausted) continue;
            token.ThrowIfCancellationRequested();
            string[] values = chosen.Split(' ');
            words.Insert(index, new TextWordRegion { Text = values[index], Bounds = missing.Area });
            for (int i = 0; i < words.Count; i++) words[i].Text = values[i];
            line.Text = chosen;
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }
}
