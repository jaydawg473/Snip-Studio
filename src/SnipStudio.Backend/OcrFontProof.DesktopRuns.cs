#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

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

    private sealed record DesktopFace(string Name, int Height, FontStyle Style, bool Gdi, bool Transparent);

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
            g.Flush();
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

    private static void RecoverDesktopRuns(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (result.DetectedGrid != null || image.Width is < 50 or > 2400 || image.Height > 1800 || result.Lines.Count < 2 ||
            result.Lines.Count(l => DrivePath(l.Text)) >= 3) return;
        using var canvas = new Bitmap(96,Cell);
        using var g = Graphics.FromImage(canvas);
        using var fmt = StringFormat.GenericTypographic;
        fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        var prior = new List<DesktopFace>();
        var atlases = new Dictionary<(DesktopFace,byte,byte),Atlas>();
        var widths = new Dictionary<(DesktopFace,char,char),int>();
        var budget = new WorkBudget();
        int probes = 0, renders = 0;
        var changes = new List<(Strip run, TextLineRegion[] old, TextLineRegion next)>();
        var runs = DesktopRuns(image,result,token,true).Concat(DesktopRuns(image,result,token,false))
            .DistinctBy(s => s.Area).Take(240).ToList();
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
            if (gap.W > 150 || result.Lines.Any(l => l.Bounds.IntersectsWith(gap.Area))) continue;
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
        foreach (var observed in runs.OrderBy(s => anchors.Contains(s.Area) ? 0 : gaps.Contains(s.Area) ? 1 :
                         timeSlots.Contains(s.Area) ? 3 : 2)
                     .ThenByDescending(s => s.W))
        {
            var run = observed;
            if (budget.Exhausted || renders >= 450) break;
            if (result.ProtectedGraphics.Any(r => r.IntersectsWith(run.Area)) ||
                changes.Any(c => c.run.Area.IntersectsWith(run.Area))) continue;
            var old = result.Lines.Where(l => l.Bounds.IntersectsWith(run.Area)).OrderBy(l => l.Bounds.Left).ToArray();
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
            if (old.Length == 0 && !missingTime && !gaps.Contains(run.Area)) continue;
            string hint = string.Join(" ",old.Select(l => l.Text));
            if (!graphic.IsEmpty && old.Length == 1 && old[0].Bounds.Left < graphic.Right)
            {
                int delimiter = hint.IndexOf(' ');
                if (delimiter is < 1 or > 2 || hint[..delimiter].Any(char.IsAsciiDigit)) continue;
                hint = hint[(delimiter+1)..];
            }
            if (hint.Length > 127) continue;
            var known = prior.ToArray();
            IEnumerable<DesktopFace> Candidates()
            {
                foreach (var saved in known) yield return saved;
                if (hint.Length < 3) yield break;
                foreach (int size in Enumerable.Range(10,12).OrderBy(n => Math.Abs(n-run.H*1.16)))
                foreach (var family in new[] { "Segoe UI", "Arial", "Consolas", "Tahoma" })
                foreach (var style in new[] { FontStyle.Regular, FontStyle.Bold })
                for (int mode=0; mode<3; mode++)
                {
                    if (probes >= 1200) yield break;
                    if (run.H < size*.55 || run.H > size*1.25 ||
                        (family is "Consolas" or "Tahoma") && style == FontStyle.Bold) continue;
                    var face = new DesktopFace(family,size,style,mode!=1,mode==2);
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
                var hintMode = face.Gdi ? TextRenderingHint.SystemDefault : TextRenderingHint.AntiAliasGridFit;
                g.TextRenderingHint = draw.TextRenderingHint = hintMode;
                if (!known.Contains(face))
                {
                    probes++;
                    if (!(face.Name == "Consolas" && (old.Length > 1 || hint.Contains('\\'))) &&
                        !HasAnchor(run,hint,font,face,canvas,g,fmt)) continue;
                }
                bool Matches(string value)
                {
                    if (++renders > 450) return false;
                    if (face.Gdi) return CellMatches(run,value,font,proofCanvas,draw,face.Transparent);
                    using var brush = new SolidBrush(Gray(run.Pen));
                    draw.Clear(Gray(run.Paper));
                    draw.DrawString(value,font,brush,Pad,Pad,fmt);
                    draw.Flush();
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
                    atlas = MakeAtlas(font,hintMode,run.Paper,brush,fmt,face.Gdi,face.Transparent);
                    atlases.Add(key,atlas);
                }
                var value = Decode(run,atlas,s => Matches(s) &&
                    (!atlas.IdenticalStems || KeepsIdenticalLetters(s,hint)),
                    budget,token,face.Gdi ? Pair : null);
                if (value == null || budget.Exhausted ||
                    aligned && !(face.Name == "Consolas" && LogTimestamp.IsMatch(value)) ||
                    clipped && !(face.Name == "Consolas" && value.Contains('\\')) ||
                    old.Length == 0 && (missingTime ? !IsClockCell(value) :
                        !(StorageSize.IsMatch(value) || value.TrimStart('-').All(char.IsAsciiDigit)))) continue;
                if (Words(run,value,font,draw,fmt,face.Gdi) is not { Count: > 0 } words) continue;
                if (!prior.Contains(face) && prior.Count < 6) prior.Add(face);
                var next = new TextLineRegion { Text=value, Bounds=run.Area, ExcludedGraphicBounds=graphic };
                if (clipped) next.RecognitionClipBounds = Rectangle.Inflate(run.Area,1,1);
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
        foreach (var (_,old,next) in changes)
        {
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
