using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrBinaryGlyphs()
    {
        const string upper = "Tool.UI.exe", lower = "Tool.Ul.exe";
        const string recovery = "unmodified second reading";
        using var clear = Draw(upper, false, out var bounds);
        var corrected = Read(lower, bounds);
        var other = new TextLineRegion { Text = "Other", Bounds = new Rectangle(20, 30, 44, 18) };
        corrected.Lines.Add(other);
        corrected.Text += Environment.NewLine + other.Text;
        OcrBinaryGlyphs.Recover(corrected, clear, CancellationToken.None);
        Check(corrected.Text == upper + Environment.NewLine + other.Text && corrected.Lines[0].Text == upper &&
            corrected.Lines[0].Words.Single().Text == upper && corrected.Lines[0].Words[0].Bounds == bounds &&
            string.IsNullOrEmpty(corrected.Lines[0].AlternativeSpelling) &&
            corrected.RawText == lower && corrected.RecoveryRawText == recovery,
            "A unique capital I updates the filename, word and ordered copy while preserving geometry and both raw reads");
        Verify("Addin.Al.dll", "Addin.AI.dll", "Addin.Al.dll");
        Verify("Addin.Al.dll", "Addin.Al.dll", "Addin.Al.dll");
        Verify(upper, upper, upper);
        Verify("Tool.U1.exe", lower, lower);
        CheckBinarySharedEdges();

        // The fractional advance preceding the ambiguous letter can move the
        // extension by one pixel, so independently compare both complete draws.
        bool tied = false;
        foreach (string prefix in new[] { "Tool", "Host" })
        {
            string a = prefix + ".UI.exe", b = prefix + ".Ul.exe";
            using var image = Draw(a, true, out var ink);
            using var second = Draw(b, true, out _);
            bool identical = TextRecognition.ReadPixels(image).AsSpan().SequenceEqual(TextRecognition.ReadPixels(second));
            tied |= identical;
            var read = Read(b, ink);
            OcrBinaryGlyphs.Recover(read, image, CancellationToken.None);
            Check(read.RawText == b && read.RecoveryRawText == recovery &&
                read.Text == (identical ? b : a) && read.Lines[0].Text == read.Text &&
                read.Lines[0].Words.Single().Text == read.Text &&
                (identical ? read.Lines[0].AlternativeSpelling == a : string.IsNullOrEmpty(read.Lines[0].AlternativeSpelling)),
                "Identical rendered binary names offer a whole-line alternative without changing OCR or copied text");
            if (!identical) continue;
            var reverse = Read(a, ink);
            OcrBinaryGlyphs.Recover(reverse, image, CancellationToken.None);
            Check(reverse.Text == a && reverse.Lines[0].AlternativeSpelling == b,
                "A tied uppercase reading is equally eligible for review");

            var process = Read(b, ink);
            process.Lines.Add(new TextLineRegion { Text = "Process ID", Bounds = new Rectangle(145, 60, 65, 12) });
            process.Lines.Add(new TextLineRegion { Text = "0086", Bounds = new Rectangle(177, 262, 33, 12) });
            process.Lines.Add(new TextLineRegion { Text = "1.0%", Bounds = new Rectangle(256, 262, 34, 12) });
            OcrBinaryGlyphs.Recover(process, image, default);
            Check(process.Lines[0].Text == a && process.Lines[0].Words.Single().Text == a &&
                process.Lines[0].AlternativeSpelling == b && process.RawText == b &&
                process.Text.StartsWith(a + Environment.NewLine, StringComparison.Ordinal),
                "A process row ranks the conventional software reading of identical glyphs and retains the original");
        }
        Check(tied, "At least one 15 px Segoe UI binary filename exercises a true full-color tie");

        var app = Read("Client.APl.dll", new Rectangle(18, 50, 90, 12));
        var filename = app.Lines[0];
        app.Lines.Add(new TextLineRegion { Text = "Client.exe", Bounds = new Rectangle(18, 92, 70, 12) });
        var amount = new TextLineRegion { Text = "14 KB", Bounds = new Rectangle(168, 50, 38, 12) };
        app.Lines.Add(amount);
        Check(OcrBinaryGlyphs.PreferSoftwareTerm(app, filename, "Client.API.dll"),
            "A binary column with a same-row file size gives context to a software acronym");
        amount.Bounds = new Rectangle(168, 92, 38, 12);
        Check(!OcrBinaryGlyphs.PreferSoftwareTerm(app, filename, "Client.API.dll"),
            "Size under another filename does not provide evidence for the ambiguous row");
        amount.Bounds = new Rectangle(168, 50, 38, 12);
        foreach (string segment in new[] { "Al", "Cl", "Il", "El", "Url" })
        {
            filename.Text = $"Client.{segment}.dll";
            Check(!OcrBinaryGlyphs.PreferSoftwareTerm(app, filename, filename.Text.Replace('l', 'I')),
                "Nonstandard abbreviations and ordinary mixed case must not default to capitals");
        }
        filename.Text = "Client.ClI.exe";
        Check(!OcrBinaryGlyphs.PreferSoftwareTerm(app, filename, "Client.CII.exe"),
            "Multiple lookalike stems cannot be resolved by one substitution");

        Verify(@"C:\Tool.UI.exe", @"C:\Tool.Ul.exe", @"C:\Tool.Ul.exe");
        Verify("Tool.UI.csv", "Tool.Ul.csv", "Tool.Ul.csv");
        Verify("Tool.II.exe", "Tool.Il.exe", "Tool.Il.exe");
        Verify("Tool.UI4.exe", "Tool.Ul4.exe", "Tool.Ul4.exe");

        foreach (Action<TextRecognitionResult> block in new Action<TextRecognitionResult>[]
        {
            r => r.ProtectedGraphics.Add(bounds),
            r => r.Lines[0].ExcludedGraphicBounds = bounds,
            r => r.Lines[0].RecognitionClipBounds = bounds,
            r => r.Lines.Add(new TextLineRegion { Text = "near", Bounds = new RectangleF(bounds.Right + 1, bounds.Top, 8, 9) }),
            r => r.IsCodeLayout = true,
            r => r.HasUncertainClippedText = true,
            r => r.TextAngle = 10
        })
        {
            var read = Read(lower, bounds);
            block(read);
            OcrBinaryGlyphs.Recover(read, clear, CancellationToken.None);
            Check(read.Text == lower && read.Lines[0].Words[0].Text == lower &&
                string.IsNullOrEmpty(read.Lines[0].AlternativeSpelling),
                "An unsafe crop or layout permits neither an automatic edit nor an alternate spelling");
        }
        var canceled = Read(lower, bounds);
        bool stopped = false;
        try { OcrBinaryGlyphs.Recover(canceled, clear, new CancellationToken(true)); }
        catch (OperationCanceledException) { stopped = true; }
        Check(stopped && canceled.Text == lower, "Canceled filename review leaves the original untouched");

        var corrupted = Read(lower, bounds);
        var sample = Point.Round(bounds.Location);
        Color pixel = clear.GetPixel(sample.X, sample.Y);
        clear.SetPixel(sample.X, sample.Y, Color.FromArgb(pixel.R ^ 1, pixel.G, pixel.B));
        OcrBinaryGlyphs.Recover(corrupted, clear, CancellationToken.None);
        Check(corrupted.Text == lower && string.IsNullOrEmpty(corrupted.Lines[0].AlternativeSpelling),
            "Even a one-channel change outside the ambiguous letter invalidates the complete match");

        static void Verify(string printed, string observed, string expected)
        {
            using var image = Draw(printed, false, out var ink);
            var read = Read(observed, ink);
            long started = Stopwatch.GetTimestamp();
            OcrBinaryGlyphs.Recover(read, image, CancellationToken.None);
            var elapsed = Stopwatch.GetElapsedTime(started);
            var row = read.Lines.Single();
            bool valid = read.Text == expected && row.Text == expected && row.Words.Count == 1 &&
                row.Words[0].Text == expected && read.RawText == observed && read.RecoveryRawText == recovery &&
                string.IsNullOrEmpty(row.AlternativeSpelling);
            // Render diagnostics only after the original decision has failed.
            // No retry can turn a mismatch into a passing assertion.
            Check(valid, valid ? $"Binary filename {observed} with source {printed}" :
                $"Binary filename printed={printed} observed={observed} expected={expected} actual={read.Text} " +
                $"line={row.Text} words={string.Join('|', row.Words.Select(w => w.Text))} " +
                $"alternate={row.AlternativeSpelling} raw={read.RawText} recovery={read.RecoveryRawText} " +
                $"ink={ink} elapsedMs={elapsed.TotalMilliseconds:F2} originalOrigin={Difference(false)} " +
                $"proofOrigin={Difference(true)}");

            string Difference(bool proofOrigin)
            {
                using var again = Draw(printed, false, out var area, proofOrigin ? (int)ink.Width + 64 : 0);
                if (area.Size != ink.Size) return $"different bounds {area}";
                if (ink.IsEmpty) return "empty";
                byte[] left = TextRecognition.ReadPixels(image, Rectangle.Round(ink));
                byte[] right = TextRecognition.ReadPixels(again, Rectangle.Round(area));
                int count = 0;
                string first = "";
                for (int i = 0; i < left.Length; i += 4)
                {
                    if (left.AsSpan(i, 4).SequenceEqual(right.AsSpan(i, 4))) continue;
                    if (count++ == 0)
                        first = $" at ({i / 4 % (int)ink.Width},{i / 4 / (int)ink.Width}) " +
                            $"{BitConverter.ToInt32(left, i):X8} vs {BitConverter.ToInt32(right, i):X8}";
                }
                return $"{count} differing ARGB pixels{first}";
            }
        }

        static TextRecognitionResult Read(string text, RectangleF ink)
        {
            var row = new TextLineRegion { Text = text, Bounds = ink };
            row.Words.Add(new TextWordRegion { Text = text, Bounds = ink });
            var read = new TextRecognitionResult { Available = true, Text = text, RawText = text, RecoveryRawText = recovery };
            read.Lines.Add(row);
            return read;
        }

        static Bitmap Draw(string text, bool dark, out RectangleF ink, int proofWidth = 0)
        {
            var page = proofWidth > 0 ? new Bitmap(proofWidth, 64) : new Bitmap(350, 300);
            var paper = dark ? Color.FromArgb(28, 34, 43) : Color.White;
            using (var draw = Graphics.FromImage(page))
            using (var brush = new SolidBrush(dark ? Color.FromArgb(235, 241, 250) : Color.Black))
            using (var font = new Font(dark ? "Segoe UI" : "Consolas", dark ? 15 : 20, GraphicsUnit.Pixel))
            using (var template = StringFormat.GenericTypographic)
            using (var format = (StringFormat)template.Clone())
            {
                format.LineAlignment = format.Alignment = StringAlignment.Near;
                draw.Clear(paper);
                draw.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                draw.DrawString(text, font, brush, proofWidth > 0 ? 6 : 33, proofWidth > 0 ? 4 : 257, format);
                draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            }
            ink = RectangleF.Empty;
            for (int y = proofWidth > 0 ? 0 : 250; y < page.Height; y++)
            for (int x = proofWidth > 0 ? 0 : 20; x < page.Width; x++)
            {
                if (page.GetPixel(x, y).ToArgb() == paper.ToArgb()) continue;
                var dot = new RectangleF(x, y, 1, 1);
                ink = ink.IsEmpty ? dot : RectangleF.Union(ink, dot);
            }
            if (dark) ink.Offset(.5f, .5f);
            return page;
        }
    }

    private static void CheckBinarySharedEdges()
    {
        // Deterministic paired masks, independent of the GDI+ state that
        // produced a 0x94/0xA3 transition on the leading A of Addin.Al.dll.
        const int width = 60, height = 15, paper = -1;
        int pen = Color.Black.ToArgb();
        int edge = Color.FromArgb(0x94, 0x94, 0x94).ToArgb();
        int shifted = Color.FromArgb(0xa3, 0xa3, 0xa3).ToArgb();
        var lower = Enumerable.Repeat(paper, width * height).ToArray();
        for (int y = 1; y < height - 1; y++)
        {
            foreach (int left in new[] { 2, 12, 22, 40, 50 })
                Array.Fill(lower, pen, y * width + left, 4);
            lower[y * width + 6] = lower[y * width + 16] = lower[y * width + 26] = edge;
            lower[y * width + 31] = lower[y * width + 32] = pen;
        }
        var upper = (int[])lower.Clone();
        foreach (int y in new[] { 1, 2, 12, 13 }) Array.Fill(upper, pen, y * width + 28, 8);
        var captured = (int[])lower.Clone();
        foreach (int y in new[] { 6, 7 }) captured[y * width + 6] = captured[y * width + 16] = shifted;

        Check(OcrBinaryGlyphs.CompareSharedEdges(captured, upper, lower, width, paper, pen) == (false, true) &&
            OcrBinaryGlyphs.CompareSharedEdges(captured, lower, upper, width, paper, pen) == (true, false),
            "Four adjacent grayscale edge changes outside the disputed stem leave its unique reading intact in both directions");
        Check(OcrBinaryGlyphs.CompareSharedEdges(captured, lower, lower, width, paper, pen) == (false, false),
            "An identical pair cannot promote a spelling by antialias evidence");
        var weak = (int[])lower.Clone();
        weak[width + 28] = pen;
        Check(OcrBinaryGlyphs.CompareSharedEdges(captured, weak, lower, width, paper, pen) == (false, false),
            "One decisive pixel is inadequate evidence for changing an identifier");
        var displaced = (int[])upper.Clone();
        displaced[width + 50] = paper;
        Check(OcrBinaryGlyphs.CompareSharedEdges(captured, displaced, lower, width, paper, pen) == (false, false),
            "A shifted suffix cannot supply additional evidence for a different stem");

        Reject(6, 6, shifted ^ 0x10000, "a one-channel discrepancy on an otherwise valid edge");
        Reject(6, 6, paper, "missing ink on a shared antialias edge");
        Reject(6, 6, Color.FromArgb(127, 127, 127).ToArgb(), "an excessive grayscale change");
        Reject(6, 8, shifted, "a fifth changed edge pixel");
        Reject(8, 8, shifted, "a speck on unchanged paper");
        Reject(28, 1, edge, "damage to a pixel that distinguishes the two readings");
        Reject(28, 1, pen, "a mix of original and alternative strokes");
        var guarded = (int[])captured.Clone();
        guarded[6 * width + 6] = edge;
        guarded[6 * width + 26] = shifted;
        Check(OcrBinaryGlyphs.CompareSharedEdges(guarded, upper, lower, width, paper, pen) == (false, false),
            "The two-column safety margin stays exact even on a shared stroke");

        void Reject(int x, int y, int value, string reason)
        {
            var damaged = (int[])captured.Clone();
            damaged[y * width + x] = value;
            Check(OcrBinaryGlyphs.CompareSharedEdges(damaged, upper, lower, width, paper, pen) == (false, false),
                $"Binary filename comparison rejects {reason}");
        }
    }
}
