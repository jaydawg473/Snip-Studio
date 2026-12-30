#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    private const TextFormatFlags CellFlags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
        TextFormatFlags.SingleLine;

    private static void DrawCell(Graphics g, string value, Font font, int x, Color pen, Color paper,
        bool transparent = false)
    {
        if (transparent) TextRenderer.DrawText(g, value, font, new Point(x, Pad), pen, CellFlags);
        else TextRenderer.DrawText(g, value, font, new Point(x, Pad), pen, paper, CellFlags);
    }

    private static int CellWidth(Graphics g, string value, Font font) =>
        TextRenderer.MeasureText(g, value, font, Size.Empty, CellFlags).Width;

    internal static readonly Regex StorageSize = new(@"\A\d[\d,.]*\s?(?:[KMGTPE]i?B|bytes)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static bool DrivePath(string value) => value.Length > 3 && char.IsAsciiLetter(value[0])
        && value[1] == ':' && value[2] == '\\';

    // A selected row can cause OCR to read its document icon as a single
    // letter. Require an isolated sheet outline with horizontal ink strokes
    // and identical RGB copies beside other filenames, outside their text.
    private static void ProtectFileIcons(TextRecognitionResult result, Bitmap source,
        TextLineRegion[] files, CancellationToken token)
    {
        var frame = new Rectangle(Point.Empty,source.Size);
        foreach (var mark in result.Lines.Where(l => l.Words.Count > 0 && l.Words[0].Text.Length == 1 &&
            l.Words.All(w => w.Footprint == null) && l.RecognitionClipBounds.IsEmpty &&
            l.ExcludedGraphicBounds.IsEmpty && l.Words[0].Bounds.Width is >= 7 and <= 32 &&
            l.Words[0].Bounds.Height is >= 9 and <= 36).ToArray())
        {
            token.ThrowIfCancellationRequested();
            // The same icon can be a standalone OCR line or the first
            // word of a filename. Preserve all the remaining word regions.
            var glyph = mark.Words[0].Bounds;
            bool joined = mark.Words.Count > 1;
            if (joined && (!files.Contains(mark) ||
                !mark.Text.StartsWith(mark.Words[0].Text+" ",StringComparison.Ordinal) ||
                mark.Words.Skip(1).Any(w => w.Bounds.Left < glyph.Right+3))) continue;
            if (!joined && mark.Text.Length != 1) continue;
            var label = joined ? mark.Words[1].Bounds : files.FirstOrDefault(f =>
                f.Bounds.Left - glyph.Right is >= 3 and <= 20 &&
                Math.Abs(f.Bounds.Top + f.Bounds.Height/2 - glyph.Top - glyph.Height/2) < 4)?.Bounds;
            if (label == null || label.Value.Left-glyph.Right > 20 || result.ProtectedGraphics.Count >= 512) continue;
            var box = Rectangle.Ceiling(RectangleF.Inflate(glyph,2,2));
            if (!frame.Contains(box) || result.Lines.Any(l => l != mark && l.Bounds.IntersectsWith(box)) ||
                Crop(source,mark,box) is not { } icon || icon.W < 7 || icon.H <= icon.W ||
                Math.Abs(icon.W-glyph.Width) > 2 || Math.Abs(icon.H-glyph.Height) > 2) continue;
            var a = icon.Area;
            int border = source.GetPixel(a.Left,a.Top).ToArgb();
            int paper = source.GetPixel(a.Left+1,a.Top+1).ToArgb();
            if (paper == border) continue;
            int bars = 0;
            bool sheet = true;
            for (int y=0; y<a.Height && sheet; y++)
            {
                int ink = 0, last = -1;
                for (int x=0; x<a.Width; x++)
                {
                    int color = source.GetPixel(a.Left+x,a.Top+y).ToArgb();
                    if (x == 0 || y == 0 || x == a.Width-1 || y == a.Height-1)
                    {
                        if (color != border) sheet = false;
                    }
                    else if (color != paper)
                    {
                        if (ink > 0 && last != x-1) sheet = false;
                        ink++;
                        last = x;
                    }
                }
                if (ink > 0 && ink < a.Width/3) sheet = false;
                if (ink > 0) bars++;
            }
            if (!sheet || bars < 2 || bars > a.Height/2) continue;
            byte[] pixels = TextRecognition.ReadPixels(source,a);
            var matches = new List<Rectangle> { a };
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (Math.Abs(file.Bounds.Left-label.Value.Left) > 3) continue;
                int top = (int)Math.Round(file.Bounds.Top + (file.Bounds.Height-a.Height)/2);
                for (int dy=-3; dy<=3; dy++)
                {
                    var copy = new Rectangle(a.X,top+dy,a.Width,a.Height);
                    if (!frame.Contains(copy) || matches.Any(r => r.IntersectsWith(copy)) ||
                        result.Lines.Any(l => l.Bounds.IntersectsWith(copy)) ||
                        !pixels.AsSpan().SequenceEqual(TextRecognition.ReadPixels(source,copy))) continue;
                    matches.Add(copy);
                    break;
                }
                if (matches.Count == 3) break;
            }
            if (matches.Count < 3) continue;
            if (!result.ProtectedGraphics.Contains(a)) result.ProtectedGraphics.Add(a);
            if (joined)
            {
                mark.Text = mark.Text[2..];
                mark.Words.RemoveAt(0);
                mark.Bounds = mark.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
                mark.ExcludedGraphicBounds = a;
            }
            else result.Lines.Remove(mark);
            result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
        }
    }

    // In details views, right-justified sizes can be much shorter than
    // their neighbors. Use the date and filename to locate a missing cell,
    // then read its own ink using the size column's independently found face.
    private static void RecoverFileDetails(TextRecognitionResult result, Bitmap source,
        TextLineRegion[] sizes, TextLineRegion[] files, CancellationToken token)
    {
        int left = (int)sizes.Min(l => l.Bounds.Left);
        int right = (int)Math.Ceiling(sizes.Max(l => l.Bounds.Right));
        if (sizes.Any(l => right-l.Bounds.Right > 4) || right-left > 320 || left < 4) return;
        var gaps = new List<Strip>();
        var missingNames = new List<Strip>();
        int nameLeft = (int)files.Select(f => f.Bounds.Left).Order().ElementAt(files.Length/2);
        var names = new List<(Strip Run, TextLineRegion[] Parts)>();
        var frame = new Rectangle(Point.Empty,source.Size);
        foreach (var date in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (gaps.Count >= 6 && names.Count >= 8 && missingNames.Count >= 4) break;
            if (date.Bounds.Right + 8 >= left || !date.RecognitionClipBounds.IsEmpty ||
                date.Bounds.Height is < 6 or > 30 ||
                !Regex.IsMatch(date.Text, @"\A\d{1,4}[/.-]\d{1,2}[/.-]\d{1,4}(?:\s|\z)")) continue;
            int cy = (int)Math.Round(date.Bounds.Top + date.Bounds.Height/2);
            int half = (int)Math.Ceiling(date.Bounds.Height*.85);
            var parts = result.Lines.Where(l => l.Bounds.Right + 8 < date.Bounds.Left &&
                Math.Abs(l.Bounds.Top+l.Bounds.Height/2-cy) < half*.5)
                .OrderBy(l => l.Bounds.Left).ToArray();
            // An entirely omitted filename has no provider crop. Only
            // probe a blank slot with both a date and size on this row,
            // using the repeated text origin beyond any leading icons.
            if (parts.Length == 0 && missingNames.Count < 4 &&
                files.Count(f => Math.Abs(f.Bounds.Left-nameLeft) < 4) >= 3 &&
                sizes.Any(s => Math.Abs(s.Bounds.Top+s.Bounds.Height/2-cy) < half*.5))
            {
                var field = Rectangle.FromLTRB(nameLeft-4,cy-half,(int)date.Bounds.Left-5,cy+half);
                if (field.Width is >= 12 and <= 880 && frame.Contains(field) &&
                    !result.ProtectedGraphics.Any(p => p.IntersectsWith(field)) &&
                    !result.Lines.Any(l => l.Bounds.IntersectsWith(field) || l.ExcludedGraphicBounds.IntersectsWith(field)) &&
                    !missingNames.Any(n => n.Area.IntersectsWith(field)) &&
                    Crop(source,new TextLineRegion { Text = "" },field) is { } missing &&
                    Math.Abs(missing.Area.Left-nameLeft) < 4 && Math.Abs(missing.Area.Top+missing.H/2-cy) < half*.5)
                    missingNames.Add(missing);
            }
            if (parts.Length is < 1 or > 2 ||
                files.Count(f => Math.Abs(f.Bounds.Left-parts[0].Bounds.Left) < 4) < 3) continue;
            // A region retry can return just the tail of a name. Read the
            // whole field up to the date, keeping the icon outside the crop.
            bool complete = Regex.IsMatch(parts[^1].Text, @"\.[A-Za-z0-9]{1,10}\z");
            if (names.Count < 8 && (parts.Length > 1 || !complete || parts[0].Text.Contains(". ")) &&
                parts[0].RecognitionClipBounds.IsEmpty && parts.All(p => p.Words.All(w => w.Footprint == null)) &&
                (parts.Length == 1 || parts[1].ExcludedGraphicBounds.IsEmpty &&
                    parts[1].Bounds.Left-parts[0].Bounds.Right <= half))
            {
                var field = Rectangle.FromLTRB((int)parts[0].Bounds.Left-3,cy-half,
                    (int)date.Bounds.Left-5,cy+half);
                if (field.Width is >= 12 and <= 1024 && frame.Contains(field) &&
                    !result.ProtectedGraphics.Any(p => p.IntersectsWith(field)) &&
                    !result.Lines.Any(l => l.ExcludedGraphicBounds.IntersectsWith(field) ||
                        !parts.Contains(l) && l.Bounds.IntersectsWith(field)) &&
                    Crop(source,parts[0],field) is { } run &&
                    parts.All(p => p.Bounds.IntersectsWith(run.Area)) &&
                    !names.Any(n => n.Run.Area.IntersectsWith(run.Area))) names.Add((run,parts));
            }
            if (gaps.Count >= 6 || !complete && !names.Any(n => n.Run.Row == parts[0])) continue;
            var box = Rectangle.FromLTRB(left-4,cy-half,Math.Min(source.Width,right+4),cy+half);
            if (!frame.Contains(box) || result.ProtectedGraphics.Any(p => p.IntersectsWith(box)) ||
                result.Lines.Any(l => l.Bounds.IntersectsWith(box) || l.ExcludedGraphicBounds.IntersectsWith(box)) ||
                gaps.Any(s => s.Area.IntersectsWith(box))) continue;
            if (Crop(source,new TextLineRegion { Text = "" },box) is { } gap &&
                Math.Abs(gap.Area.Right-right) <= 4 && Math.Abs(gap.Area.Top+gap.H/2-cy) < half*.5)
                gaps.Add(gap);
        }
        if (gaps.Count == 0 && names.Count == 0 && missingNames.Count == 0) return;
        var samples = new List<Strip>();
        foreach (var size in sizes.Take(12))
        {
            var box = Rectangle.Intersect(frame,Rectangle.Ceiling(RectangleF.Inflate(size.Bounds,3,3)));
            if (box.Width >= 10 && box.Height is >= 8 and <= 36 && Crop(source,size,box) is { } sample)
                samples.Add(sample);
        }
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        if (samples.Count < 3 || Identify(samples,format,token) is not { } face) return;
        var alphabets = new Dictionary<(byte,byte,FontStyle),Atlas>();
        var budget = new WorkBudget();
        bool repaired = false;
        if (missingNames.Count > 0)
        {
            using var canvas = new Bitmap(928,Cell);
            using var g = Graphics.FromImage(canvas);
            var seeds = samples.Take(5).ToArray();
            foreach (var missing in missingNames)
            {
                token.ThrowIfCancellationRequested();
                if (budget.Exhausted) break;
                // With no native spelling, require a complete raster
                // decode. Preserve visible truncation, never expand it.
                if (!ReadProportionalCells(new[] { missing },seeds,canvas,g,format,budget,token) ||
                    !Regex.IsMatch(missing.Row.Text,@"\S(?:\.[A-Za-z0-9]{1,10}|\.{3}|…)\z")) continue;
                missing.Row.RecognitionClipBounds = Rectangle.Inflate(missing.Area,1,1);
                result.Lines.Add(missing.Row);
                repaired = true;
            }
        }
        foreach (var (run,parts) in names)
        {
            token.ThrowIfCancellationRequested();
            if (budget.Exhausted) break;
            if (ReadStrip(run,face,format,alphabets,budget,token) is not { } read ||
                !Regex.IsMatch(read.Value, @"\.[A-Za-z0-9]{1,10}\z")) continue;
            if (parts.Length == 2)
            {
                if (read.Value != parts[0].Text + " " + parts[1].Text &&
                    read.Value != parts[0].Text + parts[1].Text) continue;
                result.Lines.Remove(parts[1]);
                if (!parts[1].RecognitionClipBounds.IsEmpty)
                    run.Row.RecognitionClipBounds = Rectangle.Inflate(run.Area,1,1);
            }
            run.Row.Text = read.Value;
            run.Row.Bounds = run.Area;
            run.Row.Words.Clear();
            run.Row.Words.AddRange(read.Words);
            repaired = true;
        }
        foreach (var gap in gaps)
        {
            token.ThrowIfCancellationRequested();
            if (budget.Exhausted) break;
            if (ReadStrip(gap,face,format,alphabets,budget,token) is not { } read ||
                !SizeCell.IsMatch(read.Value)) continue;
            gap.Row.Text = read.Value;
            gap.Row.Bounds = gap.Area;
            gap.Row.Words.AddRange(read.Words);
            result.Lines.Add(gap.Row);
        }
        if (repaired) OrderFileDetails(result, files, face.Size);
        result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
    }

    // Folder rows may have neither a date nor a size. Only reorder when a
    // single evenly spaced name column accounts for every row and heading.
    private static void OrderFileDetails(TextRecognitionResult result, TextLineRegion[] files, int height)
    {
        float x = files.Select(f => f.Bounds.Left).Order().ElementAt(files.Length/2);
        float Mid(TextLineRegion l) => l.Bounds.Top + l.Bounds.Height/2;
        var centers = result.Lines.Where(l => Math.Abs(l.Bounds.Left-x) < 4).Select(Mid).Order().ToArray();
        if (centers.Length < 3) return;
        float pitch = (centers[^1]-centers[0])/(centers.Length-1);
        if (pitch < height || pitch > height*4) return;
        int Row(TextLineRegion l) => (int)Math.Round((Mid(l)-centers[0])/pitch);
        if (result.Lines.Any(l => Row(l) < -1 || Row(l) >= centers.Length ||
            Math.Abs(Mid(l)-centers[0]-Row(l)*pitch) > pitch*.25 ||
            l.Bounds.Left < x-3*height || l.Words.Any(w => w.Footprint != null))) return;
        var rows = result.Lines.GroupBy(Row).OrderBy(g => g.Key).ToArray();
        if (rows.Length != centers.Length+1 || rows[0].Count() < 3 ||
            rows.Any(r => r.Count() < 2 || r.Count() > rows[0].Count())) return;
        var ordered = rows.SelectMany(r => r.OrderBy(l => l.Bounds.Left)).ToArray();
        result.Lines.Clear();
        result.Lines.AddRange(ordered);
    }

    // In a name-only details view, Windows may merge the final dot and
    // extension into a single glyph. An independent read can propose a
    // complete spelling, but it must reproduce every pixel of this name.
    private static void ReviewFileExtensions(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        string alternate = result.RecoveryRawText;
        var sizes = result.Lines.Where(l => StorageSize.IsMatch(l.Text)).ToArray();
        if (sizes.Length < 3) return;
        // A narrow size cell may itself be missing. A visible timestamp
        // can still locate that row's filename and its leading graphic.
        var anchors = sizes.Concat(result.Lines.Where(l =>
            Regex.IsMatch(l.Text,@"\A\d{1,4}[/.-]\d{1,2}[/.-]\d{1,4}\s+\d{1,2}:\d{2}"))).ToArray();
        var names = result.Lines.Where(l => l.Text.Length is >= 5 and <= 120 &&
            anchors.Any(s => s.Bounds.Left > l.Bounds.Right + 8 &&
                Math.Abs(s.Bounds.Top+s.Bounds.Height/2-l.Bounds.Top-l.Bounds.Height/2) < 5)).ToArray();
        var files = names.Where(l => Regex.IsMatch(l.Text, @"\.[A-Za-z0-9]{1,10}\z")).ToArray();
        if (files.Length < 3) return;
        ProtectFileIcons(result, source, files, token);
        ReviewNativeFiles(result, source, files, sizes, token);
        RecoverMediaColumns(result,source,sizes,files,token);
        RecoverFileDetails(result, source, sizes, files, token);
        if (alternate.Length is 0 or > 65536) return;
        using var canvas = new Bitmap(1088,Cell);
        using var g = Graphics.FromImage(canvas);
        using var fmt = StringFormat.GenericTypographic;
        int remaining = 6;
        foreach (var line in names)
        {
            token.ThrowIfCancellationRequested();
            if (remaining == 0) break;
            if (files.Contains(line) || files.Count(f => Math.Abs(f.Bounds.Left-line.Bounds.Left) < 4) < 3 ||
                !line.RecognitionClipBounds.IsEmpty || line.Words.Any(w => w.Footprint != null)) continue;
            var box = Rectangle.Ceiling(RectangleF.Inflate(line.Bounds,3,3));
            if (box.Width is < 10 or > 1024 || box.Height is < 8 or > 36 ||
                !new Rectangle(Point.Empty,source.Size).Contains(box) ||
                line.ExcludedGraphicBounds.IntersectsWith(box) || result.ProtectedGraphics.Any(b => b.IntersectsWith(box)) ||
                result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box))) continue;
            // Preserve the stem verbatim. Reject conflicting alternative
            // reads, and never use the extension of a neighboring row.
            var readings = new HashSet<string>(StringComparer.Ordinal);
            for (int trim=0; trim<=2; trim++)
            {
                string stem = line.Text[..(line.Text.Length-trim)];
                if (stem.Length < 4 || !alternate.Contains(stem + ".",StringComparison.Ordinal)) continue;
                foreach (Match m in Regex.Matches(alternate, @"(?<!\S)" + Regex.Escape(stem) +
                    @"\.[A-Za-z0-9]{1,10}(?!\S)")) readings.Add(m.Value);
            }
            if (readings.Count != 1) continue;
            var proposed = new TextLineRegion { Text = readings.Single() };
            if (Crop(source,proposed,box) is not { } observed) continue;
            remaining--;
            foreach (var strip in Tones(observed,TextRenderingHint.ClearTypeGridFit))
            {
                using var face = FindCellFont(strip,canvas,g,token);
                if (face == null) continue;
                if (CellMatches(strip,line.Text,face,canvas,g) ||
                    Words(strip,proposed.Text,face,g,fmt,gdi:true) is not { Count: > 0 } words) break;
                line.Text = proposed.Text;
                line.Bounds = strip.Area;
                line.Words.Clear();
                line.Words.AddRange(words);
                result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
                break;
            }
        }
    }

    // Repeated unit suffixes may be classified as the next column's
    // leading graphic. Restore only if the complete amount, separator and
    // suffix reproduce all RGB channels and the mark is the final word.
    private static bool ConfirmStorageUnit(Bitmap image, Strip strip, RectangleF mark,
        Bitmap canvas, Graphics g, StringFormat format, CancellationToken token)
    {
        if (strip.Row.Words.Count!=2 || strip.Area.Left<2 ||
            !((RectangleF)strip.Area).Contains(mark)) return false;
        var unit=strip.Row.Words[1].Bounds;
        if (Math.Abs(unit.Left-mark.Left)>1 || Math.Abs(unit.Right-mark.Right)>1 ||
            Math.Abs(unit.Top-mark.Top)>1 || Math.Abs(unit.Bottom-mark.Bottom)>1) return false;
        foreach (var hint in new[]{TextRenderingHint.ClearTypeGridFit,TextRenderingHint.AntiAliasGridFit})
        {
            g.TextRenderingHint=hint;
            foreach (int size in Enumerable.Range(10,17).OrderBy(n=>Math.Abs(n-strip.H*1.25)))
            foreach (string family in new[]{"Segoe UI","Tahoma","Calibri","Arial","Consolas"})
            {
                token.ThrowIfCancellationRequested();
                using var font=new Font(family,size,GraphicsUnit.Pixel);
                if (VerifyCellColors(image,strip,strip.Row.Text,font,canvas,g,format)) return true;
            }
        }
        return false;
    }

    // Archive and disk tools can right-align several size columns. Treat
    // their headers as anchors only when each has a quorum of numeric cells.
    private static void ReviewStorageColumns(TextRecognitionResult result, Bitmap source,
        List<TextLineRegion> header, List<TextLineRegion>[] body, float pitch, CancellationToken token)
    {
        var labels=body.Select(r=>r[0]).ToArray();
        if (labels.Any(l=>Math.Abs(l.Bounds.Left-labels[0].Bounds.Left)>4) ||
            labels.Count(l=>Regex.IsMatch(l.Text,@"\.[a-zA-Z0-9]{1,10}\z"))<4) return;
        var fields=body.SelectMany(r=>r.Skip(1)).Where(l=>StorageSize.IsMatch(l.Text)).ToArray();
        var anchors=header.Skip(1).Select(h=>fields.Where(l=>Math.Abs(l.Bounds.Right-h.Bounds.Right)<=5).ToArray())
            .Where(a=>a.Length>=4 && a.Length*2>=body.Length).ToArray();
        if (anchors.Length is <2 or >4) return;
        var frame=new Rectangle(Point.Empty,source.Size);
        using var canvas=new Bitmap(1100,Cell);
        using var g=Graphics.FromImage(canvas);
        using var format=(StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags|=StringFormatFlags.MeasureTrailingSpaces;
        var budget=new WorkBudget();
        var samples=new List<Strip>();
        foreach (var item in fields.Take(8))
        {
            var box=Rectangle.Ceiling(RectangleF.Inflate(item.Bounds,3,3));
            if (box.Width<200 && frame.Contains(box) && Crop(source,item,box) is { } strip) samples.Add(strip);
        }
        if (samples.Count<3) return;
        var seeds=samples.Take(3).ToArray();
        int probes=0;
        foreach (var anchor in anchors)
        {
            int right=(int)Math.Ceiling(anchor.Max(l=>l.Bounds.Right));
            int left=(int)anchor.Min(l=>l.Bounds.Left)-7;
            if (left<1 || right-left>180) continue;
            foreach (var row in body)
            {
                token.ThrowIfCancellationRequested();
                int y=(int)Math.Round(row.Average(l=>l.Bounds.Top+l.Bounds.Height/2));
                int half=(int)(pitch*.42);
                var box=Rectangle.FromLTRB(left,y-half,right+4,y+half);
                if (!frame.Contains(box)) continue;
                var marks=result.ProtectedGraphics.Where(p=>p.IntersectsWith(box)).ToArray();
                var owners=result.Lines.Where(l=>l.ExcludedGraphicBounds.IntersectsWith(box)).ToArray();
                if (marks.Length==0 && row.Any(anchor.Contains)) continue;
                if (marks.Length!=owners.Length || marks.Length>1 ||
                    marks.Length==1 && (!row.Contains(owners[0]) || owners[0].ExcludedGraphicBounds!=marks[0] ||
                        owners[0].Bounds.Left<=right || !box.Contains(Rectangle.Ceiling(marks[0])))) continue;
                var existing=result.Lines.Where(l=>l.Bounds.IntersectsWith(box)).ToArray();
                if (existing.Length>1 || existing.Length==1 && (!row.Contains(existing[0]) ||
                    !existing[0].RecognitionClipBounds.IsEmpty || !box.Contains(Rectangle.Ceiling(existing[0].Bounds)) ||
                    !existing[0].ExcludedGraphicBounds.IsEmpty ||
                    !anchor.Contains(existing[0]) && !Regex.IsMatch(existing[0].Text,@"\A[IlO]\s?[KMGT]i?B\z"))) continue;
                var line=new TextLineRegion { Text=existing.FirstOrDefault()?.Text ?? "" };
                if (Crop(source,line,box) is not { } strip || Math.Abs(strip.Area.Right-right)>4 ||
                    ++probes>8 || budget.Exhausted ||
                    !ReadProportionalCells(new[]{strip},seeds,canvas,g,format,budget,token) ||
                    !StorageSize.IsMatch(line.Text)) continue;
                if (marks.Length==1)
                {
                    if (!ConfirmStorageUnit(source,strip,marks[0],canvas,g,format,token)) continue;
                    owners[0].ExcludedGraphicBounds=RectangleF.Empty;
                    result.ProtectedGraphics.Remove(marks[0]);
                }
                line.RecognitionClipBounds=Rectangle.Inflate(strip.Area,1,1);
                if (existing.Length==1) result.Lines[result.Lines.IndexOf(existing[0])]=line;
                else result.Lines.Add(line);
                result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
            }
        }

        // A wrapped or misread path may still have the same final component
        // as another item. Accept a proposed repair only when the entire
        // path reproduces the source pixels, including all separators.
        int attempts=0;
        foreach (var name in labels)
        {
            int split=name.Text.LastIndexOf('\\');
            if (split<1 || !name.ExcludedGraphicBounds.IsEmpty || !name.RecognitionClipBounds.IsEmpty ||
                Regex.IsMatch(name.Text,@"\.[A-Za-z0-9]{1,10}\z")) continue;
            int y=(int)Math.Round(name.Bounds.Top+name.Bounds.Height/2);
            int half=(int)(pitch*.42);
            var box=Rectangle.FromLTRB((int)name.Bounds.Left-4,y-half,
                (int)Math.Ceiling(name.Bounds.Right)+18,y+half);
            if (box.Width>1024 || !frame.Contains(box) || result.ProtectedGraphics.Any(p=>p.IntersectsWith(box)) ||
                result.Lines.Any(l=>l!=name && l.Bounds.IntersectsWith(box))) continue;
            string prefix=name.Text[..(split+1)].Replace(" ","");
            string fragment=name.Text[(split+1)..].Replace(" ","");
            if (fragment.Length<4) continue;
            var leaves=labels.Select(l=>l.Text[(l.Text.LastIndexOf('\\')+1)..])
                .Where(s=>s.StartsWith(fragment[..4],StringComparison.Ordinal) &&
                    Regex.IsMatch(s,@"\.[A-Za-z0-9]{1,10}\z")).Distinct().Take(2).ToArray();
            if (leaves.Length!=1 || ++attempts>3) continue;
            var proposal=new TextLineRegion { Text=prefix+leaves[0] };
            if (Crop(source,proposal,box) is not { } strip || budget.Exhausted ||
                !ReadProportionalCells(new[]{strip},seeds,canvas,g,format,budget,token) ||
                proposal.Text!=prefix+leaves[0]) continue;
            name.Text=proposal.Text;
            name.Bounds=proposal.Bounds;
            name.Words.Clear();
            name.Words.AddRange(proposal.Words);
            result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
        }
    }

    // A borderless list can drop small, right-aligned fields and return
    // repeated leading icons as words. Require a regular row pitch, several
    // size labels and a full header. Use geometry only to find the crops.
    internal static void ReviewListRows(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        var lines = result.Lines;
        if (source.Width > 4096 || lines.Count < 18 || lines.Count(l => StorageSize.IsMatch(l.Text)) < 4 ||
            lines.Any(l => l.Words.Count == 0 || l.Words.Any(w => w.Footprint != null))) return;
        float Middle(TextLineRegion l) => l.Bounds.Top + l.Bounds.Height/2;
        var rows = new List<List<TextLineRegion>>();
        foreach (var line in lines.OrderBy(Middle))
        {
            if (rows.Count == 0 || Middle(line)-Middle(rows[^1][0]) > 5)
                rows.Add(new List<TextLineRegion>());
            rows[^1].Add(line);
        }
        if (rows.Count < 6 || rows[0].Count is < 3 or > 10 ||
            rows[0].Any(l => !l.Text.Any(char.IsLetter))) return;
        foreach (var row in rows) row.Sort((a,b) => a.Bounds.Left.CompareTo(b.Bounds.Left));
        var body = rows.Skip(1).ToArray();
        int columns = rows[0].Count;
        float pitch = (Middle(body[^1][0])-Middle(body[0][0]))/(body.Length-1);
        if (pitch is < 15 or > 56 || body.Where((row,i) => row.Count < Math.Max(2,columns-2) ||
            row.Count > columns || Math.Abs(Middle(row[0])-Middle(body[0][0])-i*pitch) > pitch*.2).Any()) return;
        ReviewInteriorStorage(result, source, rows[0], body, pitch, token);
        ReviewVersionCells(result, source, rows[0], body, pitch, token);
        if (body.Any(row => row.Count < columns-1 || Math.Abs(row[1].Bounds.Left-body[0][1].Bounds.Left) > 4))
        {
            ReviewStorageColumns(result,source,rows[0],body,pitch,token);
            return;
        }
        float start = body.Select(row => row[0].Bounds.Left).Order().ElementAt(body.Length/2);
        var aligned = body.Select(row => row[0]).Where(l => Math.Abs(l.Bounds.Left-start) < 3).ToArray();
        if (aligned.Length < 4) return;
        var frame = new Rectangle(Point.Empty,source.Size);
        foreach (var row in body)
        {
            token.ThrowIfCancellationRequested();
            var name = row[0];
            var word = name.Words[0];
            if (name.Words.Count < 2 || !name.ExcludedGraphicBounds.IsEmpty ||
                !name.RecognitionClipBounds.IsEmpty || word.Text.Length > 3 ||
                !name.Text.StartsWith(word.Text+" ",StringComparison.Ordinal) ||
                Math.Abs(name.Words[1].Bounds.Left-start) > 3 || word.Bounds.Right > start-4 ||
                word.Bounds.Width is < 10 or > 32 || Math.Abs(word.Bounds.Width-word.Bounds.Height)>3) continue;
            var area = Rectangle.Ceiling(RectangleF.Inflate(word.Bounds,1,1));
            if (!frame.Contains(area) || lines.Any(l => l != name && l.Bounds.IntersectsWith(area))) continue;
            // At least two rows with no recognized prefix must contain
            // the same saturated core, independent of the row background.
            var colors = new List<(int X,int Y,Color Ink)>();
            var paper = source.GetPixel(area.Left,area.Top);
            for (int y=area.Top;y<area.Bottom;y++)
            for (int x=area.Left;x<area.Right;x++)
            {
                var c=source.GetPixel(x,y);
                if (Math.Abs(c.R-c.B)>70 && Math.Abs(c.B-paper.B)+Math.Abs(c.R-paper.R)>60)
                    colors.Add((x,y,c));
            }
            if (colors.Count < area.Width*area.Height*.16) continue;
            int matches=0;
            foreach(var peer in aligned.Take(12))
            {
                int dy=(int)Math.Round(Middle(peer)-Middle(name));
                if (Enumerable.Range(dy-3,7).Any(offset => area.Top+offset>=0 && area.Bottom+offset<=source.Height &&
                    colors.Count(p => {
                        var c=source.GetPixel(p.X,p.Y+offset);
                        return Math.Abs(c.R-p.Ink.R)+Math.Abs(c.G-p.Ink.G)+Math.Abs(c.B-p.Ink.B)<24;
                    }) >= colors.Count*.85)) matches++;
                if (matches==2) break;
            }
            if (matches<2) continue;
            name.Words.RemoveAt(0);
            name.Text=name.Text[(word.Text.Length+1)..];
            name.Bounds=name.Words.Select(w=>w.Bounds).Aggregate(RectangleF.Union);
            name.ExcludedGraphicBounds=area;
            result.ProtectedGraphics.Add(area);
            result.Text=string.Join(Environment.NewLine,lines.Select(l=>l.Text));
        }

        var existing = body.Where(row=>row.Count==columns).Select(row=>row[^1]).ToArray();
        bool sizes = existing.All(l=>StorageSize.IsMatch(l.Text));
        if (existing.Length < 4 || !sizes && !existing.All(l=>l.Text.All(char.IsAsciiDigit))) return;
        int right=(int)Math.Ceiling(existing.Max(l=>l.Bounds.Right));
        int left=(int)existing.Min(l=>l.Bounds.Left)-6;
        if (left<2 || right-left>180 || existing.Any(l=>right-l.Bounds.Right>4)) return;
        // A blank interior cell shortens a row even when its amount is
        // present. Check space independently so that row neither blocks a
        // missing amount on another row nor receives a duplicate amount.
        var missing = body.Where(row=>row.Count==columns-1 && row[^1].Bounds.Right+6<left).ToArray();
        if (missing.Length is 0 or > 6) return;
        var samples = new List<Strip>();
        foreach (var item in existing.Take(8))
        {
            var box=Rectangle.Ceiling(RectangleF.Inflate(item.Bounds,3,3));
            if (frame.Contains(box) && Crop(source,item,box) is { } strip) samples.Add(strip);
        }
        if (samples.Count<3) return;
        using var canvas=new Bitmap(256,Cell);
        using var g=Graphics.FromImage(canvas);
        using var format=(StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags|=StringFormatFlags.MeasureTrailingSpaces;
        var budget=new WorkBudget();
        foreach(var row in missing)
        {
            token.ThrowIfCancellationRequested();
            int y=(int)Math.Round(row.Average(Middle));
            int half=(int)(pitch*.43);
            var box=Rectangle.FromLTRB(left,y-half,right+4,y+half);
            var line=new TextLineRegion { Text="" };
            if (!frame.Contains(box) || result.ProtectedGraphics.Any(p=>p.IntersectsWith(box)) ||
                lines.Any(l=>l.Bounds.IntersectsWith(box) || l.ExcludedGraphicBounds.IntersectsWith(box)) ||
                Crop(source,line,box) is not { } strip || Math.Abs(strip.Area.Right-right)>4 ||
                !ReadProportionalCells(new[]{strip},samples.Take(3).ToArray(),canvas,g,format,budget,token) ||
                (sizes ? !StorageSize.IsMatch(line.Text) : !line.Text.All(char.IsAsciiDigit))) continue;
            line.RecognitionClipBounds=Rectangle.Inflate(strip.Area,1,1);
            lines.Insert(lines.IndexOf(row[^1])+1,line);
            result.Text=string.Join(Environment.NewLine,lines.Select(l=>l.Text));
        }
    }

    // In a details list, OCR may stop at a GUID, or omit a whole selected cell.
    // Use repeated column geometry only to locate the ink. A neighboring value
    // is never evidence for the contents of a missing cell.
    private static void RecoverFileColumns(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.DetectedGrid != null || source.Width > 4096) return;
        var paths = result.Lines.Where(l => DrivePath(l.Text)).ToArray();
        if (paths.Length == 0)
        {
            ReviewFileExtensions(result,source,token);
            return;
        }
        int start = (int)paths.Select(l => l.Bounds.Left).Order().ElementAt(paths.Length / 2);
        int alignedPaths = paths.Count(l => Math.Abs(l.Bounds.Left - start) < 4);
        if (start < 3 || alignedPaths < Math.Min(3,paths.Length)) return;
        var sizes = result.Lines.Where(l => l.Bounds.Left > start + 40 && l.Bounds.Height is >= 6 and <= 24
            && l.Text.Length <= 24 && StorageSize.IsMatch(l.Text)).OrderBy(l => l.Bounds.Right).ToList();
        var columns = new List<(int Left, int Right)>();
        for (int i = 0; i < sizes.Count;)
        {
            int end = i + 1;
            while (end < sizes.Count && sizes[end].Bounds.Right - sizes[i].Bounds.Right < 4) end++;
            if (end - i >= 3)
                columns.Add(((int)sizes.GetRange(i, end-i).Min(l => l.Bounds.Left),
                    (int)Math.Ceiling(sizes[end-1].Bounds.Right)));
            i = end;
        }
        // Details views also use left-aligned sizes of varying widths. Don't
        // mistake a few equal-width values for the full column.
        if (sizes.Count >= 3 && sizes.Max(l => l.Bounds.Left) - sizes.Min(l => l.Bounds.Left) < 4)
        {
            columns.Clear();
            columns.Add(((int)sizes.Min(l => l.Bounds.Left), (int)Math.Ceiling(sizes[^1].Bounds.Right)));
        }
        if (columns.Count is 0 or > 4 || alignedPaths < 3 && columns.Count < 2) return;
        using var canvas = new Bitmap(Math.Min(2048, source.Width + 64), Cell);
        using var g = Graphics.FromImage(canvas);
        using var fmt = StringFormat.GenericTypographic;
        using var face = FindColumnFont(source, sizes, canvas, g, token, out bool transparent);
        if (face == null) return;
        int half = Math.Max(7, (int)(face.Size * .75));
        int after = columns[^1].Right;
        var dateCells = result.Lines.Where(l => l.Bounds.Left > start + 40 &&
            Regex.IsMatch(l.Text, @"\A\d{1,4}(?:[/.-]\d{1,2}[/.-]\d{1,4}| [A-Za-z]{3,9} \d{4}\b)")).ToArray();
        var dates = dateCells.Where(l => l.Bounds.Left > after + 5).ToArray();
        var beforeSize = dateCells.Where(l => l.Bounds.Right < columns[0].Left - 4).ToArray();
        int pathEnd = columns[0].Left - 4;
        if (beforeSize.Length >= 3 && beforeSize.Max(l => l.Bounds.Left) - beforeSize.Min(l => l.Bounds.Left) < 4)
            pathEnd = (int)beforeSize.Min(l => l.Bounds.Left) - 4;
        else beforeSize = Array.Empty<TextLineRegion>();
        var rows = new List<int>();
        foreach (var line in sizes.Concat(paths).Concat(dates).Concat(beforeSize))
        {
            int center = (int)Math.Round(line.Bounds.Top + line.Bounds.Height / 2);
            if (!rows.Any(c => Math.Abs(c - center) < half)) rows.Add(center);
        }
        if (rows.Count < 3 || rows.Count > 80) return;
        // A separate path column bypasses ReviewFileExtensions. Locate the
        // filename by its row, even if OCR lost the dot or split the suffix.
        if (!transparent && alignedPaths >= 3)
        {
            var names = result.Lines.Where(l => PlainFileName(l) && l.Bounds.Right + 8 < start &&
                paths.Any(p => Math.Abs(p.Bounds.Left - start) < 4 &&
                    Math.Abs(p.Bounds.Top + p.Bounds.Height / 2 - l.Bounds.Top - l.Bounds.Height / 2) <= 4)).ToArray();
            var anchors = names.Where(l => Regex.IsMatch(l.Text, @"\.[A-Za-z0-9]{1,10}\z")).ToArray();
            if (anchors.Length >= 3)
            {
                float nameLeft = anchors.Select(l => l.Bounds.Left).Order().ElementAt(anchors.Length / 2);
                bool Aligned(TextLineRegion line) => Math.Abs(line.Bounds.Left - nameLeft) <= 3;
                if (anchors.Count(Aligned) >= 3)
                    ReviewNativeFileRuns(result, source, names.Where(Aligned), [], face, canvas, g, token);
            }
        }
        var ranges = new List<(int Left, int Right)> { (start - 3, pathEnd) };
        foreach (var col in columns)
            ranges.Add((col.Left - 3, Math.Min(source.Width, col.Right + 3)));
        if (dates.Length >= 3)
            ranges.Add(((int)dates.Min(l => l.Bounds.Left) - 3,
                Math.Min(source.Width, (int)dates.Max(l => l.Bounds.Right) + 4)));

        var atlases = new Dictionary<(byte,byte), Atlas>();
        var widths = new Dictionary<(char,char), int>();
        int Kerning(char a, char b)
        {
            if (!widths.TryGetValue((a,b), out int delta))
            {
                delta = CellWidth(g, string.Concat(a,b), face) - CellWidth(g, a.ToString(), face)
                    - CellWidth(g, b.ToString(), face);
                widths.Add((a,b), delta);
            }
            return delta;
        }
        var budget = new WorkBudget();
        var updated = new List<TextLineRegion>();
        var replaced = new HashSet<TextLineRegion>();
        var units = new HashSet<RectangleF>();
        foreach (int cy in rows)
        for (int index = 0; index < ranges.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            if (budget.Exhausted) break;
            var range = ranges[index];
            Rectangle box = Rectangle.FromLTRB(range.Left, Math.Max(0,cy-half), range.Right,
                Math.Min(source.Height,cy+half));
            if (box.Width < 10 || box.Width > canvas.Width - 32 || box.Height < 8 ||
                !new Rectangle(Point.Empty, source.Size).Contains(box)) continue;
            bool sizeColumn = index > 0 && index <= columns.Count;
            var line = new TextLineRegion { Text = "" };
            var strip = Crop(source, line, box);
            if (strip == null && sizeColumn)
            {
                // The widest size might have been missed. Probe farther left
                // without reading across the previous column's right edge.
                int boundary = index == 1 ? start + 6 : columns[index-2].Right + 2;
                int x = Math.Max(boundary, box.Left - (int)(4 * face.Size));
                if (x < box.Left)
                {
                    box = Rectangle.FromLTRB(x,box.Top,box.Right,box.Bottom);
                    strip = Crop(source, line, box);
                }
            }
            if (strip == null || strip.H > face.Size * 1.4 ||
                updated.Any(other => other.Bounds.IntersectsWith(strip.Area))) continue;
            var current = result.Lines.Where(l => l.Bounds.IntersectsWith(box)).ToArray();
            if (current.Any(l => !l.Bounds.IntersectsWith(strip.Area) ||
                !l.RecognitionClipBounds.IsEmpty && !(index == 0 && current.Length >= 2 ||
                    sizeColumn && current.Length == 1 && l.RecognitionClipBounds.Contains(strip.Area)) ||
                !l.ExcludedGraphicBounds.IsEmpty && !units.Contains(l.ExcludedGraphicBounds) ||
                Math.Abs(l.Bounds.Top + l.Bounds.Height / 2 - cy) >= half ||
                l.Bounds.Left < box.Left - 1 || l.Bounds.Right > box.Right + 1 ||
                replaced.Contains(l) || l.Words.Any(w => w.Footprint != null))) continue;
            var graphics = result.ProtectedGraphics.Where(p => p.IntersectsWith(box)).ToArray();
            if (graphics.Length > 0 && !sizeColumn) continue;
            bool Matches(string text) => CellMatches(strip, text, face, canvas, g, transparent);
            if (current.Length == 1 && Matches(current[0].Text))
            {
                // The icon detector sometimes treats a ClearType unit suffix
                // as the next cell's icon. Require a complete matching size
                // and an exact suffix rectangle before removing that exclusion.
                if (graphics.Length == 1 && StorageSize.IsMatch(current[0].Text) &&
                    Words(strip, current[0].Text, face, g, fmt, gdi:true) is { Count: 2 } pair &&
                    pair[1].Bounds.Contains(graphics[0]) && pair[1].Bounds.Width - graphics[0].Width <= 1 &&
                    pair[1].Bounds.Height == graphics[0].Height &&
                    VerifyCellColors(source, strip, current[0].Text, face, canvas, g)) units.Add(graphics[0]);
                continue;
            }
            if (graphics.Length > 0) continue;
            var key = (strip.Paper,strip.Pen);
            if (!atlases.TryGetValue(key, out var atlas))
            {
                if (atlases.Count >= 6) continue;
                using var brush = new SolidBrush(Gray(strip.Pen));
                atlas = MakeAtlas(face, TextRenderingHint.SystemDefault, strip.Paper, brush, fmt,
                    gdi:true, transparent:transparent);
                atlases.Add(key, atlas);
            }
            string? value = Decode(strip, atlas, Matches, budget, token, Kerning);
            if (budget.Exhausted || value == null || (index == 0 ? !DrivePath(value) : sizeColumn ?
                !StorageSize.IsMatch(value) : !char.IsAsciiDigit(value[0]))) continue;
            var words = Words(strip, value, face, g, fmt, gdi:true);
            if (words == null) continue;
            line.Text = value;
            line.Bounds = strip.Area;
            // The old fragment clips end inside the path. Restrict any new
            // mask to the freshly verified run, including its ClearType fringe.
            if (current.Any(l => !l.RecognitionClipBounds.IsEmpty))
                line.RecognitionClipBounds = sizeColumn ? current[0].RecognitionClipBounds :
                    Rectangle.Intersect(box, Rectangle.Inflate(strip.Area,1,1));
            line.Words.AddRange(words);
            updated.Add(line);
            replaced.UnionWith(current);
        }
        // A single native path is only a crop hint. Require repeated proof
        // of actual drive roots before accepting a sparsely recognized list.
        if (alignedPaths < 3 && updated.Count(l => DrivePath(l.Text) &&
            Math.Abs(l.Bounds.Left-start) < 4) < 3) return;
        // A provider line can span adjacent size headings. Split at a
        // wide word gap straddling the first column's right edge, only
        // when both groups independently reproduce the original pixels.
        for (int i = 1; i < columns.Count; i++)
        {
            int edge = columns[i-1].Right;
            foreach (var heading in result.Lines.Where(l => l.Bounds.Bottom < rows.Min() - half &&
                l.Bounds.Top >= rows.Min() - 4*half && l.Bounds.Left < edge && l.Bounds.Right > edge &&
                l.RecognitionClipBounds.IsEmpty && l.ExcludedGraphicBounds.IsEmpty &&
                !replaced.Contains(l) && l.Words.All(w => w.Footprint == null)))
            {
                token.ThrowIfCancellationRequested();
                var parts = heading.Words.OrderBy(w => w.Bounds.Left).ToArray();
                int cut = Array.FindIndex(parts, w => w.Bounds.Left > edge);
                if (cut <= 0 || parts[cut-1].Bounds.Right >= edge ||
                    parts[cut].Bounds.Left - parts[cut-1].Bounds.Right < face.Size ||
                    string.Join(" ",parts.Select(w => w.Text)) != heading.Text) continue;
                var halves = new List<TextLineRegion>();
                foreach (var part in new[] { parts[..cut], parts[cut..] })
                {
                    var bounds = part.Select(w => w.Bounds).Aggregate(RectangleF.Union);
                    var box = Rectangle.Intersect(new Rectangle(Point.Empty,source.Size),
                        Rectangle.Ceiling(RectangleF.Inflate(bounds,3,3)));
                    var item = new TextLineRegion { Text = string.Join(" ",part.Select(w => w.Text)), Bounds = bounds };
                    if (box.Width < 4 || box.Width > canvas.Width-32 || box.Height is < 8 or > 40 ||
                        result.ProtectedGraphics.Any(p => p.IntersectsWith(box)) ||
                        Crop(source,item,box) is not { } strip ||
                        !CellMatches(strip,item.Text,face,canvas,g,transparent)) break;
                    item.Words.AddRange(part);
                    halves.Add(item);
                }
                if (halves.Count != 2) continue;
                updated.AddRange(halves);
                replaced.Add(heading);
            }
        }
        if (updated.Count == 0 && units.Count == 0) return;
        token.ThrowIfCancellationRequested();
        result.ProtectedGraphics.RemoveAll(units.Contains);
        foreach (var l in result.Lines)
            if (units.Contains(l.ExcludedGraphicBounds)) l.ExcludedGraphicBounds = RectangleF.Empty;
        if (updated.Count == 0) return;
        // Keep surrounding text in provider order. Only reorder the rows of
        // this list and the nearby headings above the first data row.
        float Center(TextLineRegion l) => l.Bounds.Top + l.Bounds.Height / 2;
        int first = rows.Min(), bottom = rows.Max()+half, left = start - 2 * half;
        var headings = result.Lines.Where(l => Center(l) < first-half && Center(l) >= first-6*half &&
            l.Bounds.Left >= left && l.Bounds.Left <= after && l.Bounds.Right >= columns[0].Left-5*half)
            .Select(l => Center(l)).ToArray();
        float RowKey(TextLineRegion l)
        {
            float y = Center(l);
            foreach (int row in rows)
                if (Math.Abs(y-row) < half) return row;
            foreach (float heading in headings)
                if (Math.Abs(y-heading) < half) return heading;
            return y;
        }
        // Group labels and the first header may precede the file icon.
        bool InList(TextLineRegion l) => l.Bounds.Left >= (Center(l) < first-half ? start-6*half : left) &&
            l.Bounds.Left <= ranges[^1].Right + 8*half && Center(l) >= first-6*half && Center(l) <= bottom;
        var ordered = new Queue<TextLineRegion>(result.Lines.Where(l => !replaced.Contains(l) && InList(l))
            .Concat(updated).OrderBy(RowKey).ThenBy(l => l.Bounds.Left));
        var output = new List<TextLineRegion>();
        int last = 0;
        foreach (var original in result.Lines)
        {
            if (!replaced.Contains(original) && !InList(original)) output.Add(original);
            else
            {
                if (ordered.TryDequeue(out var next)) output.Add(next);
                last = output.Count;
            }
        }
        output.InsertRange(last, ordered);
        result.Lines.Clear();
        result.Lines.AddRange(output);
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }

    // A green-channel match alone cannot rule out a colored icon or mark.
    // Require the original RGB raster before relaxing graphic protection.
    private static bool VerifyCellColors(Bitmap source, Strip s, string text, Font face, Bitmap canvas, Graphics g,
        StringFormat? format = null, Color? inkColor = null)
    {
        var area = s.Area;
        if (area.Left < 1) return false;
        Color bg = source.GetPixel(Math.Max(0, area.Left - 2), area.Top);
        var original = TextRecognition.ReadPixels(source,area);
        int r = bg.R, b = bg.B;
        for (int i = 0; i < original.Length; i += 4)
        {
            if (Math.Abs(original[i]-bg.B) > Math.Abs(b-bg.B)) b = original[i];
            if (Math.Abs(original[i+2]-bg.R) > Math.Abs(r-bg.R)) r = original[i+2];
        }
        g.Clear(bg);
        var color = inkColor ?? Color.FromArgb(r,s.Pen,b);
        if (format == null) DrawCell(g,text,face,Pad,color,bg);
        else
        {
            using var brush = new SolidBrush(color);
            g.DrawString(text,face,brush,Pad,Pad,format);
        }
        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        int width = Math.Min(canvas.Width, area.Width+2*Pad+8);
        var pixels = TextRecognition.ReadPixels(canvas,new Rectangle(0,0,width,Cell));
        var ink = Bounds(pixels,width,0,width,s.Paper);
        if (ink.Size != area.Size) return false;
        for (int y=0; y<ink.Height; y++)
        for (int x=0; x<ink.Width; x++)
        for (int c=0; c<3; c++)
            if (pixels[4*((y+ink.Top)*width+x+ink.Left)+c] != original[4*(y*s.W+x)+c]) return false;
        return true;
    }

    private static Font? FindColumnFont(Bitmap source, List<TextLineRegion> sizes, Bitmap canvas,
        Graphics g, CancellationToken token, out bool transparent)
    {
        transparent = false;
        foreach (var sample in sizes.DistinctBy(l => l.Text).Take(3))
        {
            var box = Rectangle.Intersect(new Rectangle(Point.Empty, source.Size),
                Rectangle.Ceiling(RectangleF.Inflate(sample.Bounds, 3, 3)));
            if (box.Width is < 10 or > 320 || box.Height < 8) continue;
            if (Crop(source, sample, box) is not { } seed) continue;
            if (FindCellFont(seed, canvas, g, token) is { } face) return face;
            if (FindCellFont(seed, canvas, g, token, true) is { } overlay)
            {
                transparent = true;
                return overlay;
            }
        }
        return null;
    }

    private static Font? FindCellFont(Strip seed, Bitmap canvas, Graphics g, CancellationToken token,
        bool transparent = false)
    {
        foreach (int size in Enumerable.Range(10, 16).OrderBy(n => Math.Abs(n * .8 - seed.H)))
        foreach (string family in new[] { "Segoe UI", "Tahoma", "Arial", "Calibri" })
        {
            token.ThrowIfCancellationRequested();
            var face = new Font(family, size, GraphicsUnit.Pixel);
            if (CellMatches(seed, seed.Row.Text, face, canvas, g, transparent)) return face;
            face.Dispose();
        }
        return null;
    }

    private static bool CellMatches(Strip s, string value, Font face, Bitmap canvas, Graphics g, bool transparent = false)
    {
        g.Clear(Gray(s.Paper));
        DrawCell(g, value, face, Pad, Gray(s.Pen), Gray(s.Paper), transparent);
        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        int width = Math.Min(canvas.Width, s.W + 2 * Pad + 8);
        if (CellWidth(g, value, face) + Pad >= width - 1) return false;
        byte[] pixels = TextRecognition.ReadPixels(canvas, new Rectangle(0, 0, width, Cell));
        var ink = Bounds(pixels, width, 0, width, s.Paper);
        if (ink.Size != s.Area.Size || ink.Right >= width-1) return false;
        for (int y = 0; y < s.H; y++)
        for (int x = 0; x < s.W; x++)
            if (pixels[4*((ink.Y+y)*width+ink.X+x)+1] != s.Ink[y*s.W+x]) return false;
        return true;
    }
}
