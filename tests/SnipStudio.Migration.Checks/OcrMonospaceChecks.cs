using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;
using SnipStudio.WinUI.Backend;
using LineRegion = SnipStudio.TextLineRegion;
using Recognition = SnipStudio.TextRecognitionResult;

internal static partial class Program
{
    private static void CheckOcrMonospace()
    {
        CheckScaledEditorRows();
        CheckLogWithFooterLink();
        CheckNativeEditorRows();
        CheckConsoleSymbolEdge();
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

    private static void CheckConsoleRasterPairs()
    {
        // Force every relative direction, independent of the order in
        // which this machine caches its native letter and symbol shapes.
        foreach (int letter in new[] {-1,1})
        foreach (int symbol in new[] {-1,1})
        {
            List<(int Y,int Subpixel,int Step)> changes=[
                (3,20,letter),(3,21,letter),(3,22,letter),
                (6,52,0),
                (9,54,symbol),(9,55,symbol),(9,56,symbol)];
            Check(SnipStudio.OcrFontProof.ClassifyConsoleEdges("A&B",10,13,changes,out int interior,out var samples) &&
                interior==1 && samples.SequenceEqual(new[]{(7,3),(18,9)}),
                "Independent palette shifts leave the correction on the same symbol");
            bool Rejected(string text) => !SnipStudio.OcrFontProof.ClassifyConsoleEdges(text,10,13,changes,out _,out _);
            Check(Rejected("1&B") && Rejected("A1B") && Rejected("I&B") && Rejected("AAB") &&
                Rejected("@&B"),"Do not transfer an edge to digits, ambiguous stems or two symbols");
            changes[1]=(3,21,-letter);
            Check(Rejected("A&B"),"Reject a nonuniform triplet on the letter");
            changes[1]=(3,21,letter);
            changes[3]=(6,82,0);
            Check(Rejected("A&!"),"The interior and rounded symbol must agree");
        }
    }

    private static void CheckConsoleSymbolEdge()
    {
        CheckConsoleRasterPairs();
        using var image = new Bitmap(440, 142, PixelFormat.Format32bppArgb);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        using var face = new Font("Consolas", 16, GraphicsUnit.Pixel);
        using var ink = new SolidBrush(Color.FromArgb(224, 224, 224));
        string[] rows = ["[Start] Read report", "[Check] A & B", "[Item] Valve1 valid", "[End] Result 11"];
        var native = new Recognition { Available = true, Language = "en-US" };
        int x;
        float pitch;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Black);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            pitch = g.MeasureString("M", face, 4096, format).Width;
            for (int i = 0; i < rows.Length; i++)
            {
                g.DrawString(rows[i], face, ink, 14, 10 + i * 30, format);
                native.Lines.Add(new LineRegion { Text = rows[i].Replace("Valve1", "Va1vel"),
                    Bounds = new RectangleF(16, 14 + i * 30, rows[i].Length * pitch - 4, 13) });
            }
            x = 14 + (int)((rows[1].IndexOf('&') + .5f) * pitch);
        }
        // Change one interior shade without adding or removing a stroke.
        int y = 47;
        while (y < 53 && image.GetPixel(x, y).G == 0) y++;
        byte green = image.GetPixel(x, y).G;
        Check(green != 0, "The synthetic symbol has a visible interior stroke");
        image.SetPixel(x, y, Color.FromArgb(green, green - 1, green));
        native.Text = native.RawText = string.Join(Environment.NewLine, native.Lines.Select(l => l.Text));
        native.RecoveryRawText = rows[1].Replace('&', '+');
        Check(!SnipStudio.OcrFontProof.TryReadMonoRows(native, image, default) && native.Text == native.RawText,
            "An unconfirmed symbol edge must preserve the native reading");
        native.RecoveryRawText = rows[1];
        var sourceRows=native.Lines.ToArray();
        Check(SnipStudio.OcrFontProof.TryReadMonoRows(native, image, default) &&
            native.Lines.Select(l => l.Text).SequenceEqual(rows),
            "A confirmed symbol edge cannot suppress a verified letter or change a genuine digit");

        Recognition Original()
        {
            var read=new Recognition { Available=true,Language="en-US",RecoveryRawText=rows[1],
                Text=native.RawText,RawText=native.RawText };
            read.Lines.AddRange(sourceRows);
            return read;
        }
        var canceled=Original();
        bool interrupted=false;
        try { SnipStudio.OcrFontProof.TryReadMonoRows(canceled,image,new CancellationToken(true)); }
        catch (OperationCanceledException) { interrupted=true; }
        Check(interrupted && canceled.Text==canceled.RawText && canceled.Lines.SequenceEqual(sourceRows),
            "Canceling a console proof leaves the original records untouched");

