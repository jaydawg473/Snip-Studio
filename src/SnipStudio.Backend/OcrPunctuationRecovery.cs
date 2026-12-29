#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrPunctuationRecovery
{
    private const double MatchTolerance = .009;
    private const double SignificantInk = .20;
    private const double PunctuationBand = .45;
    private const int MaximumRows = 8;
    private const int MaximumWordsPerLine = 64;
    private const int MaximumTargetWordsPerLine = 6;
    private const int MaximumModelCount = 12;
    private const int MaximumAnchorRendersPerLine = 1200;

    private static readonly string[] Families =
    [
        "Segoe UI", "Segoe UI Variable Text", "Segoe UI Variable Small", "Arial", "Calibri",
        "Tahoma", "Verdana", "Trebuchet MS", "Consolas", "Courier New", "Cascadia Mono", "Aptos",
        "Microsoft Sans Serif", "Times New Roman", "Georgia"
    ];

    private static readonly FontStyle[] Styles =
    [
        FontStyle.Regular, FontStyle.Italic, FontStyle.Bold, FontStyle.Bold | FontStyle.Italic
    ];

    private static readonly TextRenderingHint[] RenderingModes =
    [
        TextRenderingHint.AntiAliasGridFit, TextRenderingHint.AntiAlias,
        TextRenderingHint.ClearTypeGridFit, TextRenderingHint.SingleBitPerPixelGridFit
    ];

    private sealed record Ink(double[] Pixels, int Width, int Height, Rectangle Bounds, double Peak, double Mass)
    {
        internal double At(int x, int y) =>
            (uint)x < (uint)Width && (uint)y < (uint)Height ? Pixels[y * Width + x] : 0;
    }

    private sealed record Anchor(string Text, Ink Ink, Rectangle Crop);
    private sealed record Model(string Family, int PixelSize, FontStyle Style, TextRenderingHint Rendering);
    private sealed record Template(string Text, Ink Ink, int OffsetX, int OffsetY, double BodyError, double NextBodyError)
    {
        internal double At(int x, int y) => Ink.At(x + OffsetX, y + OffsetY);
    }

    private sealed record WordEdit(TextWordRegion Word, string Text);
    private sealed record LineEdit(TextLineRegion Line, string Text, List<WordEdit> Words);

    internal static int Recover(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || Math.Abs(result.TextAngle.GetValueOrDefault()) > .25 ||
            result.Lines.Count is < 1 or > 256 || (long)source.Width * source.Height > 1_600_000) return 0;

        Rectangle frame = new(Point.Empty, source.Size);
        var planned = new List<LineEdit>();
        int reviewedRows = 0, contractionRows = 0;
        GlyphCanvas? reusableCanvas = null;
        try
        {
            foreach (TextLineRegion line in result.Lines)
            {
                token.ThrowIfCancellationRequested();
                if (line.Text is not { Length: > 0 and <= 512 } ||
                    line.Words.Count is < 3 or > MaximumWordsPerLine) continue;

                if (!line.Text.Any(IsStraightMark))
                {
                    if (contractionRows < MaximumRows && line.Words.Any(w => SuffixPosition(w.Text) > 0) &&
                        TryFindWordOffsets(line, out int[] positions))
                    {
                        contractionRows++;
                        var corrected = RecoverContractions(line, positions, result, source, frame, ref reusableCanvas, token);
                        if (corrected != null) planned.Add(corrected);
                    }
                    continue;
                }

                var targets = line.Words.Where(word => IsTarget(word.Text)).ToArray();
                if (targets.Length is < 1 or > MaximumTargetWordsPerLine ||
                    !TryFindWordOffsets(line, out int[] offsets)) continue;

                var anchors = new List<Anchor>();
                foreach (TextWordRegion neighbor in line.Words.Where(word => IsAnchor(word.Text))
                    .OrderByDescending(word => word.Bounds.Width).Take(3))
                {
                    Ink? ink = ReadWord(source, result, line, neighbor, frame, token, out Rectangle crop);
                    if (ink != null) anchors.Add(new Anchor(neighbor.Text, ink, crop));
                }
                if (anchors.Count < 2) continue;
                if (++reviewedRows > MaximumRows) break;

                GlyphCanvas canvas = reusableCanvas ??= new GlyphCanvas();
                // In small proportional text a repeated apostrophe can have
                // a clear leftward tilt but almost no measurable taper.
                var raised = new HashSet<TextWordRegion>();
                if (targets.Length >= 2 && !result.IsCodeLayout && result.DetectedGrid == null)
                {
                    foreach (var word in targets)
                    {
                        int mark = word.Text.IndexOf('\'');
                        if (mark <= 0 || mark == word.Text.Length - 1 ||
                            word.Text.Count(IsMark) != 1 ||
                            word.Bounds.Height is < 8 or > 14) continue;
                        if (ReadWord(source, result, line, word, frame, token, out Rectangle rect) == null ||
                            ReadSmallTextColorInk(source, rect, token) is not { } observed) continue;
                        Ink sample = observed.ToGray();
                        Rectangle stroke = FindInteriorApostrophe(sample);
                        if (LeansLeft(sample.Pixels, sample.Width, sample.Height, stroke)) raised.Add(word);
                    }
                }
                List<Model> models = FitAnchorModels(anchors, canvas, token);
                bool? smallTextAnchored = null;
                var edits = new List<WordEdit>();
                var text = new StringBuilder(line.Text);
                foreach (TextWordRegion target in targets)
                {
                    token.ThrowIfCancellationRequested();
                    Ink? ink = ReadWord(source, result, line, target, frame, token, out Rectangle crop);
                    if (ink == null) continue;
                    string? match = models.Count == 0 ? null : ReadPunctuation(ink, target.Text, models, canvas, token);
                    if (match == null && ink.Bounds.Height is >= 7 and <= 14 &&
                        ReadSmallTextColorInk(source, crop, token) is ColorInk observed)
                    {
                        string? candidate = ReadSmallTextPunctuation(observed.ToGray(), target.Text);
                        if (candidate != null)
                        {
                            smallTextAnchored ??= TryAnchorSmallSegoeText(source, anchors, canvas, token);
                            if (smallTextAnchored.Value && HasSupportedSmallTextBody(observed, target.Text, canvas, token))
                                match = candidate;
                        }
                    }
                    if (match == null && raised.Count >= 2 && raised.Contains(target))
                        match = target.Text.Replace('\'', '\u2019');
                    if (match == null || String.Equals(match, target.Text, StringComparison.Ordinal)) continue;
                    int wordIndex = line.Words.IndexOf(target);
                    text.Remove(offsets[wordIndex], target.Text.Length).Insert(offsets[wordIndex], match);
                    edits.Add(new WordEdit(target, match));
                }
                if (edits.Count > 0) planned.Add(new LineEdit(line, text.ToString(), edits));
            }
        }
        catch (Exception error) when (error is ArgumentException or ExternalException)
        {
            // An unavailable font or GDI raster leaves the recognition untouched.
            return 0;
        }
        finally { reusableCanvas?.Dispose(); }

        token.ThrowIfCancellationRequested();
        if (planned.Count == 0) return 0;
        foreach (LineEdit row in planned)
        {
            row.Line.Text = row.Text;
            foreach (WordEdit word in row.Words) word.Word.Text = word.Text;
        }
        result.Text = String.Join(Environment.NewLine, result.Lines.Select(line => line.Text));
        return planned.Sum(row => row.Words.Count);
    }

    private static int SuffixPosition(string text)
    {
        if (text.Length is < 3 or > 12 || !text.All(IsAsciiLetter)) return -1;
        if (text.EndsWith("nt", StringComparison.OrdinalIgnoreCase)) return text.Length - 1;
        if (text.EndsWith("ve", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith("ll", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith("re", StringComparison.OrdinalIgnoreCase)) return text.Length - 2;
        return -1;
    }

    // A suffix merely proposes a position. Require a separate raised stroke and
    // an independent match of the entire word, including the punctuation.
    private static LineEdit? RecoverContractions(TextLineRegion line, int[] offsets, TextRecognitionResult result,
        Bitmap source, Rectangle frame, ref GlyphCanvas? reusableCanvas, CancellationToken token)
    {
        var edits = new List<WordEdit>();
        var text = new StringBuilder(line.Text);
        int attempts = 0;
        for (int i = line.Words.Count - 1; i >= 0; i--)
        {
            var word = line.Words[i];
            int at = SuffixPosition(word.Text);
            if (at < 1 || word.Bounds.Height is < 6 or > 26) continue;
            var ink = ReadWord(source, result, line, word, frame, token, out _);
            if (ink == null || ++attempts > MaximumTargetWordsPerLine) continue;
            if (!HasRaisedStroke(ink)) continue;
            GlyphCanvas canvas = reusableCanvas ??= new GlyphCanvas();
            string? replacement = MatchContraction(word.Text, at, ink, canvas, token);
            if (replacement == null) continue;
            text.Remove(offsets[i], word.Text.Length).Insert(offsets[i], replacement);
            edits.Add(new WordEdit(word, replacement));
        }
        return edits.Count > 0 ? new LineEdit(line, text.ToString(), edits) : null;
    }

    private static bool HasRaisedStroke(Ink ink)
    {
        // A tiny mark can touch the crossbar of the following t. Look for
        // a raised column with clear space beneath it, not a disconnected blob.
        for (int x = ink.Bounds.Left + 1; x < ink.Bounds.Right - 1; x++)
        {
            int limit = ink.Bounds.Top + (int)Math.Ceiling(ink.Bounds.Height * .46);
            int count = 0;
            for (int y = ink.Bounds.Top; y < limit; y++)
                if (ink.At(x, y) >= .32) count++;
            if (count >= 2 && !HasInkBelow(ink, Rectangle.FromLTRB(x, ink.Bounds.Top, x + 1, limit)))
                return true;
        }
        return false;
    }

    private static string? MatchContraction(string original, int at, Ink observed, GlyphCanvas canvas, CancellationToken token)
    {
        string? best = null;
        double bestError = .095, otherError = double.MaxValue;
        foreach (string variant in new[] { original, original.Insert(at, "'"), original.Insert(at, "’") })
        {
            double variantError = double.MaxValue;
            foreach (var name in Families.Take(6))
            {
                if (!canvas.InstalledFonts.Contains(name)) continue;
                for (int size = Math.Max(9, observed.Bounds.Height); size <= Math.Min(32, observed.Bounds.Height * 1.6); size++)
                {
                    token.ThrowIfCancellationRequested();
                    using var font = new Font(name, size, GraphicsUnit.Pixel);
                    if (Math.Abs(canvas.MeasureWidth(variant, font) - observed.Bounds.Width) > 4) continue;
                    foreach (var hint in new[] { TextRenderingHint.AntiAliasGridFit, TextRenderingHint.ClearTypeGridFit })
                    {
                        var model = canvas.Draw(variant, font, hint, token);
                        if (model == null || model.Bounds.Size != observed.Bounds.Size) continue;
                        double error = 0;
                        for (int y = 0; y < observed.Bounds.Height; y++)
                            for (int x = 0; x < observed.Bounds.Width; x++)
                                error += Math.Abs(observed.At(x + observed.Bounds.Left, y + observed.Bounds.Top) -
                                    model.At(x + model.Bounds.Left, y + model.Bounds.Top) / model.Peak);
                        variantError = Math.Min(variantError, error / observed.Mass);
                    }
                }
            }
            if (variantError < bestError)
            {
                otherError = bestError;
                bestError = variantError;
                best = variant;
            }
            else otherError = Math.Min(otherError, variantError);
        }
        return best != original && otherError - bestError > .012 ? best : null;
    }

    private static bool TryFindWordOffsets(TextLineRegion line, out int[] offsets)
    {
        offsets = new int[line.Words.Count];
        int position = 0;
        for (int index = 0; index < line.Words.Count; index++)
        {
            string value = line.Words[index].Text;
            while (position < line.Text.Length && Char.IsWhiteSpace(line.Text[position])) position++;
            if (String.IsNullOrEmpty(value) || !line.Text.AsSpan(position).StartsWith(value.AsSpan(), StringComparison.Ordinal))
                return false;
            offsets[index] = position;
            position += value.Length;
            if (position < line.Text.Length && !Char.IsWhiteSpace(line.Text[position])) return false;
        }
        return line.Text.AsSpan(position).Trim().IsEmpty;
    }

    private static bool IsAnchor(string text) => text is { Length: >= 3 and <= 12 } && text.All(IsAsciiLetter);

    private static bool IsTarget(string text) => text is { Length: >= 3 and <= 40 } && text.Count(IsMark) is >= 1 and <= 2 &&
        text.Any(IsStraightMark) && text.Count(IsAsciiLetter) >= 2 && text.All(value => IsMark(value) || IsAsciiLetter(value));

    private static bool IsAsciiLetter(char value) => value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    private static bool IsStraightMark(char value) => value is '\u0022' or '\u0027';
    private static bool IsMark(char value) => value is '\u0022' or '\u0027' or '\u2018' or '\u2019' or '\u201c' or '\u201d';

    private static Ink? ReadWord(Bitmap source, TextRecognitionResult result, TextLineRegion line, TextWordRegion word,
        Rectangle frame, CancellationToken token, out Rectangle crop)
    {
        crop = Rectangle.Empty;
        RectangleF bounds = word.Bounds;
        if (!(bounds.Width is >= 3 and <= 280 && bounds.Height is >= 5 and <= 48 &&
            ((RectangleF)frame).Contains(bounds) && RectangleF.Inflate(line.Bounds, 2, 2).Contains(bounds))) return null;
        Rectangle region = Rectangle.Intersect(frame, Rectangle.FromLTRB(
            (int)Math.Floor(bounds.Left) - 1, (int)Math.Floor(bounds.Top) - 1,
            (int)Math.Ceiling(bounds.Right) + 1, (int)Math.Ceiling(bounds.Bottom) + 1));
        if (region.Width * region.Height > 10_000 ||
            (!line.RecognitionClipBounds.IsEmpty && !line.RecognitionClipBounds.Contains(region)) ||
            (!line.ExcludedGraphicBounds.IsEmpty && line.ExcludedGraphicBounds.IntersectsWith(region)) ||
            result.ProtectedGraphics.Exists(graphic => graphic.IntersectsWith(region))) return null;
        crop = region;
        return ReadRaster(source, crop, true, token);
    }

    private static List<Model> FitAnchorModels(List<Anchor> anchors, GlyphCanvas canvas, CancellationToken token)
    {
        int largest = anchors.Max(sample => sample.Ink.Bounds.Height);
        int minimumSize = Math.Max(7, largest - 1);
        int maximumSize = Math.Min(48, largest + Math.Max(8, (int)Math.Round(largest * .55)));
        var models = new List<Model>();
        int renderedAnchors = 0;

        foreach (string name in Families)
        {
            if (!canvas.InstalledFonts.Contains(name)) continue;
            using var family = new FontFamily(name);
            foreach (FontStyle style in Styles)
            {
                if (!family.IsStyleAvailable(style)) continue;
                for (int size = minimumSize; size <= maximumSize; size++)
                {
                    token.ThrowIfCancellationRequested();
                    using var font = new Font(family, size, style, GraphicsUnit.Pixel);
                    if (Math.Abs(canvas.MeasureWidth(anchors[0].Text, font) - anchors[0].Ink.Bounds.Width) > 2 + size * .13)
                        continue;

                    foreach (TextRenderingHint mode in RenderingModes)
                    {
                        int matching = 0;
                        for (int index = 0; index < anchors.Count; index++)
                        {
                            if (++renderedAnchors > MaximumAnchorRendersPerLine) return [];
                            Anchor anchor = anchors[index];
                            Ink? rendered = canvas.Draw(anchor.Text, font, mode, token);
                            if (rendered != null && MatchesAnchor(anchor.Ink, rendered)) matching++;
                            if (matching == 2 || matching + anchors.Count - index - 1 < 2) break;
                        }
                        if (matching != 2) continue;
                        if (models.Count == MaximumModelCount) return [];
                        models.Add(new Model(name, size, style, mode));
                    }
                }
            }
        }
        return models;
    }

    private static bool MatchesAnchor(Ink source, Ink model)
    {
        int excessColumns = source.Bounds.Width - model.Bounds.Width;
        if (excessColumns is < -1 or > 4 || source.Bounds.Height != model.Bounds.Height) return false;
        double scale = source.Peak / model.Peak;
        double limit = source.Mass * MatchTolerance;
        int offsetY = model.Bounds.Top - source.Bounds.Top;
        int sourceLeft = source.Bounds.Left;
        // A native word crop can reach an antialiased stroke at an adjacent
        // edge. Align within that small uncertainty, then require the full
        // independently rendered letter band to agree at native resolution.
        for (int shift = -1; shift <= Math.Max(0, excessColumns) + 1; shift++)
        {
            int offsetX = model.Bounds.Left - sourceLeft - shift;
            double difference = 0;
            for (int y = model.Bounds.Top - 1; y <= model.Bounds.Bottom && difference <= limit; y++)
                for (int x = model.Bounds.Left; x < model.Bounds.Right && difference <= limit; x++)
                    difference += Math.Abs(source.At(x - offsetX, y - offsetY) - model.At(x, y) * scale);
            if (difference <= limit) return true;
        }
        return false;
    }

    private static string? ReadPunctuation(Ink source, string original, List<Model> models, GlyphCanvas canvas,
        CancellationToken token)
    {
        string[] values = Forms(original);
        int split = source.Bounds.Top + (int)Math.Ceiling(source.Bounds.Height * PunctuationBand);
        string? agreed = null;
        foreach (Model model in models)
        {
            using var font = new Font(model.Family, model.PixelSize, model.Style, GraphicsUnit.Pixel);
            var templates = new List<Template>(values.Length);
            foreach (string text in values)
            {
                token.ThrowIfCancellationRequested();
                Ink? rendered = canvas.Draw(text, font, model.Rendering, token);
                if (rendered == null) return null;
                templates.Add(AlignBody(source, text, rendered, split));
            }
            string? winner = UniqueUpperMatch(source, templates, split);
            if (winner == null || (agreed != null && !String.Equals(agreed, winner, StringComparison.Ordinal))) return null;
            agreed = winner;
        }
        return agreed;
    }

    private static string[] Forms(string word)
    {
        string[] forms = [word];
        for (int index = 0; index < word.Length; index++)
        {
            string? letters = word[index] switch
            {
                '\u0022' or '\u201c' or '\u201d' => "\u0022\u201c\u201d",
                '\u0027' or '\u2018' or '\u2019' => "\u0027\u2018\u2019",
                _ => null
            };
            if (letters == null) continue;
            int position = index;
            forms = forms.SelectMany(form => letters.Select(mark => form[..position] + mark + form[(position + 1)..])).ToArray();
        }
        return forms;
    }

    private static Template AlignBody(Ink source, string value, Ink model, int split)
    {
        double best = Double.PositiveInfinity, next = Double.PositiveInfinity;
        int x = 0, y = 0;
        int offsetX = model.Bounds.Left - source.Bounds.Left;
        int offsetY = model.Bounds.Bottom - source.Bounds.Bottom;
        for (int dy = offsetY - 1; dy <= offsetY + 1; dy++)
            for (int dx = offsetX - 2; dx <= offsetX + 2; dx++)
            {
                double error = 0, mass = 0;
                for (int row = split; row < source.Height; row++)
                    for (int column = 0; column < source.Width; column++)
                    {
                        double observed = source.At(column, row);
                        double predicted = model.At(column + dx, row + dy);
                        error += Math.Abs(observed - predicted);
                        mass += Math.Max(observed, predicted);
                    }
                if (mass == 0) continue;
                double cost = error / mass;
                if (cost < best)
                {
                    next = best;
                    best = cost;
                    x = dx;
                    y = dy;
                }
                else if (cost < next) next = cost;
            }
        return new Template(value, model, x, y, best, next);
    }

    private static string? UniqueUpperMatch(Ink source, List<Template> templates, int split)
    {
        var errors = new double[templates.Count];
        double mass = 0;
        for (int y = 0; y < split; y++)
            for (int x = 0; x < source.Width; x++)
            {
                double low = 1, high = 0;
                foreach (Template candidate in templates)
                {
                    double value = candidate.At(x, y);
                    low = Math.Min(low, value);
                    high = Math.Max(high, value);
                }
                double separation = high - low;
                if (separation < SignificantInk) continue;
                mass += separation;
                double observed = source.At(x, y);
                for (int index = 0; index < templates.Count; index++)
                    errors[index] += separation * Math.Abs(observed - templates[index].At(x, y));
            }

        if (mass < 1) return null;
        Template? winner = null;
        for (int index = 0; index < templates.Count; index++)
        {
            Template candidate = templates[index];
            if (candidate.BodyError > MatchTolerance || errors[index] / mass > MatchTolerance) continue;
            if (winner != null || candidate.NextBodyError - candidate.BodyError <= MatchTolerance) return null;
            winner = candidate;
        }
        return winner?.Text;
    }

    private static Ink? ReadRaster(Bitmap bitmap, Rectangle area, bool source, CancellationToken token)
    {
        var levels = new double[area.Width * area.Height];
        var edge = new List<double>(2 * (area.Width + area.Height));
        var pixels = new byte[area.Width * 4];
        BitmapData data = bitmap.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < area.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, 0, pixels.Length);
                for (int x = 0; x < area.Width; x++)
                {
                    int index = x * 4;
                    if (pixels[index + 3] != 255) return null;
                    double value = (pixels[index] + 2 * pixels[index + 1] + pixels[index + 2]) / 4.0;
                    levels[y * area.Width + x] = value;
                    if (source && (y == 0 || x == 0 || y == area.Height - 1 || x == area.Width - 1)) edge.Add(value);
                }
            }
        }
        finally { bitmap.UnlockBits(data); }
        edge.Sort();
        double background = source ? edge[edge.Count / 2] : 255;
        double darkest = 0, lightest = 0;
        for (int index = 0; index < levels.Length; index++)
        {
            double relative = levels[index] - background;
            darkest = Math.Min(darkest, relative);
            lightest = Math.Max(lightest, relative);
            levels[index] = Math.Abs(relative);
        }
        double peak = Math.Max(-darkest, lightest);
        if (peak < 15 || (source && Math.Min(-darkest, lightest) > 3)) return null;
        double strength = source ? peak : 255;
        int left = area.Width, right = -1, top = area.Height, bottom = -1;
        double mass = 0;
        for (int y = 0; y < area.Height; y++)
            for (int x = 0; x < area.Width; x++)
            {
                int index = y * area.Width + x;
                levels[index] /= strength;
                mass += levels[index];
                if (levels[index] < SignificantInk) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
            }
        if (right < left || bottom < top || mass < 2) return null;
        return new Ink(levels, area.Width, area.Height, Rectangle.FromLTRB(left, top, right + 1, bottom + 1), peak / strength, mass);
    }

    private sealed class GlyphCanvas : IDisposable
    {
        private readonly Bitmap bitmap = new(480, 72, PixelFormat.Format32bppArgb);
        private readonly Graphics graphics;
        private readonly StringFormat layout = StringFormat.GenericTypographic;

        internal HashSet<string> InstalledFonts { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal GlyphCanvas()
        {
            graphics = Graphics.FromImage(bitmap);
            using var installed = new InstalledFontCollection();
            foreach (FontFamily family in installed.Families)
            {
                using (family) InstalledFonts.Add(family.Name);
            }
        }

        internal float MeasureWidth(string text, Font font) => graphics.MeasureString(text, font, bitmap.Width, layout).Width;

        internal Ink? Draw(string text, Font font, TextRenderingHint mode, CancellationToken token)
        {
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = mode;
            graphics.DrawString(text, font, Brushes.Black, new PointF(4, 3), layout);
            graphics.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            int width = Math.Min(bitmap.Width, (int)Math.Ceiling(MeasureWidth(text, font)) + 12);
            int height = Math.Min(bitmap.Height, (int)Math.Ceiling(font.GetHeight(graphics)) + 11);
            return ReadRaster(bitmap, new Rectangle(0, 0, width, height), false, token);
        }

        internal ColorInk? DrawSmallTextAnchor(string text, Font font, CancellationToken token)
        {
            const System.Windows.Forms.TextFormatFlags flags = System.Windows.Forms.TextFormatFlags.NoPadding |
                System.Windows.Forms.TextFormatFlags.NoPrefix | System.Windows.Forms.TextFormatFlags.SingleLine;
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            System.Windows.Forms.TextRenderer.DrawText(graphics, text, font, new Point(4, 3), Color.Black, Color.White, flags);
            graphics.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            Size measured = System.Windows.Forms.TextRenderer.MeasureText(graphics, text, font, Size.Empty, flags);
            return ReadSmallTextColorInk(bitmap, new Rectangle(0, 0, Math.Min(bitmap.Width, measured.Width + 10),
                Math.Min(bitmap.Height, measured.Height + 8)), token);
        }

        public void Dispose()
        {
            graphics.Dispose();
            layout.Dispose();
            bitmap.Dispose();
        }
    }
}
