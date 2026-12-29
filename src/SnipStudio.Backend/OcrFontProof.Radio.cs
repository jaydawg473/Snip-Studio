#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A vertical radio group can have a white selected centre on white
    // paper. Require two pixel-identical unselected controls with distinct
    // insets and an aligned selected peer sharing their outer silhouette.
    internal static void RecoverRadioControls(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            !(Math.Abs(result.TextAngle ?? 0) <= 1) || lines.Count is < 3 or > 80 ||
            result.ProtectedGraphics.Count > 400) return;
        var candidates = new List<(TextLineRegion Line, Rectangle Mark, byte[] Pixels, bool Empty)>();
        var frame = new RectangleF(0, 0, source.Width, source.Height);
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            if (!line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty ||
                line.Words.Count is < 2 or > 80 || line.Words.Any(w => w.Footprint != null ||
                    !frame.Contains(w.Bounds) || w.Bounds.Width < 1 || w.Bounds.Height < 1)) continue;
            var first = line.Words[0];
            var label = line.Words[1];
            var b = first.Bounds;
            if (first.Text.Length is < 1 or > 2 || first.Text.Any(char.IsDigit) ||
                string.IsNullOrWhiteSpace(label.Text) ||
                !line.Text.StartsWith(first.Text + " " + label.Text, StringComparison.Ordinal) ||
                b.Width is < 9 or > 26 || Math.Abs(b.Width - b.Height) > 2 ||
                label.Bounds.Left - b.Right is < 2 or > 16 ||
                ChoiceInk(source, Rectangle.Inflate(Rectangle.Round(b), 2, 2)) is not { } mark ||
                mark.Width is < 10 or > 24 || Math.Abs(mark.Width - b.Width) > 2 ||
                Math.Abs(label.Bounds.Top + label.Bounds.Height / 2 - mark.Top - mark.Height / 2f) > mark.Height * .35 ||
                line.Words.Skip(1).Any(w => w.Bounds.Left < mark.Right + 2) ||
                lines.Any(l => l != line && l.Bounds.IntersectsWith(mark)) ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(mark))) continue;
            candidates.Add((line, mark, TextRecognition.ReadPixels(source, mark), RadioAccent(source, mark) == 0));
        }

        var accepted = new List<(TextLineRegion Line, Rectangle Mark)>();
        foreach (var column in candidates.GroupBy(c => (c.Mark.Left, c.Mark.Width)))
        {
            token.ThrowIfCancellationRequested();
            var rows = column.OrderBy(c => c.Mark.Top).ToArray();
            if (rows.Length < 3 || rows.Count(c => !c.Empty) != 1) continue;
            int side = column.Key.Width;
            double pitch = (rows[^1].Mark.Top - rows[0].Mark.Top) / (rows.Length - 1.0);
            var empty = rows.First(c => c.Empty).Pixels;
            if (pitch < side * 1.25 || pitch > side * 7 ||
                rows.Zip(rows.Skip(1)).Any(p => Math.Abs(p.Second.Mark.Top - p.First.Mark.Top - pitch) > 2) ||
                rows.Any(c => Math.Abs(c.Line.Words[1].Bounds.Left - rows[0].Line.Words[1].Bounds.Left) > 2 ||
                    (c.Empty ? !c.Pixels.AsSpan().SequenceEqual(empty) : !MatchesSelectedRadio(c.Pixels, empty, side))))
                continue;
            accepted.AddRange(rows.Select(c => (c.Line, c.Mark)));
        }
        token.ThrowIfCancellationRequested();
        if (accepted.Count == 0) return;
        foreach (var (line, mark) in accepted)
        {
            line.Text = line.Text[(line.Words[0].Text.Length + 1)..];
            line.Words.RemoveAt(0);
            line.Bounds = line.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
            line.ExcludedGraphicBounds = mark;
            result.ProtectedGraphics.Add(mark);
        }
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
    }

    private static bool MatchesSelectedRadio(byte[] pixels, byte[] empty, int side)
    {
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * side + x));
        int mid = side / 2, paper = At(0, 0), centre = At(mid, mid), rim = At(mid, 0);
        Color edge = Color.FromArgb(rim);
        if (paper != BitConverter.ToInt32(empty, 0) || rim == paper ||
            Math.Max(edge.R, Math.Max(edge.G, edge.B)) - Math.Min(edge.R, Math.Min(edge.G, edge.B)) < 65 ||
            Math.Abs(Color.FromArgb(centre).G - edge.G) < 55 || At(mid, side - 1) != rim ||
            At(0, mid) != rim || At(side - 1, mid) != rim) return false;
        double r = side / 2.0, c = r - .5;
        for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
            double d = Math.Sqrt((x - c) * (x - c) + (y - c) * (y - c)) / r;
            int pixel = At(x, y);
            if (d <= .22 && pixel != centre || d is >= .57 and <= .80 && pixel != rim ||
                d >= .5 && (pixel == paper) != (BitConverter.ToInt32(empty, 4 * (y * side + x)) == paper))
                return false;
        }
        return true;
    }
}
