using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckRuledGridRecoveryAsync()
    {
        CheckGridTextRepairs();
        const int padding = 10;
        const int rowHeight = 27;
        const int maxDimension = 4096;
        const string originalRead = "Original provider result";
        using var source = new Bitmap(1180, 11 * rowHeight);
        var primary = new TextRecognitionResult { Available = true, Language = "en-US", RawText = originalRead };
        Rectangle[] digits = [Digit(3), Digit(5)];
        Rectangle blank = Digit(4);
        int reads = 0;
        using (Graphics paint = Graphics.FromImage(source))
        {
            paint.Clear(Color.White);
            using var rule = new Pen(Color.FromArgb(100, 100, 100));
            for (int x = 240; x < source.Width; x += 240)
                paint.DrawLine(rule, x, 0, x, source.Height - 1);
            for (int y = 0; y < source.Height; y += rowHeight)
                paint.DrawLine(rule, 0, y, source.Width - 1, y);
            using var pale = new SolidBrush(Color.FromArgb(212, 229, 244));
            paint.FillRectangle(pale, 241, 1, 239, 26);
            paint.FillRectangle(Brushes.White, 250, 9, 5, 10);
            paint.DrawRectangle(Pens.Black, 790, 36, 12, 12);

            using var font = new Font("Segoe UI", 12, GraphicsUnit.Pixel);
            for (int row = 1; row <= 10; row++)
            {
                int y = row * rowHeight + 9;
                foreach (var (x, label) in new[] { (8, $"Item{row:00}"), (488, $"ID-{row:000}") })
                {
                    paint.DrawString(label, font, Brushes.Black, x, y - 3);
                    primary.Lines.Add(Line(label, new Rectangle(x, y, 38, 10)));
                }
            }
            foreach (Rectangle digit in digits)
            {
                paint.FillRectangle(Brushes.Black, digit.X, digit.Y + 1, 2, 1);
                paint.FillRectangle(Brushes.Black, digit.X + 2, digit.Y, 1, digit.Height);
            }
        }
        primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(line => line.Text));
        var original = primary.Lines.Select(line => (line.Text, line.Bounds)).ToArray();
        using var control = new Bitmap(source.Size.Width, source.Size.Height);
        foreach (Color background in new[] { Color.White, Color.Black })
        {
            using (Graphics paint = Graphics.FromImage(control)) paint.Clear(background);
            Check(await OcrGridRecovery.RecoverAsync(control, primary, maxDimension, Read, CancellationToken.None) == 0 &&
                reads == 0, $"A plain {background.Name} capture skips the ruled-table reread");
        }

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await ExpectAsync<OperationCanceledException>(
            () => OcrGridRecovery.RecoverAsync(source, primary, maxDimension, Read, cancellation.Token),
            "Pre-canceled table recovery exits before invoking the recognizer");
        Check(reads == 0 && original.SequenceEqual(primary.Lines.Select(line => (line.Text, line.Bounds))),
            "Skipped and canceled grid reads leave the original cells intact");

        int recovered = await OcrGridRecovery.RecoverAsync(source, primary, maxDimension, Read, CancellationToken.None);
        Check(recovered == 2 && primary.Lines.Count == original.Length + 2 &&
            primary.Lines.Count(line => line.Text == "1") == 2 &&
            digits.All(digit => primary.Lines.Any(line => line.Text == "1" && line.Bounds == digit &&
                line.Words.Count == 1 && line.Words[0].Bounds == digit && line.Words[0].Text == "1")),
            "Two identical single-digit values return to their own source cells without filling the blank between them");
        Check(primary.RawText == originalRead && original.All(cell => primary.Lines.Any(line =>
                line.Text == cell.Text && line.Bounds == cell.Bounds)) &&
            source.GetPixel(240, 12).R == 100 && source.GetPixel(12, rowHeight).R == 100,
            "A conflicting ID cannot replace the existing ID, and recovery preserves the image rules and raw read");
        using var session = new EditorSession();
        using var stream = new MemoryStream();
        source.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        session.OpenImageBytes(stream.ToArray());
        var baseline = session.GetCaptureBaseline();
        var snapshot = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, primary);
        var table = session.PrepareRecognizedTable(snapshot);
        Check(table is { RowCount: 11, ColumnCount: 5 } &&
            table.Html.Contains(">Item03</td>") && table.Html.Split(">1</td>").Length == 3 &&
            session.PrepareRecognizedTextForCopy(snapshot).Contains("Item03 1 ID-003\r\nItem04 ID-004\r\nItem05 1 ID-005"),
            "Table copy retains empty columns and plain text follows row order across the recovered cells");
        var bands = RecognizedTextSpotlightLayout.CreateAreas(snapshot.Lines, source.Width, source.Height);
        bool Visible(Rectangle cell) => bands.Any(area => area.X <= cell.Left && area.X + area.Width >= cell.Right &&
            area.Y <= cell.Top && area.Y + area.Height >= cell.Bottom);
        Check(digits.All(Visible) && !Visible(blank),
            "The editor reveals both recovered quantities and leaves their empty neighbor dim");
        Check(OfflineOcrEngine.GridReadCorroborates("PANEL, 20.618,", "PANEL, 20.6LB, 400PSI", true) &&
            OfflineOcrEngine.GridReadCorroborates("REF43OO", "REF4300", false) &&
            !OfflineOcrEngine.GridReadCorroborates("REF4300", "REF4310", false) &&
            !OfflineOcrEngine.GridReadCorroborates("REF4300", "REF4300 11", false) &&
            !OfflineOcrEngine.GridReadCorroborates("PART 07", "PART 07B", true),
            "A focused read must match the visible prefix and cannot invent a suffix or replace a known quantity");
        Check(OcrGridRecovery.CorroboratesLetterShapes("Tool-FiIe", "TooI-File", "Tool-File") &&
            !OcrGridRecovery.CorroboratesLetterShapes("AB-I0", "AB-I0", "AB-l0") &&
            !OcrGridRecovery.CorroboratesLetterShapes("AB-I0", "AB-l1", "AB-l1"),
            "Similar vertical strokes require two agreeing reads at each position and cannot change digits");
        var splitLine = Line("A", new Rectangle(231, 10, 8, 9));
        splitLine.Text = "A B";
        splitLine.Words.Add(new TextWordRegion { Text = "B", Bounds = new Rectangle(242, 10, 8, 9) });
        splitLine.Bounds = RectangleF.Union(splitLine.Bounds, splitLine.Words[1].Bounds);
        primary.Lines.Add(splitLine);
        var splitSnapshot = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, primary);
        Check(session.PrepareRecognizedTable(splitSnapshot) is { ColumnCount: 5 } splitTable &&
            splitTable.Html.Contains(">A</td>") && splitTable.Html.Contains(">B</td>"),
            "A narrow ruled divider splits a provider line into separate columns even with a three pixel gap");

        Task<TextRecognitionResult> Read(Bitmap prepared, Size paddedSize, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            reads++;
            Check(prepared.GetPixel(2 * (252 + padding), 2 * (12 + padding)).R < 40 &&
                prepared.GetPixel(2 * (260 + padding), 2 * (12 + padding)).R > 200,
                "A pale header with white lettering receives local polarity and contrast correction");
            Check(paddedSize == new Size(source.Width + 2 * padding, source.Height + 2 * padding) &&
                prepared.Width == 2 * paddedSize.Width && prepared.Height == 2 * paddedSize.Height,
                "The recognition copy enlarges the padded source at the bounded twofold scale");
            Check(prepared.GetPixel(2 * (240 + padding), 2 * (12 + padding)).R > 200 &&
                prepared.GetPixel(2 * (12 + padding), 2 * (rowHeight + padding)).R > 200,
                "The recognition copy suppresses both vertical and horizontal ruling");
            var result = new TextRecognitionResult { Available = true, Language = "en-US" };
            foreach (Rectangle box in new[] { digits[0], blank, digits[1] })
                result.Lines.Add(Line("1", Padded(box)));
            result.Lines.Add(Line("ID-999", Padded(new Rectangle(488, 3 * rowHeight + 9, 38, 10))));
            result.Lines.Add(Line("OCR", Padded(new Rectangle(786, 34, 20, 17))));
            result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(line => line.Text));
            return Task.FromResult(result);
        }

        static Rectangle Digit(int row) => new(245, row * rowHeight + 9, 3, 9);
        static Rectangle Padded(Rectangle box) => new(box.X + padding, box.Y + padding, box.Width, box.Height);
        static TextLineRegion Line(string value, Rectangle bounds)
        {
            var line = new TextLineRegion { Text = value, Bounds = bounds };
            line.Words.Add(new TextWordRegion { Text = value, Bounds = bounds });
            return line;
        }
    }

    private static void CheckGridTextRepairs()
    {
        var cell = new Rectangle(0, 0, 160, 24);
        var original = Words("Test 30 45V 3X4X5", 4, 10);
        var second = Words("Test 30-45V 3 x 4 x 5", 4, 10);
        var third = Words("Test 30-45V 3X4X5", 4, 10);
        var result = OcrGridRecovery.ConfirmWords(original, second, third, cell, cell);
        Check(result?.Text == "Test 30-45V 3 X 4 X 5" && result.Words.Count == 7,
            "Agreed hyphenated ranges retain all digits and measured gaps split dimensions without changing case");
        Check(OcrGridRecovery.ConfirmWords(original, third, Words("Test 30-48V 3X4X5", 4, 10),
            cell, cell) == null, "Conflicting range reads cannot replace the source");

        var grid = new OcrGridRecovery.Grid([-1, 160], [-1, 23, 47, 72]);
        var labels = new List<TextLineRegion> { Words("Open display", 8, 12), Words("Open display", 32, 12),
            Words("Ooen displav", 56, 9) };
        var pixels = Enumerable.Repeat((byte)255, 160 * 72 * 4).ToArray();
        foreach (int top in new[] { 8, 32, 56 })
            for (int x = 3; x < 66; x++) Array.Clear(pixels, (160 * top + x) * 4, 3);
        int different = (160 * 58 + 12) * 4;
        pixels[different + 1] = 0;
        Check(OcrGridRecovery.CheckClippedLabels(labels, grid, pixels, new Size(160, 72), default) == 0,
            "A single visibly different stroke prevents borrowing descenders from a repeated label");
        pixels[different + 1] = 255;
        Check(OcrGridRecovery.CheckClippedLabels(labels, grid, pixels, new Size(160, 72), default) == 1 &&
            labels[2].Text == "Open display" && labels[2].Words[1].Text == "display" && labels[2].Bounds.Height == 9,
            "Two matching visible rasters corroborate clipped descenders, retaining the cropped word geometry");

        var marker = Enumerable.Repeat((byte)245, 24 * 10 * 4).ToArray();
        int[] strokes = [2, 10, 7, 10, 2];
        for (int y = 0; y < 9; y++)
        for (int x = 1; x < 20; x++)
            if (x == 13 || (x <= 10 && (strokes[(x - 1) % 5] & (1 << y)) != 0))
                Array.Clear(marker, (y * 24 + x) * 4, 3);
        var gap = new Rectangle(0, 0, 24, 10);
        Check(OcrGridRecovery.ReadMarker(marker, 24, gap, "\"*AB") == "**AB" &&
            OcrGridRecovery.ReadMarker(marker, 24, gap, "\"*12") == null,
            "Repeated marker counts follow image pixels and do not alter numeric identifiers");
        Array.Clear(marker, 4, 3);
        Check(OcrGridRecovery.ReadMarker(marker, 24, gap, "\"*AB") == null,
            "Different stroke patterns cannot substantiate a missing repeated marker");

        var paper = Enumerable.Repeat((byte)240, 160 * 72).ToArray();
        Array.Fill(paper, (byte)165, 30, 160);
        var reversed = OfflineOcrEngine.SmallLabelPolarity(new Size(160, 72), paper);
        Check(reversed[30] == 90 && reversed[0] == 15 && paper[30] == 165 &&
            OfflineOcrEngine.SmallLabelPolarity(new Size(160, 72), reversed) == reversed,
            "The local second read flips only faint light panels without mutating the source");

        static TextLineRegion Words(string text, int top, int height)
        {
            int left = 2;
            var line = new TextLineRegion { Text = text };
            foreach (string part in text.Split(' '))
            {
                var box = new Rectangle(left, top, part.Length * 6, height);
                line.Words.Add(new TextWordRegion { Text = part, Bounds = box });
                left += box.Width + (part.Length == 1 ? 1 : part == "30-45V" ? 2 : 5);
            }
            line.Bounds = line.Words.Select(w => w.Bounds).Aggregate(RectangleF.Union);
            return line;
        }
    }
}
