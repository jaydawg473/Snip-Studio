using System.Drawing;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckOcrCodeGlyphs()
    {
        foreach (bool dark in new[] { false, true })
        {
            using var image = new Bitmap(180, 95);
            Color paper = dark ? Color.Black : Color.White;
            Color ink = dark ? Color.White : Color.Black;
            using (var graphics = Graphics.FromImage(image)) graphics.Clear(paper);
            var result = new SnipStudio.TextRecognitionResult { Available = true, RawText = "raw" };
            result.Lines.Add(new() { Text = "while (ready) {", Bounds = new(10, 8, 120, 13) });
            result.Lines.Add(new() { Text = "send();", Bounds = new(30, 34, 50, 13) });
            Check(OcrCodeGlyphs.Recover(result, image, default) == 0, "Never infer unseen source delimiters");
            for (int row = 0; row < 13; row++)
            {
                image.SetPixel(14, 60 + row, ink);
                if (row is 0 or 12)
                {
                    image.SetPixel(12, 60 + row, ink);
                    image.SetPixel(13, 60 + row, ink);
                }
            }
            Check(OcrCodeGlyphs.Recover(result, image, default) == 0, "A square bracket is not a curly brace");
            image.SetPixel(15, 66, ink);
            image.SetPixel(16, 66, ink);
            result.ProtectedGraphics.Add(new(10, 59, 10, 16));
            Check(OcrCodeGlyphs.Recover(result, image, default) == 0, "Protect UI icons at code indentation");
            result.ProtectedGraphics.Clear();
            Check(OcrCodeGlyphs.Recover(result, image, default) == 1 &&
                result.Lines.Count == 3 && result.Lines[2].Text == "}" &&
                result.Lines[2].Words.Single().Bounds == new RectangleF(12, 60, 5, 13) &&
                result.RawText == "raw" && result.Text.EndsWith(Environment.NewLine + "}") &&
                OcrCodeGlyphs.Recover(result, image, default) == 0,
                "Restore a pixel-backed brace exactly once with original bounds in either polarity");
        }
    }
}
