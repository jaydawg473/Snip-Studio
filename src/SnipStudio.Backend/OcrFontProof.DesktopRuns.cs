#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    private static readonly Regex LogTimestamp = new(
        @"\A\[?\d{1,2}:\d{2}:\d{2}(?:[.,]\d{1,7})?\]?\s", RegexOptions.CultureInvariant);
    private static readonly Regex ClockCell = new(
        @"\A(?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9](?:[.,][0-9]{1,7})?\z", RegexOptions.CultureInvariant);
    internal static bool IsClockCell(string value) => ClockCell.IsMatch(value);
    // Native OCR can start midway through a filename, so discover both
    // ends of the ink independently of the proposed word boundaries.
    private static IEnumerable<Strip> DesktopRuns(Bitmap image, TextRecognitionResult result, CancellationToken token, bool wide)
    {
        const int rowSeparation = 6;
        static int Center(TextLineRegion line) => (int)Math.Round(line.Bounds.Top+line.Bounds.Height/2);
        var centers = new List<int>();
        foreach (var line in result.Lines.OrderBy(l => l.Bounds.Height))
        {
            token.ThrowIfCancellationRequested();
            if (line.Bounds.Height is < 7 or > 24) continue;
            int y = Center(line);
            if (centers.Any(c => Math.Abs(c-y) < rowSeparation)) continue;
            centers.Add(y);
            // A tight second pass separates icons from small type and
            // avoids sampling the edge of a nearby selected row.
            int dy = wide ? Math.Clamp((int)Math.Ceiling(line.Bounds.Height*.7)+1, 9, 15)
                : Math.Clamp((int)Math.Ceiling(line.Bounds.Height*.6), 8, 13);
            int top = Math.Max(0,y-dy), bottom = Math.Min(image.Height,y+dy);
            if (!wide)
            {
                // A short number may have been the first anchor on a row
                // with descenders. Include the other cells and a clear edge.
                foreach (var sibling in result.Lines)
                {
                    // Every anchor skipped as a duplicate must contribute its extent.
                    if (sibling.Bounds.Height is < 6 or > 24 ||
                        Math.Abs(Center(sibling)-y) >= rowSeparation) continue;
                    top = Math.Max(0,Math.Min(top,(int)Math.Floor(sibling.Bounds.Top)-2));
                    bottom = Math.Min(image.Height,Math.Max(bottom,(int)Math.Ceiling(sibling.Bounds.Bottom)+2));
                }
            }
            if (bottom-top < 8) continue;
            int w = image.Width;
            var pixels = TextRecognition.ReadPixels(image,Rectangle.FromLTRB(0,top,w,bottom));
            // Do not include a neighboring selection band in the sampling
            // box. Fall back to a tighter edge only on a broad color change.
            int origin = top, mid = y-top;
            bool Changed(int j)
            {
                int count=0, span=0;
                byte prev=0;
                for (int x=0;x<w;x+=5)
                {
                    byte value = pixels[4*(j*w+x)+1];
                    if (value != prev) span=0;
                    prev=value;
                    if (value!=pixels[4*(mid*w+x)+1])
                    {
                        count++;
                        if (++span >= 12 && span*20>=w) return true;
                    }
                    else span=0;
                }
                return count*10>w;
            }
            if (mid < 0 || y >= bottom) continue;
            while (top < y-6 && Changed(top-origin)) top++;
            while (bottom > y+6 && Changed(bottom-origin-1)) bottom--;
            // Keep the two-space gaps used in console output. A leading
            // graphic separated from the text is isolated below.
            int start = -1, end = -1, gap = wide ? Math.Max(25,2*dy) : 8;
            for (int x = 0; x <= w; x++)
            {
                bool uniform = true;
                for (int j = top-origin; x < w && j < bottom-origin; j++)
                    if (pixels[4*(j*w+x)+1] != pixels[4*(mid*w+x)+1]) { uniform = false; break; }
                if (!uniform)
                {
                    if (start < 0) start = x;
                    end = x;
                }
                else if (start >= 0 && (x == w || x-end >= gap))
                {
                    int a = start;
                    start = -1;
                    if (a < 1 || end >= w-1 || end-a is < 3 or > 1150) continue;
                    var box = Rectangle.FromLTRB(a-1,top,end+2,bottom);
                    if (Crop(image,new TextLineRegion { Text = "" },box) is { } strip &&
                        Math.Abs(strip.Area.Top+strip.H/2-y) <= 4)
                    {
                        // A uniform gap after a small symbol may separate a
                        // button or file icon from the adjacent label.
                        int split = IconGap(strip);
                        if (split > 0 && Crop(image,strip.Row,Rectangle.FromLTRB(a+split-1,top,end+2,bottom))
                            is { } label)
                        {
                            label.Row.ExcludedGraphicBounds = Rectangle.FromLTRB(a,strip.Area.Top,
                                a+split-1,strip.Area.Bottom);
                            yield return label;
                        }
                        else yield return strip;
                    }
                }
            }
        }
    }

    private static int IconGap(Strip strip)
    {
        int last = -1;
        for (int x=0;x<Math.Min(56,strip.W);x++)
        {
            bool occupied = false;
            for (int y=0;y<strip.H;y++)
                if (strip.Ink[y*strip.W+x]!=strip.Paper) { occupied=true; break; }
            if (!occupied) continue;
            if (last is >= 7 and < 29 && x-last >= 10 && strip.W-x >= 24)
            {
                int wide = 0;
                for (int y=0;y<strip.H;y++)
                {
                    int n = 0;
                    for (int j=0;j<=last;j++)
                        if (strip.Ink[y*strip.W+j]!=strip.Paper) n++;
                    if (n > last*.8) wide++;
                }
                // Avoid cutting off normal letters, punctuation or list numbers.
                // A single digit or initial separated by spaces must remain.
                return wide >= 2 && strip.H >= 10 && last >= 9 && last*2 >= strip.H ? x : 0;
            }
            last = x;
        }
        return 0;
    }

    private sealed record DesktopFace(string Name, float Height, FontStyle Style, bool Gdi, bool Transparent,
        bool ClearType = false);

    // TextRenderer without an explicit background can produce a fringe
    // darker than the actual brush. Probe the dominant non-background shade.
    // This is only a rendering hint, never a tolerance on the pixel proof.
    private static byte Foreground(Strip run)
    {
        Span<int> counts = stackalloc int[256];
        counts.Clear();
        byte best = run.Pen;
        foreach (byte v in run.Ink)
            if (Math.Abs(v-run.Paper) >= 60 && ++counts[v] > counts[best]) best = v;
        return best;
    }

    // Use the provider's letters as font hints only. Probe either end so
    // that a truncated prefix or a misread first letter is not fatal.
    private static bool HasAnchor(Strip s, string text, Font font, DesktopFace face, Bitmap canvas,
        Graphics g, StringFormat format)
    {
        if (text.Length < 3) return false;
        using var ink = new SolidBrush(Gray(s.Pen));
        foreach (bool tail in new[] { false, true })
        {
            var sample = tail ? text[^3..] : text[..3];
            g.Clear(Gray(s.Paper));
            if (face.Gdi) DrawCell(g,sample,font,Pad,ink.Color,Gray(s.Paper),face.Transparent);
            else g.DrawString(sample,font,ink,Pad,Pad,format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            var bytes = TextRecognition.ReadPixels(canvas);
            Rectangle box = Bounds(bytes,canvas.Width,0,canvas.Width,s.Paper);
            if (box.Height > s.H || box.Width > s.W || box.Width < 5) continue;
            int n = Math.Min(8,box.Width-2);
            for (int offset = 0; offset <= s.H-box.Height; offset++)
            {
                bool ok = true;
                for (int x = 0; x < n && ok; x++)
                for (int y = 0; y < s.H; y++)
                {
                    int iy = box.Top + y - offset;
                    int ix = tail ? box.Right-1-x : box.Left+x;
                    byte c = iy < 0 || iy >= Cell ? s.Paper : bytes[4*(iy*canvas.Width+ix)+1];
                    if (!SameInk(c, s.Ink[y*s.W+(tail ? s.W-1-x : x)],s)) { ok = false; break; }
                }
                if (ok) return true;
            }
        }
        return false;
    }

    // Windows can omit a complete identifier containing underscores. On a
    // temporary copy, separate its components for an independent spelling
    // hint. Only the original, unmodified strip can prove the final text.
    internal static async Task ReviewTruncatedRunsAsync(TextRecognitionResult result, Bitmap image,
        CancellationToken token)
    {
        if (!result.Available || result.DetectedGrid != null || result.IsCodeLayout ||
            Math.Abs(result.TextAngle ?? 0) > 2 || image.Width is < 50 or > 2400 || image.Height > 1800 ||
            result.Lines.Count is < 2 or > 160 || result.Lines.Count(l => DrivePath(l.Text)) >= 3) return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(750));
        try
        {
            await ReviewDialogPathsAsync(result,image,budget.Token).ConfigureAwait(false);
            await ReviewSuffixesAsync(result,image,budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        {
            // The independent suffix retry is optional.
        }
        catch (Exception error) when (error is ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            // An unavailable raster or font must not invalidate the first read.
        }
    }

    private static async Task ReviewSuffixesAsync(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        int attempts = 0;
        foreach (var run in DesktopRuns(image,result,token,true).DistinctBy(s => s.Area).Take(240).ToList())
        {
            token.ThrowIfCancellationRequested();
            if (!run.Row.ExcludedGraphicBounds.IsEmpty || run.H < 8 ||
                result.ProtectedGraphics.Any(g => g.IntersectsWith(run.Area))) continue;
            var old = result.Lines.Where(l => l.Bounds.IntersectsWith(run.Area)).ToArray();
            if (old.Length != 1 || !old[0].ExcludedGraphicBounds.IsEmpty || !old[0].RecognitionClipBounds.IsEmpty ||
                old[0].Words.Any(w => w.Footprint != null) || Math.Abs(old[0].Bounds.Left-run.Area.Left) > 3) continue;
            int start = (int)Math.Ceiling(old[0].Bounds.Right)-run.Area.Left;
            if (start < 12 || run.W-start is < 28 or > 480) continue;
            // Require a clear gap after the last recognized word and low,
            // isolated horizontal strokes on the final scan line.
            bool Clear(int x) => Enumerable.Range(0,run.H).All(y => run.Ink[y*run.W+x] == run.Paper);
            if (!Clear(start) || !Clear(start+1)) continue;
            int bottom = (run.H-1)*run.W;
            var rules = new List<Rectangle>();
            for (int x=start;x<run.W;)
            {
                if (run.Ink[bottom+x] == run.Paper) { x++; continue; }
                int left = x++;
                while (x < run.W && run.Ink[bottom+x] != run.Paper) x++;
                if (left <= start || x == run.W || x-left < Math.Max(4,run.H/3) || x-left > run.H ||
                    !Enumerable.Range(left,x-left).All(i => run.Ink[bottom-run.W+i] == run.Paper)) continue;
                rules.Add(new Rectangle(left-start+6,run.H+5,x-left,1));
            }
            if (rules.Count == 0) continue;
            if (++attempts > 2) break;
            using var crop = new Bitmap(run.W-start+12,run.H+12);
            using (var g = Graphics.FromImage(crop))
            using (var paper = new SolidBrush(Gray(run.Paper)))
            {
                g.Clear(paper.Color);
                g.DrawImage(image,new Rectangle(6,6,run.W-start,run.H),
                    new Rectangle(run.Area.X+start,run.Area.Y,run.W-start,run.H),GraphicsUnit.Pixel);
                g.FillRectangles(paper,rules.ToArray());
            }
            using var large = new Bitmap(crop.Width*3,crop.Height*3);
            using (var g = Graphics.FromImage(large))
            {
                g.Clear(Gray(run.Paper));
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(crop,0,0,large.Width,large.Height);
            }
            var read = await TextRecognition.RecognizeAsync(large,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            TextRecognition.RecordRecoveryRead(result,read);
            if (read.Available && read.Lines.Count == 1 && Math.Abs(read.TextAngle ?? 0) <= 2 &&
                read.RawText is { Length: >= 3 and <= 100 } suffix && suffix.Contains(' '))
                RecoverDesktopRuns(result,image,token,run,suffix);
        }
    }

    private sealed record EditField(Rectangle Box, Strip Ink, TextLineRegion Label, bool Occupied);

    // An enclosed field gives us an independent boundary even when OCR
    // only found an interior word. Ignore open or clipped borders.
    private static IEnumerable<EditField> BorderedFields(TextRecognitionResult result, Bitmap image,
        CancellationToken token)
    {
        if (result.Lines.Count > 40 || image.Width*image.Height > 1_600_000) yield break;
        var labels = result.Lines.Where(l => l.Bounds.Height is >= 8 and <= 28 &&
            l.Text.Any(char.IsLetter) && l.ExcludedGraphicBounds.IsEmpty).ToArray();
        if (labels.Length < 2) yield break;
        var seen = new HashSet<Rectangle>();
        var bytes = TextRecognition.ReadPixels(image);
        int At(int x,int y) => bytes[4*(y*image.Width+x)+1];
        foreach (var label in labels)
        {
            token.ThrowIfCancellationRequested();
            int start = Math.Max(0,(int)label.Bounds.Left-4);
            int top = Math.Max(1,(int)Math.Ceiling(label.Bounds.Bottom));
            for (int y=top;y<Math.Min(image.Height-12,top+28);y++)
            for (int left=start;left<=start+9 && left<image.Width-54;left++)
            {
                int border=At(left,y);
                if (border == At(left,y-1) || border != At(left,y+1) || border != At(left+50,y) ||
                    border == At(left+1,y+1)) continue;
                int right = left+1;
                while (right+1<image.Width && At(right+1,y)==border) right++;
                if (right-left is < 54 or > 1150 || At(right,y+1)!=border) continue;
                int bottom=y+1;
                while (bottom+1<image.Height && bottom-y<54 && At(left,bottom+1)==border &&
                    At(right,bottom+1)==border) bottom++;
                if (bottom-y is < 12 or >= 54 ||
                    !Enumerable.Range(left,right-left+1).All(x => At(x,bottom)==border)) continue;
                var box = Rectangle.FromLTRB(left+1,y+1,right,bottom);
                if (!seen.Add(box) || result.ProtectedGraphics.Any(r=>r.IntersectsWith(box)) ||
                    Crop(image,new TextLineRegion { Text="" },box) is not { } strip) continue;
                yield return new EditField(box, strip, label, result.Lines.Any(l => l.Bounds.IntersectsWith(box)));
            }
        }
    }

    // For an entirely missed field require a second, occupied field of
    // matching geometry. Never borrow text from the neighbouring field.
    private static IEnumerable<Strip> MissingFields(EditField[] fields)
    {
        foreach (var field in fields.Where(f => !f.Occupied))
            if (fields.Any(other => other.Occupied && other.Box.Left == field.Box.Left &&
                other.Box.Size == field.Box.Size && other.Ink.Paper == field.Ink.Paper &&
                other.Ink.Pen == field.Ink.Pen && Math.Abs(other.Ink.Area.Left-field.Ink.Area.Left)<=3))
                yield return field.Ink;
    }

    private static void RecoverBorderedPaths(TextRecognitionResult result, EditField[] fields,
        List<Strip> runs, StringFormat format, CancellationToken token)
    {
        int attempts = 0;
        foreach (var field in fields.Where(f => f.Occupied))
        {
            token.ThrowIfCancellationRequested();
            var occupants = result.Lines.Where(l => l.Bounds.IntersectsWith(field.Box)).ToArray();
            if (occupants.Length != 1) continue;
            var original = occupants[0];
            var ink = field.Ink;
            if (original.Text.Length < 3 || !original.Text.Contains('\\') ||
                !original.ExcludedGraphicBounds.IsEmpty || !original.RecognitionClipBounds.IsEmpty ||
                original.Words.Any(w => w.Footprint != null) ||
                !((RectangleF)field.Box).Contains(original.Bounds) ||
                !original.Bounds.IntersectsWith(ink.Area) ||
                ink.W - original.Bounds.Width < ink.H * 2) continue;

            // Learn fractional type sizes from the field label. An interior
            // fragment cannot anchor either end of the full path reliably.
            var sample = runs.FirstOrDefault(r => r.Row.ExcludedGraphicBounds.IsEmpty &&
                Math.Abs(r.Area.Left-field.Label.Bounds.Left) <= 2 &&
                Math.Abs(r.Area.Right-field.Label.Bounds.Right) <= 2 &&
                Math.Abs(r.Area.Top-field.Label.Bounds.Top) <= 2 &&
                Math.Abs(r.Area.Bottom-field.Label.Bounds.Bottom) <= 2);
            if (sample == null || field.Label.Text.Length < 3) continue;
            if (++attempts > 3) break;

            var candidate = new TextLineRegion { Text = original.Text };
            using var canvas = new Bitmap(Math.Max(sample.W, ink.W) + 64, Cell);
            using var graphics = Graphics.FromImage(canvas);
            if (!ReadProportionalCells([ink with { Row = candidate }], [sample with { Row = field.Label }],
                    canvas, graphics, format, new WorkBudget(), token) ||
                !DrivePath(candidate.Text) || !candidate.Text.Contains(original.Text, StringComparison.Ordinal) ||
                !candidate.Words.Any(w => w.Bounds.IntersectsWith(original.Bounds))) continue;

            token.ThrowIfCancellationRequested();
            original.Text = candidate.Text;
            original.Bounds = candidate.Bounds;
            original.Words.Clear();
            original.Words.AddRange(candidate.Words);
            original.RecognitionClipBounds = field.Box;
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(line => line.Text));
        }
    }

    // Dialog values may use a larger fixed-pitch face than their labels.
    // The provider's character count suggests a pitch, never the spelling.
    private static TextLineRegion? ReadIdentifierField(Strip run, string hint, Graphics measure,
        StringFormat format, MonoRaster raster, CancellationToken token)
    {
        string compact = hint.Replace(" ", "");
        if (compact.Length is < 6 or > 48 || compact.Any(c => c is < '!' or > '~') ||
            !compact.Any(char.IsAsciiLetter) || !compact.Any(char.IsAsciiDigit)) return null;
        using var reference = new Font("Consolas", 20, GraphicsUnit.Pixel);
        if (reference.Name != "Consolas") return null;
        float advance = measure.MeasureString("M", reference, 4096, format).Width / reference.Size;
        float size = (run.W + run.H * .15f) / compact.Length / advance;
        foreach (int candidate in new[] { (int)Math.Floor(size), (int)Math.Ceiling(size) }
            .Distinct().OrderBy(n => Math.Abs(n - size)))
        {
            if (candidate is < 12 or > 30 || candidate < run.H || candidate > run.H * 1.8) continue;
            token.ThrowIfCancellationRequested();
            using var font = new Font(reference.FontFamily, candidate, GraphicsUnit.Pixel);
            float pitch = measure.MeasureString("M", font, 4096, format).Width;
            if (Math.Abs(run.W - compact.Length * pitch) > pitch * .65f) continue;
            var glyphs = PhaseAlphabet(run, font, format, raster, token);
            if (glyphs == null) return null;
            var decoded = PhaseLine(run, glyphs, pitch, token)?.Line;
            if (decoded == null)
                decoded = ConfirmIdentifierFringe(run, compact, font, format, pitch, glyphs, token);
            if (decoded != null && decoded.Text.Length == compact.Length && decoded.Words.Count == 1 &&
                decoded.Text.Any(char.IsAsciiDigit)) return decoded;
        }
        return null;
    }

    // ClearType hinting can shift intermediate shades on a diagonal.
    // Permit a single letter already confirmed by native OCR to differ
    // by one shade at up to two interior pixels. Every changed character,
    // digit, separator and space must still match the unmodified capture.
    private static TextLineRegion? ConfirmIdentifierFringe(Strip run, string hint, Font font, StringFormat format,
        float pitch, List<PhaseGlyph> glyphs, CancellationToken token)
    {
        using var canvas = new Bitmap(run.W + 64, Cell);
        using var draw = Graphics.FromImage(canvas);
        using var brush = new SolidBrush(Gray(run.Pen));
        draw.Clear(Gray(run.Paper));
        draw.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        draw.DrawString(hint, font, brush, Pad, Pad, format);
        draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        var pixels = TextRecognition.ReadPixels(canvas);
        var box = Bounds(pixels, canvas.Width, 0, canvas.Width, run.Paper);
        if (box.Size != run.Area.Size) return null;
        int contrast = Math.Abs(run.Pen - run.Paper);
        var ink = (byte[])run.Ink.Clone();
        int confirmed = -1;
        for (int col = 0; col < hint.Length; col++)
        {
            if (!char.IsAsciiLetter(hint[col])) continue;
            int left = (int)Math.Round(col * pitch) + Pad - box.X;
            int right = (int)Math.Round((col + 1) * pitch) + Pad - box.X;
            int first = -1, second = -1, support = 0;
            bool valid = true;
            for (int y = 0; valid && y < run.H; y++)
            for (int x = Math.Max(0, left); x < Math.Min(right, run.W); x++)
            {
                int i = y * run.W + x;
                byte v = pixels[4 * ((box.Y + y) * canvas.Width + box.X + x) + 1];
                if (v == run.Ink[i])
                {
                    if (v != run.Paper) support++;
                    continue;
                }
                if (x <= left + 1 || x >= right - 1 || y == 0 || y == run.H - 1 ||
                    second >= 0 || Math.Abs(v - run.Ink[i]) * 5 > contrast)
                {
                    valid = false;
                    break;
                }
                if (first < 0) first = i;
                else second = i;
            }
            if (!valid || first < 0 || support < 40) continue;
            if (confirmed >= 0) return null;
            confirmed = col;
            foreach (int index in new[] { first, second })
                if (index >= 0)
                    ink[index] = pixels[4 * ((box.Y + index / run.W) * canvas.Width + box.X + index % run.W) + 1];
        }
        if (confirmed < 0) return null;
        var verified = PhaseLine(run with { Ink = ink }, glyphs, pitch, token);
        if (verified is not { } match || Math.Abs(match.X - (run.Area.X + Pad - box.X)) > .5f) return null;
        return match.Line.Text.Length == hint.Length && match.Line.Text[confirmed] == hint[confirmed] ? match.Line : null;
    }

    private static void RecoverDesktopRuns(TextRecognitionResult result, Bitmap image, CancellationToken token,
        Strip? retry = null, string? suffix = null)
    {
        if (result.DetectedGrid != null || image.Width is < 50 or > 2400 || image.Height > 1800 || result.Lines.Count < 2 ||
            result.Lines.Count(l => DrivePath(l.Text)) >= 3) return;
        if (retry == null) ProtectLeadingControls(result,image,token);
        using var canvas = new Bitmap(96,Cell);
        using var g = Graphics.FromImage(canvas);
        using var fmt = (StringFormat)StringFormat.GenericTypographic.Clone();
        fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        var prior = new List<DesktopFace>();
        var atlases = new Dictionary<(DesktopFace,byte,byte),Atlas>();
        var atlasBuffer = new AtlasBuffer();
        var widths = new Dictionary<(DesktopFace,char,char),int>();
        var budget = new WorkBudget();
        MonoRaster? dialogRaster = null;
        int identifierProbes = 0, probes = 0, fractionalProbes = 0, renders = 0;
        var changes = new List<(Strip run, TextLineRegion[] old, TextLineRegion next)>();
        var runs = retry != null ? new List<Strip> { retry } :
            DesktopRuns(image,result,token,true).Concat(DesktopRuns(image,result,token,false))
            .DistinctBy(s => s.Area).Take(240).ToList();
        var pathSlots = new HashSet<Rectangle>();
        if (retry == null)
        {
            var fields = BorderedFields(result,image,token).ToArray();
            RecoverBorderedPaths(result,fields,runs,fmt,token);
            foreach (var field in MissingFields(fields).Take(4))
                if (pathSlots.Add(field.Area) && !runs.Any(s=>s.Area==field.Area)) runs.Add(field);
        }
        // Let intact labels establish the typeface before attempting a path
        // for which Windows returned only an interior word. Never infer a
        // drive, filename or extension from the surrounding dialog.
        var fragments = runs.Where(s => retry == null && result.Lines.Count(l => l.Bounds.IntersectsWith(s.Area)) == 1 &&
            result.Lines.Any(l => l.Text.Contains('\\') &&
            l.Bounds.Left > s.Area.Left + s.H && l.Bounds.Right < s.Area.Right - s.H &&
            s.Area.Contains((int)l.Bounds.Left, (int)(l.Bounds.Top + l.Bounds.Height / 2))))
            .Select(s => s.Area).ToHashSet();
        // When a right-aligned number is missing, first establish the font
        // from an occupied cell in that column. Long labels with icons can
        // otherwise consume the font probes before we reach the numbers.
        // Keep the same work limits and pixel checks for every candidate.
        var anchors = new HashSet<Rectangle>();
        var gaps = new HashSet<Rectangle>();
        var possibleTimes = new List<Rectangle>();
        // Timestamps and identifiers also contain digits. Giving their
        // fragments priority can split a whole console line before it is read.
        var numeric = result.Lines.Where(l => l.Text.Length > 0 &&
            (l.Text.All(char.IsAsciiDigit) || StorageSize.IsMatch(l.Text))).ToArray();
        foreach (var gap in runs)
        {
            token.ThrowIfCancellationRequested();
            if (gap.W > 150 || pathSlots.Contains(gap.Area) || result.Lines.Any(l => l.Bounds.IntersectsWith(gap.Area))) continue;
            var column = numeric.Where(l => Math.Abs(l.Bounds.Right-gap.Area.Right) < 3).ToArray();
            if (column.Length < 3)
            {
                // An entire first column may be absent from the provider.
                // Require a visible heading plus two neighboring cells on
                // this row. Pixel proof and clock syntax are checked below.
                if (gap.W >= 32 && gap.Row.ExcludedGraphicBounds.IsEmpty &&
                    result.Lines.Any(l => Math.Abs(l.Bounds.Left-gap.Area.Left) < 3 &&
                        l.Bounds.Bottom < gap.Area.Top && l.Text.Any(char.IsLetter)) &&
                    result.Lines.Count(l => l.Bounds.Left > gap.Area.Right &&
                        Math.Abs(l.Bounds.Top+l.Bounds.Height/2-gap.Area.Top-gap.H/2f) < 5) >= 2)
                    possibleTimes.Add(gap.Area);
                continue;
            }
            var anchor = runs.Where(s => Math.Abs(s.Area.Right-gap.Area.Right) < 3 &&
                    column.Any(l => l.Bounds.IntersectsWith(s.Area) && l.Text.Length >= 3))
                .OrderByDescending(s => s.Paper == gap.Paper).ThenByDescending(s => s.W).FirstOrDefault();
            if (anchor != null) anchors.Add(anchor.Area);
            gaps.Add(gap.Area);
        }
        var timeSlots = possibleTimes.Where(box => possibleTimes.Count(other =>
            Math.Abs(box.Left-other.Left) < 3 && Math.Abs(box.Width-other.Width) < 5) >= 3).ToHashSet();
        // A few wide, mixed-font runs can spend the general probe budget
        // before the small controls are reached. Give them a bounded pass.
        var disputedLabels = retry == null && result.Lines.Count <= 40
            ? ProveNativeLabels(result, image, runs, changes, fmt, token) : null;
        foreach (var observed in runs.OrderBy(s => anchors.Contains(s.Area) ? 0 : gaps.Contains(s.Area) ? 1 :
                         pathSlots.Contains(s.Area) || fragments.Contains(s.Area) ? 4 : timeSlots.Contains(s.Area) ? 3 : 2)
                     .ThenByDescending(s => s.W))
        {
            var run = observed;
            if (budget.Exhausted || renders >= 450) break;
            if (result.ProtectedGraphics.Any(r => r.IntersectsWith(run.Area)) ||
                changes.Any(c => c.run.Area.IntersectsWith(run.Area))) continue;
            var old = result.Lines.Where(l => l.Bounds.IntersectsWith(run.Area)).OrderBy(l => l.Bounds.Left).ToArray();
            if (disputedLabels is { Count: > 0 } && old.Any(disputedLabels.Contains)) continue;
            var graphic = run.Row.ExcludedGraphicBounds;
            if (!graphic.IsEmpty && result.Lines.Any(l => l.Bounds.IntersectsWith(graphic) &&
                !l.Bounds.IntersectsWith(run.Area))) continue;
            bool OnBand(RectangleF bounds) => Math.Abs(bounds.Top + bounds.Height/2 -
                (run.Area.Top + run.H/2f)) <= run.H*.55f;
            bool clipped = old.Any(l => !l.RecognitionClipBounds.IsEmpty);
            if (clipped && old.Length < 2) continue;
            if (old.Any(l => !l.ExcludedGraphicBounds.IsEmpty ||
                !OnBand(l.Bounds) || l.Words.Any(w => w.Footprint != null || !OnBand(w.Bounds)) ||
                l.Bounds.Right > run.Area.Right+3 ||
                l.Bounds.Left < (graphic.IsEmpty ? run.Area.Left : graphic.Left)-3 ||
                changes.Any(c => c.old.Contains(l)))) continue;
            bool aligned = old.Skip(1).Any(right => result.Lines.Count(other => !OnBand(other.Bounds) &&
                Math.Abs(other.Bounds.Left-right.Bounds.Left) < 3 && result.Lines.Any(left =>
                    Math.Abs(left.Bounds.Right-old[0].Bounds.Right) < 3 &&
                    Math.Abs(left.Bounds.Top-other.Bounds.Top) < 3)) >= 2);
            bool missingTime = old.Length == 0 && timeSlots.Contains(run.Area);
            if (old.Length == 0 && !missingTime && !gaps.Contains(run.Area) && !pathSlots.Contains(run.Area)) continue;
            string hint = string.Join(" ",old.Select(l => l.Text));
            if (suffix != null) hint += " " + suffix;
            if (!graphic.IsEmpty && old.Length == 1 && old[0].Bounds.Left < graphic.Right)
            {
                int delimiter = hint.IndexOf(' ');
                if (delimiter is < 1 or > 2 || hint[..delimiter].Any(char.IsAsciiDigit)) continue;
                hint = hint[(delimiter+1)..];
            }
            if (hint.Length > 127) continue;
            // ClearType can change edge coverage from cell to cell. For
            // technical labels in a proportional dialog, consider a fixed
            // pitch only when every glyph and separator has pixel support.
            bool scaledLabel = !aligned && !clipped && graphic.IsEmpty && old.Length > 0 &&
                retry == null && run.W >= 100 && run.Ink.Distinct().Take(11).Count() is >= 5 and <= 10;
            if (scaledLabel && (old.Length > 1 && hint.IndexOfAny(['\\','{','}']) >= 0 ||
                    hint.Contains(':') && hint.Split(' ').Any(word =>
                        word.Length >= 5 && word.Any(char.IsAsciiDigit) && word.Any(char.IsAsciiLetter))) &&
                MonoDialogLine(run,fmt,dialogRaster ??= new MonoRaster(image.Width+64),token) is { } fixedLine)
            {
                if (old.Length != 1 || fixedLine.Text != hint) changes.Add((run,old,fixedLine));
                continue;
            }
            if (scaledLabel && old.Length == 1 && identifierProbes < 6 && hint.Any(char.IsAsciiDigit) &&
                hint.Any(char.IsAsciiLetter) && result.Lines.Any(label =>
                    Math.Abs(label.Bounds.Left - run.Area.Left) < 4 && label.Bounds.Bottom < run.Area.Top &&
                    run.Area.Top - label.Bounds.Bottom < 2 * run.H && label.Text.Any(char.IsLetter)))
            {
                identifierProbes++;
                if (ReadIdentifierField(run, hint, g, fmt, dialogRaster ??= new MonoRaster(image.Width+64), token)
                    is { } identifier)
                {
                    if (identifier.Text != hint) changes.Add((run, old, identifier));
                    continue;
                }
            }
            var known = prior.ToArray();
            IEnumerable<DesktopFace> Candidates()
            {
                foreach (var saved in known) yield return saved;
                if (hint.Length < 3) yield break;
                foreach (int size in Enumerable.Range(10,run.H >= 18 ? 18 : 12).OrderBy(n => Math.Abs(n-run.H*1.16)))
                foreach (var family in new[] { "Segoe UI", "Arial", "Consolas", "Tahoma", "Times New Roman" })
                foreach (var style in new[] { FontStyle.Regular, FontStyle.Bold })
                for (int mode=0; mode<3; mode++)
                {
                    if (probes >= 1200) yield break;
                    if (run.H < size*.55 || run.H > size*1.25 || family == "Times New Roman" && mode != 0 ||
                        (family is "Consolas" or "Tahoma") && style == FontStyle.Bold) continue;
                    var face = new DesktopFace(family,size,style,mode!=1,mode==2);
                    if (!known.Contains(face)) yield return face;
                }
                // Scaled GDI+ labels can have fractional advances even
                // when the glyphs themselves are grid fitted. Probe these
                // for gaps and for numbers embedded in ClearType labels.
                if (aligned || clipped || old.Length == 0 ||
                    !(scaledLabel && hint.Any(char.IsAsciiDigit) && hint.Any(char.IsAsciiLetter)) &&
                    run.Area.Right-old[^1].Bounds.Right <= run.H &&
                    !old.Zip(old.Skip(1)).Any(p => p.Second.Bounds.Left-p.First.Bounds.Right > run.H))
                    yield break;
                int center = (int)Math.Round(run.H*1.16*2);
                foreach (int half in Enumerable.Range(center-5,13).OrderBy(n => Math.Abs(n-center)))
                foreach (var family in new[] { "Segoe UI", "Arial", "Calibri", "Tahoma" })
                foreach (var style in new[] { FontStyle.Regular, FontStyle.Bold })
                {
                    if (fractionalProbes >= 320) yield break;
                    if (half is < 20 or > 54) continue;
                    var face = new DesktopFace(family,half/2f,style,false,false,ClearType:true);
                    if (!known.Contains(face)) yield return face;
                }
            }
            using var proofCanvas = new Bitmap(run.W+64,Cell);
            using var draw = Graphics.FromImage(proofCanvas);
            byte dominant = Foreground(observed);
            foreach (var face in Candidates())
            {
                run = face.Transparent && observed.Paper > observed.Pen && dominant != observed.Pen ?
                    observed with { Pen = dominant } : observed;
                token.ThrowIfCancellationRequested();
                if (budget.Exhausted || renders >= 450) break;
                if (run.H > face.Height*1.3) continue;
                using var font = new Font(face.Name,face.Height,face.Style,GraphicsUnit.Pixel);
                var hintMode = face.Gdi ? TextRenderingHint.SystemDefault :
                    face.ClearType ? TextRenderingHint.ClearTypeGridFit : TextRenderingHint.AntiAliasGridFit;
                g.TextRenderingHint = draw.TextRenderingHint = hintMode;
                if (!known.Contains(face))
                {
                    if(face.ClearType) fractionalProbes++;
                    else probes++;
                    if (!(face.Name == "Consolas" && (old.Length > 1 || hint.Contains('\\'))) &&
                        !HasAnchor(run,hint,font,face,canvas,g,fmt)) continue;
                }
                bool Matches(string value)
                {
                    if (face.Gdi) return ++renders <= 450 && CellMatches(run,value,font,proofCanvas,draw,face.Transparent);
                    foreach (var tone in Tones(run,hintMode))
                        if (++renders <= 450 && MatchesBrush(value,tone.Pen)) return true;
                    return false;
                }
                bool MatchesBrush(string value, byte pen)
                {
                    using var brush = new SolidBrush(Gray(pen));
                    draw.Clear(Gray(run.Paper));
                    draw.DrawString(value,font,brush,Pad,Pad,fmt);
                    draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                    var p = TextRecognition.ReadPixels(proofCanvas);
                    var b = Bounds(p,proofCanvas.Width,0,proofCanvas.Width,run.Paper);
                    if (b.Size != run.Area.Size) return false;
                    for (int y=0;y<run.H;y++)
                    for (int x=0;x<run.W;x++)
                        if (p[4*((b.Y+y)*proofCanvas.Width+b.X+x)+1] != run.Ink[y*run.W+x]) return false;
                    return true;
                }
                int Pair(char a, char b)
                {
                    if (!widths.TryGetValue((face,a,b),out int delta))
                    {
                        delta = CellWidth(draw,string.Concat(a,b),font)-CellWidth(draw,a.ToString(),font)
                            - CellWidth(draw,b.ToString(),font);
                        widths.Add((face,a,b),delta);
                    }
                    return delta;
                }
                if (old.Length == 1 && hint == old[0].Text && Matches(hint))
                {
                    if (!prior.Contains(face) && prior.Count < 6) prior.Add(face);
                    break;
                }
                var key = (face,run.Paper,run.Pen);
                if (!atlases.TryGetValue(key,out var atlas))
                {
                    // Reserve capacity for missed short values. They have
                    // no provider hint and can use only an established font.
                    if (atlases.Count >= (old.Length == 0 ? 48 : 40)) continue;
                    using var brush = new SolidBrush(Gray(run.Pen));
                    atlas = MakeAtlas(font,hintMode,run.Paper,brush,fmt,face.Gdi,face.Transparent,buffer: atlasBuffer);
                    atlases.Add(key,atlas);
                }
                string? value = null;
                if (old.Length == 1 && hint == old[0].Text && !clipped && graphic.IsEmpty)
                {
                    var options = SeparatorCandidates(hint).Where(Matches).Take(2).ToArray();
                    if (options.Length > 1) continue;
                    if (options.Length == 1) value = options[0];
                }
                value ??= Decode(run,atlas,s => Matches(s) &&
                    (!atlas.IdenticalStems || KeepsIdenticalLetters(s,hint)),
                    budget,token,face.Gdi ? Pair : null);
                // A rectangular GDI label clips the left bearing at its
                // origin. Only permit a one-column overhang for a confirmed
                // initial. The full render must still match every source pixel.
                if (value == null && !budget.Exhausted && face.Gdi && old.Length == 1 && hint.Length > 2 &&
                    LeadingOverhang(run,atlas,hint[0]) is { } extended)
                {
                    value = Decode(extended,atlas,s => s[0] == hint[0] && ++renders <= 450 &&
                        CellMatches(extended,s,font,proofCanvas,draw,face.Transparent) &&
                        (!atlas.IdenticalStems || KeepsIdenticalLetters(s,hint)),budget,token,Pair);
                }
                // Adjacent single quotation marks can multiply the search
                // paths for a double quote. Retry only its typography, with
                // every other character fixed to the original OCR reading.
                if (value == null && !budget.Exhausted && old.Length == 1 && hint == old[0].Text &&
                    hint.Contains('"'))
                {
                    var letters = hint.ToHashSet();
                    var quoted = new Atlas(atlas.Glyphs.Where(glyph =>
                        glyph.Letter is '“' or '”' || letters.Contains(glyph.Letter)).ToArray(),atlas.Space);
                    value = Decode(run,quoted,s => s.Replace('“','"').Replace('”','"') == hint && Matches(s),
                        budget,token,face.Gdi ? Pair : null);
                }
                if (value == null || budget.Exhausted ||
                    suffix != null && !value.Replace('_',' ').EndsWith(" " + suffix,StringComparison.Ordinal) ||
                    fragments.Contains(run.Area) && (!DrivePath(value) || !value.Contains(hint, StringComparison.Ordinal)) ||
                    aligned && !(face.Name == "Consolas" && LogTimestamp.IsMatch(value)) ||
                    clipped && !(face.Name == "Consolas" && value.Contains('\\')) &&
                        !(DrivePath(value) && DrivePath(hint) && value[..3] == hint[..3] &&
                            old.Zip(old.Skip(1)).All(p => p.Second.Bounds.Left-p.First.Bounds.Right <= run.H)) ||
                    old.Length == 0 && (pathSlots.Contains(run.Area) ? !DrivePath(value) : missingTime ? !IsClockCell(value) :
                        !(StorageSize.IsMatch(value) || value.TrimStart('-').All(char.IsAsciiDigit)))) continue;
                if (Words(run,value,font,draw,fmt,face.Gdi) is not { Count: > 0 } words) continue;
                if (!prior.Contains(face) && prior.Count < 6) prior.Add(face);
                var next = new TextLineRegion { Text=value, Bounds=run.Area, ExcludedGraphicBounds=graphic };
                if (clipped || pathSlots.Contains(run.Area)) next.RecognitionClipBounds = Rectangle.Inflate(run.Area,1,1);
                next.Words.AddRange(words);
                changes.Add((run,old,next));
                break;
            }
        }
        token.ThrowIfCancellationRequested();
        // Accept a new time column only with independent proof on at least
        // three rows. A lone time-like fragment is insufficient evidence.
        var times = changes.Where(c => timeSlots.Contains(c.run.Area)).Select(c => c.run.Area).ToArray();
        changes.RemoveAll(c => timeSlots.Contains(c.run.Area) &&
            times.Count(t => Math.Abs(t.Left-c.run.Area.Left) < 3) < 3);
        if (changes.Count == 0) return;
        foreach (var (run,old,next) in changes)
        {
            if (pathSlots.Contains(run.Area))
            {
                int slot = result.Lines.FindIndex(l => l.Bounds.Top >= next.Bounds.Bottom);
                result.Lines.Insert(slot < 0 ? result.Lines.Count : slot,next);
                continue;
            }
            if (!next.ExcludedGraphicBounds.IsEmpty && !result.ProtectedGraphics.Contains(next.ExcludedGraphicBounds))
                result.ProtectedGraphics.Add(next.ExcludedGraphicBounds);
            int index = old.Length > 0 ? result.Lines.FindIndex(l => old.Contains(l)) :
                result.Lines.FindIndex(l => Math.Abs(l.Bounds.Right-next.Bounds.Right) < 3 &&
                    l.Bounds.Top > next.Bounds.Top);
            if (old.Length == 0 && index < 0)
                index = result.Lines.FindLastIndex(l => Math.Abs(l.Bounds.Right-next.Bounds.Right) < 3)+1;
            result.Lines.RemoveAll(l => old.Contains(l));
            result.Lines.Insert(index < 0 ? result.Lines.Count : index,next);
        }
        // A native column pass can return timestamps first, then messages.
        // Sort only if the body now consists exclusively of proven log lines.
        var logs = result.Lines.Where(l => LogTimestamp.IsMatch(l.Text)).OrderBy(l => l.Bounds.Top).ToArray();
        if (logs.Length >= 3 && logs.Length >= result.Lines.Count-1 &&
            result.Lines.All(l => l.Bounds.Bottom <= logs[0].Bounds.Top || logs.Contains(l)))
            result.Lines.Sort((a,b) => a.Bounds.Top.CompareTo(b.Bounds.Top));
        result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
    }

    private static Strip? LeadingOverhang(Strip run, Atlas atlas, char initial)
    {
        var glyph = atlas.Glyphs.FirstOrDefault(g => g.Letter == initial);
        if (glyph == null || glyph.Box.Left != -1 || glyph.Box.Width is < 6 ||
            glyph.Box.Width >= run.W || glyph.Box.Height > run.H) return null;
        int width = glyph.Box.Width;
        for (int y=0;y<glyph.Box.Height;y++)
        for (int x=1;x<width-2;x++)
            if (glyph.Mask[y*width+x] != run.Ink[y*run.W+x-1]) return null;
        var bytes = new byte[(run.W+1)*run.H];
        for (int y=0;y<run.H;y++)
        {
            bytes[y*(run.W+1)] = y < glyph.Box.Height ? glyph.Mask[y*width] : run.Paper;
            Array.Copy(run.Ink,y*run.W,bytes,y*(run.W+1)+1,run.W);
        }
        var box = run.Area;
        box.X--;
        box.Width++;
        return run with { Area = box, Ink = bytes };
    }

    // A small status light or checkbox can be recognized as the first
    // word. Require the actual graphic, not a particular OCR spelling.
    private static void ProtectLeadingControls(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        bool changed = false;
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (line.Words.Count is < 2 or > 128 || !line.ExcludedGraphicBounds.IsEmpty ||
                !line.RecognitionClipBounds.IsEmpty || result.ProtectedGraphics.Count >= 512 ||
                line.Words.Any(w => w.Footprint != null)) continue;
            var first = line.Words[0];
            var box = first.Bounds;
            if (first.Text.Length is < 1 or > 2 || first.Text.Any(char.IsDigit) ||
                !line.Text.StartsWith(first.Text + " ",StringComparison.Ordinal) ||
                line.Words[1].Text.Length < 2 || line.Words[1].Bounds.Left-box.Right < 3) continue;
            Rectangle graphic;
            if (first.Text == "!" && WarningDisc(image,box) is { } disc)
                graphic = disc;
            else
            {
                if (box.Width is < 7 or > 48 || box.Height is < 7 or > 48 ||
                    Math.Abs(box.Width-box.Height) > 2 || line.Words[1].Bounds.Left-box.Right > Math.Max(26,box.Width))
                    continue;
                graphic = Rectangle.FromLTRB((int)Math.Floor(box.Left),(int)Math.Floor(box.Top),
                    (int)Math.Ceiling(box.Right),(int)Math.Ceiling(box.Bottom));
                if (!(box.Width <= 24 && box.Height <= 24 && IsFlatControl(image,graphic)) &&
                    !IsSystemDialogIcon(image,graphic)) continue;
            }
            if (line.Words.Skip(1).Any(w => w.Bounds.Left < graphic.Right+2) ||
                result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(graphic))) continue;
            line.ExcludedGraphicBounds = graphic;
            if (!result.ProtectedGraphics.Contains(graphic)) result.ProtectedGraphics.Add(graphic);
            line.Words.RemoveAt(0);
            line.Bounds = line.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
            line.Text = line.Text[first.Text.Length..].TrimStart();
            changed = true;
        }
        if (changed) result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
    }

    // A shaded Windows dialog icon can look like several characters.
    // Compare the complete colour raster, including the clear margin,
    // against the installed system icons at the observed display size.
    private static bool IsSystemDialogIcon(Bitmap image, Rectangle box)
    {
        if (box.Width < 12 || box.Width != box.Height) return false;
        var area = Rectangle.Inflate(box,1,1);
        if (!new Rectangle(Point.Empty,image.Size).Contains(area)) return false;
        var source = TextRecognition.ReadPixels(image,area);
        if (source[3] != 255) return false;
        var paper = Color.FromArgb(source[2],source[1],source[0]);
        // GDI+ rounds scaled icon samples differently at larger target Y
        // coordinates. Keep the compact check for cropped images and also
        // test the original vertical position, without relaxing RGB equality.
        bool MatchAt(int top)
        {
            using var sample = new Bitmap(area.Width, top + box.Height + 1);
            using var g = Graphics.FromImage(sample);
            var clip = new Rectangle(0, top - 1, area.Width, area.Height);
            foreach (var icon in new[] { SystemIcons.Error, SystemIcons.Warning, SystemIcons.Information,
                SystemIcons.Question, SystemIcons.Application, SystemIcons.Shield })
            {
                g.Clear(paper);
                g.DrawIcon(icon,new Rectangle(1,top,box.Width,box.Height));
                g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                if (source.AsSpan().SequenceEqual(TextRecognition.ReadPixels(sample, clip))) return true;
            }
            return false;
        }
        return MatchAt(1) || box.Top is > 1 and <= 2048 && MatchAt(box.Top);
    }

    // Keep a warning icon separate from its heading only when the mark
    // is surrounded by a solid coloured circle with a distinct exterior.
    private static Rectangle? WarningDisc(Bitmap image, RectangleF mark)
    {
        if (mark.Height is < 12 or > 54 || mark.Width > mark.Height*.45f) return null;
        int cx = (int)(mark.Left+mark.Width/2), cy = (int)(mark.Top+mark.Height/2);
        int reach = (int)Math.Ceiling(mark.Height)+2;
        var box = new Rectangle(cx-reach,cy-reach,reach*2+1,reach*2+1);
        if (!new Rectangle(Point.Empty,image.Size).Contains(box)) return null;
        var bytes = TextRecognition.ReadPixels(image,box);
        int At(int x,int y) => BitConverter.ToInt32(bytes,4*((reach+y)*box.Width+reach+x));
        int offset = (int)Math.Ceiling(mark.Width/2)+2;
        int fill = At(offset,0), outside = At(reach,0);
        var color = Color.FromArgb(fill);
        if (color.A != 255 || fill == outside ||
            Math.Max(color.R,Math.Max(color.G,color.B))-Math.Min(color.R,Math.Min(color.G,color.B)) < 70)
            return null;
        int radius = offset;
        while (radius < reach && At(radius,0) == fill) radius++;
        if (radius < mark.Height*.65 || radius+2 > reach) return null;
        for (int y=-reach;y<=reach;y++)
        for (int x=-reach;x<=reach;x++)
        {
            int distance = x*x+y*y;
            if (distance > (radius+2)*(radius+2) && At(x,y) != outside) return null;
            if (distance < (radius-2)*(radius-2) && !mark.Contains(cx+x,cy+y) && At(x,y) != fill) return null;
        }
        return new Rectangle(cx-radius-2,cy-radius-2,2*radius+5,2*radius+5);
    }

    private static bool IsFlatControl(Bitmap image, Rectangle box)
    {
        var sample = Rectangle.Inflate(box,2,2);
        if (!new Rectangle(Point.Empty,image.Size).Contains(sample)) return false;
        var pixels = TextRecognition.ReadPixels(image,sample);
        int At(int x, int y) => BitConverter.ToInt32(pixels,4*(y*sample.Width+x));
        int cx = sample.Width/2, cy = sample.Height/2;
        int fill = At(cx,cy);
        var color = Color.FromArgb(fill);
        if (color.A != 255) return false;
        // Measure uninterrupted fill along both axes. Letters and list
        // numbers normally have holes or an open side.
        int l = cx, r = cx, t = cy, b = cy;
        while (l > 0 && At(l-1,cy) == fill) l--;
        while (r+1 < sample.Width && At(r+1,cy) == fill) r++;
        while (t > 0 && At(cx,t-1) == fill) t--;
        while (b+1 < sample.Height && At(cx,b+1) == fill) b++;
        int w = r-l+1, h = b-t+1;
        if (w < 7 || h < 7 || Math.Abs(w-h) > 1 || l < 2 || t < 2 ||
            r >= sample.Width-2 || b >= sample.Height-2) return false;
        int chroma = Math.Max(color.R,Math.Max(color.G,color.B))-Math.Min(color.R,Math.Min(color.G,color.B));
        if (chroma >= 70 && w >= box.Width-1 && h >= box.Height-1)
        {
            // Saturated, solid badge with four rounded corners.
            if (At(l,t) == fill || At(r,t) == fill || At(l,b) == fill || At(r,b) == fill) return false;
            int count = 0;
            for (int y=t;y<=b;y++)
            for (int x=l;x<=r;x++)
            {
                if (At(x,y) == fill) count++;
                else if (Math.Abs(x-cx) < w/3 && Math.Abs(y-cy) < h/3) return false;
            }
            return count*10 >= w*h*7;
        }
        // A checkbox has a flat inset and a single, contrasting rim on
        // all four sides. Require a different surface outside the frame.
        if (l < 3 || t < 3 || r >= sample.Width-3 || b >= sample.Height-3 ||
            w < box.Width-4 || h < box.Height-4) return false;
        int rim = At(l-1,cy), paper = At(l-2,cy);
        if (paper == fill || paper == rim || Math.Abs(Color.FromArgb(rim).G-color.G) < 60) return false;
        for (int y=t+2;y<=b-2;y++)
            if (At(l-1,y) != rim || At(r+1,y) != rim || At(l-2,y) != paper || At(r+2,y) != paper) return false;
        for (int x=l+2;x<=r-2;x++)
            if (At(x,t-1) != rim || At(x,b+1) != rim || At(x,t-2) != paper || At(x,b+2) != paper) return false;
        for (int y=t+1;y<b;y++)
        for (int x=l+1;x<r;x++)
            if (At(x,y) != fill) return false;
        return true;
    }

    // Some raster fonts draw I and l identically. Preserve the recognizer's
    // spelling of an otherwise identical token instead of guessing from case.
    private static bool KeepsIdenticalLetters(string value, string hint)
    {
        if (hint.Length == 0 || value == hint) return true;
        static string Normalize(string s) => new string(s.Select(c =>
            char.IsAsciiLetterOrDigit(c) ? c : ' ').ToArray());
        hint = Normalize(hint);
        string normalized = hint.Replace('I','l');
        foreach (string word in Normalize(value).Split(' ',StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Length < 2 || !word.Contains('l') && !word.Contains('I')) continue;
            string key = word.Replace('I','l');
            int start = normalized.IndexOf(key,StringComparison.Ordinal);
            if (start >= 0 && (start == 0 || hint[start-1]==' ') &&
                (start+word.Length == hint.Length || hint[start+word.Length]==' ') &&
                normalized.LastIndexOf(key,StringComparison.Ordinal) == start &&
                !hint.AsSpan(start,word.Length).SequenceEqual(word)) return false;
        }
        return true;
    }
}
