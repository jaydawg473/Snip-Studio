using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using SnipStudio.WinUI.Backend;
using LineRegion = SnipStudio.TextLineRegion;
using Recognition = SnipStudio.TextRecognitionResult;

internal static partial class Program
{
    private static void CheckOcrMonospace()
    {
        using (var tile = new Bitmap(16, 16, PixelFormat.Format32bppArgb))
        {
            var key = EditorSession.StyleSampleKey(tile, "Line", Color.White, Color.Black);
            Check(key != null && key == EditorSession.StyleSampleKey(tile, "Line", Color.White, Color.Black),
                "Identical source cells can reuse a style fit");
            Check(key != EditorSession.StyleSampleKey(tile, "Line", Color.Black, Color.White) &&
                key != EditorSession.StyleSampleKey(tile, "line", Color.White, Color.Black),
                "Case and color affect source cell styling");
            tile.SetPixel(4, 4, Color.Red);
            Check(key != EditorSession.StyleSampleKey(tile, "Line", Color.White, Color.Black),
                "A single differing pixel requires an independent font fit");
        }
        foreach (var (printed, guess) in new[] {
            ("Request number AB-7398 issued", "Request number 48-7398 issued"),
            ("Check report BO-3014", "Check report 80-3014"),
            ("Check report 80-3014", "Check report 80-3014"),
            ("Request number 48-7398 issued", "Request number 48-7398 issued"),
            ("Request number AZ-7398 issued", "Request number 48-8398 issued"),
            ("Request ready, please check", "Request ready. please check"),
            ("Request ready. please check", "Request ready. please check") })
        {
            using var bitmap = new Bitmap(360, 42);
            using var fontFace = new Font("Arial", 16, GraphicsUnit.Pixel);
            using var fmt = (StringFormat)StringFormat.GenericTypographic.Clone();
            using (var g = Graphics.FromImage(bitmap))
            {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.Black);
                g.DrawString(printed, fontFace, Brushes.White, 10, 10, fmt);
            }
            var row = new LineRegion { Text = guess, Bounds = new Rectangle(9, 11, 320, 20) };
            foreach (var part in guess.Split(' ')) row.Words.Add(new() { Text = part });
            var result = new Recognition { Text = guess, Available = true, Language = "en-US" };
            result.Lines.Add(row);
            SnipStudio.OcrPunctuationRecovery.VerifyPrintedRows(result, bitmap, default);
            string expected = guess.Contains("8398") ? guess : printed;
            Check(result.Text == expected && string.Join(" ", row.Words.Select(w => w.Text)) == expected,
                "Match the complete raster before changing a code or period in " + printed);
        }

        foreach (var word in new[] { "Don't", "Dont", "Cant", "Wont", "Point", "Print" })
        {
            using var surface = new Bitmap(240, 40, PixelFormat.Format32bppArgb);
            using var arial = new Font("Arial", 13, GraphicsUnit.Pixel);
            using var typography = (StringFormat)StringFormat.GenericTypographic.Clone();
            using (var g = Graphics.FromImage(surface))
            {
                g.Clear(Color.FromArgb(27, 33, 43));
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.DrawString(word, arial, Brushes.WhiteSmoke, 8, 5, typography);
                g.DrawString("open file", arial, Brushes.WhiteSmoke, 75, 5, typography);
            }
            string guess = word.Replace("'", "");
            var row = new LineRegion { Text = guess + " open file", Bounds = new Rectangle(5, 4, 155, 24) };
            row.Words.Add(new() { Text = guess, Bounds = new Rectangle(7, 5, 54, 20) });
            row.Words.Add(new() { Text = "open", Bounds = new Rectangle(75, 5, 30, 20) });
            row.Words.Add(new() { Text = "file", Bounds = new Rectangle(110, 5, 20, 20) });
            var read = new Recognition { Text = row.Text, Available = true, Language = "en-US" };
            read.Lines.Add(row);
            SnipStudio.OcrPunctuationRecovery.Recover(read, surface, default);
            Check(read.Text == word + " open file" && row.Words[0].Text == word, "Require visible ink before restoring an apostrophe in " + word);
        }
        string[] original = ["int sample = 42;", "if (sample >= 10) {", "    stream.Write(sample);", "}"];
        // Simulate a missed operator stroke, a punctuation substitution, and
        // a completely omitted last line. The bitmap remains the authority.
        string[] windows = ["int sample = 42;", "if (sample > 10) {", "stream.Write(sample):"];
        string[] prose = ["Pick a new folder.", "Keep all the files together.", "Please open the summary."];
        using var font = new Font("Consolas", 18, GraphicsUnit.Pixel);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        const int left = 19, top = 12, lineStep = 35;

