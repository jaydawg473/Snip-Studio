#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // The editor's coverage check and the final OCR pass must agree about
    // exactly which pixels belong to the window manager.
    private static bool TryCaptionControls(Bitmap source, out Rectangle minimize, out Rectangle maximize,
        out Rectangle close)
    {
        minimize = maximize = close = Rectangle.Empty;
        if (source.Width is < 160 or > 8192 || source.Height < 80) return false;
        var pixels = TextRecognition.ReadPixels(source, new Rectangle(0, 0, source.Width, 80));
        if (ReadCaptionControls(source, pixels, CancellationToken.None) is not { } controls) return false;
        (minimize, maximize, close) = (controls.Minimize, controls.Maximize, controls.Close);
        return true;
    }

    private sealed record CaptionControls(int Height, Rectangle Icon, Rectangle Minimize,
        Rectangle Maximize, Rectangle Close);

    private static CaptionControls? ReadCaptionControls(Bitmap source, byte[] pixels, CancellationToken token)
    {
        int w = source.Width;
        int Pixel(int x, int y) => BitConverter.ToInt32(pixels, 4 * (y * w + x));
        int paper = Pixel(w - 1, 0);
        int h = 1;
        while (h < 76 && Pixel(w - 1, h) == paper) h++;
        // A tab bar or ribbon may use the same fill as its caption. Infer
        // the caption height from the centered cross only in that case.
        // The complete button trio and a stock app icon must still match.
        bool sharedFill = h == 76;
        if (sharedFill)
        {
            int first = 76, last = -1;
            for (int y = 0; y < 48; y++)
            for (int x = w - 36; x < w; x++)
            {
                if (Pixel(x, y) == paper) continue;
                first = Math.Min(first, y);
                last = Math.Max(last, y);
            }
            if (last < first) return null;
            h = first + last + 1;
        }
        if (h is < 22 or >= 76 || w < 6 * h || source.Height < 3 * h || (paper >>> 24) != 255 ||
            !sharedFill && Pixel(w - 1, h + 3) == paper) return null;

        // A sidebar or editor gutter can continue through one end of
        // the boundary. Require a continuous transition on the right.
        for (int x = 0; x < w; x++)
            if (Pixel(x, 0) != paper || Pixel(x, h - 1) != paper ||
                x >= w / 2 && Pixel(x, h) != Pixel(w - 1, h)) return null;

        Rectangle Ink(int start, int end)
        {
            int left = end, right = start, top = h, bottom = 0;
            for (int y = 0; y < h; y++)
            for (int x = start; x < end; x++)
            {
                if (Pixel(x, y) == paper) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x + 1);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y + 1);
            }
            return Rectangle.FromLTRB(left, top, right, bottom);
        }
        var min = Ink(w - 3 * h, w - 2 * h);
        if (min.Width < .22 * h || min.Width > .48 * h || min.Height < 1 || min.Height > h * .1) return null;
        var max = Ink(w - 2 * h, w - h);
        var close = Ink(w - h, w);
        if (Math.Abs(max.Width - min.Width) > 1 || Math.Abs(close.Width - min.Width) > 1 ||
            max.Height != max.Width || Math.Abs(close.Width - close.Height) > 2) return null;
        int pen = Pixel(min.Left, min.Top);
        if ((pen >>> 24) != 255 || Math.Abs(((pen >> 8) & 255) - ((paper >> 8) & 255)) < 50) return null;
        // Pixel rounding can put both horizontal strokes on the top
        // edge. Require the exact rectangular outline (or open base
        // with a double top), including every blank interior pixel.
        int Stroke(int x, int y, int dx, int dy) => Pixel(x, y) != pen ? 0 :
            Pixel(x + dx, y + dy) == pen ? 2 : 1;
        int cx = max.Left + max.Width / 2, cy = max.Top + max.Height / 2;
        int left = Stroke(max.Left, cy, 1, 0), right = Stroke(max.Right - 1, cy, -1, 0);
        int top = Stroke(cx, max.Top, 0, 1), bottom = Stroke(cx, max.Bottom - 1, 0, -1);
        // Scaled outlines can clip both trailing edges. Accept the
        // remaining corner only at the same stroke weight as minimize.
        bool corner = left == 2 && top == 2 && right == 0 && bottom == 0 && min.Height == 2;
        if (!corner && (left == 0 || right == 0 || top == 0 || bottom == 0 && top != 2)) return null;
        int index = 0;
        foreach (var box in new[] { close, max, min })
        {
            if (Math.Abs(box.Top + box.Height / 2f - h / 2f) > h * .1 ||
                Math.Abs(w - box.Left - box.Width / 2f - (index++ + .55) * h) > h * .18) return null;
            for (int y = 0; y < box.Height; y++)
            for (int x = 0; x < box.Width; x++)
            {
                int p = Pixel(box.Left + x, box.Top + y);
                if (p != pen && p != paper) return null;
                if (box == min && p != pen) return null;
                if (box == max)
                {
                    bool edge = x < left || x >= box.Width - right || y < top || y >= box.Height - bottom;
                    if (p != (edge ? pen : paper)) return null;
                }
            }
        }
        if (!DrawnCross(close, Pixel, paper)) return null;
        var ink = Ink(0, h * 9 / 10);
        if (ink.Width < h * .3 || ink.Width > h * .65 || ink.Height < h * .3 ||
            Math.Abs(ink.Top + ink.Height / 2f - h / 2f) > h * .15) return null;
        var square = new Rectangle(ink.Left, ink.Top - (ink.Width - ink.Height + 1) / 2, ink.Width, ink.Width);
        var icon = MatchListGraphic(source, new Rectangle(0, 0, h, h), square, Rectangle.Empty, token);
        return icon.IsEmpty ? null : new CaptionControls(h, icon, min, max, close);
    }

    private static bool DrawnCross(Rectangle cross, Func<int, int, int> Pixel, int paper,
        double? strokeTolerance = null)
    {
        double tolerance = strokeTolerance ?? (cross.Width >= 20 ? 1.1 : .8);
        for (int y = 0; y < cross.Height; y++)
        {
            double diagonal = y * (cross.Width - 1.0) / (cross.Height - 1);
            bool a = false, b = false;
            for (int x = 0; x < cross.Width; x++)
            {
                if (Pixel(cross.Left + x, cross.Top + y) == paper) continue;
                bool rising = Math.Abs(cross.Width - 1 - x - diagonal) <= tolerance;
                bool falling = Math.Abs(x - diagonal) <= tolerance;
                if (!rising && !falling) return false;
                a |= rising;
                b |= falling;
            }
            if (!a || !b) return false;
        }
        return true;
    }

    // A standalone X is valid text. Require the whole window caption, including
    // a colored application icon and a drawn diagonal cross in the button area.
    private static void RecoverWindowCaption(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        int w = source.Width;
        if (result.DetectedGrid != null || result.Lines.Count < 3 || result.ProtectedGraphics.Count > 510 ||
            w is < 160 or > 8192 || source.Height < 80 || Math.Abs(result.TextAngle ?? 0) > 1) return;
        RecoverEllipsisLabels(result, source, token);
        OcrChatGraphics.ProtectAvatars(result, source, token);
        bool hasCross = result.Lines.Any(l => l.Text is "X" or "x" or "×" or "><" &&
            l.Bounds.Top < 48 && l.Bounds.Right > w - 80);
        token.ThrowIfCancellationRequested();
        var pixels = TextRecognition.ReadPixels(source, new Rectangle(0, 0, w, 80));
        if (result.ProtectedGraphics.Count <= 508 &&
            ReadCaptionControls(source, pixels, token) is { } controls)
        {
            var buttons = new[] { controls.Minimize, controls.Maximize, controls.Close };
            var rows = result.Lines.Where(l => l.Bounds.Top < controls.Height).OrderBy(l => l.Bounds.Left).ToArray();
            if (rows.Length is < 1 or > 4 || rows[0].Bounds.Right >= controls.Minimize.Left ||
                rows[0].Bounds.Bottom >= controls.Height || rows[0].Words.Count == 0) return;
            // As in the single-close-button path, OCR can attach a
            // token from the app icon to the start of the title.
            var heading = rows[0];
            var initial = heading.Words[0];
            bool attached = initial.Bounds.IntersectsWith(controls.Icon);
            if (attached && (heading.Words.Count < 2 || !heading.ExcludedGraphicBounds.IsEmpty ||
                !RectangleF.Inflate(controls.Icon, 2, 2).Contains(initial.Bounds) ||
                !heading.Text.StartsWith(initial.Text + " ", StringComparison.Ordinal))) return;
            float start = heading.Words[attached ? 1 : 0].Bounds.Left;
            if (start < controls.Icon.Right + 2 || start < controls.Height * .92 ||
                start > controls.Height * 1.6 || !attached && heading.Bounds.Left < controls.Icon.Right + 2) return;
            // Only drop OCR fragments contained entirely in a proven
            // control. A word spanning any other ink must stay intact.
            foreach (var row in rows.Skip(1))
                if (!buttons.Any(b => RectangleF.Inflate(b, 2, 2).Contains(row.Bounds) &&
                    row.Bounds.IntersectsWith(b) && row.Words.All(word =>
                        RectangleF.Inflate(b, 2, 2).Contains(word.Bounds)))) return;
            token.ThrowIfCancellationRequested();
            if (attached)
            {
                heading.Words.RemoveAt(0);
                heading.Text = heading.Text[initial.Text.Length..].TrimStart();
                heading.Bounds = heading.Words.Select(word => word.Bounds).Aggregate(RectangleF.Union);
                heading.ExcludedGraphicBounds = controls.Icon;
            }
            foreach (var graphic in buttons.Append(controls.Icon))
                if (!result.ProtectedGraphics.Contains(graphic)) result.ProtectedGraphics.Add(graphic);
            foreach (var row in rows.Skip(1)) result.Lines.Remove(row);
            if (!result.IsCodeLayout && result.Lines.All(l => !l.Text.StartsWith(' ')))
            {
                OrderCaptionedDialog(result, source);
                if (result.IsCaptionedDialog) RecoverDialogDashes(result, source, token);
            }
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return;
        }
        if (!hasCross && (result.IsCodeLayout || result.Lines.Count is < 5 or > 24)) return;
        if (TryFramedDialog(result, source, pixels, token)) return;
        int Pixel(int x, int y) => BitConverter.ToInt32(pixels, (y * w + x) * 4);
        int paper = Pixel(0, 0);
        int h = 1;
        while (h < 76 && Pixel(0, h) == paper) h++;
        if (h is < 22 or >= 76 || w < 6 * h || source.Height < 3 * h ||
            Pixel(0, h + 3) == paper || (paper >>> 24) != 255) return;
        var caption = result.Lines.Where(l => l.Bounds.Top < h).OrderBy(l => l.Bounds.Left).ToArray();
        // Some settings panels have a heading but no window controls.
        // Require a separate toolbar of raised buttons before changing
        // reading order. Never remove or rewrite text in this branch.
        if (!hasCross && caption.Length == 1)
        {
            var heading = caption[0].Bounds;
            if (heading.Left < 2 || heading.Left > h || heading.Top < h * .1 ||
                heading.Bottom > h * .9 || heading.Right > w - h) return;
            for (int x = 0; x < w; x++)
                if (Pixel(x, 0) != paper || Pixel(x, h - 1) != paper || Pixel(x, h) != Pixel(0, h)) return;
            if (!HasRaisedDialogFooter(result.Lines, source, token)) return;
            OrderCaptionedDialog(result, source);
            if (result.IsCaptionedDialog)
                result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return;
        }
        if (!hasCross) return;
        if (caption.Length != 2) return;
        var title = caption[0];
        var close = caption[1];
        var box = close.Bounds;
        if (close.Text is not ("X" or "x" or "×" or "><") || close.Words.Count != 1 ||
            Math.Abs(box.Top + box.Height / 2 - h / 2f) > h * .12 ||
            Math.Abs(w - box.Right + box.Width / 2 - .7 * h) > h * .18 + 1 ||
            box.Width < .22 * h || box.Width > .55 * h || box.Height < .22 * h || box.Height > .55 * h ||
            title.Words.Count == 0 || title.Bounds.Top < h * .12 || title.Bounds.Bottom > h * .9 ||
            title.Bounds.Right > w - 2 * h) return;
        for (int x = 0; x < w; x++)
            if (Pixel(x, 0) != paper || Pixel(x, h - 1) != paper || Pixel(x, h) != Pixel(0, h)) return;

        Rectangle Ink(int start, int end, out int colored)
        {
            colored = 0;
            int left = end, right = start, top = h, bottom = 0;
            for (int y = 0; y < h; y++)
            for (int x = start; x < end; x++)
            {
                int p = Pixel(x, y);
                if (p == paper) continue;
                if (Math.Abs((p & 255) - ((p >> 16) & 255)) > 32) colored++;
                left = Math.Min(left, x);
                right = Math.Max(right, x + 1);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y + 1);
            }
            return Rectangle.FromLTRB(left, top, right, bottom);
        }
        var icon = Ink(0, h * 9 / 10, out int color);
        if (color < h * h / 64 || icon.Left < .1 * h || icon.Right >= .9 * h ||
            icon.Width < .3 * h || icon.Width > .65 * h || icon.Height < .3 * h || icon.Height > .65 * h ||
            Math.Abs(icon.Top + icon.Height / 2f - h / 2f) > .15 * h) return;
        var cross = Ink(w - h * 5 / 4, w, out _);
        if (cross.Width < .22 * h || cross.Width > .48 * h || Math.Abs(cross.Width - cross.Height) > 1 ||
            !RectangleF.Inflate(box, 2, 2).Contains(cross)) return;
        if (!DrawnCross(cross, Pixel, paper)) return;
        // Some application icons have transparent top and bottom margins.
        // Restore that square before checking the full native color raster.
        // A colored initial in the same position must remain editable.
        var square = new Rectangle(icon.Left, icon.Top - (icon.Width - icon.Height + 1) / 2,
            icon.Width, icon.Width);
        icon = MatchListGraphic(source, new Rectangle(0, 0, h, h), square, Rectangle.Empty, token);
        if (icon.IsEmpty) return;
        var first = title.Words[0];
        bool prefix = RectangleF.Inflate(icon, 2, 2).Contains(first.Bounds);
        if (prefix && (title.Words.Count < 2 || !title.Text.StartsWith(first.Text + " ", StringComparison.Ordinal) ||
            !title.ExcludedGraphicBounds.IsEmpty)) return;
        float label = title.Words[prefix ? 1 : 0].Bounds.Left;
        if (label < h * .92 || label > h * 1.6 || label < icon.Right + 2) return;
        token.ThrowIfCancellationRequested();
        if (prefix)
        {
            title.Words.RemoveAt(0);
            title.Text = title.Text[first.Text.Length..].TrimStart();
            title.Bounds = title.Words.Select(word => word.Bounds).Aggregate(RectangleF.Union);
            title.ExcludedGraphicBounds = icon;
        }
        if (!result.ProtectedGraphics.Contains(icon)) result.ProtectedGraphics.Add(icon);
        if (!result.ProtectedGraphics.Contains(cross)) result.ProtectedGraphics.Add(cross);
        result.Lines.Remove(close);
        if (!result.IsCodeLayout) OrderCaptionedDialog(result, source);
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        if (!result.IsCodeLayout && result.Lines.Count <= 32)
            VerifyWindowRuns(result, source, h, token);
    }

    // An isolated separator between two words can fall below the OCR
    // engine's minimum glyph height. Require centered ink in a wide gap
    // and a matching render of the entire line before restoring it.
    private static void RecoverDialogDashes(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        int probes = 0;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Words.Count is < 2 or > 24 || line.Text.Length > 100 ||
                line.Bounds.Height is < 8 or > 30 || line.Bounds.Width > 900 ||
                !line.RecognitionClipBounds.IsEmpty || !line.ExcludedGraphicBounds.IsEmpty ||
                line.Words.Any(word => word.Footprint != null) ||
                string.Join(" ", line.Words.Select(word => word.Text)) != line.Text) continue;
            for (int i = 1; i < line.Words.Count; i++)
            {
                var previous = line.Words[i - 1].Bounds;
                var next = line.Words[i].Bounds;
                float gap = next.Left - previous.Right;
                if (gap < .8 * line.Bounds.Height || gap > 2.4 * line.Bounds.Height) continue;
                var box = Rectangle.Ceiling(RectangleF.Inflate(line.Bounds, 3, 3));
                if (!new Rectangle(Point.Empty, source.Size).Contains(box) ||
                    result.ProtectedGraphics.Any(r => r.IntersectsWith(box)) ||
                    result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(box))) continue;
                var candidate = string.Join(" ", line.Words.Take(i).Select(word => word.Text)
                    .Append("-").Concat(line.Words.Skip(i).Select(word => word.Text)));
                if (Crop(source, new TextLineRegion { Text = candidate }, box) is not { } run) continue;
                int start = (int)Math.Ceiling(previous.Right) - run.Area.Left + 1;
                int end = (int)next.Left - run.Area.Left - 1;
                if (start < 0 || end > run.W) continue;
                int left = end, right = start, top = run.H, bottom = 0;
                for (int x = start; x < end; x++)
                for (int y = 0; y < run.H; y++)
                {
                    if (run.Ink[y * run.W + x] == run.Paper) continue;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x + 1);
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y + 1);
                }
                if (left <= start || right >= end || right - left < 3 || bottom - top is < 1 or > 4 ||
                    Math.Abs(top + bottom - run.H) > run.H * .4) continue;
                if (++probes > 3) return;
                using var canvas = new Bitmap(run.W + 64, Cell);
                using var graphics = Graphics.FromImage(canvas);
                using var face = FindCellFont(run, canvas, graphics, token);
                if (face == null) continue;
                var dash = new Rectangle(run.Area.Left + left, run.Area.Top + top, right - left, bottom - top);
                line.Words.Insert(i, new TextWordRegion { Text = "-", Bounds = dash });
                line.Text = candidate;
                break;
            }
        }
    }

    // Use a separate aligned run to identify the typeface. Verify the
    // entire combined line, including the space after a numbered prefix.
    private static void VerifyWindowRuns(TextRecognitionResult result, Bitmap source, int bar, CancellationToken token)
    {
        var runs = new List<(Strip Strip, TextLineRegion First, TextLineRegion? Second)>();
        bool Eligible(TextLineRegion l) => l.Bounds.Top > bar && l.Bounds.Height is >= 6 and <= 28 &&
            l.Text.Length is >= 1 and <= 110 && l.Text.All(c => c is >= ' ' and <= '~') &&
            l.RecognitionClipBounds.IsEmpty && l.ExcludedGraphicBounds.IsEmpty &&
            l.Words.Count > 0 && l.Words.All(w => w.Footprint == null);
        static float Mid(RectangleF r) => r.Top + r.Height / 2;
        var lines = result.Lines;
        for (int i = 0; i < lines.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var first = lines[i];
            if (!Eligible(first)) continue;
            var bounds = first.Bounds;
            string text = first.Text;
            TextLineRegion? second = null;
            if (text.Length <= 5 &&
                text[^1] is '.' or ')' && text.Length > 1 && text[..^1].All(char.IsAsciiDigit))
            {
                // Native reading order may put all list numbers in their
                // own column. Require a unique neighbor on the same row.
                var neighbors = lines.Where(l => Eligible(l) && l.Bounds.Left - bounds.Right >= 1 &&
                    l.Bounds.Left - bounds.Right < l.Bounds.Height &&
                    Math.Abs(Mid(bounds) - Mid(l.Bounds)) < bounds.Height * .3).ToArray();
                if (neighbors.Length == 1)
                {
                    second = neighbors[0];
                    text += " " + second.Text;
                    bounds = RectangleF.Union(bounds, second.Bounds);
                }
            }
            if (bounds.Width is < 10 or > 900 || text.Length < 3) continue;
            var box = Rectangle.Ceiling(RectangleF.Inflate(bounds, 4, 3));
            if (!new Rectangle(Point.Empty, source.Size).Contains(box) ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(box)) ||
                lines.Any(l => l != first && l != second && l.Bounds.IntersectsWith(box))) continue;
            if (Crop(source, new TextLineRegion { Text = text }, box) is { } run)
                runs.Add((run, first, second));
        }
        if (runs.Count < 2) return;
        using var canvas = new Bitmap(960, Cell);
        using var g = Graphics.FromImage(canvas);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        var budget = new WorkBudget();
        int attempts = 0;
        var verified = new List<(TextLineRegion First, TextLineRegion? Second, TextLineRegion Row)>();
        var continuations = runs.Where(r => r.Second != null).Select(r => r.Second).ToHashSet();
        foreach (var (run, first, second) in runs)
        {
            if (continuations.Contains(first)) continue;
            token.ThrowIfCancellationRequested();
            if (budget.Exhausted || attempts >= 10) break;
            if (second == null && !first.Text.Any(char.IsAsciiDigit) && !first.Text.Any(char.IsPunctuation)) continue;
            var samples = runs.Where(r => r.Second == null && r.First != first && r.First.Text.Length >= 5 &&
                    r.Strip.Paper == run.Paper && Math.Abs(r.Strip.Pen - run.Pen) < 20 &&
                    Math.Abs(r.Strip.H - run.H) <= 5 &&
                    (Math.Abs(r.Strip.Area.Left - run.Area.Left) <= 3 ||
                     Math.Abs(Mid(r.Strip.Area) - Mid(run.Area)) <= 3))
                .OrderByDescending(r => r.First.Text.Length).Take(2).Select(r => r.Strip).ToArray();
            if (samples.Length == 0) continue;
            attempts++;
            string original = run.Row.Text;
            if (!ReadProportionalCells(new[] { run }, samples, canvas, g, format, budget, token)) continue;
            if (second == null ? run.Row.Text == original : run.Row.Text != original) continue;
            verified.Add((first, second, run.Row));
        }
        // A missed token may leave two complete fragments. Keep both
        // verbatim and require visible ink and an exact full-line proof
        // before replacing the apparent column gap with recovered text.
        var occupied = verified.SelectMany(v => new[] { v.First, v.Second }).ToHashSet();
        foreach (var (left, first, following) in runs)
        {
            token.ThrowIfCancellationRequested();
            if (budget.Exhausted || attempts >= 12) break;
            if (following != null || occupied.Contains(first) || continuations.Contains(first)) continue;
            var right = runs.Where(r => r.Second == null && !occupied.Contains(r.First) &&
                !continuations.Contains(r.First) && r.Strip.Paper == left.Paper &&
                Math.Abs(r.Strip.Pen - left.Pen) <= 10 &&
                Math.Abs(r.Strip.Area.Bottom - left.Area.Bottom) <= 4 &&
                r.Strip.Area.Left - left.Area.Right >= left.H &&
                r.Strip.Area.Left - left.Area.Right <= 12 * left.H).ToArray();
            if (right.Length != 1) continue;
            var second = right[0].First;
            var area = Rectangle.Union(left.Area, right[0].Strip.Area);
            var box = Rectangle.Inflate(area, 3, 3);
            if (area.Width > 900 || !new Rectangle(Point.Empty, source.Size).Contains(box) ||
                result.ProtectedGraphics.Any(p => p.IntersectsWith(box)) ||
                lines.Any(l => l != first && l != second && l.Bounds.IntersectsWith(box))) continue;
            var row = new TextLineRegion { Text = first.Text + " " + second.Text };
            if (Crop(source, row, box) is not { } full || full.Area.Left != area.Left ||
                full.Area.Right != area.Right || full.Paper != left.Paper ||
                !Enumerable.Range(0, full.H).Any(y => full.Ink.AsSpan(y * full.W + left.W,
                    right[0].Strip.Area.Left - left.Area.Right).ContainsAnyExcept(full.Paper))) continue;
            var seed = runs.FirstOrDefault(r => r.Second == null && r.First != first &&
                r.First.Text.Length >= 6 && r.Strip.Paper == full.Paper &&
                Math.Abs(r.Strip.Pen - full.Pen) <= 10 && Math.Abs(r.Strip.H - full.H) <= 4 &&
                Math.Abs(r.Strip.Area.Left - full.Area.Left) <= 3).Strip;
            if (seed == null) continue;
            attempts++;
            if (!ReadProportionalCells(new[] { full }, new[] { seed }, canvas, g, format, budget, token) ||
                row.Text.Length <= first.Text.Length + second.Text.Length + 2 ||
                !row.Text.StartsWith(first.Text + " ", StringComparison.Ordinal) ||
                !row.Text.EndsWith(" " + second.Text, StringComparison.Ordinal)) continue;
            occupied.Add(first);
            occupied.Add(second);
            verified.Add((first, second, row));
        }
        if (verified.Count == 0) return;
        token.ThrowIfCancellationRequested();
        foreach (var (first, second, row) in verified)
        {
            first.Text = row.Text;
            first.Bounds = row.Bounds;
            first.Words.Clear();
            first.Words.AddRange(row.Words);
            if (second != null) lines.Remove(second);
        }
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
    }

    private static bool HasRaisedDialogFooter(List<TextLineRegion> lines, Bitmap source, CancellationToken token)
    {
        int w = source.Width, bottom = source.Height, offset = Math.Max(0, bottom - 160);
        var last = lines.MaxBy(l => l.Bounds.Bottom)!.Bounds;
        if (last.Height is < 7 or > 36 || bottom - last.Bottom > 4 * last.Height) return false;
        var footer = lines.Where(l => Math.Abs(l.Bounds.Top - last.Top) < last.Height * .4)
            .OrderBy(l => l.Bounds.Left).ToArray();
        if (footer.Length is < 2 or > 3 || footer.Any(l => l.Text.Length > 24 || l.Words.Count > 4 ||
            l.Bounds.Left < 4 || l.Bounds.Right > w - 4 || l.Bounds.Top <= offset || l.Bounds.Bottom >= bottom)) return false;
        int bodyEnd = (int)Math.Ceiling(lines.Except(footer).Max(l => l.Bounds.Bottom));
        if (bodyEnd + last.Height >= last.Top) return false;
        var pixels = TextRecognition.ReadPixels(source, Rectangle.FromLTRB(0, offset, w, bottom));
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * ((y - offset) * w + x));
        int Green(int color) => (color >> 8) & 255;
        int frameTop = -1, frameBottom = -1, previousRight = -1;
        foreach (var line in footer)
        {
            token.ThrowIfCancellationRequested();
            var label = line.Bounds;
            int cx = (int)(label.Left + label.Width / 2), cy = (int)(label.Top + label.Height / 2);
            int fill = At((int)label.Left - 3, cy);
            int y = (int)Math.Ceiling(label.Bottom);
            while (y < bottom && At(cx, y) == fill) y++;
            if (y >= bottom || y - label.Bottom > 2 * label.Height) return false;
            // The inset shadow may be lighter than the outer bottom edge.
            while (y + 1 < bottom && Green(At(cx, y + 1)) < Green(At(cx, y))) y++;
            int shadow = At(cx, y);
            if (Green(fill) - Green(shadow) < 50) return false;
            int left = cx, right = cx, top = y;
            while (left > 0 && At(left - 1, y) == shadow) left--;
            while (right + 1 < w && At(right + 1, y) == shadow) right++;
            while (top > offset && At(right, top - 1) == shadow) top--;
            if (left <= previousRight || left >= label.Left - 3 || right <= label.Right + 3 ||
                top <= bodyEnd || top >= label.Top - 2 || y - top < 15 || y - top > 96 ||
                right - left < (y - top) * 1.4 || Math.Abs(left + right - 2 * cx) > 8 ||
                Math.Abs(y + top - 2 * cy) > 8 || frameTop >= 0 && (top != frameTop || y != frameBottom)) return false;
            int light = At(left, top);
            if (Green(light) <= Green(fill)) return false;
            for (int x = left; x < right; x++) if (At(x, top) != light) return false;
            for (int j = top; j < y; j++) if (At(left, j) != light) return false;
            frameTop = top;
            frameBottom = y;
            previousRight = right;
        }
        for (int y = Math.Max(bodyEnd, offset + 1); y < frameTop; y++)
        {
            int rule = At(0, y);
            if (rule == At(0, y - 1) || rule == At(0, y + 1)) continue;
            if (Enumerable.Range(1, w - 1).All(x => At(x, y) == rule)) return true;
        }
        return false;
    }

    // Native OCR may read the right side of a dialog as a separate column.
    // Accept non-overlapping rows above paired controls or a framed input.
    private static void OrderCaptionedDialog(TextRecognitionResult result, Bitmap source, int maxRowItems = 4)
    {
        var size = source.Size;
        var lines = result.Lines;
        if (lines.Count is < 5 or > 24) return;
        static float Center(TextLineRegion l) => l.Bounds.Top + l.Bounds.Height / 2;
        var sorted = lines.OrderBy(Center).ToArray();
        int start = 0;
        while (start < sorted.Length)
        {
            int end = start + 1;
            var anchor = sorted[start].Bounds;
            while (end < sorted.Length && Center(sorted[end]) - Center(sorted[start]) <=
                .4 * Math.Min(anchor.Height, sorted[end].Bounds.Height)) end++;
            // Four compact fields can share a form row or a tab strip.
            if (end - start > (end == sorted.Length ? 3 : maxRowItems)) return;
            Array.Sort(sorted, start, end - start, Comparer<TextLineRegion>.Create(
                (a, b) => a.Bounds.Left.CompareTo(b.Bounds.Left)));
            for (int i = start; i < end; i++)
            {
                var r = sorted[i].Bounds;
                if (i > start && r.Left - sorted[i - 1].Bounds.Right < r.Height ||
                    end < sorted.Length && r.Bottom > sorted[end].Bounds.Top) return;
            }
            if (end == sorted.Length)
            {
                var button = sorted[^1];
                if (size.Height - button.Bounds.Bottom > button.Bounds.Height * 4) return;
                if (end - start == 1)
                {
                    if (!HasBottomInput(source, button.Bounds)) return;
                }
                else if (button.Text.Length > 20 || button.Words.Count > 3 ||
                    size.Width - button.Bounds.Right > button.Bounds.Height * 6 ||
                    end - start == 3 && (sorted[^2].Bounds.Left < size.Width / 2 ||
                        sorted[^2].Text.Length > 20 || sorted[^2].Words.Count > 3)) return;
            }
            start = end;
        }
        lines.Clear();
        lines.AddRange(sorted);
        result.IsCaptionedDialog = true;
    }

    private static bool HasBottomInput(Bitmap source, RectangleF label)
    {
        if (label.Left > source.Width / 5 || label.Height is < 7 or > 40) return false;
        int w = source.Width;
        int top = Math.Max(0, (int)(label.Top - 2 * label.Height));
        int bottom = Math.Min(source.Height, (int)(label.Bottom + 2 * label.Height));
        if (top >= bottom || label.Bottom >= bottom) return false;
        var pixels = TextRecognition.ReadPixels(source, Rectangle.FromLTRB(0, top, w, bottom));
        int At(int x, int y) => BitConverter.ToInt32(pixels, 4 * ((y - top) * w + x));
        int mid = (int)(label.Top + label.Height / 2);
        int left = (int)label.Left - 3;
        if (left < 2 || mid < top) return false;
        int paper = At(left, mid);
        while (left > 0 && At(left, mid) == paper) left--;
        if (left == 0) return false;
        int edge = At(left, mid);
        int upper = mid, lower = mid;
        while (upper > top && At(left, upper - 1) == edge) upper--;
        while (lower + 1 < bottom && At(left, lower + 1) == edge) lower++;
        if (upper >= label.Top || lower <= label.Bottom) return false;
        for (int x = left + 1; x < w; x++)
        {
            if (At(x, upper) != edge || At(x, lower) != edge) return false;
            if (x < w * .85 || x <= label.Right || At(x, mid) != edge) continue;
            for (int y = upper; y <= lower; y++)
                if (At(x, y) != edge) return false;
            return true;
        }
        return false;
    }
}