        void RejectAdditionalChange(Bitmap source,int row,int column,string reason)
        {
            using var changed=source.Clone(new Rectangle(Point.Empty,source.Size),PixelFormat.Format32bppArgb);
            int start=14+(int)Math.Ceiling(column*pitch);
            var mark=(from yy in Enumerable.Range(14+row*30,13)
                      from xx in Enumerable.Range(start,(int)pitch-1)
                      where changed.GetPixel(xx,yy).G>1
                      select new Point(xx,yy)).First();
            var pixel=changed.GetPixel(mark.X,mark.Y);
            changed.SetPixel(mark.X,mark.Y,Color.FromArgb(pixel.R,pixel.G-1,pixel.B));
            var read=Original();
            Check(!SnipStudio.OcrFontProof.TryReadMonoRows(read,changed,default) &&
                read.Text==read.RawText && read.Lines.SequenceEqual(sourceRows),reason);
        }
        RejectAdditionalChange(image,1,rows[1].IndexOf('B'),
            "A second unpaired channel change invalidates a confirmed symbol row");
        RejectAdditionalChange(image,3,rows[3].LastIndexOf('1'),
            "A confirmed symbol never excuses a changed digit elsewhere on the console");

        // Two captured ClearType edge states vary independently. Recreate
        // the mixed pairs from this row's own palette, without relying on
        // which glyphs the process first cached. Verify the exact source
        // samples before changing anything on either clone.
        const int rowTop=40;
        var palette=(from yy in Enumerable.Range(rowTop,20)
                     from xx in Enumerable.Range(14,(int)(pitch*rows[1].Length))
                     where xx!=x || yy!=y
                     let color=image.GetPixel(xx,yy)
                     from channel in new[] { color.R,color.G,color.B }
                     select channel).Distinct().Order().ToArray();
        Check(palette.Length==7 && palette[0]==0 && palette[^1]==ink.Color.G,
            "The generated console has the full seven-level ClearType palette");
        int a=14+(int)(rows[1].IndexOf('A')*pitch)+2;
        int amp=14+(int)(rows[1].IndexOf('&')*pitch)+7;
        Color Rgb(int r,int g,int b) => Color.FromArgb(palette[r],palette[g],palette[b]);
        Color Left(int step) => Rgb(4,6,5+step);
        Color Right(int step) => Rgb(3+step,1+step,0);
        Color Symbol(int step) => Rgb(1-step,3-step,5-step);
        bool Same(int xx,int yy,Color expected) =>
            image.GetPixel(xx,rowTop+yy).ToArgb()==expected.ToArgb();
        Check(Enumerable.Range(0,2).Any(i=>Same(a,10,Left(i)) && Same(a+1,10,Right(i))) &&
            Enumerable.Range(0,2).Any(i=>Same(amp,14,Symbol(i))),
            "Both console glyphs match the captured subpixel states before replay");
        foreach (int step in new[]{0,1})
        {
            using var mixed=image.Clone(new Rectangle(Point.Empty,image.Size),PixelFormat.Format32bppArgb);
            mixed.SetPixel(a,rowTop+10,Left(step));
            mixed.SetPixel(a+1,rowTop+10,Right(step));
            mixed.SetPixel(amp,rowTop+14,Symbol(1-step));
            var read=Original();
            Check(SnipStudio.OcrFontProof.TryReadMonoRows(read,mixed,default) &&
                read.Lines.Select(l=>l.Text).SequenceEqual(rows) && read.RawText==native.RawText,
                $"Independent letter and symbol raster states preserve all console rows and digits ({step})");
            RejectAdditionalChange(mixed,1,rows[1].IndexOf('B'),
                $"An extra channel change in a different letter rejects a mixed console row ({step})");
        }
    }

    private static void CheckNativeEditorRows()
    {
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        using var face = new Font("Consolas", 18, GraphicsUnit.Pixel);
        using var caption = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
        using var image = new Bitmap(460, 218, PixelFormat.Format32bppArgb);
        const int left = 23, top = 48;
        const string heading = "Inventory check";
        Color background = Color.FromArgb(31, 37, 42);
        foreach (bool table in new[] { false, true })
        {
            string[] rows = table
                ? ["A:     Item 018", "B:     Item 023", "C:     Item 205", "D:     Item 604"]
                : ["if (itemId == 0)", "{", "    Log(\"SKU_007\");", "}", "return itemId;"];
            var native = new Recognition { Available = true, Language = "en-US" };
            native.Lines.Add(new LineRegion { Text = heading, Bounds = new Rectangle(13, 5, 145, 24) });
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(background);
                g.FillRectangle(Brushes.DimGray, 0, 0, image.Width, 35);
                g.FillRectangle(Brushes.Gainsboro, image.Width - 16, 0, 16, image.Height);
                g.FillRectangle(Brushes.Gray, image.Width - 10, 82, 3, 48);
                TextRenderer.DrawText(g, heading, caption, new Point(15, 7), Color.White, flags);
                Size cell = TextRenderer.MeasureText(g, "M", face, Size.Empty, flags);
                for (int i = 0; i < rows.Length; i++)
                {
                    string row = rows[i];
                    int y = top + (i + (i == rows.Length - 1 ? 1 : 0)) * cell.Height;
                    int split = row.IndexOf(' ', row.Length - row.TrimStart().Length);
                    // Split after the space so the next opaque brush cannot
                    // clip an overhanging letter in the previous token.
                    split = split < 0 ? row.Length : split + 1;
                    TextRenderer.DrawText(g, row[..split], face, new Point(left, y),
                        Color.LightSkyBlue, background, flags);
                    if (split < row.Length)
                        TextRenderer.DrawText(g, row[split..], face, new Point(left + split * cell.Width, y),
                            Color.WhiteSmoke, background, flags);
                    if (row.Length == 1) continue;
                    int indent = row.Length - row.TrimStart().Length;
                    native.Lines.Add(new LineRegion { Text = row.TrimStart().Replace('I', 'l').Replace("_", ""),
                        Bounds = new Rectangle(left + indent * cell.Width + 2, y + 4,
                            (row.Length - indent) * cell.Width - 5, 16) });
                }
            }
            string raw = native.Text = native.RawText = string.Join(Environment.NewLine, native.Lines.Select(l => l.Text));
            bool recovered = SnipStudio.OcrFontProof.TryReadMonoRows(native, image, default);
            if (table)
            {
                Check(!recovered && native.Text == raw, "A native cell grid cannot bridge independent table fields");
                continue;
            }
            Check(recovered && native.RawText == raw && native.Lines[0].Text == heading &&
                native.Lines.Skip(1).Select(l => l.Text).SequenceEqual(rows) &&
                native.Text == string.Join(Environment.NewLine, rows.Prepend(heading)),
                "Read color changes, missing braces and physical indentation on a native editor grid");
            Check(recovered && native.Lines.Skip(1).All(l => l.Text.TrimStart() ==
                string.Join(" ", l.Words.Select(w => w.Text)) && l.Words.All(w => l.Bounds.Contains(w.Bounds))) &&
                native.Lines[3].Bounds.Left > native.Lines[1].Bounds.Left + 30,
                "Editor word bounds follow the visible ink without treating indentation as selectable text");
        }
    }

    private static void CheckLogWithFooterLink()
    {
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        using var body = new Font("Consolas", 16.5f, GraphicsUnit.Pixel);
        using var heading = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using var link = new Font("Segoe UI", 15, FontStyle.Underline, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(Color.FromArgb(35, 39, 43));
        const int left = 18, top = 42, step = 29;
        foreach (bool table in new[] { false, true })
        {
            string gap = table ? "     " : " ";
            string[] rows = ["08:51:32" + gap + "[RX] Queue item 007", "08:51:33" + gap + "[TX] Offer 018",
                "08:51:34" + gap + "[RX] Quantity = 8", "08:51:35" + gap + "[TX] Send item 010"];
            using var image = new Bitmap(410, 210, PixelFormat.Format32bppArgb);
            var title = new LineRegion { Text = "Transfer history", Bounds = new Rectangle(16, 4, 145, 23) };
            var footer = new LineRegion { Text = "More activity", Bounds = new Rectangle(16, 171, 115, 23) };
            var native = new Recognition { Available = true, Language = "en-US" };
            native.Lines.Add(title);
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                g.FillRectangle(Brushes.Gainsboro, 0, 0, image.Width, 32);
                g.FillRectangle(Brushes.AliceBlue, 10, top + step, image.Width - 20, 25);
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.DrawString(title.Text, heading, Brushes.Black, left, 5, format);
                g.DrawString(footer.Text, link, Brushes.RoyalBlue, left, 172, format);
                float pitch = g.MeasureString("M", body, 4096, format).Width;
                // Simulate column-major fragments with an OCR error in the times.
                for (int i = 0; i < rows.Length; i++)
                {
                    int y = top + step * i;
                    g.DrawString(rows[i], body, brush, left, y, format);
                    native.Lines.Add(new LineRegion { Text = rows[i][..8].Replace('0', 'O'),
                        Bounds = new RectangleF(left + 1, y + 3, 8 * pitch - 2, 15) });
                }
                int split = 8 + gap.Length;
                for (int i = 0; i < rows.Length; i++)
                    native.Lines.Add(new LineRegion { Text = rows[i][split..],
                        Bounds = new RectangleF(left + split * pitch + 2, top + step * i + 3,
                            (rows[i].Length - split) * pitch - 4, 15) });
            }
            native.Lines.Add(footer);
            string raw = native.Text = native.RawText = string.Join(Environment.NewLine, native.Lines.Select(l => l.Text));
            bool recovered = SnipStudio.OcrFontProof.TryReadMonoRows(native, image, default);
            if (table)
            {
                Check(!recovered && native.Text == raw && native.Lines.Count == 2 * rows.Length + 2,
                    "A footer link cannot turn separated table columns into log lines");
                continue;
            }
            Check(recovered && native.RawText == raw && native.Lines[0] == title && native.Lines[^1] == footer &&
                native.Lines.Skip(1).SkipLast(1).Select(l => l.Text).SequenceEqual(rows),
                "Recover fragmented fractional-pitch log rows without changing the title or footer link");
            Check(recovered && native.Lines.Skip(1).SkipLast(1).All(l =>
                string.Join(" ", l.Words.Select(w => w.Text)) == l.Text &&
                l.Words.All(w => w.Bounds.Width > 0 && w.Bounds.Height > 0 && l.Bounds.Contains(w.Bounds)) &&
                l.Words.Zip(l.Words.Skip(1)).All(p => p.First.Bounds.Right < p.Second.Bounds.Left)),
                "Recovered log words preserve exact text and separate source bounds");
        }
    }

    private static void CheckScaledEditorRows()
    {
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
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
            if (!terminal)
            {
                // Two independent renders of this fractional row differed
                // at one interior edge of the A. Both colors must already
                // occur elsewhere on this row, away from the tested pixel.
                var edge=new Point(166,53);
                var low=Color.FromArgb(104,107,111);
                var high=Color.FromArgb(118,120,124);
                var palette=new HashSet<int>();
                var band=bands[0];
                for (int y=band.Top;y<band.Bottom;y++)
                for (int x=band.Left;x<band.Right;x++)
                    if (x!=edge.X || y!=edge.Y) palette.Add(image.GetPixel(x,y).ToArgb());
                int observed=image.GetPixel(edge.X,edge.Y).ToArgb();
                Check(band.Contains(edge) && palette.Count==16 && palette.Contains(low.ToArgb()) &&
                    palette.Contains(high.ToArgb()) && (observed==low.ToArgb() || observed==high.ToArgb()),
                    "Fractional letter captures use two adjacent shades of the generated row");
                void VerifyLetter(Color color,bool valid,string reason)
                {
                    using var variant=image.Clone(new Rectangle(Point.Empty,image.Size),PixelFormat.Format32bppArgb);
                    variant.SetPixel(edge.X,edge.Y,color);
                    var candidate=Native(16);
                    var before=candidate.Lines.ToArray();
                    bool accepted=SnipStudio.OcrFontProof.TryReadMonoRows(candidate,variant,default);
                    Check(candidate.RawText==raw && candidate.ProtectedGraphics.Count==0 &&
                        (valid ? accepted && candidate.Lines[0].Text==heading &&
                            candidate.Lines.Skip(1).Select(l=>l.Text).SequenceEqual(rows) &&
                            candidate.Lines.Skip(1).Select((l,i)=>l.Bounds==bands[i] && l.Words.Count>0).All(ok=>ok)
                            : !accepted && candidate.Text==raw && candidate.Lines.SequenceEqual(before)),reason);
                }
                VerifyLetter(low,true,"Recover original code and geometry with the lower letter-edge shade");
                VerifyLetter(high,true,"Recover original code and geometry with the higher letter-edge shade");
                VerifyLetter(Color.FromArgb(high.R,low.G,high.B),false,
                    "A matching lower green value cannot override different red and blue channels");
                VerifyLetter(Color.FromArgb(low.R,high.G,low.B),false,
                    "A matching higher green value cannot override different red and blue channels");
                VerifyLetter(Color.FromArgb(high.R,high.G-1,high.B),false,
                    "A single off-palette channel invalidates the fractional letter proof");
                continue;
            }
            var conflict = Native(28);
            Check(!SnipStudio.OcrFontProof.TryReadMonoRows(conflict, image, default) &&
                conflict.Text == raw && conflict.ProtectedGraphics.Count == 1,
                "A wider graphic is not reclaimed on the strength of adjacent repeated digits");
        }
    }
}
