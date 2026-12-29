using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrFontProof()
    {
        CheckFontProofMissingCell();
        CheckRepeatedGridInitial();
        CheckScaledDialogIcon();
        CheckInlineIdentifier();
        CheckFileBadgeBoundaries();
        foreach (var (face, hint, dark) in new[]
        {
            ("Arial", TextRenderingHint.AntiAliasGridFit, false),
            ("Segoe UI", TextRenderingHint.ClearTypeGridFit, true)
        })
        {
            // Unrelated file and part names. A plausible spelling alone must
            // not replace an already printed lookalike, or a protected mark.
            string[] printed = ["Forge.Output.csv", "VZ-0784-2", "Il1-O0", "Note.49.log", "DATA.Output.txt", "PK-1234"];
            string[] native = ["Forge-Output.csv", "VZ-0784-3", "Il1-O0", "Note.49.lag", "DATA.\u039Futput.txt", "PK-123"];
            string[] expected = [printed[0], printed[1], printed[2], native[3], native[4], native[5]];
            const int pitch = 36;
            using var image = new Bitmap(260, printed.Length * pitch);
            using var font = new Font(face, 18, GraphicsUnit.Pixel);
            Color paper = dark ? Color.Black : Color.White;
            using (var g = Graphics.FromImage(image))
            using (var format = StringFormat.GenericTypographic)
            {
                g.Clear(paper);
                g.TextRenderingHint = hint;
                for (int i = 0; i < printed.Length; i++)
                    g.DrawString(printed[i], font, dark ? Brushes.White : Brushes.Black, 15, 6 + pitch * i, format);
            }

            string raw = string.Join(Environment.NewLine, native);
            var read = new TextRecognitionResult { Available = true, Language = "en-US", Text = raw, RawText = raw };
            for (int i = 0; i < native.Length; i++)
            {
                Rectangle ink = Rectangle.Empty;
                for (int y = pitch * i; y < pitch * (i + 1); y++)
                for (int x = 0; x < image.Width; x++)
                {
                    if (Math.Abs(image.GetPixel(x, y).G - paper.G) < 32) continue;
                    var pixel = new Rectangle(x, y, 1, 1);
                    ink = ink.IsEmpty ? pixel : Rectangle.Union(ink, pixel);
                }
                read.Lines.Add(InterruptedLine(native[i], ink, (native[i], ink)));
            }
            read.ProtectedGraphics.Add(read.Lines[3].Bounds);
            read.Lines[5].RecognitionClipBounds = read.Lines[5].Bounds;
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                OcrFontProof.Recover(read, image, cancelled.Token);
                Check(false, "Font proof should honor cancellation");
            }
            catch (OperationCanceledException)
            {
                Check(read.Text == raw && read.Lines.Select(r => r.Text).SequenceEqual(native),
                    "Cancelled font proof preserves the original OCR rows");
            }

            for (int pass = 0; pass < 2; pass++)
            {
                OcrFontProof.Recover(read, image, CancellationToken.None);
                Check(read.Text == string.Join(Environment.NewLine, expected) && read.RawText == raw,
                    $"{face} font proof restores punctuation and the printed part number while preserving raw OCR");
                Check(read.Lines.Select(r => r.Text).SequenceEqual(expected) &&
                    read.Lines.SelectMany(r => r.Words).Select(w => w.Text).SequenceEqual(expected),
                    $"{face} editable rows and selection agree, including repeated reads and protected text");
            }
        }
    }

    private static void CheckInlineIdentifier()
    {
        const string raw = "Use revision OB-I now";
        const string expected = "Use revision 0B-1 now";
        using var image = new Bitmap(300, 50);
        using (var g = Graphics.FromImage(image))
        using (var font = new Font("Calibri", 20, GraphicsUnit.Pixel))
        using (var format = StringFormat.GenericTypographic)
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString(expected, font, Brushes.Black, 12, 10.25f, format);
        }
        var box = new Rectangle(10, 10, 230, 26);
        TextRecognitionResult Read(bool protect)
        {
            var read = new TextRecognitionResult { Available = true, Text = raw, RawText = raw };
            read.Lines.Add(InterruptedLine(raw, box, ("Use", box), ("revision", box), ("OB-I", box), ("now", box)));
            if (protect) read.ProtectedGraphics.Add(box);
            OcrFontProof.FinishWindow(read, image, CancellationToken.None);
            return read;
        }
        var result = Read(false);
        Check(result.Text == expected && result.RawText == raw && result.Lines.Single().Words.Any(w => w.Text == "0B-1"),
            "Inline identifier repair preserves the original read and updates the selectable word");
        Check(Read(true).Text == raw, "Inline identifier recovery leaves protected graphics alone");
    }

    private static void CheckScaledDialogIcon()
    {
        using var bitmap = new Bitmap(440, 510);
        Rectangle symbol = new(35, 360, 34, 34);
        Rectangle label = new(92, 367, 124, 19);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.White);
            graphics.DrawIcon(SystemIcons.Information, symbol);
        }
        TextRecognitionResult Read()
        {
            var result = new TextRecognitionResult { Available = true, Text = "O\r\nDetails" };
            result.Lines.Add(InterruptedLine("O", symbol, ("O", symbol)));
            result.Lines.Add(InterruptedLine("Details", label, ("Details", label)));
            OcrFontProof.FinishWindow(result, bitmap, CancellationToken.None);
            return result;
        }
        var confirmed = Read();
        Check(confirmed.Lines.Count == 1 && confirmed.Text == "Details" && confirmed.ProtectedGraphics.Contains(symbol),
            "A standalone scaled information icon stays protected and out of copied text");
        bitmap.SetPixel(symbol.Left + 10, symbol.Top + 10, Color.Magenta);
        var different = Read();
        Check(different.Lines.Count == 2 && different.Lines[0].Text == "O" && !different.ProtectedGraphics.Contains(symbol),
            "A square mark differing by one pixel is not suppressed as an exact system icon");
    }

    private static void CheckRepeatedGridInitial()
    {
        var grid = new OcrGridRecovery.Grid([0, 45, 110, 230], [0, 20, 40, 60, 80, 100, 120]);
        var rows = new List<TextLineRegion>();
        void Add(string text, int x, int row)
        {
            var box = new RectangleF(x, 20 * row + 4, 30, 10);
            rows.Add(InterruptedLine(text, box, (text, box)));
        }
        int row = 1;
        foreach (var (code, label) in new[] {
            ("A05", "Apple"), ("1008", "Invoice"), ("N012", "North"), ("R34", "Ruby"), ("D072", "Desk")
        })
        {
            Add(code, 50, row);
            Add(label, 120, row++);
        }

        var key = rows[2];
        string? Resolve() => OcrFontProof.RepeatedGridInitial(grid, rows.ToArray(), key);
        Check(Resolve() == "I008" && key.Text == "1008",
            "A proven I/l tie can use matching initials without modifying leading zeroes or raw input");
        rows[3].Text = "Invoice".ToLowerInvariant();
        Check(Resolve() == null, "A lowercase label does not prove an uppercase initial");
        rows[3].Text = "Invoice";
        rows[1].Text = "Banana";
        Check(Resolve() == null, "One contradictory pairing rules out the inferred initial");
        rows[1].Text = "Apple";
        rows.Add(rows[0]);
        Check(Resolve() == null, "Overlapping keys are ambiguous");
        rows.RemoveRange(rows.Count - 2, 2);
        Check(Resolve() == null, "Every peer must have a title");
    }

    private static void CheckFontProofMissingCell()
    {
        using var source = new Bitmap(485, 215);
        using var font = new Font("Segoe UI", 18, GraphicsUnit.Pixel);
        using var format = StringFormat.GenericTypographic;
        var result = new TextRecognitionResult { Available = true };
        using (var g = Graphics.FromImage(source))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            for (int row = 0; row < 5; row++)
            {
                int y = 10 + row * 40;
                foreach (var (x, text) in new[] { (15, $"Build{row}.zip"), (170, $"1/2{row}/2026"),
                    (350, row == 0 ? "7 KB" : row == 4 ? "88" : "423 KB") })
                {
                    g.DrawString(text, font, Brushes.Black, x, y, format);
                    if (x == 350 && row is 0 or 4) continue;
                    Rectangle box = new(x, y + 3, (int)Math.Ceiling(g.MeasureString(text,font,1024,format).Width), 19);
                    result.Lines.Add(InterruptedLine(text, box, (text, box)));
                }
            }
        }
        OcrFontProof.Recover(result, source, CancellationToken.None);
        OcrFontProof.Recover(result, source, CancellationToken.None);
        Check(result.Lines.Count == 14 && result.Lines.Count(l => l.Text == "7 KB" &&
            l.Words.Count == 2 && l.Bounds.Top < 40 && l.Bounds.Left >= 350) == 1 &&
            !result.Lines.Any(l => l.Text.StartsWith("88", StringComparison.Ordinal)),
            "Missing size must be proven from the correct row, added once and never inferred for a unitless number");
    }

    // A filename starting with an isolated initial is valid. Even an oversized
    // colorful square needs corroboration before its word is removed.
    private static void CheckFileBadgeBoundaries()
    {
        static TextRecognitionResult Read(bool repeated, bool colored)
        {
            using var image = new Bitmap(250, 88, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            const string native = "a test.bin";
            var result = new TextRecognitionResult { Available = true, RawText = native, Text = native };
            using (var draw = Graphics.FromImage(image))
            {
                draw.Clear(Color.White);
                using var font = new Font("Segoe UI", 12, GraphicsUnit.Pixel);
                for (int row = 0; row < 3; row++)
                {
                    int y = 5 + 26 * row;
                    if (colored)
                    {
                        draw.FillRectangle(row == 0 || repeated ? Brushes.RoyalBlue : Brushes.IndianRed, 5, y, 16, 16);
                        draw.FillRectangle(Brushes.White, 9, y + 4, 4, 7);
                    }
                    else draw.DrawString("a", font, Brushes.Black, 5, y);
                    draw.DrawString("test.bin", font, Brushes.Black, 25, y);
                    var line = new TextLineRegion { Bounds = new Rectangle(5, y, 66, 16), Text = native };
                    line.Words.Add(new TextWordRegion { Text = "a", Bounds = new Rectangle(5, y, 16, 16) });
                    line.Words.Add(new TextWordRegion { Text = "test.bin", Bounds = new Rectangle(25, y+3, 46, 12) });
                    result.Lines.Add(line);
                }
            }
            OcrFontProof.SeparateFileBadges(result, image, CancellationToken.None);
            return result;
        }
        var icons = Read(true, true);
        Check(icons.Lines.Count == 3 && icons.Lines.All(l => l.Text == "test.bin" && l.Words.Count == 1 &&
            l.Bounds.Left == 25 && l.ExcludedGraphicBounds.Width == 16) && icons.ProtectedGraphics.Count == 3 &&
            icons.RawText == "a test.bin", "Repeated app tiles are protected outside the filename and the raw read survives");
        Check(Read(true, false).Lines.All(l => l.Text == "a test.bin" && l.Words.Count == 2),
            "A genuine leading initial survives even when repeated in a filename column");
        Check(Read(false, true).Lines[0].Text == "a test.bin", "An unconfirmed rectangular mark does not authorize deletion");
    }
}
