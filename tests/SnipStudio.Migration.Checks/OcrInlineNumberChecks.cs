using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckInlineNumbers()
    {
        using var image = new Bitmap(120, 45);
        var version = new RectangleF(60, 6, 28, 10);
        var suffix = new RectangleF(60, 26, 15, 9);
        TextRecognitionResult Sample(string number, string prefix = "5:01")
        {
            var first = InterruptedLine("Build " + number, new RectangleF(5, 6, 83, 10),
                ("Build", new RectangleF(5, 6, 44, 10)), (number, version));
            var second = InterruptedLine(prefix + " 9M", new RectangleF(5, 26, 70, 9),
                (prefix, new RectangleF(5, 26, 44, 9)), ("9M", suffix));
            string text = first.Text + Environment.NewLine + second.Text;
            var result = new TextRecognitionResult { Available = true, Text = text, RawText = text };
            result.Lines.Add(first);
            result.Lines.Add(second);
            return result;
        }

        void Draw(bool dot, bool stem, bool inverted)
        {
            using var g = Graphics.FromImage(image);
            g.Clear(inverted ? Color.Black : Color.White);
            Brush ink = inverted ? Brushes.White : Brushes.Gray;
            foreach (int x in new[] { 60, 71, 82 }) g.FillRectangle(ink, x, 6, 6, 10);
            if (dot) g.FillRectangle(ink, 68, 14, 1, 2);
            g.FillRectangle(ink, 79, 14, 2, 2);
            g.FillRectangle(ink, 60, 26, 6, 1);
            g.FillRectangle(ink, 60, 31, 6, 1);
            g.FillRectangle(ink, 60, 26, 1, stem ? 9 : 6);
            g.FillRectangle(ink, 65, 26, 1, stem ? 6 : 9);
            g.FillRectangle(ink, 68, 26, 7, 9);
        }

        int Apply(TextRecognitionResult result) =>
            OcrInlineNumberRecovery.Recover(result, image, CancellationToken.None);
        foreach (bool inverted in new[] { false, true })
        {
            Draw(true, true, inverted);
            foreach (string value in new[] { "07.6", "0.76" })
            {
                var result = Sample(value);
                string raw = result.RawText;
                Check(Apply(result) == 2 && result.Text == "Build 0.7.6" + Environment.NewLine + "5:01 PM" &&
                    result.Lines[0].Words[1].Text == "0.7.6" && result.Lines[1].Words[1].Text == "PM" &&
                    result.Lines[0].Words[1].Bounds == version && result.RawText == raw && Apply(result) == 0,
                    "Restore both inline marks only with image evidence, preserving raw OCR and selection bounds");
            }
        }
        Draw(false, false, false);
        var original = Sample("07.6");
        Check(Apply(original) == 0 && original.Text == original.RawText, "Keep genuine 9 and single decimal point");
        Draw(true, true, false);
        var protectedSample = Sample("07.6", "Part");
        protectedSample.ProtectedGraphics.Add(version);
        Check(Apply(protectedSample) == 0, "Ignore protected graphics and non-clock suffixes");
        image.SetPixel(68, 14, Color.Transparent);
        Check(Apply(Sample("07.6", "17:78")) == 0, "Reject invisible separators and malformed clock readings");
    }
}
