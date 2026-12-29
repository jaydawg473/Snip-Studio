using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckNativeAlternates()
    {
        const string phrase = "Please export the sample.";
        const string misread = "Please expott the sample.";
        const string joined = "Flight_01-42.log";
        const string spaced = "Flight _ 01-42.log";
        var corrected = Verify(phrase, misread, "expott\r\nexport\r\nexpott");
        Check(corrected.Text == phrase && corrected.Lines.Single().Words[1].Text == "export" &&
            corrected.RawText == misread && corrected.RecoveryRawText == "expott\r\nexport\r\nexpott",
            "A single independently recovered spelling can beat a repeated misread when every glyph matches");
        Check(Verify(misread, misread, "export").Text == misread &&
            Verify(phrase, misread, "other").Text == misread,
            "Keep real spelling and do not invent a correction without a second reading");
        var file = Verify(joined, spaced, "");
        Check(file.Text == joined && file.Lines[0].Words.Single().Text == joined &&
            file.Lines[0].Words[0].Bounds == file.Lines[0].Bounds,
            "An underscore in a single continuous filename remains in the same selectable word");
        Check(Verify(spaced, spaced, "").Text == spaced &&
            Verify(joined, spaced, "", alterPixel: true).Text == spaced &&
            Verify(joined, spaced, "", protect: true).Text == spaced,
            "The full source raster must support removing spaces and remain clear of protected pixels");
        var duplicate = Verify("Speed", "Spex", "", repeated: true);
        Check(duplicate.Lines.Count == 2 && duplicate.Lines.All(l => l.Text == "Speed" && l.Words.Single().Text == l.Text) &&
            duplicate.Text == "Speed" + Environment.NewLine + "Speed",
            "A repeated bold label preserves both rows and recovers a fused final pair");
        Check(Verify("Spex", "Spex", "", repeated: true).Lines.All(l => l.Text == "Spex"),
            "Repeated correctly spelled short labels win over a longer reading");
        const string raw = "Change display options Manage display\r\ndisplav";
        Check(Verify("Manage display", "Manage displav", raw, hyperlink: true).Text == "Manage display" &&
            Verify("Manage displav", "Manage displav", raw, hyperlink: true).Text == "Manage displav",
            "Fractional-size underlined text accepts a differing panel reading only on an exact pixel match");
        const string link = "View shipped orders", marked = "View shipped_ orders";
        Check(Verify(link, marked, link, hyperlink: true).Text == link &&
            Verify(marked, marked, link, hyperlink: true).Text == marked,
            "Remove a phantom low stroke but preserve a genuine underscore in an underlined link");
        const string log = "Read item 0039 from queue (key 18).", misreadLog = "Read item 0O39 from queue (key 18) .";
        var code = Verify(log, misreadLog, "", fixedPitch: true);
        Check(code.Text == log && code.Lines[0].Words[2].Text == "0039" && code.Lines[0].Words[^1].Text == "18)." &&
            Verify(misreadLog, misreadLog, "", fixedPitch: true).Text == misreadLog,
            "An embedded fixed-pitch line checks every digit and space against its own fractional origin");
        const string zero = "Station 0 is ready", upper = "Station O is ready", lower = "Station o is ready";
        Check(Verify(zero, upper, "", grayscale: true).Text == zero &&
            Verify(upper, zero, "", grayscale: true).Text == upper &&
            Verify(lower, upper, "", grayscale: true).Text == lower,
            "An isolated zero and both letter cases follow the captured glyphs in identical surrounding text");
        Check(Verify(upper, upper, "", grayscale: true).Text == upper &&
            Verify(zero, upper, "", grayscale: true, protect: true).Text == upper,
            "Keep real letter O and never overwrite protected source ink");

        static TextRecognitionResult Verify(string source, string native, string recovery,
            bool alterPixel = false, bool protect = false, bool repeated = false, bool hyperlink = false,
            bool fixedPitch = false, bool grayscale = false)
        {
            using var page = new Bitmap(fixedPitch ? 480 : 340, repeated ? 100 : 56);
            Color paper = hyperlink || fixedPitch ? Color.FromArgb(25, 28, 34) : Color.White;
            using var brush = new SolidBrush(grayscale ? Color.FromArgb(108, 119, 135) :
                hyperlink || fixedPitch ? Color.FromArgb(122, 197, 255) : Color.Black);
            using (var draw = Graphics.FromImage(page))
            using (var face = grayscale ? new Font("Segoe UI", 13, GraphicsUnit.Pixel) :
                fixedPitch ? new Font("Consolas", 17.5f, GraphicsUnit.Pixel) :
                hyperlink ? new Font("Segoe UI", 17.5f, FontStyle.Underline, GraphicsUnit.Pixel) :
                repeated ? new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel) :
                new Font("Arial", 15, GraphicsUnit.Pixel))
            using (var format = StringFormat.GenericTypographic)
            {
                draw.Clear(paper);
                draw.TextRenderingHint = grayscale ? TextRenderingHint.AntiAliasGridFit :
                    fixedPitch ? TextRenderingHint.AntiAlias :
                    repeated || hyperlink ? TextRenderingHint.ClearTypeGridFit :
                    TextRenderingHint.SingleBitPerPixelGridFit;
                draw.DrawString(source, face, brush, fixedPitch ? 12.75f : 12, 14, format);
                if (repeated) draw.DrawString(source, face, brush, 12, 62, format);
            }
            Rectangle ink = Rectangle.Empty;
            for (int y = 0; y < 56; y++)
            for (int x = 0; x < page.Width; x++)
            {
                if (page.GetPixel(x, y).G == paper.G) continue;
                var pixel = new Rectangle(x, y, 1, 1);
                ink = ink.IsEmpty ? pixel : Rectangle.Union(ink, pixel);
            }
            if (alterPixel) page.SetPixel(ink.Left + 3, ink.Top + 1, Color.Gray);
            var row = new TextLineRegion { Text = native, Bounds = ink };
            string[] parts = native.Split(' ');
            // Fixed-pitch OCR bounds exclude the separator cells. The
            // punctuation case deliberately models touching token boxes.
            int letters = fixedPitch ? native.Length : parts.Sum(p => p.Length), used = 0;
            foreach (string part in parts)
            {
                int left = ink.Left + ink.Width * used / letters;
                used += part.Length;
                int right = ink.Left + ink.Width * used / letters;
                row.Words.Add(new TextWordRegion { Text = part, Bounds = Rectangle.FromLTRB(left, ink.Top, right, ink.Bottom) });
                if (fixedPitch) used++;
            }
            var read = new TextRecognitionResult { Available = true, RawText = native, RecoveryRawText = recovery, Text = native };
            read.Lines.Add(row);
            if (repeated)
            {
                ink.Offset(0, 48);
                var copy = new TextLineRegion { Text = native, Bounds = ink };
                copy.Words.Add(new TextWordRegion { Text = native, Bounds = ink });
                read.Lines.Add(copy);
                read.Text = read.RawText = native + Environment.NewLine + native;
            }
            if (protect) read.ProtectedGraphics.Add(row.Words[1].Bounds);
            OcrFontProof.FinishWindow(read, page, CancellationToken.None);
            return read;
        }
    }
}
