#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // A field can be much longer than the fragment the provider noticed.
    // Follow its baseline back to a clear margin, stopping before an icon,
    // another column or the field border.
    private static Strip? FieldRun(Bitmap image, TextLineRegion line)
    {
        var b = Rectangle.Ceiling(line.Bounds);
        int y = b.Top - 3, bottom = b.Bottom + 7;
        int left = Math.Max(0, b.Left - 850), right = b.Right + 4;
        if (y < 0 || bottom > image.Height || right > image.Width || right <= left ||
            b.Width is < 6 or > 900 || b.Height is < 8 or > 24) return null;
        var box = Rectangle.FromLTRB(left, y, right, bottom);
        var data = TextRecognition.ReadPixels(image, box);
        int start = b.Left - left;
        int gap = 0;
        for (int x = start - 1; x >= 0; x--)
        {
            byte first = data[4*x+1];
            bool blank = true;
            for (int j = 1; j < box.Height; j++)
                if (data[4*(j*box.Width+x)+1] != first) { blank = false; break; }
            if (blank && ++gap >= Math.Max(10, b.Height * .7)) break;
            if (blank) continue;
            if (gap >= 5 && first != data[4*(x+1)+1]) break;
            gap = 0;
            start = x;
        }
        return start < 1 ? null : Crop(image, new TextLineRegion { Text = "" },
            Rectangle.FromLTRB(left+start-1,y,right,bottom));
    }

    private static async Task ReviewDialogPathsAsync(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (result.Lines.Count > 40) return;
        var targets = result.Lines.Where(l => l.Text.Length is >= 4 and <= 120 &&
            (l.Text.StartsWith("- ",StringComparison.Ordinal) || l.Text.Contains('\\')) &&
            l.RecognitionClipBounds.IsEmpty && l.Words.All(w => w.Footprint == null)).Take(4).ToArray();
        if (targets.Length == 0) return;
        using var canvas = new Bitmap(1200, Cell);
        using var g = Graphics.FromImage(canvas);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        var budget = new WorkBudget();
        int reads = 0;
        foreach (var line in targets)
        {
            token.ThrowIfCancellationRequested();
            if (budget.Exhausted || FieldRun(image,line) is not { } run || run.W > 1100 ||
                Math.Abs(run.Area.Right - line.Bounds.Right) > 3 ||
                result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(run.Area)) ||
                result.ProtectedGraphics.Any(r => r.IntersectsWith(run.Area))) continue;
            var seeds = result.Lines.Where(l => l != line && l.Text.Length is >= 5 and <= 36 &&
                l.Bounds.Width < 460 && Math.Abs(l.Bounds.Height - run.H) <= 6)
                .OrderBy(l => Math.Abs(l.Bounds.Left - run.Area.Left))
                .Select(l => (Line:l, Box:Rectangle.Ceiling(RectangleF.Inflate(l.Bounds,3,3))))
                .Where(s => new Rectangle(Point.Empty,image.Size).Contains(s.Box))
                .Select(s => Crop(image,s.Line,s.Box)).OfType<Strip>()
                .Where(s => s.Paper == run.Paper && s.Pen == run.Pen).Take(2).ToArray();
            if (seeds.Length == 0) continue;
            int prefix = (int)line.Bounds.Left - run.Area.Left;
            if (prefix > 6 && prefix < run.H * 4)
            {
                // A leading number can be lost between a folder icon and a dash.
                run.Row.Text = line.Text;
                if (ReadProportionalCells([run],seeds,canvas,g,format,budget,token) &&
                    run.Row.Text.EndsWith(" "+line.Text,StringComparison.Ordinal) &&
                    run.Row.Text[..^(line.Text.Length+1)].All(char.IsAsciiDigit))
                    Replace(run.Row.Text,run.Row.Words);
                continue;
            }
            string value = line.Text;
            if (prefix >= run.H * 4)
            {
                if (++reads > 2 || run.W > 900) continue;
                using var enlarged = new Bitmap((run.W+10)*2,(run.H+10)*2);
                using (var draw = Graphics.FromImage(enlarged))
                {
                    draw.Clear(Gray(run.Paper));
                    draw.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    draw.DrawImage(image,new Rectangle(10,10,run.W*2,run.H*2),run.Area,GraphicsUnit.Pixel);
                }
                var read = await TextRecognition.RecognizeAsync(enlarged,token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                TextRecognition.RecordRecoveryRead(result,read);
                if (!read.Available || read.Lines.Count != 1 || !DrivePath(read.Lines[0].Text) ||
                    !read.Lines[0].Text.EndsWith(" " + line.Text,StringComparison.Ordinal)) continue;
                value = read.Lines[0].Text;
            }
            else if (!value.Contains('\\')) continue;

            // A path can be laid out as independent text runs, with the
            // gap between runs wider than a normal typeset space. Verify
            // all newly recovered words before committing any of them.
            string[] parts = value.Split(' ');
            int needed = prefix >= run.H * 4 ? parts.Length - line.Text.Split(' ').Length : parts.Length;
            if (needed is < 1 or > 8 || parts.Any(string.IsNullOrEmpty)) continue;
            var strips = new List<Strip>();
            int start = 0, last = -1;
            for (int x=0; x<=run.W; x++)
            {
                bool ink = false;
                for (int j=0; x<run.W && j<run.H; j++)
                    if (run.Ink[j*run.W+x] != run.Paper) { ink = true; break; }
                if (!ink && x<run.W) continue;
                if (last>=0 && (x==run.W || x-last-1 >= Math.Max(4,run.H*.3)))
                {
                    var box = Rectangle.FromLTRB(run.Area.Left+start-1,run.Area.Top-1,
                        run.Area.Left+last+2,run.Area.Bottom+1);
                    var row = new TextLineRegion { Text = prefix >= run.H * 4 ? parts[strips.Count] : "" };
                    if (Crop(image,row,box) is not { } word) break;
                    strips.Add(word);
                    if (strips.Count == needed) break;
                    start = x;
                }
                last = x;
            }
            if (strips.Count != needed || (prefix >= run.H * 4 ?
                line.Bounds.Left-strips[^1].Area.Right is < 3 or > 24 : strips[^1].Area.Right != run.Area.Right)) continue;
            if (!ReadProportionalCells(strips.ToArray(),seeds,canvas,g,format,budget,token) ||
                strips.Any(s => s.Row.Words.Count != 1)) continue;
            var words = strips.SelectMany(s => s.Row.Words).ToList();
            string decoded = string.Join(" ",strips.Select(s => s.Row.Text));
            if (prefix >= run.H * 4)
            {
                decoded += " " + line.Text;
                if (decoded != value || line.Words.Count == 0) continue;
                words.AddRange(line.Words);
            }
            else if (decoded == value || decoded.Replace('I','l') != value.Replace('I','l')) continue;
            Replace(decoded,words);

            void Replace(string text, List<TextWordRegion> replacement)
            {
                token.ThrowIfCancellationRequested();
                line.Text = text;
                line.Bounds = run.Area;
                line.Words.Clear();
                line.Words.AddRange(replacement);
                result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
            }
        }
    }

    // A typographic ellipsis and three periods have different advances.
    // Replace only if the full label agrees at every original pixel.
    private static void RecoverEllipsisLabels(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (result.Lines.Count > 40) return;
        foreach (var line in result.Lines.Where(l => l.Text.Length is >= 3 and <= 32 &&
            l.Text.EndsWith('…') && l.Words.Count == 1 && l.Words[0].Text == l.Text &&
            l.Words[0].Footprint == null && l.RecognitionClipBounds.IsEmpty).Take(3))
        {
            token.ThrowIfCancellationRequested();
            var rect = Rectangle.Ceiling(RectangleF.Inflate(line.Bounds,3,3));
            if (!new Rectangle(Point.Empty,image.Size).Contains(rect) || rect.Width > 400 ||
                rect.Height > 34 || Crop(image,line,rect) is not { } run) continue;
            using var canvas = new Bitmap(run.W+64,Cell);
            using var g = Graphics.FromImage(canvas);
            using var brush = new SolidBrush(Gray(run.Pen));
            using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            bool Matches(string value, Font font)
            {
                g.Clear(Gray(run.Paper));
                g.DrawString(value,font,brush,Pad,Pad,format);
                g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                var pixels = TextRecognition.ReadPixels(canvas);
                var area = Bounds(pixels,canvas.Width,0,canvas.Width,run.Paper);
                if (area.Size != run.Area.Size) return false;
                for (int y = 0; y < run.H; y++)
                for (int x = 0; x < run.W; x++)
                    if (pixels[4*((area.Top+y)*canvas.Width+area.Left+x)+1] != run.Ink[y*run.W+x])
                        return false;
                return true;
            }
            string expanded = line.Text[..^1] + "...";
            bool verified = false;
            foreach (int half in Enumerable.Range(20,35))
            {
                token.ThrowIfCancellationRequested();
                if (half*.5 < run.H || half*.5 > run.H*1.8) continue;
                using var font = new Font("Segoe UI",half*.5f,GraphicsUnit.Pixel);
                if (Matches(line.Text,font)) { verified = false; break; }
                if (!verified && Matches(expanded,font)) verified = true;
            }
            if (!verified) continue;
            line.Text = line.Words[0].Text = expanded;
            result.Text = string.Join(Environment.NewLine,result.Lines.Select(l => l.Text));
        }
    }
}
