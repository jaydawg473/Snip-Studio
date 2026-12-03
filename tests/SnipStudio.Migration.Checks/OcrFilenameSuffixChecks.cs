using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckVerifiedDllSuffixes()
    {
        var size = new Size(100, 88);
        byte[] gray = new byte[size.Width * size.Height];
        Array.Fill(gray, (byte)255);
        DrawExtension(5, 9, 9);
        DrawExtension(23, 29, 9);
        DrawExtension(36, 49, 7);
        DrawExtension(42, 69, 9);

        TextLineRegion reference = MakeLine("Known.dll", 5, 9);
        TextLineRegion recovered = MakeLine("0123_Keep8.dII", 23, 29);
        TextLineRegion uppercase = MakeLine("Literal.dII", 36, 49);
        TextLineRegion protectedLine = MakeLine("Graphic.dII", 42, 69);
        var primary = new TextRecognitionResult { Available = true, RawText = "Original Windows OCR" };
        primary.Lines.AddRange([recovered, uppercase]);
        Check(OfflineOcrEngine.RecoverVerifiedDllSuffixes(primary, size, gray, CancellationToken.None) == 0 &&
            recovered.Text == "0123_Keep8.dII", "A similar-looking filename is not changed without a source glyph reference");

        primary.Lines.Insert(0, reference);
        primary.Lines.Add(protectedLine);
        primary.ProtectedGraphics.Add(protectedLine.Bounds);
        Check(OfflineOcrEngine.RecoverVerifiedDllSuffixes(primary, size, gray, CancellationToken.None) == 1 &&
            recovered.Text == "0123_Keep8.dll" && recovered.Words[0].Text == recovered.Text &&
            uppercase.Text == "Literal.dII" && protectedLine.Text == "Graphic.dII" &&
            primary.Lines.SequenceEqual(new[] { reference, recovered, uppercase, protectedLine }) &&
            primary.RawText == "Original Windows OCR" && primary.RecoveryPasses == 1,
            "An identical suffix raster corrects one word while preserving identifiers, protected pixels, literal uppercase glyphs, and source order");
        Check(OfflineOcrEngine.RecoverVerifiedDllSuffixes(primary, size, gray, CancellationToken.None) == 0 &&
            primary.Text == string.Join(Environment.NewLine, primary.Lines.Select(line => line.Text)),
            "Repeating suffix validation is idempotent and keeps copied text consistent with selectable OCR words");

        void DrawExtension(int left, int top, int terminalHeight)
        {
            for (int row = 0; row < 9; row++)
            {
                if (row >= 7) Pixel(6, row);
                if (row >= 3) Pixel(10, row);
                if (row is 3 or 8)
                {
                    Pixel(11, row);
                    Pixel(12, row);
                }
                Pixel(13, row);
                if (row >= 9 - terminalHeight)
                {
                    Pixel(17, row);
                    Pixel(20, row);
                }
            }

            void Pixel(int x, int y) => gray[(top + y) * size.Width + left + x] = 39;
        }

        static TextLineRegion MakeLine(string text, int x, int y)
        {
            var bounds = new RectangleF(x, y, 23, 10);
            var line = new TextLineRegion { Text = text, Bounds = bounds };
            line.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
            return line;
        }
    }
}
