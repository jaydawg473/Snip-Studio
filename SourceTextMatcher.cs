using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SnipStudio
{
    // A raster estimate, not recovered font metadata. Callers should keep all
    // fields editable and must not describe Confidence as an exact-font result.
    public sealed class SourceTextStyle
    {
        public string FontFamily { get; private set; }
        public float FontSizePixels { get; private set; }
        public FontStyle Style { get; private set; }
        public double Confidence { get; private set; }
        public string Description { get; private set; }
        internal ReadOnlyCollection<SourceTextCandidate> Candidates { get; private set; }
        internal ReadOnlyCollection<SourceTextCandidate> Models { get; private set; }
        internal SourceTextFamilyContext FamilyContext { get; private set; }

        internal SourceTextStyle(string family, float size, FontStyle style, double confidence, string description)
            : this(family, size, style, confidence, description, null) { }

        internal SourceTextStyle(string family, float size, FontStyle style, double confidence, string description,
            IEnumerable<SourceTextCandidate> candidates)
            : this(family, size, style, confidence, description, candidates, null, null) { }

        internal SourceTextStyle(string family, float size, FontStyle style, double confidence, string description,
            IEnumerable<SourceTextCandidate> candidates, IEnumerable<SourceTextCandidate> models, SourceTextFamilyContext context)
        {
            FontFamily = family;
            FontSizePixels = size;
            Style = style;
            Confidence = confidence;
            Description = description;
            Candidates = new List<SourceTextCandidate>(candidates ?? new SourceTextCandidate[0]).AsReadOnly();
            Models = new List<SourceTextCandidate>(models ?? new SourceTextCandidate[0]).AsReadOnly();
            FamilyContext = context;
        }
    }

    internal sealed class SourceTextCandidate
    {
        internal readonly string Family;
        internal readonly float Size;
        internal readonly FontStyle Style;
        internal readonly double Score;
        internal readonly bool Grows, SlantMismatch, StrokeMismatch;
        internal SourceTextCandidate(string family, float size, FontStyle style)
            : this(family, size, style, 0, false, false, false) { }
        internal SourceTextCandidate(string family, float size, FontStyle style, double score, bool grows, bool mismatch, bool strokeMismatch)
        { Family = family; Size = size; Style = style; Score = score; Grows = grows; SlantMismatch = mismatch; StrokeMismatch = strokeMismatch; }
    }

    public sealed class SourceTextFamilySample
    {
        public Rectangle Bounds { get; private set; }
        public string Text { get; private set; }
        public Color Foreground { get; private set; }
        public Color Background { get; private set; }
        public SourceTextFamilySample(Rectangle bounds, string text, Color foreground, Color background)
        { Bounds = bounds; Text = text; Foreground = foreground; Background = background; }
    }

    // A family-only raster prior; it contains no bitmap or editable line state.
    // EvidenceGap is a score difference, never a probability of exact recovery.
    public sealed class SourceTextFamilyContext
    {
        public string PreferredFamily { get; private set; }
        public int SampleCount { get; private set; }
        public double EvidenceGap { get; private set; }
        internal SourceTextFamilyContext(string family, int count, double gap)
        { PreferredFamily = family; SampleCount = count; EvidenceGap = gap; }
        internal double PriorFor(string family)
        {
            return String.Equals(family, PreferredFamily, StringComparison.OrdinalIgnoreCase) ?
                Math.Min(.06, .02 + Math.Max(0, EvidenceGap)) * Math.Min(1, SampleCount / 2.0) : 0;
        }
    }

    // This work is deliberately on-demand. Do not run it during startup,
    // screenshot capture, painting, zooming, or pointer movement.
    public static class SourceTextMatcher
    {
        private const int MaximumCachedStyles = 128;
        private const int MaximumTextLength = 160;
        private const float TemplateFontSize = 32;
        private static readonly string[] Families = { "Segoe UI", "Segoe UI Variable Small", "Segoe UI Variable Text", "Segoe UI Variable Display",
            "Arial", "Calibri", "Aptos", "Tahoma", "Verdana", "Times New Roman", "Cambria", "Consolas", "Courier New" };
        private static readonly FontStyle[] Styles = { FontStyle.Regular, FontStyle.Bold, FontStyle.Italic, FontStyle.Bold | FontStyle.Italic };
        private static readonly object CacheGate = new object();
        private static readonly Dictionary<string, SourceTextStyle> Cache = new Dictionary<string, SourceTextStyle>(StringComparer.Ordinal);
        private static readonly Queue<string> CacheOrder = new Queue<string>();
        private const int MaximumNativeCachedStyles = 16;
        private const int MaximumNativeCacheBytes = 2 * 1024 * 1024;
        private const int MaximumNativeCachedPixels = 128 * 1024;
        private static readonly Dictionary<string, NativeStyleCacheEntry> NativeCache = new Dictionary<string, NativeStyleCacheEntry>(StringComparer.Ordinal);
        private static readonly Queue<string> NativeCacheOrder = new Queue<string>();
        private static int nativeCacheBytes;

        public static SourceTextStyle Estimate(Bitmap source, Rectangle bounds, string text, Color foreground, Color background, CancellationToken cancellationToken)
        {
            if (source == null) throw new ArgumentNullException("source");
            cancellationToken.ThrowIfCancellationRequested();
            Rectangle clipped = Rectangle.Intersect(new Rectangle(Point.Empty, source.Size), bounds);
            SourceTextStyle fallback = Fallback(clipped.Height, "Source font estimated from line dimensions; choose a font if needed.");
            if (clipped.Width < 3 || clipped.Height < 3 || String.IsNullOrWhiteSpace(text)) return fallback;
            // Very short samples cannot distinguish font families reliably. Very
            // large/long lines are kept out of the shape-comparison work budget.
            if (LetterOrDigitCount(text) < 4 || text.Length > MaximumTextLength || clipped.Width > 8192 || clipped.Height > 512 || (long)clipped.Width * clipped.Height > 2000000)
                return fallback;

            double contrast = Square(foreground.R - background.R) + Square(foreground.G - background.G) + Square(foreground.B - background.B);
            if (contrast < 900) return Fallback(clipped.Height, "Source contrast is too low for font matching; font is estimated.");

            Coverage original;
            using (Bitmap sample = new Bitmap(clipped.Width, clipped.Height, PixelFormat.Format24bppRgb))
            {
                using (Graphics graphics = Graphics.FromImage(sample))
                {
                    graphics.Clear(Color.FromArgb(255, background));
                    graphics.DrawImage(source, new Rectangle(Point.Empty, sample.Size), clipped, GraphicsUnit.Pixel);
                }
                original = ReadCoverage(sample, foreground, background, cancellationToken);
            }
            if (original.Ink.Width < 2 || original.Ink.Height < 3 || !HasEnoughInk(original.Values, cancellationToken)) return fallback;
            int normalizedWidth = Math.Min(448, Math.Max(24, original.Ink.Width));
            int normalizedHeight = Math.Min(36, Math.Max(12, original.Ink.Height));
            byte[] observed = Normalize(original, normalizedWidth, normalizedHeight);
            string cacheKey = CacheKey(text, original.Ink.Size, normalizedWidth, normalizedHeight, observed);
            lock (CacheGate)
            {
                SourceTextStyle cached;
                if (Cache.TryGetValue(cacheKey, out cached)) return cached;
            }

            // Each worker owns its own GDI+ objects and writes a distinct slot.
            // Rank in the original order even on a tie. Keep the native editor
            // on its STA and bound the number of live raster buffers.
            ParallelOptions workers = new ParallelOptions {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(4, Math.Max(1, Environment.ProcessorCount / 2))
            };
            List<Match>[] byFamily = new List<Match>[Families.Length];
            Parallel.For(0, Families.Length, workers, familyIndex =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                string familyName = Families[familyIndex];
                List<Match> group = byFamily[familyIndex] = new List<Match>(Styles.Length);
                FontFamily family = null;
                try
                {
                    // Named FontFamily construction either resolves the installed
                    // family or fails. Do not mistake Font's silent fallback for
                    // evidence that an unavailable family matched the source.
                    family = new FontFamily(familyName);
                    if (!String.Equals(family.Name, familyName, StringComparison.OrdinalIgnoreCase)) return;
                    foreach (FontStyle style in Styles)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!family.IsStyleAvailable(style)) continue;
                        Match candidate = Compare(family, style, text, original, observed, normalizedWidth, normalizedHeight, cancellationToken);
                        if (candidate != null) group.Add(candidate);
                    }
                }
                catch (ArgumentException) { /* A common family is not installed. */ }
                catch (ExternalException) { /* A font could not render this sample. */ }
                finally { if (family != null) family.Dispose(); }
            });
            Match best = null;
            List<Match> matches = new List<Match>();
            double runnerUp = Double.NegativeInfinity;
            foreach (List<Match> group in byFamily)
            foreach (Match candidate in group)
            {
                matches.Add(candidate);
                if (best == null || candidate.Score > best.Score)
                {
                    if (best != null) runnerUp = Math.Max(runnerUp, best.Score);
                    best = candidate;
                }
                else runnerUp = Math.Max(runnerUp, candidate.Score);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (best == null || best.Score < .35) return fallback;
            // A 32px normalized template can rank a small-font style well while
            // extrapolating the wrong physical size. Validate every available
            // model at three nearby actual pixel sizes before the native
            // shortlist is formed. This remains background-only GDI work:
            // at most 52 templates plus 156 actual-size comparisons.
            // Prime the lazy source descriptors used by this pass, so
            // physical-size comparisons share strictly read-only source data.
            SlantState(original, cancellationToken);
            SourcePrefixInkMass(original);
            Parallel.For(0, matches.Count, workers, i =>
                CompareActualSizes(matches[i], text, original, foreground, background, cancellationToken));
            Match physicalBest = null;
            foreach (Match candidate in matches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Double.IsNegativeInfinity(candidate.ActualScore)) continue;
                if (BetterActualFit(candidate, physicalBest)) physicalBest = candidate;
            }
            if (physicalBest != null) best = physicalBest;
            double margin = Double.IsNegativeInfinity(runnerUp) ? 0 : Math.Max(0, best.Score - runnerUp);
            // Similar families can have almost identical glyphs. Deliberately
            // conservative confidence keeps this an adjustable starting point.
            double confidence = Math.Max(.1, Math.Min(.9, best.Score * .65 + margin * 1.5));
            SourceTextStyle result = new SourceTextStyle(best.Family, best.Size, best.Style, confidence,
                "Estimated source style: " + best.Family + StyleLabel(best.Style) + ", " + best.Size.ToString("0.#", CultureInfo.InvariantCulture) + " px. Adjust if needed.",
                Shortlist(best, matches), AllModels(matches), null);
            lock (CacheGate)
            {
                if (!Cache.ContainsKey(cacheKey))
                {
                    while (Cache.Count >= MaximumCachedStyles && CacheOrder.Count > 0) Cache.Remove(CacheOrder.Dequeue());
                    Cache[cacheKey] = result;
                    CacheOrder.Enqueue(cacheKey);
                }
            }
            return result;
        }

        public static SourceTextFamilyContext EstimateFamilyContext(Bitmap source, IEnumerable<SourceTextFamilySample> samples, CancellationToken token)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (samples == null) throw new ArgumentNullException("samples");
            token.ThrowIfCancellationRequested();
            Dictionary<string, double> totals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int attempted = 0, accepted = 0;
            foreach (SourceTextFamilySample sample in samples)
            {
                if (attempted++ >= 3) break;
                token.ThrowIfCancellationRequested();
                if (sample == null) continue;
                SourceTextStyle estimate = Estimate(source, sample.Bounds, sample.Text, sample.Foreground, sample.Background, token);
                if (estimate.Models.Count == 0) continue;
                Dictionary<string, SourceTextCandidate> familyBest = new Dictionary<string, SourceTextCandidate>(StringComparer.OrdinalIgnoreCase);
                foreach (SourceTextCandidate model in estimate.Models)
                {
                    SourceTextCandidate current;
                    if (!familyBest.TryGetValue(model.Family, out current) || BetterModel(model, current)) familyBest[model.Family] = model;
                }
                accepted++;
                foreach (KeyValuePair<string, SourceTextCandidate> item in familyBest)
                {
                    double total; int count;
                    totals.TryGetValue(item.Key, out total); counts.TryGetValue(item.Key, out count);
                    // Unsupported slant/growth must not gain a consensus vote
                    // merely by covering a long or misrecognized string.
                    totals[item.Key] = total + item.Value.Score - (item.Value.Grows ? .15 : 0) - (item.Value.SlantMismatch ? .15 : 0);
                    counts[item.Key] = count + 1;
                }
            }
            token.ThrowIfCancellationRequested();
            if (accepted == 0) return null;
            string bestFamily = null;
            double bestScore = Double.NegativeInfinity, second = Double.NegativeInfinity;
            foreach (string family in Families)
            {
                double total;
                if (!totals.TryGetValue(family, out total) || counts[family] != accepted) continue;
                double score = total / accepted;
                if (score > bestScore) { second = bestScore; bestScore = score; bestFamily = family; }
                else second = Math.Max(second, score);
            }
            return bestFamily == null ? null : new SourceTextFamilyContext(bestFamily, accepted,
                Double.IsNegativeInfinity(second) ? 0 : Math.Max(0, bestScore - second));
        }

        public static SourceTextStyle EstimateWithFamilyContext(Bitmap source, Rectangle bounds, string text,
            Color foreground, Color background, CancellationToken token, SourceTextFamilyContext context)
        {
            SourceTextStyle line = Estimate(source, bounds, text, foreground, background, token);
            if (context == null || line.Models.Count == 0) return line;
            // Retain independently supported alternatives. A document family
            // hint must not evict a better third-family line model.
            List<SourceTextCandidate> candidates = new List<SourceTextCandidate>(line.Candidates);
            foreach (FontStyle style in Styles)
                foreach (SourceTextCandidate model in line.Models)
                    if (model.Style == style && String.Equals(model.Family, context.PreferredFamily, StringComparison.OrdinalIgnoreCase))
                    {
                        bool present = false;
                        foreach (SourceTextCandidate existing in candidates)
                            if (existing.Family == model.Family && existing.Style == model.Style) { present = true; break; }
                        if (!present && candidates.Count < 12) candidates.Add(model);
                        break;
                    }
            return new SourceTextStyle(line.FontFamily, line.FontSizePixels, line.Style, line.Confidence, line.Description,
                candidates, line.Models, context);
        }

        private static bool BetterModel(SourceTextCandidate candidate, SourceTextCandidate current)
        {
            if (candidate.Grows != current.Grows) return !candidate.Grows;
            if (candidate.SlantMismatch != current.SlantMismatch) return !candidate.SlantMismatch;
            return candidate.Score > current.Score;
        }

        private static IEnumerable<SourceTextCandidate> AllModels(List<Match> matches)
        {
            List<SourceTextCandidate> models = new List<SourceTextCandidate>();
            foreach (Match match in matches)
                if (!Double.IsNegativeInfinity(match.ActualScore)) models.Add(new SourceTextCandidate(match.Family, match.Size,
                    match.Style, match.ActualScore, match.ActualGrows, match.ActualSlantMismatch, match.ActualStrokeMismatch));
            return models;
        }

        private static void CompareActualSizes(Match match, string text, Coverage original, Color foreground, Color background, CancellationToken token)
        {
            try
            {
                using (FontFamily family = new FontFamily(match.Family))
                using (StringFormat format = (StringFormat)StringFormat.GenericTypographic.Clone())
                using (SolidBrush brush = new SolidBrush(foreground))
                using (Bitmap measure = new Bitmap(1, 1))
                using (Graphics measuring = Graphics.FromImage(measure))
                {
                    format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                    format.Trimming = StringTrimming.None;
                    float center = (float)Math.Round(match.Size);
                    float[] sizes = { center, center - 1, center + 1 };
                    SourceTextCandidate model = new SourceTextCandidate(match.Family, match.Size, match.Style);
                    NativeMatch best = null;
                    foreach (float size in sizes)
                    {
                        token.ThrowIfCancellationRequested();
                        if (size < 8 || size > 160) continue;
                        using (Font font = new Font(family, size, match.Style, GraphicsUnit.Pixel))
                        {
                            SizeF measured = measuring.MeasureString(text, font, Int32.MaxValue, format);
                            int width = (int)Math.Ceiling(measured.Width) + 20;
                            int height = (int)Math.Ceiling(font.GetHeight()) + 20;
                            if (width < 4 || width > 8192 || height < 4 || height > 512) continue;
                            using (Bitmap rendered = new Bitmap(width, height, PixelFormat.Format24bppRgb))
                            {
                                using (Graphics graphics = Graphics.FromImage(rendered))
                                {
                                    graphics.Clear(background);
                                    graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                                    graphics.DrawString(text, font, brush, new PointF(8, 6), format);
                                }
                                Coverage predicted = ReadCoverage(rendered, foreground, background, token);
                                if (predicted.Ink.Width < 2 || predicted.Ink.Height < 2) continue;
                                // GDI antialiasing can have a different stroke
                                // thickness from final RichEdit output. Keep it
                                // out of the shortlist's hard stroke constraint.
                                NativeMatch comparison = PhysicalFitCore(original, predicted, size, token, false);
                                comparison.Candidate = model;
                                if (BetterNativeFit(comparison, best, original.Ink.Width)) best = comparison;
                            }
                        }
                    }
                    if (best == null) return;
                    match.Size = best.Size;
                    match.ActualScore = best.PhysicalScore;
                    match.ActualGrows = best.Grows;
                    match.ActualSlantMismatch = best.SlantMismatch;
                    match.ActualStrokeMismatch = best.StrokeMismatch;
                }
            }
            catch (ArgumentException) { }
            catch (ExternalException) { }
        }

        private static Match Compare(FontFamily family, FontStyle style, string text, Coverage original, byte[] observed, int width, int height, CancellationToken token)
        {
            using (Font font = new Font(family, TemplateFontSize, style, GraphicsUnit.Pixel))
            using (StringFormat format = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                format.Trimming = StringTrimming.None;
                SizeF measured;
                using (Bitmap measure = new Bitmap(1, 1))
                using (Graphics graphics = Graphics.FromImage(measure)) measured = graphics.MeasureString(text, font, Int32.MaxValue, format);
                int bitmapWidth = (int)Math.Ceiling(measured.Width) + 20;
                int bitmapHeight = (int)Math.Ceiling(font.GetHeight()) + 20;
                if (bitmapWidth < 4 || bitmapWidth > 8192 || bitmapHeight > 256) return null;
                Coverage template;
                using (Bitmap bitmap = new Bitmap(bitmapWidth, bitmapHeight, PixelFormat.Format24bppRgb))
                {
                    using (Graphics graphics = Graphics.FromImage(bitmap))
                    using (SolidBrush black = new SolidBrush(Color.Black))
                    {
                        graphics.Clear(Color.White);
                        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        graphics.DrawString(text, font, black, new PointF(8, 6), format);
                    }
                    template = ReadCoverage(bitmap, Color.Black, Color.White, token);
                }
                if (template.Ink.Width < 2 || template.Ink.Height < 2) return null;
                byte[] predicted = Normalize(template, width, height);
                double overlap = SoftOverlap(observed, predicted);
                double observedRatio = original.Ink.Width / (double)original.Ink.Height;
                double predictedRatio = template.Ink.Width / (double)template.Ink.Height;
                double geometryDifference = Math.Abs(Math.Log(predictedRatio / observedRatio));
                double score = .84 * overlap + .16 * (1 - Math.Min(1, geometryDifference * 2));
                float sizeFromHeight = TemplateFontSize * original.Ink.Height / template.Ink.Height;
                float sizeFromWidth = TemplateFontSize * original.Ink.Width / template.Ink.Width;
                float size = Math.Max(8, Math.Min(160, (float)Math.Round((sizeFromHeight * .7f + sizeFromWidth * .3f) * 10) / 10f));
                return new Match { Family = family.Name, Style = style, Size = size, Score = score };
            }
        }

        private static IEnumerable<SourceTextCandidate> Shortlist(Match best, List<Match> matches)
        {
            List<SourceTextCandidate> result = new List<SourceTextCandidate>();
            result.Add(new SourceTextCandidate(best.Family, best.Size, best.Style));
            foreach (FontStyle style in Styles)
            {
                foreach (Match candidate in matches)
                    if (candidate.Style == style && String.Equals(candidate.Family, best.Family, StringComparison.OrdinalIgnoreCase))
                    { AddCandidate(result, candidate); break; }
            }
            // Reserve every style, including Regular when the coarse winner is
            // Bold Italic. Also retain the best other-family model per style;
            // a coarse rasterizer must not decide the final weight or slant.
            foreach (FontStyle style in Styles)
            {
                Match other = null;
                foreach (Match candidate in matches)
                    if (!Double.IsNegativeInfinity(candidate.ActualScore) && candidate.Style == style &&
                        !String.Equals(candidate.Family, best.Family, StringComparison.OrdinalIgnoreCase) &&
                        BetterActualFit(candidate, other)) other = candidate;
                AddCandidate(result, other);
            }
            return result;
        }

        private static void AddCandidate(List<SourceTextCandidate> candidates, Match match)
        {
            if (match == null || candidates.Count >= 8) return;
            foreach (SourceTextCandidate candidate in candidates)
                if (candidate.Family == match.Family && candidate.Style == match.Style) return;
            candidates.Add(new SourceTextCandidate(match.Family, match.Size, match.Style));
        }

        // The background search remains GDI-only and MTA-safe. Validate at most
        // twelve shortlisted appearances with the final RichEdit renderer on STA,
        // once per edit. Never run this from paint, typing, or pointer movement.
        internal static SourceTextStyle RefineSizeOnUi(Bitmap source, Rectangle bounds, string text,
            Color foreground, Color background, SourceTextStyle initial, CancellationToken token)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (initial == null) throw new ArgumentNullException("initial");
            token.ThrowIfCancellationRequested();
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA) return initial;
            Rectangle clipped = Rectangle.Intersect(new Rectangle(Point.Empty, source.Size), bounds);
            if (clipped.Width < 3 || clipped.Height < 3 || clipped.Width > 8192 || clipped.Height > 512 ||
                String.IsNullOrWhiteSpace(text) || text.Length > MaximumTextLength || initial.Confidence <= .1) return initial;
            try
            {
                Coverage original;
                int nativeDpiX, nativeDpiY;
                using (Bitmap sample = new Bitmap(clipped.Width, clipped.Height, PixelFormat.Format24bppRgb))
                {
                    using (Graphics graphics = Graphics.FromImage(sample))
                    {
                        graphics.Clear(background); graphics.DrawImage(source, new Rectangle(Point.Empty, sample.Size), clipped, GraphicsUnit.Pixel);
                        // Match the device-capability inputs used by the native
                        // RichEdit renderer, including a changed display scale.
                        IntPtr hdc = graphics.GetHdc();
                        try { nativeDpiX = Math.Max(1, GetDeviceCaps(hdc, 88)); nativeDpiY = Math.Max(1, GetDeviceCaps(hdc, 90)); }
                        finally { graphics.ReleaseHdc(hdc); }
                    }
                    original = ReadCoverage(sample, foreground, background, token);
                }
                if (original.Ink.Width < 2 || original.Ink.Height < 3 || !HasEnoughInk(original.Values, token)) return initial;
                string nativeCacheKey = original.Values.Length <= MaximumNativeCachedPixels ?
                    NativeCacheKey(text, clipped.Size, original, foreground, background, initial, nativeDpiX, nativeDpiY) : null;
                SourceTextStyle reused;
                if (nativeCacheKey != null && TryNativeStyle(nativeCacheKey, original.Values, token, out reused)) return reused;
                int glyphCount = SimpleGlyphCount(text);
                Rectangle[] sourceGlyphs = glyphCount == 0 ? null : VerifiedGlyphRuns(original, glyphCount, token);
                Coverage sourceLeading = sourceGlyphs == null ? null : CropCoverage(original, sourceGlyphs[0]);
                string leadingText = null;
                if (sourceLeading != null)
                    foreach (char character in text) if (character != ' ') { leadingText = character.ToString(); break; }
                Dictionary<string, Coverage> leadingCache = new Dictionary<string, Coverage>(StringComparer.Ordinal);
                int renderWidth = Math.Min(8192, Math.Max(32, checked(clipped.Width * 2 + 32)));
                List<SourceTextCandidate> candidates = new List<SourceTextCandidate>();
                candidates.Add(new SourceTextCandidate(initial.FontFamily, initial.FontSizePixels, initial.Style));
                foreach (SourceTextCandidate candidate in initial.Candidates)
                {
                    if (candidates.Count >= 12) break;
                    if (candidate.Family == initial.FontFamily && candidate.Style == initial.Style) continue;
                    candidates.Add(candidate);
                }
                NativeMatch best = null, bestRegular = null, bestItalic = null;
                for (int candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
                {
                    SourceTextCandidate candidate = candidates[candidateIndex];
                    HashSet<string> renderedRtf = new HashSet<string>(StringComparer.Ordinal);
                    float center = (float)Math.Round(candidate.Size * 2) / 2;
                    float[] sizes = { center, center - .5f, center + .5f, center - 1, center + 1 };
                    foreach (float size in sizes)
                    {
                        token.ThrowIfCancellationRequested();
                        // Complete the bounded evidence set regardless of CPU
                        // scheduling. Timed partial searches can choose different
                        // styles for identical pixels. At most sixty full-run
                        // appearances plus sixty verified leading glyphs are
                        // rendered; cancellation stays active.
                        if (size < 8 || size > 160) continue;
                    string rtf = RichTextLayout.CreateStyleTrialRtf(text, candidate.Family, size, candidate.Style, foreground);
                    // Center is tested first and is nearest the coarse size.
                    // Canonically identical neighboring sizes add no evidence.
                    if (!renderedRtf.Add(rtf)) continue;
                    using (Bitmap rendered = RichTextLayout.RenderStyleTrial(rtf, renderWidth, background))
                    {
                        if (rendered == null) continue;
                        Coverage predicted = ReadCoverage(rendered, foreground, background, token);
                        if (predicted.Ink.Width < 2 || predicted.Ink.Height < 2) continue;
                        NativeMatch measured = PhysicalFit(original, predicted, size, token);
                        measured.Candidate = candidate;
                        if (sourceGlyphs != null)
                        {
                            Rectangle[] predictedGlyphs = VerifiedGlyphRuns(predicted, glyphCount, token);
                            if (predictedGlyphs != null)
                            {
                                measured.GlyphAgreement = GlyphAgreement(original, sourceGlyphs, predicted, predictedGlyphs, token);
                                measured.PhysicalScore = .5 * measured.PhysicalScore + .5 * measured.GlyphAgreement;
                            }
                            else
                            {
                                // A backend can join neighboring characters even
                                // when the source glyph identities are clear.
                                // Abstain from full-run correspondence, then test
                                // the same verified first character independently.
                                string glyphRtf = RichTextLayout.CreateStyleTrialRtf(leadingText, candidate.Family, size, candidate.Style, foreground);
                                Coverage leading;
                                if (!leadingCache.TryGetValue(glyphRtf, out leading))
                                {
                                    token.ThrowIfCancellationRequested();
                                    using (Bitmap glyphBitmap = RichTextLayout.RenderStyleTrial(glyphRtf, 256, background))
                                        leading = glyphBitmap == null ? null : ReadCoverage(glyphBitmap, foreground, background, token);
                                    leadingCache[glyphRtf] = leading;
                                }
                                if (leading != null && !leading.Ink.IsEmpty)
                                {
                                    measured.GlyphAgreement = PhysicalFit(sourceLeading, leading, size, token).PhysicalScore;
                                    measured.PhysicalScore = .5 * measured.PhysicalScore + .5 * measured.GlyphAgreement;
                                }
                            }
                        }
                        measured.AppearanceScore = measured.PhysicalScore;
                        if (initial.FamilyContext != null) measured.PhysicalScore += initial.FamilyContext.PriorFor(candidate.Family);
                        // Score size and appearance together. Selecting a size
                        // by bounding-box geometry first can discard the model
                        // whose unstretched source-pixel glyphs actually agree.
                        if (BetterNativeFit(measured, best, original.Ink.Width)) best = measured;
                        if (candidate.Style == FontStyle.Regular && BetterNativeFit(measured, bestRegular, original.Ink.Width))
                            bestRegular = measured;
                        if (candidate.Style == FontStyle.Italic && BetterNativeFit(measured, bestItalic, original.Ink.Width))
                            bestItalic = measured;
                    }
                    }
                }
                token.ThrowIfCancellationRequested();
                if (best == null || best.Grows) return initial;
                best = VerifyBoldWeight(best, bestRegular, bestItalic);
                SourceTextStyle result = new SourceTextStyle(best.Candidate.Family, best.Size, best.Candidate.Style, initial.Confidence,
                    "Estimated source style: " + best.Candidate.Family + StyleLabel(best.Candidate.Style) + ", " +
                    best.Size.ToString("0.#", CultureInfo.InvariantCulture) + " px. Appearance compared with editor rendering; adjust if needed.");
                if (nativeCacheKey != null) RememberNativeStyle(nativeCacheKey, original.Values, result);
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (ArgumentException) { return initial; }
            catch (InvalidOperationException) { return initial; }
            catch (ExternalException) { return initial; }
        }

        private static string NativeCacheKey(string text, Size sourceSize, Coverage coverage,
            Color foreground, Color background, SourceTextStyle initial, int nativeDpiX, int nativeDpiY)
        {
            StringBuilder key = new StringBuilder();
            AppendNativeField(key, CacheKey(text, coverage.Ink.Size, sourceSize.Width, sourceSize.Height, coverage.Values));
            key.Append('|').Append(foreground.ToArgb()).Append('|').Append(background.ToArgb()).Append('|')
                .Append(Thread.CurrentThread.ManagedThreadId).Append('|').Append(nativeDpiX).Append('|').Append(nativeDpiY)
                .Append('|').Append(initial.Confidence.ToString("R", CultureInfo.InvariantCulture));
            AppendNativeCandidate(key, initial.FontFamily, initial.FontSizePixels, initial.Style);
            int count = 1;
            foreach (SourceTextCandidate candidate in initial.Candidates)
            {
                if (count >= 12) break;
                if (candidate.Family == initial.FontFamily && candidate.Style == initial.Style) continue;
                AppendNativeCandidate(key, candidate.Family, candidate.Size, candidate.Style);
                count++;
            }
            if (initial.FamilyContext != null)
            {
                key.Append("|context|");
                AppendNativeField(key, initial.FamilyContext.PreferredFamily);
                key.Append('|').Append(initial.FamilyContext.SampleCount).Append('|')
                    .Append(initial.FamilyContext.EvidenceGap.ToString("R", CultureInfo.InvariantCulture));
            }
            return key.ToString();
        }

        private static void AppendNativeCandidate(StringBuilder key, string family, float size, FontStyle style)
        {
            key.Append('|'); AppendNativeField(key, family);
            key.Append('|').Append(size.ToString("R", CultureInfo.InvariantCulture)).Append('|').Append((int)style);
        }

        private static void AppendNativeField(StringBuilder key, string value)
        { value = value ?? ""; key.Append(value.Length).Append(':').Append(value); }

        private static bool TryNativeStyle(string key, byte[] coverage, CancellationToken token, out SourceTextStyle style)
        {
            token.ThrowIfCancellationRequested();
            lock (CacheGate)
            {
                NativeStyleCacheEntry entry;
                if (NativeCache.TryGetValue(key, out entry) && entry.Coverage.Length == coverage.Length)
                {
                    bool same = true;
                    for (int index = 0; index < coverage.Length; index++)
                        if (entry.Coverage[index] != coverage[index]) { same = false; break; }
                    if (same) { token.ThrowIfCancellationRequested(); style = entry.Style; return true; }
                }
            }
            style = null;
            return false;
        }

        private static void RememberNativeStyle(string key, byte[] coverage, SourceTextStyle style)
        {
            int bytes = coverage.Length + key.Length * 2;
            if (bytes > MaximumNativeCacheBytes) return;
            lock (CacheGate)
            {
                // A hash is an index, not proof of identical raster evidence.
                // TryNativeStyle also compares every observed coverage byte.
                if (NativeCache.ContainsKey(key)) return;
                while ((NativeCache.Count >= MaximumNativeCachedStyles || nativeCacheBytes + bytes > MaximumNativeCacheBytes) && NativeCacheOrder.Count > 0)
                {
                    string oldest = NativeCacheOrder.Dequeue();
                    NativeStyleCacheEntry entry;
                    if (NativeCache.TryGetValue(oldest, out entry)) { nativeCacheBytes -= entry.Bytes; NativeCache.Remove(oldest); }
                }
                NativeCache.Add(key, new NativeStyleCacheEntry { Coverage = (byte[])coverage.Clone(), Style = style, Bytes = bytes });
                NativeCacheOrder.Enqueue(key);
                nativeCacheBytes += bytes;
            }
        }

        private sealed class NativeStyleCacheEntry
        {
            internal byte[] Coverage;
            internal SourceTextStyle Style;
            internal int Bytes;
        }

        [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr hdc, int index);

        private static bool BetterActualFit(Match candidate, Match current)
        {
            if (current == null) return true;
            if (current.ActualGrows != candidate.ActualGrows) return !candidate.ActualGrows;
            if (current.ActualSlantMismatch != candidate.ActualSlantMismatch) return !candidate.ActualSlantMismatch;
            return candidate.ActualScore > current.ActualScore;
        }

        private static NativeMatch PhysicalFit(Coverage original, Coverage predicted, float size, CancellationToken token)
        {
            return PhysicalFitCore(original, predicted, size, token, true);
        }

        private static NativeMatch PhysicalFitCore(Coverage original, Coverage predicted, float size, CancellationToken token, bool validateStroke)
        {
            double sourceMass = SourcePrefixInkMass(original);
            double massRatio = PrefixInkMass(predicted, Math.Min(128, original.Ink.Width)) / Math.Max(1, sourceMass);
            int sourceSlant = SlantState(original, token);
            int predictedSlant = sourceSlant < 0 ? -1 : SlantState(predicted, token);
            NativeMatch result = new NativeMatch
            {
                Size = size, Width = predicted.Ink.Width, Height = predicted.Ink.Height,
                MassError = Math.Abs(Math.Log(Math.Max(.001, massRatio))),
                // Allow one pixel of ordinary antialiasing height variation.
                Geometry = Math.Abs(Math.Log(predicted.Ink.Width / (double)original.Ink.Width)) +
                    Math.Max(0, Math.Abs(predicted.Ink.Height - original.Ink.Height) - 1) / (double)original.Ink.Height,
                Grows = predicted.Ink.Width > original.Ink.Width * 1.10 + 2 || predicted.Ink.Height > original.Ink.Height + 1
            };
            MeasureAgreement(original, predicted, result);
            result.SlantMismatch = sourceSlant >= 0 && predictedSlant >= 0 && sourceSlant != predictedSlant;
            if (validateStroke) MeasureStrokeFit(original, predicted, result, token);
            result.PhysicalScore = .40 * result.Score + .35 * result.Prefix32 + .25 * result.Prefix64 -
                .15 * result.Geometry - .10 * result.MassError;
            return result;
        }

        private static NativeMatch VerifyBoldWeight(NativeMatch winner, NativeMatch regular, NativeMatch italic)
        {
            if ((winner.Candidate.Style & FontStyle.Bold) == 0) return winner;
            NativeMatch lighter = (winner.Candidate.Style & FontStyle.Italic) == 0 ? regular : italic;
            if (lighter == null || lighter.Grows || lighter.SlantMismatch != winner.SlantMismatch || lighter.StrokeMismatch)
                return winner;

            // Spacing and font-family resemblance can favor a heavier template
            // even when the source strokes are lighter. Compare appearance
            // without the document's family prior, and require a clearer gain
            // when a usable lighter match is closer on the measured weight.
            double requiredGain = .035;
            if (winner.StrokesThicker && winner.StrokeError is double boldError && lighter.StrokeError is double lightError)
                requiredGain += Math.Min(.12, .25 * Math.Max(0, boldError - lightError));
            return winner.AppearanceScore - lighter.AppearanceScore >= requiredGain ? winner : lighter;
        }

        private static bool BetterNativeFit(NativeMatch candidate, NativeMatch current, int sourceWidth)
        {
            if (current == null) return true;
            if (current.Grows != candidate.Grows) return !candidate.Grows;
            if (current.SlantMismatch != candidate.SlantMismatch) return !candidate.SlantMismatch;
            if (current.StrokeMismatch != candidate.StrokeMismatch) return !candidate.StrokeMismatch;
            return candidate.PhysicalScore > current.PhysicalScore + .0001 ||
                (Math.Abs(candidate.PhysicalScore - current.PhysicalScore) <= .0001 &&
                 (candidate.Geometry < current.Geometry - .0001 ||
                  (Math.Abs(candidate.Geometry - current.Geometry) <= .0001 &&
                   Math.Abs(candidate.Size - candidate.Candidate.Size) < Math.Abs(current.Size - current.Candidate.Size))));
        }

        private sealed class NativeMatch
        {
            internal SourceTextCandidate Candidate;
            internal float Size;
            internal double Score, Geometry, MassError, Prefix32, Prefix64, PhysicalScore, AppearanceScore, GlyphAgreement;
            internal double? StrokeError;
            internal int Width, Height;
            internal bool Grows, SlantMismatch, StrokeMismatch, StrokesThicker;
        }

        private static int SimpleGlyphCount(string text)
        {
            int count = 0;
            foreach (char c in text)
            {
                if (c == ' ') continue;
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))) return 0;
                count++;
            }
            return count >= 4 && count <= 16 ? count : 0;
        }

        private static Coverage CropCoverage(Coverage coverage, Rectangle bounds)
        {
            byte[] values = new byte[bounds.Width * bounds.Height];
            for (int y = 0; y < bounds.Height; y++)
            {
                Buffer.BlockCopy(coverage.Values, (bounds.Top + y) * coverage.Width + bounds.Left, values, y * bounds.Width, bounds.Width);
            }
            return new Coverage { Width = bounds.Width, Height = bounds.Height, Values = values,
                Ink = new Rectangle(0, 0, bounds.Width, bounds.Height) };
        }

        // Only a complete, independently separable simple run supplies glyph
        // identities. Joined/fragmented source ink abstains for the entire run.
        // Fixed-size analysis; no scaling, font-style labels or word rules.
        private static Rectangle[] VerifiedGlyphRuns(Coverage coverage, int expected, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Rectangle ink = coverage.Ink;
            if (expected < 4 || expected > 16 || ink.Width < 4 || ink.Width > 512 || ink.Height < 4 || ink.Height > 128) return null;
            List<Rectangle> groups = new List<Rectangle>();
            int start = -1, top = ink.Bottom, bottom = -1;
            for (int x = ink.Left; x <= ink.Right; x++)
            {
                if ((x & 31) == 0) token.ThrowIfCancellationRequested();
                bool present = false;
                if (x < ink.Right)
                    for (int y = ink.Top; y < ink.Bottom; y++)
                        if (coverage.Values[y * coverage.Width + x] >= 64)
                        { present = true; top = Math.Min(top, y); bottom = Math.Max(bottom, y); }
                if (present) { if (start < 0) start = x; }
                else if (start >= 0)
                { groups.Add(Rectangle.FromLTRB(start, top, x, bottom + 1)); start = -1; top = ink.Bottom; bottom = -1; }
            }
            if (groups.Count == expected) return groups.ToArray();
            int width = ink.Width, height = ink.Height;
            bool[] seen = new bool[width * height]; int[] queue = new int[seen.Length];
            groups.Clear();
            for (int first = 0; first < seen.Length; first++)
            {
                if ((first & 1023) == 0) token.ThrowIfCancellationRequested();
                int firstY = first / width, firstX = first % width;
                if (seen[first] || coverage.Values[(ink.Top + firstY) * coverage.Width + ink.Left + firstX] < 64) continue;
                int head = 0, tail = 1, left = width, right = -1, componentTop = height, componentBottom = -1;
                queue[0] = first; seen[first] = true;
                while (head < tail)
                {
                    int index = queue[head++], y = index / width, x = index % width;
                    left = Math.Min(left, x); right = Math.Max(right, x); componentTop = Math.Min(componentTop, y); componentBottom = Math.Max(componentBottom, y);
                    for (int direction = 0; direction < 4; direction++)
                    {
                        int nx = x + (direction == 0 ? -1 : direction == 1 ? 1 : 0);
                        int ny = y + (direction == 2 ? -1 : direction == 3 ? 1 : 0);
                        if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;
                        int next = ny * width + nx;
                        if (seen[next] || coverage.Values[(ink.Top + ny) * coverage.Width + ink.Left + nx] < 64) continue;
                        seen[next] = true; queue[tail++] = next;
                    }
                }
                if (componentBottom - componentTop + 1 >= height * .55 && tail >= 3)
                    groups.Add(Rectangle.FromLTRB(ink.Left + left, ink.Top + componentTop, ink.Left + right + 1, ink.Top + componentBottom + 1));
            }
            if (groups.Count != expected) return null;
            groups.Sort(delegate(Rectangle a, Rectangle b) { return a.Left.CompareTo(b.Left); });
            return groups.ToArray();
        }

        private static double GlyphAgreement(Coverage original, Rectangle[] sourceGlyphs, Coverage predicted, Rectangle[] predictedGlyphs, CancellationToken token)
        {
            double intersection = 0, union = 0;
            for (int i = 0; i < sourceGlyphs.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                Rectangle a = sourceGlyphs[i], b = predictedGlyphs[i];
                for (int y = 0; y < Math.Max(a.Height, b.Height); y++)
                    for (int x = 0; x < Math.Max(a.Width, b.Width); x++)
                    {
                        int av = x < a.Width && y < a.Height ? original.Values[(a.Top + y) * original.Width + a.Left + x] : 0;
                        int bv = x < b.Width && y < b.Height ? predicted.Values[(b.Top + y) * predicted.Width + b.Left + x] : 0;
                        intersection += Math.Min(av, bv); union += Math.Max(av, bv);
                    }
            }
            return intersection / Math.Max(1, union);
        }

        // Area divided by horizontal/vertical edge variation estimates stroke
        // thickness without assigning Regular/Bold from a family name. Require
        // disagreement in both axes before this independent evidence is used.
        // Null means unknown; each bounded coverage prefix is analyzed once.
        private static void MeasureStrokeFit(Coverage source, Coverage predicted, NativeMatch match, CancellationToken token)
        {
            double[] original = StrokeWidths(source, token);
            if (original == null) return;
            double[] candidate = StrokeWidths(predicted, token);
            if (candidate == null) return;
            double horizontal = candidate[0] / original[0], vertical = candidate[1] / original[1];
            match.StrokeMismatch = (horizontal < .75 && vertical < .75) || (horizontal > 4.0 / 3 && vertical > 4.0 / 3);
            match.StrokesThicker = horizontal > 1 && vertical > 1;
            match.StrokeError = Math.Abs(Math.Log(horizontal)) + Math.Abs(Math.Log(vertical));
        }

        private static double[] StrokeWidths(Coverage coverage, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (coverage.StrokeAnalyzed) return coverage.Stroke;
            int width = Math.Min(512, coverage.Ink.Width), height = coverage.Ink.Height;
            if (width < 8 || height < 6 || height > 128)
            { coverage.StrokeAnalyzed = true; return null; }
            double area = 0, horizontal = 0, vertical = 0;
            for (int y = 0; y < height; y++)
            {
                if ((y & 15) == 0) token.ThrowIfCancellationRequested();
                int offset = (coverage.Ink.Top + y) * coverage.Width + coverage.Ink.Left;
                int previous = 0;
                for (int x = 0; x < width; x++)
                {
                    int value = coverage.Values[offset + x];
                    int above = y == 0 ? 0 : coverage.Values[offset - coverage.Width + x];
                    area += value; horizontal += Math.Abs(value - previous); vertical += Math.Abs(value - above);
                    previous = value;
                }
                horizontal += previous;
            }
            int last = (coverage.Ink.Bottom - 1) * coverage.Width + coverage.Ink.Left;
            for (int x = 0; x < width; x++) vertical += coverage.Values[last + x];
            if (area >= 12 * 255 && horizontal > 1 && vertical > 1)
            {
                double x = area / horizontal, y = area / vertical;
                if (!Double.IsNaN(x) && !Double.IsInfinity(x) && !Double.IsNaN(y) && !Double.IsInfinity(y) && x > 0 && y > 0)
                    coverage.Stroke = new double[] { x, y };
            }
            coverage.StrokeAnalyzed = true;
            return coverage.Stroke;
        }

        // An image descriptor, independent of OCR spelling and FontStyle.
        // Compare signed horizontal edges between separated rows. Vertical
        // stems agree at zero shift; slanted stems agree at a nonzero shift.
        // Ambiguous evidence does not impose a slant preference. Each coverage
        // is analyzed once; two lags, <=32 row pairs, <=512 columns, <=17 shifts.
        private static int SlantState(Coverage coverage, CancellationToken token)
        {
            if (coverage.SlantAnalyzed) return coverage.Slant;
            int width = Math.Min(512, coverage.Ink.Width), height = coverage.Ink.Height;
            if (width < 8 || height < 6 || height > 128)
            { coverage.SlantAnalyzed = true; coverage.Slant = -1; return -1; }
            int agreed = -1;
            int[] lags = { Math.Max(2, height / 3), Math.Max(2, height / 2) };
            int maximumShift = Math.Min(8, Math.Max(3, height / 6));
            // Reuse each lower edge across all shifts. A zero-padded row
            // contributes exactly zero for out-of-range comparisons.
            int[] lowerEdges = new int[width - 1 + maximumShift * 2];
            foreach (int lag in lags)
            {
                token.ThrowIfCancellationRequested();
                int availableRows = height - lag, rows = Math.Min(32, availableRows);
                double[] products = new double[maximumShift * 2 + 1];
                double upperEnergy = 0, lowerEnergy = 0;
                for (int row = 0; row < rows; row++)
                {
                    int y = rows < 2 ? 0 : row * (availableRows - 1) / (rows - 1);
                    int upper = (coverage.Ink.Top + y) * coverage.Width + coverage.Ink.Left;
                    int lower = (coverage.Ink.Top + y + lag) * coverage.Width + coverage.Ink.Left;
                    for (int x = 0; x < width - 1; x++)
                    {
                        int b = coverage.Values[lower + x + 1] - coverage.Values[lower + x];
                        lowerEdges[x + maximumShift] = b;
                        lowerEnergy += b * b;
                    }
                    for (int x = 0; x < width - 1; x++)
                    {
                        int a = coverage.Values[upper + x + 1] - coverage.Values[upper + x];
                        if (a == 0) continue;
                        upperEnergy += a * a;
                        for (int i = 0; i < products.Length; i++) products[i] += a * lowerEdges[x + i];
                    }
                }
                double denominator = Math.Sqrt(upperEnergy * lowerEnergy);
                if (denominator < 1) continue;
                double zero = products[maximumShift] / denominator;
                double bestNonzero = Double.NegativeInfinity;
                for (int shift = 0; shift < products.Length; shift++)
                    if (shift != maximumShift) bestNonzero = Math.Max(bestNonzero, products[shift] / denominator);
                int state = zero >= .1 && zero - bestNonzero >= .05 ? 0 :
                    bestNonzero >= .1 && bestNonzero - zero >= .05 ? 1 : -1;
                if (state < 0) continue;
                if (agreed >= 0 && agreed != state) { agreed = -1; break; }
                agreed = state;
            }
            coverage.Slant = agreed; coverage.SlantAnalyzed = true;
            return agreed;
        }

        // The source prefix is fixed for the lifetime of this raster. The
        // candidate prefix still uses the source width, even for wider text.
        private static double SourcePrefixInkMass(Coverage source)
        {
            if (!source.PrefixMass.HasValue)
                source.PrefixMass = PrefixInkMass(source, Math.Min(128, source.Ink.Width));
            return source.PrefixMass.Value;
        }

        private static double PrefixInkMass(Coverage coverage, int width)
        {
            double mass = 0;
            int columns = Math.Min(width, coverage.Ink.Width);
            for (int y = coverage.Ink.Top; y < coverage.Ink.Bottom; y++)
                for (int x = 0; x < columns; x++) mass += coverage.Values[y * coverage.Width + coverage.Ink.Left + x];
            return mass;
        }

        // The full run and its two prefixes use the same integer pixel sums.
        // Visit each pair once. Outside the shared rectangle only union grows.
        private static void MeasureAgreement(Coverage original, Coverage predicted, NativeMatch result)
        {
            int width = Math.Max(original.Ink.Width, predicted.Ink.Width);
            int height = Math.Max(original.Ink.Height, predicted.Ink.Height);
            long intersection = 0, union = 0;
            int start = 0;
            for (int segment = 0; segment < 3; segment++)
            {
                int end = segment == 2 ? width : Math.Min(width, segment == 0 ? 32 : 64);
                for (int y = 0; start < end && y < height; y++)
                {
                    int a = (original.Ink.Top + y) * original.Width + original.Ink.Left;
                    int b = (predicted.Ink.Top + y) * predicted.Width + predicted.Ink.Left;
                    int aEnd = y < original.Ink.Height ? Math.Min(end, original.Ink.Width) : 0;
                    int bEnd = y < predicted.Ink.Height ? Math.Min(end, predicted.Ink.Width) : 0;
                    int common = Math.Min(aEnd, bEnd);
                    int x = start;
                    for (; x < common; x++)
                    {
                        int observed = original.Values[a + x], candidate = predicted.Values[b + x];
                        intersection += Math.Min(observed, candidate);
                        union += Math.Max(observed, candidate);
                    }
                    for (; x < aEnd; x++) union += original.Values[a + x];
                    for (; x < bEnd; x++) union += predicted.Values[b + x];
                }
                double score = intersection / (double)Math.Max(1L, union);
                if (segment == 0) result.Prefix32 = score;
                else if (segment == 1) result.Prefix64 = score;
                else result.Score = score;
                start = end;
            }
        }

        // Only the original sample needs this gate. Trial font and cropped
        // glyph rasters use the coverage bytes directly. Keep the original
        // accumulation order at the threshold for very faint text.
        internal static bool HasEnoughInk(byte[] values, CancellationToken token)
        {
            double energy = 0;
            for (int i = 0; i < values.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                if (values[i] == 0) continue;
                energy += values[i] / 255.0;
                if (energy >= 12) return true;
            }
            return false;
        }

        private static Coverage ReadCoverage(Bitmap bitmap, Color foreground, Color background, CancellationToken token)
        {
            int width = bitmap.Width, height = bitmap.Height;
            byte[] values = new byte[checked(width * height)];
            byte[] row = new byte[checked(width * 3)];
            int left = width, top = height, right = -1, bottom = -1;
            int bgRed = background.R, bgGreen = background.G, bgBlue = background.B;
            double red = foreground.R - bgRed, green = foreground.G - bgGreen, blue = foreground.B - bgBlue;
            double denominator = Math.Max(1, red * red + green * green + blue * blue);
            bool blackOnWhite = red == -255 && green == -255 && blue == -255;
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                for (int y = 0; y < height; y++)
                {
                    if ((y & 15) == 0) token.ThrowIfCancellationRequested();
                    Marshal.Copy(IntPtr.Add(data.Scan0, checked(y * data.Stride)), row, 0, row.Length);
                    int destination = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        int position = x * 3;
                        int r = row[position + 2] - bgRed, g = row[position + 1] - bgGreen, b = row[position] - bgBlue;
                        // Most trial pixels are unpainted margins. The
                        // destination is already zero-initialized.
                        if ((r | g | b) == 0) continue;
                        // On the black-on-white font templates the projection
                        // is the mean of three byte deficits. A third cannot
                        // be a half-integer, so nearest rounding is exact.
                        byte coverage;
                        if (blackOnWhite) coverage = (byte)((1 - r - g - b) / 3);
                        else
                        {
                            double ink = (r * red + g * green + b * blue) / denominator;
                            coverage = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(ink * 255)));
                        }
                        values[destination + x] = coverage;
                        if (coverage < 42) continue;
                        left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x); bottom = Math.Max(bottom, y);
                    }
                }
            }
            finally { bitmap.UnlockBits(data); }
            Rectangle inkBounds = right < left ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
            return new Coverage { Width = width, Height = height, Values = values, Ink = inkBounds };
        }

        private static byte[] Normalize(Coverage coverage, int width, int height)
        {
            byte[] normalized = new byte[width * height];
            for (int y = 0; y < height; y++)
            {
                double sourceY = Math.Max(coverage.Ink.Top, Math.Min(coverage.Ink.Bottom - 1, coverage.Ink.Top + (y + .5) * coverage.Ink.Height / height - .5));
                int y0 = (int)Math.Floor(sourceY);
                int y1 = Math.Min(coverage.Ink.Bottom - 1, y0 + 1);
                double fy = sourceY - y0;
                for (int x = 0; x < width; x++)
                {
                    double sourceX = Math.Max(coverage.Ink.Left, Math.Min(coverage.Ink.Right - 1, coverage.Ink.Left + (x + .5) * coverage.Ink.Width / width - .5));
                    int x0 = (int)Math.Floor(sourceX);
                    int x1 = Math.Min(coverage.Ink.Right - 1, x0 + 1);
                    double fx = sourceX - x0;
                    double upper = coverage.Values[y0 * coverage.Width + x0] * (1 - fx) + coverage.Values[y0 * coverage.Width + x1] * fx;
                    double lower = coverage.Values[y1 * coverage.Width + x0] * (1 - fx) + coverage.Values[y1 * coverage.Width + x1] * fx;
                    normalized[y * width + x] = (byte)Math.Round(upper * (1 - fy) + lower * fy);
                }
            }
            return normalized;
        }

        private static double SoftOverlap(byte[] observed, byte[] predicted)
        {
            double intersection = 0, total = 0;
            for (int i = 0; i < observed.Length; i++)
            {
                intersection += Math.Min(observed[i], predicted[i]);
                total += Math.Max(observed[i], predicted[i]);
            }
            return total == 0 ? 0 : intersection / total;
        }

        private static string CacheKey(string text, Size originalSize, int width, int height, byte[] coverage)
        {
            ulong hash = 14695981039346656037UL;
            unchecked { foreach (byte value in coverage) { hash ^= value; hash *= 1099511628211UL; } }
            return text + "\n" + originalSize.Width.ToString(CultureInfo.InvariantCulture) + ":" + originalSize.Height.ToString(CultureInfo.InvariantCulture) + ":" + width + ":" + height + ":" + hash.ToString("X16", CultureInfo.InvariantCulture);
        }
        private static SourceTextStyle Fallback(int height, string description)
        {
            return new SourceTextStyle("Segoe UI", Math.Max(8, Math.Min(160, (float)Math.Round(height * 1.2))), FontStyle.Regular, .1, description);
        }
        private static int LetterOrDigitCount(string text)
        {
            int count = 0;
            foreach (char value in text) if (Char.IsLetterOrDigit(value)) count++;
            return count;
        }
        private static double Square(double value) { return value * value; }
        private static string StyleLabel(FontStyle style)
        {
            return style == (FontStyle.Bold | FontStyle.Italic) ? " Bold Italic" : style == FontStyle.Bold ? " Bold" : style == FontStyle.Italic ? " Italic" : "";
        }
        private sealed class Coverage
        {
            internal int Width, Height;
            internal byte[] Values;
            internal Rectangle Ink;
            internal double? PrefixMass;
            internal bool SlantAnalyzed;
            internal int Slant;
            internal bool StrokeAnalyzed;
            internal double[] Stroke;
        }
        private sealed class Match
        {
            internal string Family;
            internal FontStyle Style;
            internal float Size;
            internal double Score;
            internal double ActualScore = Double.NegativeInfinity;
            internal bool ActualGrows;
            internal bool ActualSlantMismatch;
            internal bool ActualStrokeMismatch;
        }
    }
}
