#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Ocr;
using NativeLine = SnipStudio.TextLineRegion;
using NativeResult = SnipStudio.TextRecognitionResult;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    // Allow one bounded worker sheet even when the desktop image itself
    // exceeds the worker's input dimensions. Missing ink gets first choice.
    private const int RetryLimit = 12;
    private const int SheetPadding = 5;
    private sealed record Tile(Rectangle Source, Rectangle Slot);
    internal sealed record ReviewSheet(Size Size, byte[] Gray, Rectangle[] Slots, Rectangle[] Sources);

    internal static List<Rectangle> SelectReviewRegions(NativeResult primary, Rectangle[] detected,
        List<Rectangle> missing, List<Row> independent, CancellationToken token)
    {
        var proposed = missing.Concat(detected).Concat(primary.Lines.Select(l => Rectangle.Round(l.Bounds)));
        var regions = new List<Rectangle>();
        int columns = 0;
        foreach (var area in proposed)
        {
            token.ThrowIfCancellationRequested();
            if (area.Width < 3 || area.Height < 4 || area.Width > 1760 || area.Height > 72 ||
                primary.ProtectedGraphics.Any(g => g.IntersectsWith(area)) ||
                independent.Any(row => Covers(row.Bounds.ToRectangle(), area)) ||
                regions.Any(r => Covers(r, area) || Covers(area, r))) continue;
            // The worker normalizes each strip to a fixed height. Long lines
            // cost much more than labels, even if their source heights match.
            // Missing ink is queued first and never skipped for this budget.
            int cost = Math.Min(2250, (int)Math.Ceiling(48d * (area.Width + 4) / (area.Height + 4)));
            if (primary.Lines.Count >= 10 && primary.DetectedGrid == null &&
                columns + cost > 10500 && !missing.Contains(area)) continue;
            columns += cost;
            regions.Add(area);
            if (regions.Count == MaximumSparseRows) break;
        }
        return regions;
    }

    private static async Task ReviewRegionsAsync(NativeResult primary, Size size, byte[] gray,
        Response? panel, string root, string host, CancellationToken token)
    {
        if (primary.Lines.Count > 2048) return;
        var detected = DetectTextRegions(size, gray, token);
        var coverage = primary.Lines.SelectMany(line => line.Words).Select(word => word.Bounds).ToArray();
        var missing = UncoveredInk(detected, coverage, primary.ProtectedGraphics, size, gray, token);
        var independent = panel?.Rows is { Length: > 0 and <= 64 } ? AgreeingRows(panel.Rows)
            .Where(row => CreateLine(row, new Rectangle(Point.Empty, size)) != null).ToList() : [];
        var regions = SelectReviewRegions(primary, detected, missing, independent, token);
        primary.IndependentRegions = independent.Count;
        if (regions.Count > 0)
        {
            var sheet = MakeReviewSheet(size, gray, regions, token);
            if (sheet.Slots.Length > 0)
            {
                byte[] request = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    width = sheet.Size.Width, height = sheet.Size.Height, gray = sheet.Gray,
                    sparseColumn = ToBox(new Rectangle(Point.Empty, sheet.Size)),
                    sparseRows = sheet.Slots.Select(ToBox).ToArray()
                }, Json);
                var response = await ReadLocalResponseAsync<Response>(root, host, request, token).ConfigureAwait(false);
                primary.IndependentRegions += sheet.Slots.Length;
                independent.AddRange(MapReviewRows(sheet, response));
                RememberWeakTokens(primary, sheet, response, token);
            }
        }
        RememberReadings(primary, independent, token);
        if (missing.Count == 0 && independent.Count == 0) return;

        var differences = FindSpanDifferences(primary, independent, size, token).ToArray();
        var targets = missing.Concat(differences.Select(d => d.Area)).Concat(FindDisagreements(primary, independent, token)
            .Select(box => Rectangle.FromLTRB((int)Math.Floor(box.Left), (int)Math.Floor(box.Top),
                (int)Math.Ceiling(box.Right), (int)Math.Ceiling(box.Bottom))))
            .Distinct().Take(RetryLimit).ToArray();
        if (targets.Length == 0) return;
        OcrEngine? engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine == null || !engine.RecognizerLanguage.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            var english = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault(language =>
                language.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase));
            engine = english == null ? null : OcrEngine.TryCreateFromLanguage(english);
        }
        if (engine == null) return;
        var retries = new List<Row>();
        foreach (var area in targets)
        {
            token.ThrowIfCancellationRequested();
            if (!new Rectangle(Point.Empty, size).Contains(area) || area.Width < 3 || area.Height < 4 ||
                area.Width > 1100 || area.Height > 72 || primary.ProtectedGraphics.Any(g => g.IntersectsWith(area))) continue;
            var prepared = NormalizeRegion(size, gray, area);
            primary.RetriedRegions++;
            foreach (var (scale, inverse) in new[] { (2, false), (3, false), (2, true) })
            {
                token.ThrowIfCancellationRequested();
                using var view = PrepareRetry(prepared, area.Size, scale, inverse);
                if (view.Width > OcrEngine.MaxImageDimension || view.Height > OcrEngine.MaxImageDimension) continue;
                var crop = Rectangle.Inflate(area, SheetPadding, SheetPadding);
                var pass = await TextRecognition.RecognizePixelsAsync(engine, TextRecognition.ReadPixels(view),
                    size, crop, view.Size, token).ConfigureAwait(false);
                TextRecognition.RecordRecoveryRead(primary, pass);
                if (pass.Lines.Count != 1 || Math.Abs(pass.TextAngle ?? 0) > 2) continue;
                var line = pass.Lines[0];
                if (!Valid(line.Bounds, new Rectangle(Point.Empty, size)) || !Covers(line.Bounds, area)) continue;
                retries.Add(new Row(line.Text, RegionBox(line.Bounds),
                    line.Words.Select(w => new Word(w.Text, RegionBox(w.Bounds))).ToArray(), 1, 1));
            }
        }

        RememberReadings(primary, retries, token);
        int changes = ReconcileSpans(differences.ToList(), retries);
        changes += ReconcileWords(primary, independent, retries, token);
        foreach (var area in missing.Take(RetryLimit))
            if (InsertVerifiedRegion(primary, area, independent, retries)) changes++;
        if (changes > 0) RecordRecovery(primary, new Response("regions", null, independent.ToArray()));
    }

    private static void RememberReadings(NativeResult primary, List<Row> rows, CancellationToken token)
    {
        foreach (var row in ConsensusReads(rows, token))
        foreach (var word in row.Words)
        {
            if (primary.ReviewReads.Count >= 4096) return;
            primary.ReviewReads.Add((word.Text, word.Bounds.ToRectangle(), word.Weak));
        }
    }

    private static Box RegionBox(RectangleF b) => new(b.X, b.Y, b.Width, b.Height);
    private static bool Covers(RectangleF region, RectangleF target)
    {
        var intersection = RectangleF.Intersect(region, target);
        return intersection.Width >= target.Width * .75 && intersection.Height >= target.Height * .6;
    }

    internal static List<Rectangle> UncoveredInk(Rectangle[] regions, RectangleF[] known,
        List<RectangleF> graphics, Size size, byte[] gray, CancellationToken token)
    {
        var output = new List<Rectangle>();
        foreach (var box in regions.Take(1024))
        {
            token.ThrowIfCancellationRequested();
            if (box.Width > 4096 || box.Height < 5 || !new Rectangle(Point.Empty, size).Contains(box)) continue;
            var spans = known.Where(w => RectangleF.Intersect(w, box).Height >= Math.Min(w.Height, box.Height) * .5f)
                .OrderBy(w => w.Left);
            int start = box.Left;
            foreach (var span in spans)
            {
                AddGap(start, (int)Math.Floor(span.Left) - 1);
                start = Math.Max(start, (int)Math.Ceiling(span.Right) + 1);
                if (start >= box.Right) break;
            }
            AddGap(start, box.Right);
            if (output.Count >= RetryLimit) break;

            void AddGap(int left, int right)
            {
                if (right - left < Math.Max(4, box.Height / 2) || output.Count >= RetryLimit) return;
                var gap = Rectangle.FromLTRB(left, box.Top, right, box.Bottom);
                if (graphics.Any(g => g.IntersectsWith(gap))) return;
                var mask = NormalizeRegion(size, gray, gap);
                int lo = right, hi = left, pixels = 0;
                for (int k = 0; k < mask.Length; k++)
                {
                    if (mask[k] > 160) continue;
                    pixels++;
                    int x = left + k % gap.Width;
                    lo = Math.Min(lo, x);
                    hi = Math.Max(hi, x + 1);
                }
                if (pixels >= 8 && hi - lo >= Math.Max(4, gap.Height / 2) && hi - lo <= 1100 &&
                    !output.Any(r => r.IntersectsWith(gap)))
                    output.Add(Rectangle.FromLTRB(lo, gap.Top, hi, gap.Bottom));
            }
        }
        return output;
    }

    // Normalize each region against its dominant paper shade. This allows
    // opposite polarities in a single capture and keeps the source untouched.
    private static byte[] NormalizeRegion(Size size, byte[] gray, Rectangle area)
    {
        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        int peak = 0;
        for (int y = area.Top; y < area.Bottom; y++)
        for (int x = area.Left; x < area.Right; x++)
        {
            byte value = gray[y * size.Width + x];
            if (++histogram[value] > histogram[peak]) peak = value;
        }
        int darkest = 0, lightest = 255;
        while (darkest < peak && histogram[darkest] == 0) darkest++;
        while (lightest > peak && histogram[lightest] == 0) lightest--;
        bool dark = lightest - peak > peak - darkest;
        int range = Math.Max(18, dark ? lightest - peak : peak - darkest);
        var copy = new byte[area.Width * area.Height];
        int i = 0;
        for (int y = area.Top; y < area.Bottom; y++)
        for (int x = area.Left; x < area.Right; x++)
        {
            int delta = gray[y * size.Width + x] - peak;
            copy[i++] = (byte)Math.Clamp(255 - (dark ? delta : -delta) * 255 / range, 0, 255);
        }
        return copy;
    }

    internal static ReviewSheet MakeReviewSheet(Size size, byte[] gray, IEnumerable<Rectangle> regions, CancellationToken token)
    {
        var tiles = new List<Tile>();
        int width = 0, height = 0;
        foreach (var area in regions)
        {
            token.ThrowIfCancellationRequested();
            if (area.Width < 3 || area.Height < 4 || !new Rectangle(Point.Empty, size).Contains(area)) continue;
            float scale = Math.Min(1, Math.Min(30f / area.Height, 1750f / area.Width));
            int w = (int)Math.Round(area.Width * scale), h = (int)Math.Round(area.Height * scale);
            if (w < 3 || h < 4) continue;
            var slot = new Rectangle(0, height, w + 2 * SheetPadding, h + 2 * SheetPadding);
            if (slot.Bottom > 900 || tiles.Count == MaximumSparseRows) break;
            tiles.Add(new(area, slot));
            height = slot.Bottom;
            width = Math.Max(width, slot.Width);
        }
        var pixels = new byte[width * height];
        Array.Fill(pixels, (byte)255);
        foreach (var (area, slot) in tiles)
        {
            token.ThrowIfCancellationRequested();
            var normalized = NormalizeRegion(size, gray, area);
            int w = slot.Width - 2 * SheetPadding, h = slot.Height - 2 * SheetPadding;
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                pixels[(slot.Top + SheetPadding + y) * width + x + SheetPadding] =
                    normalized[(y * area.Height / h) * area.Width + x * area.Width / w];
        }
        return new(new Size(width, height), pixels, tiles.Select(t => t.Slot).ToArray(), tiles.Select(t => t.Source).ToArray());
    }

    // Averaging one weak character into a short label can drop the whole row below
    // the correction threshold. Keep only the weak offsets for matching words.
    // These observations cannot vote for an edit or supply a suggested spelling.
    internal static void RememberWeakTokens(NativeResult primary, ReviewSheet sheet, Response? response,
        CancellationToken token)
    {
        HashSet<string>? originals = null;
        foreach (var row in MapReviewRows(sheet, response, weakOnly: true))
        {
            token.ThrowIfCancellationRequested();
            originals ??= primary.Lines.SelectMany(line => line.Words).Select(w => w.Text).ToHashSet(StringComparer.Ordinal);
            foreach (var word in row.Words)
            {
                if (primary.WeakReadings.Count >= 512) return;
                if (word.Weak is { Length: > 0 and <= 128 } && originals.Contains(word.Text))
                    primary.WeakReadings.Add((word.Text, word.Bounds.ToRectangle(), word.Weak));
            }
        }
    }

    internal static IEnumerable<Row> MapReviewRows(ReviewSheet sheet, Response? response, bool weakOnly = false)
    {
        var frame = new Rectangle(Point.Empty, sheet.Size);
        if (response is not { Kind: "sparse-column", Rows.Length: > 0 and <= MaximumSparseRows } ||
            response.Panel?.ToRectangle() != frame) yield break;
        var rows = weakOnly ? response.Rows.Where(row => row?.Bounds != null && row.Agreement >= 2 &&
            row.Confidence is >= .75 and < .95 && row.Text is { Length: > 0 and <= 512 } &&
            !row.Text.Any(char.IsControl) && row.Words is { Length: > 0 and <= 128 } &&
            row.Words.Any(word => word?.Weak is { Length: > 0 })) : AgreeingRows(response.Rows);
        foreach (var row in rows)
        {
            int i = Array.FindIndex(sheet.Slots, s => ((RectangleF)s).Contains(row.Bounds.ToRectangle()));
            if (i < 0) continue;
            var tile = Rectangle.Inflate(sheet.Slots[i], -SheetPadding, -SheetPadding);
            var src = sheet.Sources[i];
            if (CreateLine(row, tile) == null) continue;
            Box Map(Box box)
            {
                float sx = (float)src.Width / tile.Width, sy = (float)src.Height / tile.Height;
                return new(src.Left + (box.X - tile.Left) * sx, src.Top + (box.Y - tile.Top) * sy,
                    box.Width * sx, box.Height * sy);
            }
            yield return row with { Bounds = Map(row.Bounds), Words = row.Words.Select(w => w with { Bounds = Map(w.Bounds) }).ToArray() };
        }
    }

    private static Bitmap PrepareRetry(byte[] normalized, Size size, int scale, bool inverse)
    {
        using var input = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        var bits = input.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int[] pixels = new int[size.Width];
            for (int y = 0; y < size.Height; y++)
            {
                for (int x = 0; x < size.Width; x++)
                {
                    int sample = normalized[y * size.Width + x];
                    if (scale == 3) sample = Math.Max(0, 255 - (255 - sample) * 3 / 2);
                    pixels[x] = unchecked((int)0xff000000) | (inverse ? 255 - sample : sample) * 0x010101;
                }
                Marshal.Copy(pixels, 0, IntPtr.Add(bits.Scan0, y * bits.Stride), size.Width);
            }
        }
        finally { input.UnlockBits(bits); }
        var output = new Bitmap((size.Width + SheetPadding * 2) * scale, (size.Height + SheetPadding * 2) * scale);
        using var g = Graphics.FromImage(output);
        g.Clear(inverse ? Color.Black : Color.White);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(input, SheetPadding * scale, SheetPadding * scale, size.Width * scale, size.Height * scale);
        return output;
    }

    internal static bool InsertVerifiedRegion(NativeResult primary, Rectangle gap,
        IReadOnlyList<Row> independent, IReadOnlyList<Row> retries)
    {
        // Do not reinsert a graphic or overlap even part of an existing word.
        if (primary.ProtectedGraphics.Any(g => g.IntersectsWith(gap)) ||
            primary.Lines.Any(l => l.ExcludedGraphicBounds.IntersectsWith(gap) ||
                l.Words.Any(w => w.Bounds.IntersectsWith(gap)))) return false;
        bool Aligned(Row r) => Covers(r.Bounds.ToRectangle(), gap) && Covers(gap, r.Bounds.ToRectangle()) &&
            CreateLine(r, Rectangle.Inflate(gap, 2, 2)) != null;
        var votes = retries.Where(Aligned).Distinct<Row>(ReferenceEqualityComparer.Instance).ToArray();
        if (votes.Length < 2) return false;
        var winner = votes.GroupBy(r => r.Text, StringComparer.Ordinal).OrderByDescending(g => g.Count()).First();
        if (winner.Count() < 2 || winner.Key.Length > 200 || winner.Key.Any(char.IsControl) ||
            winner.Key.Count(char.IsLetterOrDigit) < 2) return false;
        var supporting = independent.Where(r => r.Confidence >= .95 && Aligned(r)).ToArray();
        if (supporting.Any(r => r.Text != winner.Key)) return false;
        if (supporting.Length == 0 && (winner.Count() < 3 || winner.Key.Length < 4 ||
            winner.Key.Any(char.IsDigit))) return false;
        var recovered = CreateLine(winner.First(), Rectangle.Inflate(gap, 2, 2))!;
        if (primary.ProtectedGraphics.Any(g => g.IntersectsWith(recovered.Bounds)) ||
            primary.Lines.Any(l => l.ExcludedGraphicBounds.IntersectsWith(recovered.Bounds) ||
                l.Words.Any(w => w.Bounds.IntersectsWith(recovered.Bounds)))) return false;
        if (primary.DetectedGrid is { } grid)
        {
            var key = grid.Locate(recovered.Bounds);
            if (key.Column < 0 || key.Row < 0 || !((RectangleF)grid.Cell(key.Column, key.Row)).Contains(recovered.Bounds) ||
                primary.Lines.Any(l => grid.Locate(l.Bounds) == key)) return false;
        }
        var neighbor = primary.Lines.FirstOrDefault(line => line.Bounds.IntersectsWith(recovered.Bounds));
        if (neighbor != null)
        {
            if (!neighbor.RecognitionClipBounds.IsEmpty || !neighbor.Bounds.Contains(recovered.Bounds) ||
                neighbor.Text != string.Join(" ", neighbor.Words.Select(w => w.Text))) return false;
            int next = neighbor.Words.FindIndex(w => w.Bounds.Left > recovered.Bounds.Right);
            if (next <= 0 || neighbor.Words[next - 1].Bounds.Right > recovered.Bounds.Left) return false;
            neighbor.Words.InsertRange(next, recovered.Words);
            neighbor.Text = string.Join(" ", neighbor.Words.Select(w => w.Text));
        }
        else
        {
            int index = primary.Lines.FindIndex(l => l.Bounds.Top > recovered.Bounds.Bottom ||
                (Math.Abs(l.Bounds.Top - recovered.Bounds.Top) < gap.Height * .5 && l.Bounds.Left > recovered.Bounds.Left));
            primary.Lines.Insert(index < 0 ? primary.Lines.Count : index, recovered);
        }
        primary.Available = true;
        if (string.IsNullOrWhiteSpace(primary.Language)) primary.Language = "en";
        primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(line => line.Text));
        return true;
    }
}
