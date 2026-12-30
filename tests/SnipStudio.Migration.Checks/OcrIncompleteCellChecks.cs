using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrIncompleteCells()
    {
        using var format = StringFormat.GenericTypographic;
        using var sample = new Bitmap(290, 54);
        using var face = new Font("Arial", 13, GraphicsUnit.Pixel);
        const string original = "Pin. 714\"";
        const string fraction = "Pin, 7/4\"";
        void CheckMeasurement(string printed, string expected, bool protect = false, bool damage = false)
        {
            using (var g = Graphics.FromImage(sample))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.DrawString(printed, face, Brushes.MidnightBlue, 16, 12.5f, format);
            }
            var box = Ink(sample, new Rectangle(10, 10, 170, 30), Color.White);
            if (damage)
            {
                var pixel = sample.GetPixel(box.Left + 1, box.Top + 1);
                sample.SetPixel(box.Left + 1, box.Top + 1, Color.FromArgb(pixel.R ^ 1, pixel.G, pixel.B));
            }
            var read = new TextRecognitionResult { Available = true, RawText = original, Text = original };
            var line = InterruptedLine(original, box, ("Pin.", box), ("714\"", box));
            read.Lines.Add(line);
            if (protect) read.ProtectedGraphics.Add(box);
            OcrFontProof.FinishWindow(read, sample, CancellationToken.None);
            Check(line.Text == expected && read.Text == expected && read.RawText == original &&
                string.Join(" ", line.Words.Select(w => w.Text)) == expected &&
                (expected == original || line.Words[0].Bounds.Right < line.Words[1].Bounds.Left),
                $"A full-color measurement preserves exact digits, punctuation and words ({printed}, protected {protect}, changed pixel {damage})");
        }
        CheckMeasurement(fraction, fraction);
        CheckMeasurement(original, original);
        CheckMeasurement("Pin, 7/2\"", original);
        CheckMeasurement(fraction, original, protect: true);
        CheckMeasurement(fraction, original, damage: true);

        byte[] ramp = Enumerable.Range(0, 16)
            .SelectMany(step => BitConverter.GetBytes(Color.FromArgb(30 + step * 9, 36 + step * 9, 44 + step * 9).ToArgb()))
            .ToArray();
        var variant = ramp.ToArray();
        bool MarkerMatches(int left = 5, int right = 10) =>
            OcrFontProof.TransfersMarkerInk(variant, ramp, 16, new Rectangle(0, 0, 16, 1), left, right);
        Array.Copy(ramp, 7 * 4, variant, 6 * 4, 4);
        Check(!MarkerMatches(), "A single changed shade cannot establish a numbered marker");
        Array.Copy(ramp, 6 * 4, variant, 7 * 4, 4);
        Check(MarkerMatches() && !MarkerMatches(5, 7),
            "Only adjacent opposite steps inside the marker are permitted, with no tolerance across a digit boundary");
        variant[7 * 4] ^= 1;
        Check(!MarkerMatches(), "A single-channel variation cannot substitute for a rendered shade");

        // Exercise both GDI+ coverage states without relying on which
        // Windows font cache happens to generate the page on this run.
        var tile = ramp.Concat(ramp).Concat(ramp).ToArray();
        var ink = new Rectangle(0, 0, 16, 3);
        var pixels = tile.ToArray();
        void Shade(int at, int index) => Array.Copy(ramp, 4 * index, pixels, 4 * at, 4);
        Shade(18, 3);
        Shade(23, 8);
        Check(OcrFontProof.MatchesPairedCoverage(pixels, tile, 16, ink, 0, 9, prefix: true) &&
            !OcrFontProof.MatchesPairedCoverage(pixels, tile, 16, ink, 0, 7, prefix: true) &&
            !OcrFontProof.TransfersMarkerInk(pixels, tile, 16, ink, 0, 9),
            "Both sides of the same identifier prefix can round one level without touching a digit");
        Shade(27, 12);
        Check(!OcrFontProof.MatchesPairedCoverage(pixels, tile, 16, ink, 0, 9, prefix: true),
            "A change outside the initial glyph rejects the entire proposed label");
        pixels = tile.ToArray();
        Shade(9, 8);
        Shade(23, 8);
        Check(OcrFontProof.TransfersMarkerInk(pixels, tile, 16, ink, 6, 11) &&
            !OcrFontProof.TransfersMarkerInk(pixels, tile, 16, ink, 8, 11),
            "An antialiased diagonal can transfer one shade across neighboring rows only within a marker");
        Shade(23, 6);
        Check(!OcrFontProof.TransfersMarkerInk(pixels, tile, 16, ink, 6, 11),
            "A marker cannot gain coverage on both pixels");

        var label = ramp.Concat(ramp).ToArray();
        Array.Copy(ramp, 15 * 4, label, 11 * 4, 4);
        var edge = label.ToArray();
        bool LabelMatches() => OcrFontProof.MatchesNativeLetterEdge(edge, label, 8,
            new Rectangle(0, 0, 8, 4), BitConverter.ToInt32(ramp, 15 * 4));
        Array.Copy(ramp, 14 * 4, edge, 11 * 4, 4);
        Check(LabelMatches(), "An unchanged label can round one interior edge to the nearest rendered shade");
        edge[11 * 4] ^= 1;
        Check(!LabelMatches(), "An off-palette channel change is rejected even at a faint letter edge");
        Array.Copy(ramp, 13 * 4, edge, 11 * 4, 4);
        Check(!LabelMatches(), "Two antialias levels cannot be mistaken for paper");
        Array.Copy(ramp, 14 * 4, edge, 11 * 4, 4);
        Array.Copy(ramp, 15 * 4, edge, 14 * 4, 4);
        Check(!LabelMatches(), "Two changed pixels cannot satisfy the single-edge check");

        // Unhinted text in a light banded table. One cell is genuinely
        // blank, one is missing and one lost a separate numbered token.
        string[][] table =
        [
            ["Part", "Process", "Owner"],
            ["A21", "Sample run", "Pat R."],
            ["A23", "Wash tray #27", ""],
            ["B05", "Check holes", "Noel T."],
            ["C17", "Release unit", "Sam E."]
        ];
        using var page = new Bitmap(480, 130);
        using var font = new Font("Segoe UI", 13, GraphicsUnit.Pixel);
        using var bold = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        var native = new List<TextLineRegion>();
        using (var g = Graphics.FromImage(page))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            for (int r = 0; r < table.Length; r++)
            {
                var paper = r == 0 ? Brushes.Gainsboro : r % 2 == 0 ? Brushes.WhiteSmoke : Brushes.White;
                g.FillRectangle(paper, 0, 26 * r, 480, 26);
                for (int c = 0; c < 3; c++)
                {
                    int x = c * 160, y = r * 26;
                    if (r == 0 && c > 0) g.FillRectangle(Brushes.Gray, x, y, 1, 26);
                    string printed = table[r][c];
                    if (printed.Length == 0) continue;
                    g.DrawString(printed, r == 0 ? bold : font, Brushes.DimGray, x + 9, y + 4.25f, format);
                    if (r == 3 && c == 2) continue;
                    string hint = r == 2 && c == 1 ? "Wash tray" : printed;
                    int width = (int)Math.Round(g.MeasureString(hint, r == 0 ? bold : font, 200, format).Width);
                    var box = new Rectangle(x + 9, y + 8, width, 10);
                    native.Add(InterruptedLine(hint, box, (hint, box)));
                }
            }
        }
        TextRecognitionResult ReadTable(string alternate)
        {
            var read = new TextRecognitionResult { Available = true, RecoveryRawText = alternate };
            read.Lines.AddRange(native.OrderBy(l => l.Bounds.Left).ThenBy(l => l.Bounds.Top));
            read.RawText = read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            OcrFontProof.Recover(read, page, CancellationToken.None);
            return read;
        }
        const string alternatives = "Process Sample run Wash tray #27 Check holes Release unit\nNoel Y.\nNoel T.";
        var result = ReadTable(alternatives);
        var expected = table.SelectMany(r => r).Where(t => t.Length != 0);
        Check(result.DetectedGrid != null && result.Lines.Select(l => l.Text).SequenceEqual(expected) &&
            result.Lines[7].Words[^1].Text == "#27" && result.Lines[10].Words.Count == 2 &&
            result.Lines.All(l => l.RecognitionClipBounds.Contains(Rectangle.Round(l.Bounds))) &&
            result.RecoveryRawText == alternatives && !result.RawText.Contains("Noel T."),
            "Whole-cell matches preserve row order, the empty cell, a missing token and an omitted name");
        var conflict = ReadTable(alternatives.Replace("27", "29", StringComparison.Ordinal));
        Check(conflict.DetectedGrid == null && !conflict.Lines.Any(l => l.Text.Contains("#29")),
            "A competing OCR number cannot pass without its own matching source pixels");

        static Rectangle Ink(Bitmap bitmap, Rectangle bounds, Color paper)
        {
            var area = Rectangle.Empty;
            for (int y = bounds.Top; y < bounds.Bottom; y++)
            for (int x = bounds.Left; x < bounds.Right; x++)
            {
                if (bitmap.GetPixel(x, y).ToArgb() == paper.ToArgb()) continue;
                var pixel = new Rectangle(x, y, 1, 1);
                area = area.IsEmpty ? pixel : Rectangle.Union(area, pixel);
            }
            return area;
        }
    }
}
