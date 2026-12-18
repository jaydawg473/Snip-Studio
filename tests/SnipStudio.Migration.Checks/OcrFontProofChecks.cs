using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrFontProof()
    {
        CheckFontProofMissingCell();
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
}
