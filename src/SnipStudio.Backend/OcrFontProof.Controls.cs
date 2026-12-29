#nullable enable
using System;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // The engine can report an icon on its own line, even though the
    // associated label was recognized in a separate region. Require the
    // complete system icon to match, including the outside margin.
    private static void ProtectStandaloneControls(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (result.IsCodeLayout || result.Lines.Count is < 2 or > 512) return;
        int attempts = 0;
        foreach (var line in result.Lines.ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (line.Text.Length is < 1 or > 2 || line.Text.Any(char.IsDigit) ||
                line.Words.Count != 1 || line.Words[0].Footprint != null ||
                !line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty ||
                result.ProtectedGraphics.Count >= 512) continue;
            var box = Rectangle.Round(line.Bounds);
            if (box.Width is < 12 or > 64 || box.Height != box.Width ||
                result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(box))) continue;
            if (++attempts > 24) return;
            if (!IsSystemDialogIcon(image, box)) continue;
            if (!result.ProtectedGraphics.Contains(box)) result.ProtectedGraphics.Add(box);
            result.Lines.Remove(line);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }

    // An enlarged read can skip a whole token. A regional read must
    // independently echo the native reading at the same word boundary.
    // Before adding it, render the proposed full line and compare every
    // pixel. Never substitute an existing word or infer missing digits.
    private static void RecoverOmittedIdentifiers(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (result.IsCodeLayout || result.Lines.Count is < 2 or > 128 ||
            result.RecoveryRawText is not { Length: > 0 and <= 16384 } raw) return;
        var reads = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (reads.Length < 2) return;
        string context = " " + reads[0] + " ";
        var hints = reads.Skip(1).Where(s => s.Length is >= 3 and <= 28 && s.Any(char.IsAsciiDigit) &&
            s.All(c => char.IsAsciiLetterOrDigit(c) || c is '#' or '-' or '_' or '.')).Distinct().Take(12).ToArray();
        RecoverSplitFormFields(result, image, context, hints, token);
        if (hints.Length == 0) return;
        int attempts = 0;
        foreach (var line in result.Lines)
        {
            if (line.Words.Count is < 2 or > 32 || line.Bounds.Width > 960 || line.Bounds.Height is < 8 or > 25 ||
                !line.RecognitionClipBounds.IsEmpty || !line.ExcludedGraphicBounds.IsEmpty ||
                line.Words.Any(w => w.Footprint != null) || line.Text != string.Join(" ", line.Words.Select(w => w.Text)))
                continue;
            token.ThrowIfCancellationRequested();
            for (int i = 2; i <= line.Words.Count; i++)
            {
                if (i < line.Words.Count && line.Words[i].Bounds.Left - line.Words[i-1].Bounds.Right < line.Bounds.Height)
                    continue;
                string prefix = " " + line.Words[i-2].Text + " " + line.Words[i-1].Text + " ";
                if (!context.Contains(prefix, StringComparison.Ordinal)) continue;
                string? hint = hints.FirstOrDefault(s => context.Contains(prefix + s + " ", StringComparison.Ordinal));
                if (hint == null) continue;
                if (++attempts > 6) return;
                var values = line.Words.Select(w => w.Text).ToList();
                values.Insert(i, hint);
                string proposal = string.Join(" ", values);
                var area = Rectangle.Inflate(Rectangle.Ceiling(line.Bounds), 5, 4);
                if (i == line.Words.Count) area.Width += (int)Math.Ceiling((hint.Length + 1) * line.Bounds.Height);
                area.Intersect(new Rectangle(Point.Empty, image.Size));
                if (area.IsEmpty || result.ProtectedGraphics.Any(b => b.IntersectsWith(area)) ||
                    result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(area)) ||
                    Crop(image, line, area) is not { } strip || strip.Area.Left < 1) continue;
                if (!ProveFormLine(image, strip, proposal, token)) continue;
                result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
                break;
            }
        }
    }

    // A wide missing identifier can cause an otherwise continuous line to
    // split into two independent regions. A UNC path can have the opposite
    // problem when OCR joins the preceding label and its value.
    private static void RecoverSplitFormFields(TextRecognitionResult result, Bitmap image, string context,
        string[] hints, CancellationToken token)
    {
        static bool Simple(TextLineRegion line) => line.Words.Count == 1 && line.Words[0].Footprint == null &&
            line.Words[0].Text == line.Text && line.Bounds.Height is >= 8 and <= 25 && line.Bounds.Width <= 960 &&
            line.ExcludedGraphicBounds.IsEmpty && line.RecognitionClipBounds.IsEmpty;

        int probes = 0;
        for (int i = 0; i < result.Lines.Count && probes < 4; i++)
        {
            token.ThrowIfCancellationRequested();
            var line = result.Lines[i];
            if (!Simple(line)) continue;
            var bounds = line.Bounds;
            int path = line.Text.IndexOf(@":\\", StringComparison.Ordinal);
            TextLineRegion? tail = null;
            string proposal;
            if (path is >= 2 and <= 32 && line.Text.Take(path).All(char.IsLetter) &&
                line.Text.IndexOf('\\', path + 3) > path + 3)
            {
                proposal = line.Text.Insert(path + 1, " ");
            }
            else
            {
                if (i + 1 >= result.Lines.Count || line.Text.Length > 32) continue;
                var next = result.Lines[i+1];
                float gap = next.Bounds.Left - bounds.Right;
                if (!Simple(next) || next.Text.Length > 32 || gap < bounds.Height || gap > 300 ||
                    Math.Abs(next.Bounds.Top - bounds.Top) > 3) continue;
                string? hint = hints.FirstOrDefault(h => context.Contains(
                    " " + line.Text + " " + h + " " + next.Text + " ", StringComparison.Ordinal));
                if (hint == null) continue;
                // Native reads can agree on a letter O at the start of a
                // hexadecimal prefix. Only the full raster can authorize 0.
                if (hint.Length >= 4 && (hint[0] is 'O' or 'o') && (hint[1] is 'x' or 'X') &&
                    hint.Skip(2).All(char.IsAsciiHexDigit)) hint = "0" + hint[1..];
                proposal = line.Text + " " + hint + " " + next.Text;
                bounds = RectangleF.Union(bounds, next.Bounds);
                tail = next;
            }
            var area = Rectangle.Inflate(Rectangle.Ceiling(bounds), 4, 4);
            if (!new Rectangle(Point.Empty, image.Size).Contains(area) ||
                result.ProtectedGraphics.Any(b => b.IntersectsWith(area)) ||
                result.Lines.Any(l => l != line && l != tail && l.Bounds.IntersectsWith(area)) ||
                Crop(image, line, area) is not { } strip || strip.Area.Left < 1) continue;
            probes++;
            if (!ProveFormLine(image, strip, proposal, token)) continue;
            if (tail != null) result.Lines.RemoveAt(i+1);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }

    private static bool ProveFormLine(Bitmap image, Strip strip, string text, CancellationToken token)
    {
        var source = TextRecognition.ReadPixels(image, strip.Area);
        var paper = image.GetPixel(strip.Area.Left - 1, strip.Area.Top);
        int pen = 4 * Array.IndexOf(strip.Ink, strip.Pen);
        if (pen < 0 || paper.A != 255 || paper.G != strip.Paper) return false;
        using var brush = new SolidBrush(Color.FromArgb(source[pen+2], source[pen+1], source[pen]));
        using var format = StringFormat.GenericTypographic;
        using var canvas = new Bitmap(strip.W + 64, Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        foreach (string family in new[] { "Calibri", "Segoe UI", "Arial", "Tahoma" })
        {
            using var basis = new Font(family, 16, GraphicsUnit.Pixel);
            float estimate = 16f * strip.W / g.MeasureString(text, basis, 4096, format).Width;
            if (!float.IsFinite(estimate) || estimate is < 8 or > 32) continue;
            int center = (int)Math.Round(estimate * 4);
            // Fractional DPI can put an otherwise identical baseline partway
            // between device pixels, changing the raster height by one.
            for (int step = 0; step <= 10; step++)
            for (int phase = 0; phase < 4; phase++)
            {
                token.ThrowIfCancellationRequested();
                int quarter = center + (step % 2 == 0 ? step / 2 : -(step + 1) / 2);
                using var font = new Font(family, quarter / 4f, GraphicsUnit.Pixel);
                g.Clear(paper);
                g.DrawString(text, font, brush, Pad, Pad + phase * .25f, format);
                g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                var bytes = TextRecognition.ReadPixels(canvas);
                var box = Bounds(bytes, canvas.Width, 0, canvas.Width, strip.Paper);
                if (box.Size != strip.Area.Size || box.Right >= canvas.Width - 1 || box.Bottom >= Cell - 1) continue;
                int y = 0;
                while (y < box.Height && source.AsSpan(y * box.Width * 4, box.Width * 4)
                    .SequenceEqual(bytes.AsSpan(((box.Top + y) * canvas.Width + box.Left) * 4, box.Width * 4))) y++;
                if (y != box.Height || Words(strip, text, font, g, format) is not { } words) continue;
                strip.Row.Words.Clear();
                strip.Row.Words.AddRange(words);
                strip.Row.Bounds = strip.Area;
                strip.Row.Text = text;
                return true;
            }
        }
        return false;
    }
}
