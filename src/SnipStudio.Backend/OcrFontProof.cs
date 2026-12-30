#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace SnipStudio;

// Re-read flat Windows text when its actual typeface can be recovered.
// No dictionary or identifier pattern. A complete rendered line must
// reproduce the original ink, including punctuation and inter-word gaps.
// Finish each draw synchronously before comparing its pixels or reusing
// the canvas. A parameterless Flush can return while work is pending.
internal static partial class OcrFontProof
{
    // Each proof owns its layout. Neither alignment nor wrap flags from
    // another drawing operation should affect the width of a candidate.
    internal static StringFormat CreateProofFormat(StringFormatFlags extra = 0)
    {
        using var template = StringFormat.GenericTypographic;
        var format = (StringFormat)template.Clone();
        format.LineAlignment = format.Alignment = StringAlignment.Near;
        format.FormatFlags |= extra;
        return format;
    }

    private sealed record Strip(TextLineRegion Row, Rectangle Area, byte[] Ink, byte Paper, byte Pen)
    {
        internal int W => Area.Width;
        internal int H => Area.Height;
    }
    private sealed record Face(string Family, int Size, TextRenderingHint Hint);
    private sealed record Glyph(char Letter, Rectangle Box, float Advance, int Anchor, int First, byte[] Mask);
    private sealed record Atlas(Glyph[] Glyphs, float Space)
    {
        internal bool IdenticalStems { get; } =
            Glyphs.FirstOrDefault(c => c.Letter == 'I') is { } upper &&
            Glyphs.FirstOrDefault(c => c.Letter == 'l') is { } lower &&
            upper.Box.Size == lower.Box.Size && upper.Mask.AsSpan().SequenceEqual(lower.Mask);
    }
    private const int Cell = 40;
    private const int Pad = 5;

    // An isolated footer can be returned in the middle of a dialog's
    // message when native OCR treats individual buttons as columns.
    // Keep controls independently editable and order the footer last.
    private static void OrderDialogFooter(TextRecognitionResult result, Size size)
    {
        if (result.DetectedGrid!=null || result.IsCodeLayout ||
            result.Lines.Count is <5 or >24 || Math.Abs(result.TextAngle??0)>1) return;
        var last=result.Lines.MaxBy(l=>l.Bounds.Bottom)!.Bounds;
        if(last.Height<6 || size.Height-last.Bottom>last.Height*4) return;
        var footer=result.Lines.Where(l=>Math.Abs(l.Bounds.Bottom-last.Bottom)<=last.Height*.35)
            .OrderBy(l=>l.Bounds.Left).ToArray();
        if(footer.Length is <2 or >5 || footer.Any(l=>l.Text.Length>24 || l.Words.Count>4) ||
            footer.Zip(footer.Skip(1)).Any(p=>p.Second.Bounds.Left-p.First.Bounds.Right<last.Height) ||
            result.Lines.TakeLast(footer.Length).SequenceEqual(footer)) return;
        var body=result.Lines.Except(footer).ToArray();
        if(body.Length<3 || body.Zip(body.Skip(1)).Any(p=>p.First.Bounds.Bottom>p.Second.Bounds.Top) ||
            footer.Min(l=>l.Bounds.Top)-body[^1].Bounds.Bottom<last.Height*1.5) return;
        result.Lines.RemoveAll(footer.Contains);
        result.Lines.AddRange(footer);
        result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
    }

