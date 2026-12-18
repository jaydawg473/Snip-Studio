using System.Drawing.Text;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckOcrPunctuationRecovery()
    {
        const string recognized = "shipment\tinventory  accepted \"Supply\"  0007";
        const string literal = "shipment\tinventory  accepted \u201cSupply\u201d  0007";
        using Font font = new("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using Bitmap source = RenderPunctuationFixture(
            ["shipment", "inventory", "accepted", "\u201cSupply\u201d", "0007"],
            font, TextRenderingHint.AntiAliasGridFit, out RectangleF[] bounds);
        TextRecognitionResult read = PunctuationFixtureRead(recognized,
            ["shipment", "inventory", "accepted", "\"Supply\"", "0007"], bounds);
        Check(OcrPunctuationRecovery.Recover(read, source, CancellationToken.None) > 0,
            "Native-scale punctuation recovery uses the independent line anchors");
        Check(read.Text == literal && read.Lines[0].Text == literal && read.Lines[0].Words[3].Text == "\u201cSupply\u201d",
            "Punctuation recovery preserves literal case, tabs, double spaces and a leading-zero field");
        Check(read.RawText == recognized && read.RecoveryRawText == "unchanged provider diagnostic" &&
            read.Lines[0].Words.Select(word => word.Bounds).SequenceEqual(bounds),
            "Punctuation recovery preserves provider evidence and the source word geometry");

        using Bitmap straight = RenderPunctuationFixture(
            ["shipment", "inventory", "accepted", "\"Supply\"", "0007"],
            font, TextRenderingHint.AntiAliasGridFit, out RectangleF[] straightBounds);
        TextRecognitionResult straightRead = PunctuationFixtureRead(recognized,
            ["shipment", "inventory", "accepted", "\"Supply\"", "0007"], straightBounds);
        Check(OcrPunctuationRecovery.Recover(straightRead, straight, CancellationToken.None) == 0 && straightRead.Text == recognized,
            "Independently rendered straight quotes stay straight");

        TextRecognitionResult interrupted = PunctuationFixtureRead(recognized,
            ["shipment", "inventory", "accepted", "\"Supply\"", "0007"], bounds);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            OcrPunctuationRecovery.Recover(interrupted, source, canceled.Token);
            Check(false, "Punctuation recovery must honor cancellation");
        }
        catch (OperationCanceledException)
        {
            Check(interrupted.Text == recognized && interrupted.Lines[0].Words[3].Text == "\"Supply\"",
                "Canceled punctuation recovery leaves the recognition result unchanged");
        }

        Rectangle aperture = new(0, 0, 3, 3);
        double[] opening = [.8, 0, 0, .4, .5, 0, 0, .9, .45];
        double[] closing = [0, .9, .45, .4, .5, 0, .8, 0, 0];
        double[] vertical = [0, .9, 0, 0, .9, 0, 0, .9, 0];
        double[] uncertain = [0, .9, 0, 0, .9, 0, 0, .50, 0];
        Check(OcrPunctuationRecovery.ClassifySmallQuote(opening, 3, 3, aperture, true) == '\u201c' &&
            OcrPunctuationRecovery.ClassifySmallQuote(closing, 3, 3, aperture, true) == '\u201d',
            "Small quote orientation comes from the individual stroke shape");
        Check(OcrPunctuationRecovery.ClassifySmallQuote(closing, 3, 3, aperture, false) == '\u2019' &&
            OcrPunctuationRecovery.ClassifySmallQuote(vertical, 3, 3, aperture, false) == '\u0027' &&
            OcrPunctuationRecovery.ClassifySmallQuote(uncertain, 3, 3, aperture, false) == '\0',
            "Small apostrophes preserve straight strokes and abstain on uncertain shapes");
        double[] sloped = [0, 0, .65, .31, 0, 0, .05, .65, .10, 0, 0, .21, .59, 0, 0, 0, 0, 0, 0, 0];
        var interior = new Rectangle(1, 0, 3, 3);
        Check(OcrPunctuationRecovery.LeansLeft(sloped, 5, 4, interior), "A repeated leaning raised stroke has measurable tilt");
        sloped[11] = 0;
        sloped[13] = .31;
        Check(!OcrPunctuationRecovery.LeansLeft(sloped, 5, 4, interior), "A vertical stroke is not evidence for smart punctuation");
    }

    private static Bitmap RenderPunctuationFixture(string[] words, Font font, TextRenderingHint hint, out RectangleF[] bounds)
    {
        var image = new Bitmap(600, 50);
        using (Graphics graphics = Graphics.FromImage(image))
        using (StringFormat format = StringFormat.GenericTypographic)
        {
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = hint;
            for (int index = 0; index < words.Length; index++)
                graphics.DrawString(words[index], font, Brushes.Black, new PointF(12 + 112 * index, 10), format);
        }
        bounds = new RectangleF[words.Length];
        for (int index = 0; index < words.Length; index++)
        {
            int start = 112 * index;
            var ink = Rectangle.Empty;
            for (int y = 1; y < image.Height - 1; y++)
                for (int x = start; x < start + 112; x++)
                    if (image.GetPixel(x, y).G < 205)
                    {
                        var pixel = new Rectangle(x, y, 1, 1);
                        ink = ink.IsEmpty ? pixel : Rectangle.Union(ink, pixel);
                    }
            bounds[index] = ink;
        }
        return image;
    }

    private static TextRecognitionResult PunctuationFixtureRead(string text, string[] words, RectangleF[] bounds)
    {
        var result = new TextRecognitionResult
        {
            Available = true,
            Language = "en-US",
            RawText = text,
            RecoveryRawText = "unchanged provider diagnostic",
            Text = text
        };
        var line = new TextLineRegion { Text = text, Bounds = bounds.Aggregate(RectangleF.Union) };
        for (int index = 0; index < words.Length; index++)
            line.Words.Add(new TextWordRegion { Text = words[index], Bounds = bounds[index] });
        result.Lines.Add(line);
        return result;
    }
}