        foreach (bool dark in new[] { false, true })
        {
            using var bitmap = new Bitmap(376, 172, PixelFormat.Format32bppArgb);
            bitmap.SetResolution(96, 96);
            Color paper = dark ? Color.FromArgb(25, 29, 35) : Color.White;
            Color ink = dark ? Color.WhiteSmoke : Color.FromArgb(33, 35, 41);

            Recognition Render(string[] source, string[] guesses)
            {
                using (var g = Graphics.FromImage(bitmap))
                using (var brush = new SolidBrush(ink))
                {
                    g.Clear(paper);
                    g.TextRenderingHint = dark ? TextRenderingHint.ClearTypeGridFit : TextRenderingHint.AntiAliasGridFit;
                    for (int i = 0; i < source.Length; i++)
                        g.DrawString(source[i], font, brush, left, top + i * lineStep, format);
                }

                string text = string.Join(Environment.NewLine, guesses);
                var primary = new Recognition { Available = true, Language = "en-US", RawText = text, Text = text };
                for (int i = 0; i < guesses.Length; i++)
                {
                    var line = new LineRegion { Text = guesses[i] };
                    var tokens = guesses[i].Split(' ');
                    // Estimate each word's ink independently by splitting at
                    // wide vertical gutters on the rendered scanline band.
                    int y0 = top + i * lineStep, previous = -1;
                    var spans = new List<Rectangle>();
                    for (int x = 0; x < bitmap.Width; x++)
                    {
                        int first = y0 + lineStep, last = -1;
                        for (int y = y0; y < y0 + lineStep; y++)
                            if (Math.Abs(bitmap.GetPixel(x, y).G - paper.G) > 55)
                            {
                                first = Math.Min(first, y);
                                last = y;
                            }
                        if (last < 0) continue;
                        var stripe = Rectangle.FromLTRB(x, first, x + 1, last + 1);
                        if (previous < 0 || x - previous >= 10) spans.Add(stripe);
                        else spans[^1] = Rectangle.Union(spans[^1], stripe);
                        previous = x;
                    }
                    Check(tokens.Length == spans.Count, "Synthetic source word geometry must match the native read");
                    for (int word = 0; word < tokens.Length; word++)
                        line.Words.Add(new() { Text = tokens[word], Bounds = spans[word] });
                    line.Bounds = spans.Aggregate(Rectangle.Union);
                    primary.Lines.Add(line);
                }
                return primary;
            }

            var native = Render(original, windows);
            var canceled = new CancellationToken(canceled: true);
            bool interrupted = false;
            try { OcrMonospace.TryRead(native, bitmap, canceled); }
            catch (OperationCanceledException) { interrupted = true; }
            Check(interrupted, "Code recognition honors cancellation before returning a result");
            var lines = OcrMonospace.TryRead(native, bitmap, default);
            Check(lines != null && lines.Select(l => l.Text).SequenceEqual(original.Select(s => s.TrimStart())),
                $"Recover operators, punctuation and the standalone brace in {(dark ? "dark" : "light")} code");
            Check(lines != null && lines.Select((line, i) => line.Words.Count > 0 &&
                line.Words.All(w => w.Bounds.Width > 0 && w.Bounds.Height > 0 &&
                    w.Bounds.Left >= 0 && w.Bounds.Right <= bitmap.Width &&
                    w.Bounds.Top >= top + i * lineStep && w.Bounds.Bottom <= top + (i + 1) * lineStep)).All(ok => ok),
                "Each recovered word belongs to its source row, including the closing brace");
            Check(native.RawText == string.Join(Environment.NewLine, windows), "Preserve the original Windows reading");

            var ordinary = Render(prose, prose);
            Check(OcrMonospace.TryRead(ordinary, bitmap, default) == null, "Leave monospaced prose to standard OCR");
            using (var g = Graphics.FromImage(bitmap))
            using (var brush = new SolidBrush(ink))
            {
                g.Clear(paper);
                g.FillEllipse(brush, left, top, 30, 30);
                g.FillRectangle(brush, left, top + lineStep, 90, 16);
            }
            Check(OcrMonospace.TryRead(native, bitmap, default) == null,
                "Code-looking OCR metadata cannot turn graphical shapes into code");
        }
    }
}