    internal static void FinishWindow(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.DetectedGrid != null || result.Lines.Count == 0 ||
            Math.Abs(result.TextAngle ?? 0) > 1) return;
        try
        {
            if (!result.IsCodeLayout) VerifyFileVersions(result, source, token);
            ProtectStandaloneControls(result, source, token);
            RecoverOmittedIdentifiers(result, source, token);
            ReviewInlineCodes(result, source, token);
            RecoverButtonLabels(result, source, token);
            OrderDialogFooter(result, source.Size);
            RecoverWindowCaption(result, source, token);
            RecoverMoneyRuns(result, source, token);
            RecoverNativeAlternates(result,source,token);
            RecoverPrintedSymbols(result,source,token);
            RecoverVerticalBars(result,source,token);
            RecoverDisplayPunctuation(result, source, token);
            RecoverAlignedClocks(result,source,token);
            RecoverFieldLabels(result, source, token);
            RecoverEditorStatus(result, source, token);
            RecoverPathList(result, source, token);
            RecoverNativePaths(result, source, token);
            RecoverTreeLabels(result, source, token);
            ProtectStatusIndicators(result, source, token);
            ProtectStatusPills(result, source, token);
            ProtectFormChoices(result, source, token);
            RecoverRadioControls(result, source, token);
            JoinMailHeader(result, source, token);
            OrderAttachmentHeader(result);
            SeparateCaptionIcon(result, source, token);
            RecoverTaggedLabels(result, source, token);
            RecoverInlineIntervals(result, source, token);
            RecoverPairedReadouts(result, source, token);
            RecoverPrintedIdentifiers(result, source, token);
            RecoverPrintedSeparators(result, source, token);
            RecoverClosingPunctuation(result, source, token);
            RecoverFractionalMeasurements(result, source, token);
            RecoverViewerHeader(result, source, token);
            RecoverMonoColumns(result, source, token);
            RecoverWordSpacing(result, source, token);
            RecoverMissingWord(result, source, token);
            RecoverNativeStops(result, source, token);
            VerifyInitials(result, source, token);
            RecoverItalicRuns(result, source, token);
            SeparateRepeatedRowIcons(result, source, token);
            RecoverCounts(result, source, token);
            RecoverNumericControls(result, source, token);
            RecoverEditFields(result, source, token);
            RecoverInterfaceRows(result, source, token);
            ProtectCommandGlyphs(result, source, token);
            RecoverActionStrip(result, source, token);
            RecoverEndControls(result, source, token);
            OrderNativeControls(result, source, token);
            RecoverSyntaxRows(result, source, token);
            OrderMessageAndAgenda(result, source, token);
            RecoverShortCells(result, source, token);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or ExternalException)
        {
            // Keep the existing OCR result when the native rasterizer is unavailable.
        }
    }

    // Native OCR can interleave the fields of a message header and read
    // each attachment top to bottom. Require a row of filenames directly
    // above their aligned sizes and a separate, already ordered body.
    private static void OrderAttachmentHeader(TextRecognitionResult result)
    {
        var lines = result.Lines;
        if (result.IsCodeLayout || result.IsCaptionedDialog || lines.Count is < 9 or > 100 ||
            lines.Any(l => l.Bounds.Height < 5 || !l.RecognitionClipBounds.IsEmpty ||
                l.Words.Any(w => w.Footprint != null))) return;
        var sizes = lines.Where(l => StorageSize.IsMatch(l.Text)).OrderBy(l => l.Bounds.Left).ToArray();
        if (sizes.Length is < 2 or > 6) return;
        float bottom = sizes.Max(l => l.Bounds.Bottom);
        var header = lines.Where(l => l.Bounds.Top < bottom).ToArray();
        var body = lines.Skip(header.Length).ToArray();
        if (body.Length < 2 || body[0].Bounds.Top - bottom < sizes[0].Bounds.Height ||
            body.Zip(body.Skip(1)).Any(p => p.First.Bounds.Bottom > p.Second.Bounds.Top) ||
            !body.Any(l => l.Bounds.Left < sizes[0].Bounds.Left && l.Bounds.Right > sizes[^1].Bounds.Left)) return;

        static float Center(TextLineRegion l) => l.Bounds.Top + l.Bounds.Height / 2;
        var rows = new List<List<TextLineRegion>>();
        foreach (var line in header.OrderBy(Center))
        {
            if (rows.Count == 0 || line.Bounds.Top > rows[^1].Max(l => l.Bounds.Bottom))
                rows.Add(new List<TextLineRegion>());
            var row = rows[^1];
            if (row.Any(l => Math.Abs(Center(line) - Center(l)) > .4 * Math.Min(l.Bounds.Height, line.Bounds.Height) ||
                line.Bounds.IntersectsWith(l.Bounds))) return;
            if (rows.Count > 1 && rows[^2].Any(l => l.Bounds.Bottom >= line.Bounds.Top)) return;
            row.Add(line);
        }
        foreach (var row in rows) row.Sort((a,b) => a.Bounds.Left.CompareTo(b.Bounds.Left));
        if (rows.Count < 4 || !rows[^1].SequenceEqual(sizes) || rows[^2].Count != sizes.Length ||
            !rows.Take(rows.Count - 2).Any(row => row.Count > 1)) return;
        foreach (var (name, size) in rows[^2].Zip(sizes))
            if (!Regex.IsMatch(name.Text, @"\.[A-Za-z0-9]{1,10}\z") ||
                Math.Abs(name.Bounds.Left - size.Bounds.Left) > 3 ||
                size.Bounds.Top - name.Bounds.Bottom > 2 * name.Bounds.Height) return;
        var ordered = rows.SelectMany(row => row).ToArray();
        if (ordered.SequenceEqual(header)) return;
        for (int i = 0; i < ordered.Length; i++) lines[i] = ordered[i];
        result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
    }

    // A standalone letter can be a real word. Only replace it when the
    // complete line, including the stroke below the baseline, renders
    // exactly with a bar and no competing stem reproduces the ink.
    internal static void RecoverVerticalBars(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.IsCodeLayout) return;
        int remaining = 8;
        foreach (var line in result.Lines)
        {
            if (line.Words.Count < 3 || line.Text.Length > 120 || line.Bounds.Width > 1200 ||
                !line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty ||
                line.Words.Any(w => w.Footprint != null)) continue;
            var stems = line.Words.Skip(1).SkipLast(1).Where(w => w.Text is "I" or "l" or "1").ToArray();
            if (stems.Length != 1 || line.Text != string.Join(" ", line.Words.Select(w => w.Text))) continue;
            var stem = stems[0];
            var box = Rectangle.Intersect(new Rectangle(Point.Empty, source.Size),
                Rectangle.Ceiling(RectangleF.Inflate(line.Bounds, 4, 4)));
            if (box.Width < 8 || box.Height is < 10 or > 40 ||
                result.ProtectedGraphics.Any(b => b.IntersectsWith(box)) ||
                Crop(source, line, box) is not { } strip || strip.H is < 10 or > 30 ||
                Math.Abs(stem.Bounds.Top - strip.Area.Top) > 1 || Math.Abs(stem.Bounds.Bottom - strip.Area.Bottom) > 1 ||
                result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(strip.Area))) continue;
            if (remaining-- == 0) break;
            using var canvas = new Bitmap(strip.W + 64, Cell + 16);
            using var g = Graphics.FromImage(canvas);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            string Variant(string symbol) => string.Join(" ", line.Words.Select(w => w == stem ? symbol : w.Text));
            bool Matches(string text)
            {
                foreach (var style in new[] { FontStyle.Regular, FontStyle.Bold })
                {
                    token.ThrowIfCancellationRequested();
                    using var font = new Font("Segoe UI", strip.H, style, GraphicsUnit.Pixel);
                    foreach (var tone in Tones(strip, g.TextRenderingHint))
                    {
                        using var brush = new SolidBrush(Gray(tone.Pen));
                        g.Clear(Gray(strip.Paper));
                        g.DrawString(text, font, brush, Pad, Pad);
                        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                        var pixels = TextRecognition.ReadPixels(canvas);
                        var ink = Bounds(pixels, canvas.Width, 0, canvas.Width, strip.Paper);
                        if (ink.Size != strip.Area.Size || ink.Right >= canvas.Width - 1 || ink.Bottom >= canvas.Height - 1) continue;
                        int i = 0;
                        while (i < strip.Ink.Length && strip.Ink[i] ==
                            pixels[4 * ((ink.Top + i / strip.W) * canvas.Width + ink.Left + i % strip.W) + 1]) i++;
                        if (i == strip.Ink.Length) return true;
                    }
                }
                return false;
            }
            string candidate = Variant("|");
            bool proved = Matches(candidate) && !Matches(Variant("I")) && !Matches(Variant("l")) && !Matches(Variant("1"));
            if (!proved && !VerifyBarBetweenWords(source, line, stem, canvas, g, token)) continue;
            stem.Text = "|";
            line.Text = candidate;
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
        }
    }

    // Rich text can kern the first pair differently from a plain GDI string.
    // Verify the separator and both neighboring words against full-color ink.
    private static bool VerifyBarBetweenWords(Bitmap source, TextLineRegion line, TextWordRegion stem,
        Bitmap canvas, Graphics draw, CancellationToken token)
    {
        int index = line.Words.IndexOf(stem);
        var left = line.Words[index - 1];
        var right = line.Words[index + 1];
        if (left.Text.Length < 2 || right.Text.Length < 2 || stem.Bounds.Width > stem.Bounds.Height / 2 ||
            stem.Bounds.Height < Math.Max(left.Bounds.Height, right.Bounds.Height) + 1) return false;
        var area = Rectangle.Inflate(Rectangle.Round(RectangleF.Union(stem.Bounds,
            RectangleF.Union(left.Bounds, right.Bounds))), 2, 2);
        if (!new Rectangle(Point.Empty, source.Size).Contains(area) ||
            Crop(source, line, area) is not { } run || run.H is < 10 or > 26) return false;
        foreach (int px in new[] { run.H, run.H - 1, run.H + 1 })
        foreach (var style in new[] { FontStyle.Bold, FontStyle.Regular })
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font("Segoe UI", px, style, GraphicsUnit.Pixel);
            bool Match(string symbol) => VerifyNativeInk(source, run, $"{left.Text} {symbol} {right.Text}",
                font, canvas, draw, area);
            if (Match("|") && !Match("I") && !Match("l") && !Match("1")) return true;
        }
        return false;
    }

    internal static void Recover(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.IsCodeLayout || result.Lines.Count is 0 or > 160 ||
            Math.Abs(result.TextAngle ?? 0) > 2) return;
        try
        {
            if (TryReadLightGrid(result, source, token)) return;
            if (TryReadBandedGrid(result, source, token)) return;
            if (TryReadFlatText(result, source, token)) return;
            RecoverFileColumns(result, source, token);
            RecoverDesktopRuns(result, source, token);
            SeparateFileBadges(result, source, token);
            var strips = new List<Strip>();
            foreach (var line in result.Lines)
            {
                token.ThrowIfCancellationRequested();
                if (line.Text.Length is < 2 or > 120 || line.Words.Count == 0 ||
                    line.Bounds.Height is < 5 or > 32 || line.Bounds.Width is < 8 or > 1200 ||
                    line.Text.Any(c => c > 127 && char.IsLetterOrDigit(c)) ||
                    !line.ExcludedGraphicBounds.IsEmpty || line.Words.Any(w => w.Footprint != null)) continue;
                var area = Rectangle.Intersect(new Rectangle(Point.Empty, source.Size),
                    Rectangle.Ceiling(RectangleF.Inflate(line.Bounds, 7, 5)));
                if (area.Width < 12 || area.Height < 8 || result.ProtectedGraphics.Any(g => g.IntersectsWith(area)) ||
                    !line.RecognitionClipBounds.IsEmpty && !line.RecognitionClipBounds.Contains(area)) continue;
                var strip = Crop(source, line, area);
                // The recognizer can omit a prefix or a final number. If the
                // crop actually intersects ink at an edge, try the wider
                // isolated run. Never cross another word or a protected icon.
                if (strip == null && line.RecognitionClipBounds.IsEmpty)
                {
                    int margin = Math.Clamp((int)(line.Bounds.Height * 4), 16, 96);
                    int left = Math.Max(1, area.Left - margin);
                    int right = Math.Min(source.Width - 1, area.Right + margin);
                    foreach (var other in result.Lines)
                    {
                        if (line == other || other.Bounds.Bottom <= area.Top || other.Bounds.Top >= area.Bottom) continue;
                        if (other.Bounds.Right <= area.Left) left = Math.Max(left, (int)Math.Ceiling(other.Bounds.Right) + 2);
                        if (other.Bounds.Left >= area.Right) right = Math.Min(right, (int)other.Bounds.Left - 2);
                    }
                    var wide = Rectangle.FromLTRB(left, area.Top, right, area.Bottom);
                    if (wide.Width > area.Width && !result.ProtectedGraphics.Any(g => g.IntersectsWith(wide)))
                        strip = Crop(source, line, wide);
                }
                if (strip == null) continue;
                // Padding may reach a neighboring editable word. Never claim its pixels twice.
                if (result.Lines.Any(other => other != line && other.Bounds.IntersectsWith(strip.Area) &&
                    other.Words.Any(w => strip.Area.Contains((int)(w.Bounds.Left + w.Bounds.Width / 2),
                        (int)(w.Bounds.Top + w.Bounds.Height / 2))))) continue;
                strips.Add(strip);
            }
            using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
            format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
            RecoverInternalGaps(result, source, strips, format, token);
            if (Identify(strips, format, token) is not { } face)
            {
                ReviewListRows(result, source, token);
                return;
            }
            AddMissingSizes(result, source, strips, face.Size, token);
            var alphabets = new Dictionary<(byte, byte, FontStyle), Atlas>();
            var changes = new List<(Strip strip, string value, List<TextWordRegion> words)>();
            var budget = new WorkBudget();
            foreach (var strip in strips)
            {
                token.ThrowIfCancellationRequested();
                if (budget.Exhausted) break;
                if (strip.H < face.Size * .38 || strip.H > face.Size * 1.45) continue;
                if (ReadStrip(strip, face, format, alphabets, budget, token) is { } correction)
                    changes.Add((strip, correction.Value, correction.Words));
            }
            token.ThrowIfCancellationRequested();
            foreach (var (strip, value, words) in changes)
            {
                var line = strip.Row;
                if (line.Text.Length == 0) result.Lines.Add(line);
                line.Text = value;
                line.Bounds = strip.Area;
                line.Words.Clear();
                line.Words.AddRange(words);
            }
            if (changes.Count != 0)
                result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            // A recovered size suffix may establish the numeric column
            // that was still missing units in the native OCR result.
            ReviewListRows(result, source, token);
        }
        catch (Exception error) when (error is ArgumentException or ExternalException)
        {
            // Optional raster verification is unavailable. Leave native text intact.
        }
    }

    // Try a few separator-only alternatives before the general glyph search.
    // Even a plausible separator must match the whole original raster. Do
    // not change any digits, letters, decimal points or existing commas.
    private static IEnumerable<string> SeparatorCandidates(string source)
    {
        if (source.Length is < 5 or > 120 || !source.Contains(". ", StringComparison.Ordinal)) yield break;
        string comma = Regex.Replace(source, @"(?<=[A-Za-z])\. (?=[0-9])", ", ");
        if (comma == source) yield break;
        yield return comma;
        string spaced = Regex.Replace(comma, @"(?<=[A-Za-z])/ ", " / ");
        if (spaced != comma) yield return spaced;
    }

    private sealed class WorkBudget
    {
        internal int Nodes = 18_000;
        internal int Renders = 480;
        internal bool Exhausted => Nodes <= 0 || Renders <= 0;
    }

    private static (string Value, List<TextWordRegion> Words)? ReadStrip(
        Strip observed, Face face, StringFormat format, Dictionary<(byte, byte, FontStyle), Atlas> alphabets,
        WorkBudget budget, CancellationToken token)
    {
        using var canvas = new Bitmap(observed.W + 64, Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = face.Hint;
        string native = observed.Row.Text;
        var number = Regex.Match(native,
            @"(?<![A-Za-z0-9])(?=[0-9Oo]*[0-9])(?=[0-9Oo]*[Oo])[0-9Oo]{2,24}(?![A-Za-z0-9])");
        (string Value, List<TextWordRegion> Words)? chosen = null;
        foreach (var strip in Tones(observed, face.Hint))
        foreach (var style in new[] { FontStyle.Regular, FontStyle.Bold })
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(face.Family, face.Size, style, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(Gray(strip.Pen));
            bool Matches(string text, int exactLeft = -1, int exactRight = -1)
            {
                g.Clear(Gray(strip.Paper));
                g.DrawString(text, font, brush, Pad, Pad, format);
                g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                byte[] bytes = TextRecognition.ReadPixels(canvas);
                var area = Bounds(bytes, canvas.Width, 0, canvas.Width, strip.Paper);
                if (area.Size != strip.Area.Size || area.Right >= canvas.Width - 1) return false;
                int difference = 0, ink = 0, edges = 0;
                for (int y = 0; y < strip.H; y++)
                for (int x = 0; x < strip.W; x++)
                {
                    byte original = strip.Ink[y * strip.W + x];
                    byte proposed = bytes[4 * ((area.Top + y) * canvas.Width + x + area.Left) + 1];
                    if (exactLeft >= 0)
                    {
                        // ClearType may quantize a few unchanged letter edges
                        // differently between renders. Require exact ink over
                        // the whole numeric run, including both bearings.
                        if (original != proposed && (x >= exactLeft && x < exactRight ||
                            ++edges > 6 || Math.Abs(original - proposed) > 42)) return false;
                    }
                    else if (!SameInk(original, proposed, strip)) return false;
                    difference += Math.Abs(original - proposed);
                    ink += Math.Abs(original - strip.Paper);
                }
                return difference * 100L <= ink;
            }

            // A matching original always wins, even in an alternative style.
            if (strip.Row.Text.Length != 0 && Matches(strip.Row.Text)) return null;
            if (number.Success && number.Value.Count(char.IsAsciiLetter) <= 3 &&
                face.Hint == TextRenderingHint.ClearTypeGridFit)
            {
                string candidate = native[..number.Index] + number.Value.Replace('o','0').Replace('O','0') +
                    native[(number.Index + number.Length)..];
                float Width(string prefix) => g.MeasureString(prefix, font, 4096, format).Width;
                int left = Math.Max(0, (int)Width(native[..number.Index]) - Pad);
                int end = number.Index + number.Length;
                int right = (int)Math.Ceiling(Width(candidate[..end])) + Pad;
                if (Matches(native, left, (int)Math.Ceiling(Width(native[..end])) + Pad)) return null;
                if (Matches(candidate, left, right))
                {
                    // A mixed identifier may contain a real O. Reject a
                    // zero if either letter case can occupy its position.
                    for (int i = number.Index; i < end; i++)
                        if (candidate[i] != native[i] &&
                            (Matches(candidate[..i] + 'O' + candidate[(i+1)..], left, right) ||
                             Matches(candidate[..i] + 'o' + candidate[(i+1)..], left, right))) return null;
                    if (chosen is { } prior && prior.Value != candidate) return null;
                    if (Words(strip, candidate, font, g, format) is { Count: > 0 } parts)
                        chosen = (candidate, parts);
                    continue;
                }
            }
            var alternatives = SeparatorCandidates(strip.Row.Text).Where(text => Matches(text)).Take(2).ToArray();
            if (alternatives.Length > 1) return null;
            if (alternatives.Length == 1)
            {
                if (chosen is { } previous && previous.Value != alternatives[0]) return null;
                if (Words(strip, alternatives[0], font, g, format) is { Count: > 0 } split)
                    chosen = (alternatives[0], split);
                continue;
            }
            var key = (strip.Paper, strip.Pen, style);
            if (!alphabets.TryGetValue(key, out var atlas))
            {
                if (alphabets.Count >= 20) return null;
                atlas = MakeAtlas(font, face.Hint, strip.Paper, brush, format);
                alphabets.Add(key, atlas);
            }
            // Preserve the native spelling of identifiable words when I and l
            // render alike, so those stems do not mask a proven punctuation edit.
            var value = Decode(strip, atlas, text => Matches(text) &&
                (!atlas.IdenticalStems || KeepsIdenticalLetters(text, strip.Row.Text)), budget, token);
            if (budget.Exhausted) return null;
            if (value == null) continue;
            if (chosen is { } prev && prev.Value != value) return null;
            if (strip.Row.Text.Length == 0 && !SizeCell.IsMatch(value)) return null;
            if (Words(strip, value, font, g, format) is { } words) chosen = (value, words);
        }
        return chosen;
    }

    private static Color Gray(byte v) => Color.FromArgb(v, v, v);

    private static readonly Regex SizeCell = new(@"\A[0-9]{1,10}(?:,[0-9]{3}){0,3}(?:\.[0-9]+)? (?:[KMGT]B|bytes)\z",
        RegexOptions.CultureInvariant);

    // OCR sometimes returns the file and date but drops the entire last
    // column, especially on the first row. Neighbors only locate a crop.
    // Never infer a number or unit from the surrounding values.
    private static void AddMissingSizes(TextRecognitionResult result, Bitmap source, List<Strip> strips,
        int size, CancellationToken token)
    {
        var sizes = strips.Where(s => SizeCell.IsMatch(s.Row.Text)).ToArray();
        if (sizes.Length < 3 || result.DetectedGrid != null) return;
        int left = sizes.Min(s => s.Area.Left), right = sizes.Max(s => s.Area.Right);
        if (sizes.Any(s => s.Area.Left - left > 4) || right - left > 16 * size) return;
        int added = 0;
        foreach (var date in strips.ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (added >= 6) break;
            if (date.Area.Right + size > left || !date.Row.RecognitionClipBounds.IsEmpty ||
                !Regex.IsMatch(date.Row.Text, @"\A\d{1,2}[/.-]\d{1,2}[/.-]\d{2,4}\z")) continue;
            int cy = date.Area.Top + date.H/2;
            if (!strips.Any(s => s.Area.Right < date.Area.Left && s.Row.Text.Contains('.') &&
                Math.Abs(s.Area.Top + s.H/2 - cy) < size/2)) continue;
            var crop = Rectangle.FromLTRB(left - 7, cy - size*3/4, right + size, cy + size*3/4);
            if (!new Rectangle(Point.Empty, source.Size).Contains(crop) ||
                result.Lines.Any(l => l.Bounds.IntersectsWith(crop) || l.ExcludedGraphicBounds.IntersectsWith(crop)) ||
                strips.Any(s => s.Area.IntersectsWith(crop)) ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(crop))) continue;
            if (Crop(source, new TextLineRegion { Text = "" }, crop) is { } item &&
                Math.Abs(item.Area.Left - left) <= 4 && Math.Abs(item.Area.Top + item.H/2 - cy) < size/3)
            {
                strips.Add(item);
                added++;
            }
        }
    }

    // Different GDI rasterizers can quantize the same antialiased edge
    // differently. Never add or remove an ink pixel. Allow at most one
    // quarter of the contrast at an edge and 1% of the whole line's ink.
    private static bool SameInk(byte a, byte b, Strip strip) =>
        a == b || a != strip.Paper && b != strip.Paper &&
        Math.Abs(a - b) * 4 <= Math.Abs(strip.Paper - strip.Pen);

    // A fully covered ClearType stem can round one level past the brush
    // color. Vary the brush, never the comparison against source pixels.
    private static IEnumerable<Strip> Tones(Strip strip, TextRenderingHint hint)
    {
        yield return strip;
        if (hint == TextRenderingHint.ClearTypeGridFit)
            yield return strip with { Pen = (byte)(strip.Pen + Math.Sign(strip.Paper - strip.Pen)) };
    }

    private static Rectangle Bounds(byte[] bytes, int width, int start, int end, byte bg)
    {
        int left = end, top = Cell, right = -1, bottom = -1;
        for (int y = 0; y < bytes.Length / (4 * width); y++)
        for (int x = start; x < end; x++)
        {
            if (bytes[4 * (y * width + x) + 1] == bg) continue;
            left = Math.Min(left, x); right = Math.Max(right, x);
            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        return right < left ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
    }

    private static Strip? Crop(Bitmap image, TextLineRegion line, Rectangle box)
    {
        var b = TextRecognition.ReadPixels(image, box);
        int width = box.Width, height = box.Height;
        byte At(int x, int y) => b[4 * (y * width + x) + 1];
        byte bg = At(0, height / 2), fg = bg;
        int top = height, bottom = -1, left = width, right = -1;
        for (int y = 0; y < height; y++)
        {
            if (At(0,y) != bg && At(width-1,y) != bg)
            {
                // Skip only uniform rules and selection edges.
                for (int x = 1; x < width; x++)
                    if (At(x,y) != At(0,y)) return null;
                continue;
            }
            for (int x = 0; x < width; x++)
            {
                if (b[4 * (y * width + x) + 3] != 255) return null;
                byte v = At(x,y);
                if (v == bg) continue;
                if (Math.Abs(v-bg) > Math.Abs(fg-bg)) fg = v;
                left = Math.Min(left,x); right = Math.Max(right,x);
                top = Math.Min(top,y); bottom = Math.Max(bottom,y);
            }
        }
        if (left <= 0 || right >= width-1 || top <= 0 || bottom >= height-1 ||
            bottom-top < 4 || bottom-top > 29 || Math.Abs(fg-bg) < 75) return null;
        var area = Rectangle.FromLTRB(left,top,right+1,bottom+1);
        var ink = new byte[area.Width * area.Height];
        for (int y = 0; y < area.Height; y++)
        for (int x = 0; x < area.Width; x++) ink[y * area.Width + x] = At(left+x,top+y);
        area.Offset(box.Location);
        return new(line,area,ink,bg,fg);
    }

    // Match a prefix rather than trusting the OCR spelling of a whole line.
    private static Face? Identify(List<Strip> strips, StringFormat format, CancellationToken token)
    {
        var samples = strips.Where(s => s.Row.Text.Length >= 3 && s.W >= 22 &&
            s.Row.Text.Take(3).All(char.IsAsciiLetterOrDigit)).OrderByDescending(s => s.Row.Text.Length)
            .DistinctBy(s => s.Row.Text[..3]).Take(5).ToArray();
        if (samples.Length == 0) return null;
        using var canvas = new Bitmap(96, Cell);
        using var g = Graphics.FromImage(canvas);
        foreach (int size in Enumerable.Range(10,17).OrderBy(size => Math.Abs(size * .8 - samples.Average(s => s.H))))
        foreach (string family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma", "Georgia" })
        {
            token.ThrowIfCancellationRequested();
            using var font = new Font(family, size, GraphicsUnit.Pixel);
            foreach (var hint in new[] { TextRenderingHint.ClearTypeGridFit, TextRenderingHint.AntiAliasGridFit })
            {
                g.TextRenderingHint = hint;
                foreach (var sample in samples)
                foreach (var s in Tones(sample, hint))
                {
                    if (s.H < size * .45 || s.H > size * 1.3) continue;
                    using var brush = new SolidBrush(Gray(s.Pen));
                    g.Clear(Gray(s.Paper));
                    g.DrawString(s.Row.Text[..3], font, brush, Pad, Pad, format);
                    g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                    var p = TextRecognition.ReadPixels(canvas);
                    var r = Bounds(p, canvas.Width, 0, canvas.Width, s.Paper);
                    int n = r.Width - 2;
                    if (n < 7 || n > s.W || r.Height > s.H + 1) continue;
                    for (int offset = -1; offset <= s.H - r.Height + 1; offset++)
                    {
                        bool match = true;
                        for (int y = 0; match && y < s.H; y++)
                        for (int x = 0; x < n; x++)
                        {
                            int iy = y + r.Top - offset;
                            if (iy < 0 || iy >= Cell || !SameInk(p[4 * (iy * canvas.Width + x + r.Left) + 1], s.Ink[y*s.W+x], s))
                            { match = false; break; }
                        }
                        if (match) return new(family, size, hint);
                    }
                }
            }
        }
        return null;
    }

    // Only the small, copied masks outlive a font trial. Reuse one
    // scratch raster per invocation, never across requests or threads.
    private sealed class AtlasBuffer { internal byte[]? Pixels; }

    // Draw the printable alphabet once per combination of font and colors.
    // Proportional advances are fractional but the glyphs are grid fitted.
    private static Atlas MakeAtlas(Font font, TextRenderingHint hint, byte bg, SolidBrush brush, StringFormat fmt,
        bool gdi = false, bool transparent = false, float baselineOffset = 0, AtlasBuffer? buffer = null)
    {
        const string extra = "‘’“”…–—°£€¥";
        int count = 94 + extra.Length;
        static char Letter(int index) => index < 94 ? (char)(index + 33) : extra[index - 94];
        using var canvas = new Bitmap(count * Cell, Cell);
        using var g = Graphics.FromImage(canvas);
        g.TextRenderingHint = hint;
        g.Clear(Gray(bg));
        for (int i = 0; i < count; i++)
        {
            string value = Letter(i).ToString();
            if (gdi) DrawCell(g, value, font, i*Cell + Pad, brush.Color, Gray(bg), transparent);
            else g.DrawString(value, font, brush, i*Cell + Pad, Pad + baselineOffset, fmt);
        }
        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        byte[] p;
        if (buffer==null) p=TextRecognition.ReadPixels(canvas);
        else
        {
            p=buffer.Pixels ??= new byte[checked(4*canvas.Width*canvas.Height)];
            TextRecognition.CopyPixels(canvas,new Rectangle(Point.Empty,canvas.Size),p);
        }
        var glyphs = new List<Glyph>(count);
        for (int i = 0; i < count; i++)
        {
            int start = i * Cell;
            var r = Bounds(p,canvas.Width,start,start+Cell,bg);
            if (r.IsEmpty) continue;
            var mask = new byte[r.Width*r.Height];
            int anchor = 0, first = 0, best = 0;
            for (int x = 0; x < r.Width; x++)
            {
                int weight = 0, firstInk = r.Height;
                for (int y = 0; y < r.Height; y++)
                {
                    byte v = p[4 * ((r.Top+y)*canvas.Width + r.Left+x)+1];
                    mask[y*r.Width+x] = v;
                    if (v != bg) firstInk = Math.Min(y,firstInk);
                    weight += Math.Abs(v-bg);
                }
                if (x == 0 || x == r.Width-1) weight /= 2;
                if (weight > best) { best = weight; anchor = x; first = firstInk; }
            }
            r.Offset(-start-Pad,-Pad);
            char c = Letter(i);
            glyphs.Add(new(c, r, Advance(c.ToString()), anchor, first, mask));
        }
        return new(glyphs.ToArray(), Advance(" "));
        float Advance(string value) => gdi ? CellWidth(g, value, font) : g.MeasureString(value, font, 4096, fmt).Width;
    }

    private static string? Decode(Strip s, Atlas atlas, Func<string,bool> proof, WorkBudget budget, CancellationToken token,
        Func<char,char,int>? kerning = null)
    {
        int[] top = new int[s.W];
        for (int x = 0; x < s.W; x++)
        {
            int y = 0;
            while (y < s.H && s.Ink[y*s.W+x] == s.Paper) y++;
            top[x] = y;
        }
        int steps = 0, proofs = 0;
        string? found = null;
        bool ambiguous = false;
        var chars = new char[128];
        Search(0, 0, 0, 0);
        // A search stopped by the shared budget may still have an equally
        // good alternative. Only a completed search can prove uniqueness.
        return budget.Exhausted || ambiguous || steps > 1200 || proofs > 80 ? null : found;

        void Search(int count, int vertical, float next, int end)
        {
            token.ThrowIfCancellationRequested();
            if (--budget.Nodes <= 0 || ambiguous || ++steps > 1200 || proofs > 80 || count >= chars.Length) return;
            if (end == s.W)
            {
                var value = new string(chars,0,count);
                if (--budget.Renders > 0 && ++proofs <= 80 && proof(value))
                {
                    if (found != null && found != value) ambiguous = true;
                    found = value;
                }
                return;
            }
            int ink = end;
            while (ink < s.W && top[ink] == s.H) ink++;
            if (ink == s.W) return;
            foreach (var glyph in atlas.Glyphs)
            {
                var box = glyph.Box;
                if (box.Height > s.H) continue;
                // Adjacent bearings may overlap, notably QX, italic tails and periods.
                int limit = count == 0 ? 0 : Math.Min(ink,
                    (int)(next + box.Left + (kerning == null ? atlas.Space + 2.1f : 3 * atlas.Space)));
                int bearing = count>0 && kerning!=null && chars[count-1]=='f' ? 3 : 2;
                for (int left = count == 0 ? 0 : Math.Max(0, end - bearing); left <= limit; left++)
                {
                    int right = left + box.Width;
                    if (right <= end || right > s.W) continue;
                    int x = left - box.Left;
                    float gap = count == 0 ? 0 : x - next;
                    int spaces = gap > atlas.Space * .5 ? 1 : 0;
                    if (kerning == null)
                    {
                        if (Math.Abs(gap - spaces * atlas.Space) > 2.1f) continue;
                    }
                    else if (count > 0)
                    {
                        // GDI uses integral advances. Enforce them before exploring
                        // overlapping marks that could otherwise exhaust the search.
                        spaces = Math.Max(0, (int)Math.Round(gap / atlas.Space));
                        if (spaces > 3) continue;
                    }
                    int origin = count == 0 ? top[left+glyph.Anchor] - glyph.First - box.Top : vertical;
                    int y = origin + box.Top;
                    if (y < 0 || y + box.Height > s.H) continue;
                    int peak = left + glyph.Anchor;
                    // A kerned comma or underscore can share its anchor
                    // column with a taller preceding letter.
                    if ((peak >= end || kerning == null) && top[peak] != y + glyph.First ||
                        !SameInk(s.Ink[(y+glyph.First)*s.W+peak], glyph.Mask[glyph.First*box.Width+glyph.Anchor], s)) continue;
                    bool ok = true;
                    for (int col = 0; ok && col < box.Width; col++)
                    {
                        // A descending j can share the rightmost column
                        // of a two-pixel period in both GDI and GDI+.
                        // Allow the bearing during search only. Verification
                        // still compares the entire candidate with the source.
                        int overlap = kerning != null && glyph.Letter=='f' && box.Width>=6 ? 3 :
                            kerning != null && box.Width >= 4 ? 2 :
                            box.Width > 2 || box.Width == 2 && (glyph.Letter == '.' || kerning != null && glyph.Letter == 'l') ? 1 : 0;
                        bool shared = left+col < end || col >= box.Width-overlap;
                        for (int j = 0; j < s.H; j++)
                        {
                            byte value = j < y || j >= y+box.Height ? s.Paper : glyph.Mask[(j-y)*box.Width+col];
                            byte observed = s.Ink[j*s.W+left+col];
                            // Neighbours can add ink at a shared bearing, but
                            // cannot erase the interior of this stroke.
                            if (shared ? observed == s.Paper && Math.Abs(value-s.Paper)>24 :
                                !SameInk(value, observed, s)) { ok = false; break; }
                        }
                    }
                    if (!ok) continue;
                    if (kerning != null && count > 0)
                    {
                        float advance = spaces == 0 ? kerning(chars[count-1], glyph.Letter) :
                            spaces * atlas.Space + kerning(chars[count-1], ' ') + kerning(' ', glyph.Letter);
                        if (gap != advance) continue;
                    }
                    int n = count;
                    if (count + spaces >= chars.Length) continue;
                    for (int k = 0; k < spaces; k++) chars[n++] = ' ';
                    chars[n++] = glyph.Letter;
                    Search(n,origin,x+glyph.Advance,right);
                    if (budget.Exhausted || ambiguous || steps > 1200 || proofs > 80) return;
                }
            }
        }
    }

    private static List<TextWordRegion>? Words(Strip strip, string text, Font font, Graphics g, StringFormat fmt,
        bool gdi = false, Func<string,int>? inkWidth = null, bool verifiedProse = false)
    {
        var words = new List<TextWordRegion>();
        int start = 0, left = 0;
        foreach (string value in text.Split(' '))
        {
            if (value.Length == 0) { start++; continue; }
            int end = start + value.Length;
            int right = strip.W;
            if (end < text.Length)
            {
                int mid = inkWidth!=null ? inkWidth(text[..end]) :
                    gdi ? CellWidth(g, text[..end], font) + CellWidth(g, " ", font) / 2 :
                    (int)Math.Round(g.MeasureString(text[..end], font,4096,fmt).Width +
                        g.MeasureString(" ",font,4096,fmt).Width / 2);
                right = Enumerable.Range(mid-4,9).Where(x => x > left && x < strip.W-1 &&
                    Enumerable.Range(0, strip.H).All(y => strip.Ink[y*strip.W+x] == strip.Paper))
                    .OrderBy(x => Math.Abs(x-mid)).FirstOrDefault();
                if (right == 0 && verifiedProse)
                {
                    // ClearType can leave opposing serifs in the word space.
                    // Only after a full, exact row render, allow the boundary
                    // between two faint columns near the measured separator.
                    int limit = Math.Abs(strip.Pen - strip.Paper) * 2 / 3;
                    int best = limit + 1;
                    for (int x = Math.Max(left + 2, mid - 3); x <= Math.Min(strip.W - 2, mid + 3); x++)
                    {
                        int ink = 0;
                        for (int y = 0; y < strip.H && ink < best; y++)
                        {
                            int offset = y * strip.W + x;
                            ink += Math.Abs(strip.Ink[offset - 1] - strip.Paper) +
                                Math.Abs(strip.Ink[offset] - strip.Paper);
                        }
                        if (ink >= best) continue;
                        best = ink;
                        right = x;
                    }
                }
                if (right == 0) return null;
            }
            int x0 = right, x1 = left, y0 = strip.H, y1 = 0;
            for (int x = left; x < right; x++)
            for (int y = 0; y < strip.H; y++)
            {
                if (strip.Ink[y*strip.W+x] == strip.Paper) continue;
                x0 = Math.Min(x0,x); x1 = Math.Max(x1,x+1);
                y0 = Math.Min(y0,y); y1 = Math.Max(y1,y+1);
            }
            if (x1 <= x0) return null;
            words.Add(new TextWordRegion { Text = value, Bounds = new Rectangle(
                strip.Area.X+x0,strip.Area.Y+y0,x1-x0,y1-y0) });
            start = end+1;
            left = right;
        }
        return words;
    }
}
