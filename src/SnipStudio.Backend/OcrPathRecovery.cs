#nullable enable
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SnipStudio;

internal static class OcrPathRecovery
{
    // Windows sometimes returns just a label or the first word of a long path.
    // Recover only the visible suffix. Never expand an ellipsis or consult disk.
    internal static async Task<int> RecoverAsync(Bitmap source, TextRecognitionResult result, int maximumDimension,
        Func<Bitmap, Rectangle, CancellationToken, Task<TextRecognitionResult>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.DetectedGrid != null || Math.Abs(result.TextAngle ?? 0) > 2 ||
            result.Lines.Count > 256 || source.Width < 170) return 0;
        int probes = 0, attempts = 0, recovered = 0;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (attempts == 3 || probes >= 32) break;
            if (line.Words.Count is < 1 or > 5 || !line.RecognitionClipBounds.IsEmpty ||
                line.Bounds.Height is < 6 or > 32 || source.Width - line.Bounds.Right < 48) continue;

            int head = line.Words.FindIndex(w => w.Text.Length is >= 2 and <= 24 &&
                w.Text.TrimEnd(':').All(char.IsLetter));
            if (head is < 0 or > 1 || head == 1 && line.Words[0].Text.Length > 2) continue;
            var label = line.Words[head];
            if (line.Words.Count > head + 1 && !line.Words[head + 1].Text.StartsWith('"') &&
                !line.Words[head + 1].Text.Contains(':')) continue;
            if (line.Text != string.Join(" ", line.Words.Select(w => w.Text))) continue;
            string prefix = string.Join(" ", line.Words.Skip(head + 1).Select(w => w.Text));
            // A single malformed first token such as "D:foId can lose
            // the root separator. Preserve the drive and require both
            // independent readings to agree on the full absolute path.
            if (line.Words.Count == head + 2 && prefix.Length > 3 && prefix[0] == '"' &&
                char.IsAsciiLetter(prefix[1]) && prefix[2] == ':' && !prefix.Contains('\\'))
                prefix = prefix[..3];
            probes++;
            var crop = FindSuffix(source, label.Bounds, maximumDimension, token);
            if (crop.IsEmpty || crop.Right - line.Bounds.Right < 36 ||
                result.ProtectedGraphics.Any(b => b.IntersectsWith(crop)) ||
                result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(crop))) continue;

            attempts++;
            TextLineRegion? first = null, second = null, winner = null;
            for (int scale = 2; scale <= 4 && crop.Width <= maximumDimension / scale; scale++)
            {
                token.ThrowIfCancellationRequested();
                using var image = new Bitmap(crop.Width * scale, crop.Height * scale, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(image))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(source, new Rectangle(Point.Empty, image.Size), crop, GraphicsUnit.Pixel);
                }
                var pass = await read(image, crop, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                TextRecognition.RecordRecoveryRead(result, pass);
                if (!pass.Available || Math.Abs(pass.TextAngle ?? 0) > 2 || pass.Lines.Count != 1) continue;
                var candidate = pass.Lines[0];
                if (!ValidPath(candidate, crop) || !candidate.Text.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (Agrees(first, candidate) || Agrees(second, candidate))
                {
                    winner = candidate;
                    break;
                }
                if (first == null) first = candidate;
                else second = candidate;
            }
            if (winner == null) continue;
            var joined = RectangleF.Union(label.Bounds, winner.Bounds);
            if (result.ProtectedGraphics.Any(b => b.IntersectsWith(joined)) ||
                line.ExcludedGraphicBounds.IntersectsWith(joined)) continue;

            token.ThrowIfCancellationRequested();
            line.Words.RemoveRange(head + 1, line.Words.Count - head - 1);
            line.Words.AddRange(winner.Words);
            line.Text = string.Join(" ", line.Words.Select(w => w.Text));
            line.Bounds = RectangleF.Union(line.Bounds, winner.Bounds);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            recovered++;
        }
        int checkedPaths = 0;
        foreach (var line in result.Lines)
        {
            if (checkedPaths >= 4) break;
            int first = line.Words.FindIndex(w => w.Text.Contains(@":\", StringComparison.Ordinal));
            if (first < 0 || !line.RecognitionClipBounds.IsEmpty ||
                line.Text != string.Join(" ", line.Words.Select(w => w.Text))) continue;
            string path = string.Join(" ", line.Words.Skip(first).Select(w => w.Text));
            if (path.Length < 16 || path.Count(c => c == '\\') < 2) continue;
            checkedPaths++;
            var bounds = RectangleF.Union(line.Words[first].Bounds, line.Words[^1].Bounds);
            string verified = PathGlyphProof.Verify(source, bounds, path, token);
            verified = PathGlyphProof.VerifyClipping(source, bounds, verified, token);
            bool terminal = first == 2 && line.Words[0].Text.Length <= 2 &&
                line.Words[1].Text.All(char.IsLetter) &&
                line.Words[1].Bounds.Left - line.Words[0].Bounds.Right >= 4 &&
                IsTerminalIcon(source, line.Words[0].Bounds);
            if (verified == path && !terminal) continue;
            token.ThrowIfCancellationRequested();
            var words = verified.Split(' ');
            if (words.Length != line.Words.Count - first) continue;
            for (int k = 0; k < words.Length; k++) line.Words[first + k].Text = words[k];
            if (terminal)
            {
                var icon = line.Words[0].Bounds;
                if (result.ProtectedGraphics.Count < 512 && !result.ProtectedGraphics.Contains(icon))
                    result.ProtectedGraphics.Add(icon);
                line.ExcludedGraphicBounds = icon;
                line.Words.RemoveAt(0);
                line.Bounds = line.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
            }
            line.Text = string.Join(" ", line.Words.Select(w => w.Text));
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            recovered++;
        }
        return recovered;
    }

    // Restrict removal to a fully outlined square with a prompt and underscore inside.
    private static bool IsTerminalIcon(Bitmap source, RectangleF bounds)
    {
        if (bounds.Width is < 10 or > 22 || Math.Abs(bounds.Width - bounds.Height) > 2) return false;
        var area = Rectangle.Inflate(Rectangle.Round(bounds), 1, 1);
        if (!new Rectangle(Point.Empty, source.Size).Contains(area)) return false;
        int bg = source.GetPixel(area.Left, area.Top).G;
        bool Ink(int x, int y) => Math.Abs(source.GetPixel(x, y).G - bg) >= 50;
        int left = area.Right, right = 0, top = area.Bottom, bottom = 0;
        for (int y = area.Top; y < area.Bottom; y++)
        for (int x = area.Left; x < area.Right; x++)
        {
            if (!Ink(x, y)) continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
            top = Math.Min(top, y);
            bottom = Math.Max(bottom, y);
        }
        int size = right - left;
        if (size < 9 || size != bottom - top) return false;
        for (int i = 0; i <= size; i++)
        {
            if (!Ink(left + i, top) || !Ink(left + i, bottom) ||
                !Ink(left, top + i) || !Ink(right, top + i)) return false;
        }
        int mid = top + size / 2;
        return Ink(left + 2, mid - 2) && Ink(left + 4, mid) && Ink(left + 2, mid + 2) &&
            !Ink(left + 2, mid) && Ink(right - 2, mid + 2) && Ink(right - 3, mid + 2) &&
            !Ink(right - 2, mid);
    }

    private static bool Agrees(TextLineRegion? previous, TextLineRegion current) =>
        previous != null && previous.Text == current.Text &&
        Math.Abs(previous.Bounds.Left - current.Bounds.Left) <= 3 &&
        Math.Abs(previous.Bounds.Right - current.Bounds.Right) <= 3;

    private static bool ValidPath(TextLineRegion row, Rectangle crop)
    {
        string s = row.Text.TrimStart('"');
        return s.Length is >= 16 and <= 240 && !s.Any(char.IsControl) &&
            ((char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] == '\\') || s.StartsWith(@"\\", StringComparison.Ordinal)) &&
            s.Count(c => c == '\\') >= 2 && s.Any(char.IsLetterOrDigit) &&
            row.Words.Count > 0 && row.Text == string.Join(" ", row.Words.Select(w => w.Text)) &&
            row.Bounds.Left >= crop.Left && row.Bounds.Left <= crop.Left + 12 &&
            Math.Abs(row.Bounds.Right - crop.Right) <= 14 &&
            row.Words.All(w => ((RectangleF)Rectangle.Inflate(crop, 1, 1)).Contains(w.Bounds));
    }

    private static Rectangle FindSuffix(Bitmap source, RectangleF label, int limit, CancellationToken token)
    {
        int left = (int)Math.Ceiling(label.Right) + 1;
        int top = Math.Max(0, (int)Math.Floor(label.Top) - 5);
        int bottom = Math.Min(source.Height, (int)Math.Ceiling(label.Bottom) + 5);
        int right = Math.Min(source.Width, left + Math.Min(1400, limit / 3));
        if (left < 0 || right - left < 96 || bottom - top < 10) return Rectangle.Empty;
        var pixels = TextRecognition.ReadPixels(source, Rectangle.FromLTRB(left, top, right, bottom));
        int bg = Level(left, top);
        int first = -1, last = -1, ink = 0;
        for (int x = left; x < right; x++)
        {
            if ((x & 63) == 0) token.ThrowIfCancellationRequested();
            if (first < 0 && x - left > 14 || last >= 0 && x - last > Math.Max(10, label.Height)) break;
            if (Math.Abs(Level(x, top) - bg) > 40 ||
                Math.Abs(Level(x, bottom - 1) - bg) > 40) return Rectangle.Empty;
            bool hasInk = false;
            for (int y = top + 1; y < bottom - 1; y++)
            {
                if (Math.Abs(Level(x, y) - bg) >= 46) hasInk = true;
            }
            if (!hasInk) continue;
            if (first < 0) first = x;
            last = x;
            ink++;
        }
        if (last - first < 90 || ink < (last - first) / 3 || last + 5 > right && right < source.Width)
            return Rectangle.Empty;
        int end = Math.Min(right, last + 9);
        for (int y = top; y < bottom; y++)
        for (int x = left; x < end; x++)
            if (pixels[Offset(x, y) + 3] != 255) return Rectangle.Empty;
        return Rectangle.FromLTRB(left, top, end, bottom);

        int Offset(int x, int y) => ((y - top) * (right - left) + x - left) * 4;
        int Level(int x, int y)
        {
            int i = Offset(x, y);
            return (pixels[i + 2] * 77 + pixels[i + 1] * 150 + pixels[i] * 29) >> 8;
        }
    }
}
