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
        CheckScaledEditorRows();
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

    private static void CheckScaledEditorRows()
    {
        using var format = StringFormat.GenericTypographic;
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var title = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
        foreach (bool terminal in new[] { false, true })
        {
            string[] rows = terminal
                ? ["16:07:12.430 [RUN] Starting session", "16:07:12.537 [RUN] Load 91 / 124",
                   "16:07:13.441 [RUN] Job ID: D-008", "16:07:14.337 [RUN] Done (12.5%)"]
                : ["    notify(\"12A\");", "export function logItem(qty: number) {", "    if (qty >= 12) {",
                   "        send(\"XY-03\", qty);", "    }", "    return qty + 1;", "}"];
            string heading = terminal ? "Output" : "items.ts";
            const int top = 42;
            float left = terminal ? 16 : 18.75f;
            float step = terminal ? 26 : 31.75f;
            using var image = new Bitmap(560, (int)(top + step * rows.Length + 12), PixelFormat.Format32bppArgb);
            using var face = terminal ? new Font("Cascadia Mono", 14, GraphicsUnit.Pixel) :
                new Font("Consolas", 18.75f, GraphicsUnit.Pixel);
            Color paper = Color.FromArgb(25, 29, 36);
            Color activePaper = Color.FromArgb(38, 46, 61);
            int activeRow = terminal ? -1 : 3;
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(paper);
                g.FillRectangle(Brushes.DimGray, 0, 0, image.Width, 34);
                g.TextRenderingHint = terminal ? TextRenderingHint.ClearTypeGridFit : TextRenderingHint.AntiAlias;
                g.DrawString(heading, title, Brushes.WhiteSmoke, 12, 6, format);
                if (!terminal)
                {
                    using var active = new SolidBrush(activePaper);
                    g.FillRectangle(active, 12, (int)(top + activeRow * step), image.Width - 12, (int)step);
                    g.FillRectangle(Brushes.SlateGray, 6, top, 2, image.Height - top - 4);
                }
                for (int i = 0; i < rows.Length; i++)
                    g.DrawString(rows[i], face, Brushes.WhiteSmoke, left, top + i * step, format);
            }
            var bands = new List<Rectangle>();
            for (int i = 0; i < rows.Length; i++)
            {
                int y0 = (int)(top + i * step), x0 = image.Width, right = 0, first = image.Height, last = 0;
                for (int y = y0; y < y0 + (int)step; y++)
                for (int x = 12; x < image.Width; x++)
                {
                    if (image.GetPixel(x, y).G == (i == activeRow ? activePaper.G : paper.G)) continue;
                    x0 = Math.Min(x0, x);
                    right = Math.Max(right, x + 1);
                    first = Math.Min(first, y);
                    last = Math.Max(last, y + 1);
                }
                bands.Add(Rectangle.FromLTRB(x0, first, right, last));
            }
            Recognition Native(int markedWidth)
            {
                var native = new Recognition { Available = true, Language = "en-US" };
                native.Lines.Add(new LineRegion { Text = heading, Bounds = new Rectangle(11, 6, 94, 22) });
                for (int i = 0; i < rows.Length; i++)
                {
                    if (!terminal && rows[i].Trim() == "}") continue;
                    var guess = rows[i].TrimStart().Replace(">=", ">").Replace("\"", "").Replace("16:", "16.");
                    var line = new LineRegion { Text = guess, Bounds = bands[i] };
                    if (terminal && i == 1)
                    {
                        line.ExcludedGraphicBounds = new Rectangle(16, bands[i].Top, markedWidth, 10);
                        native.ProtectedGraphics.Add(line.ExcludedGraphicBounds);
                    }
                    native.Lines.Add(line);
                }
                native.Text = native.RawText = string.Join(Environment.NewLine, native.Lines.Select(l => l.Text));
                return native;
            }
            var read = Native(16);
            var raw = read.RawText;
            Check(SnipStudio.OcrFontProof.TryReadMonoRows(read, image, default) &&
                read.Lines.Skip(1).Select(l => l.Text).SequenceEqual(rows) &&
                read.Lines[0].Text == heading && read.RawText == raw && read.ProtectedGraphics.Count == 0 &&
                read.Lines.Skip(1).Select((l, i) => l.Bounds == bands[i] && l.Words.Count > 0).All(ok => ok),
                terminal ? "Recover independently recognized timestamp digits mistaken for graphics" :
                    "Recover changing baseline phases, indentation, operators and missing braces at fractional scale");
            if (!terminal) continue;
            var conflict = Native(28);
            Check(!SnipStudio.OcrFontProof.TryReadMonoRows(conflict, image, default) &&
                conflict.Text == raw && conflict.ProtectedGraphics.Count == 1,
                "A wider graphic is not reclaimed on the strength of adjacent repeated digits");
        }
    }
}
