using System.Drawing;
using SnipStudio.WinUI.Backend;
using NativeResult = SnipStudio.TextRecognitionResult;
using NativeLine = SnipStudio.TextLineRegion;
using NativeWord = SnipStudio.TextWordRegion;
using AlternateBox = SnipStudio.WinUI.Backend.OfflineOcrEngine.Box;
using AlternateRow = SnipStudio.WinUI.Backend.OfflineOcrEngine.Row;
using AlternateWord = SnipStudio.WinUI.Backend.OfflineOcrEngine.Word;

internal static partial class Program
{
    private static void CheckOfflineOcrRecovery()
    {
        var result = new NativeResult { Available = true, Language = "en-US", RawText = "native raw" };
        result.Lines.Add(Line("heading", new(14, 6, 42, 10)));
        result.Lines.Add(Line("C:", new(12, 21, 10, 9)));
        result.Lines.Add(Line("log", new(130, 21, 13, 9)));
        result.Lines.Add(Line("A001", new(12, 57, 30, 10)));
        result.Lines.Add(Line("@", new(12, 74, 9, 7)));
        result.ProtectedGraphics.Add(new RectangleF(12, 74, 9, 7));
        const string path = @"C:\WINDOWS\Logs\DISM\dism.log";
        var rows = new[]
        {
            Row(path, 20, 136, 2),
            Row("0007_Aa.pdf", 40, 76, 2),
            Row("A007", 56, 35, 2),
            Row("A00I", 56, 35, 2),
            Row("photo", 73, 44, 3),
            Row("invented", 93, 58, 1)
        };
        OfflineOcrEngine.Merge(result, new("dark", new(4, 0, 192, 100), rows), new(200, 100));
        Check(result.Lines.Select(line => line.Text).SequenceEqual(new[] { "heading", path, "0007_Aa.pdf", "A001", "@" }),
            "Offline OCR replaces only verified complete rows and inserts missing rows in their original position");
        Check(result.RawText == "native raw" && result.RecoveryRawText.Contains(path, StringComparison.Ordinal),
            "Alternative recognition preserves both direct source readings without editing characters");
        Check(result.ProtectedGraphics.Single() == new RectangleF(12, 74, 9, 7) &&
            result.Lines[1].RecognitionClipBounds == new RectangleF(4, 0, 192, 100),
            "Offline recognition keeps protected icons and bounds writeback to the original panel");
        CheckRepeatedLeadingZeroRecovery();

        static NativeLine Line(string text, RectangleF bounds)
        {
            var line = new NativeLine { Text = text, Bounds = bounds };
            line.Words.Add(new NativeWord { Text = text, Bounds = bounds });
            return line;
        }

        static AlternateRow Row(string text, int top, int width, int agreement)
        {
            var box = new AlternateBox(11, top, width, 11);
            return new AlternateRow(text, box, [new AlternateWord(text, box)], .98, agreement);
        }
    }

    private static void CheckRepeatedLeadingZeroRecovery()
    {
        const int stride = 88, height = 24;
        Size size = new(stride, height);
        var rowBox = new AlternateBox(2, 5, 82, 12);
        var wordBox = new AlternateBox(26, 6, 36, 10);
        var prefixBox = new AlternateBox(2, 6, 20, 10);
        var suffixBox = new AlternateBox(64, 6, 18, 10);
        byte[] PaintIdentifier(bool dark, bool firstGlyphDiffers, int width = 7)
        {
            byte[] pixels = Enumerable.Repeat(dark ? (byte)18 : (byte)242, stride * height).ToArray();
            for (int position = 0; position < 4; position++)
                for (int y = 0; y < 10; y++)
                    for (int x = 0; x < width; x++)
                    {
                        bool ink = x == 0 || x == width - 1 || y is 0 or 9 || (position == 3 && y == 5);
                        if (position == 0 && firstGlyphDiffers && x == 2 && y == 5) ink = true;
                        if (ink) pixels[(y + 6) * stride + 26 + position * 9 + x] = dark ? (byte)224 : (byte)25;
                    }
            return pixels;
        }

        string Replace(string prior, string candidate, string ending, ReadOnlySpan<byte> pixels)
        {
            var record = new NativeResult { Available = true, Language = "en-US" };
            var native = new NativeLine { Text = $"Code {prior} end", Bounds = rowBox.ToRectangle() };
            native.Words.Add(new NativeWord { Text = "Code", Bounds = prefixBox.ToRectangle() });
            native.Words.Add(new NativeWord { Text = prior, Bounds = wordBox.ToRectangle() });
            native.Words.Add(new NativeWord { Text = "end", Bounds = suffixBox.ToRectangle() });
            record.Lines.Add(native);
            AlternateRow alternative = new($"Code {candidate} {ending}", rowBox,
                [new("Code", prefixBox), new(candidate, wordBox), new(ending, suffixBox)], .99, 3);
            OfflineOcrEngine.Merge(record, new("light", null, [alternative]), size, pixels);
            return record.Lines.Single().Text;
        }

        byte[] exactPositive = PaintIdentifier(dark: false, firstGlyphDiffers: false);
        Check(Replace("0008", "O008", "end", exactPositive) == "Code 0008 end",
            "An exact duplicate source glyph prevents replacing a recognized zero with the letter O");
        Check(Replace("0008", "O008", "end", PaintIdentifier(dark: true, firstGlyphDiffers: false)) == "Code 0008 end",
            "The identical glyph guard also works on light text against a dark background");
        Check(Replace("0008", "O008", "end", PaintIdentifier(dark: false, firstGlyphDiffers: true)) == "Code O008 end",
            "An intentional leading letter with different source pixels still receives the verified fallback result");
        Check(Replace("0008", "O008", "end", PaintIdentifier(dark: false, firstGlyphDiffers: false, width: 5)) == "Code O008 end",
            "Identical small hinted shapes are insufficient to prefer one OCR reading over the other");
        Check(Replace("0008", "O008", "end", ReadOnlySpan<byte>.Empty) == "Code O008 end" &&
            Replace("0008", "O008", "fin", exactPositive) == "Code O008 fin" &&
            Replace("0008", "O009", "end", exactPositive) == "Code O009 end",
            "The glyph guard abstains without source evidence or when other recognized text differs");
    }
}
