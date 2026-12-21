using System.Drawing;
using System.Threading;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckOcrFieldLayout()
    {
        using var source = new Bitmap(500, 100);
        using (var g = Graphics.FromImage(source)) g.Clear(Color.White);
        var first = Field("From:", "0005", 10, 10);
        var second = Field("Agent:", "A-17", 240, 10);
        var result = new SnipStudio.TextRecognitionResult { Available = true, RawText = "unaltered" };
        result.Lines.AddRange([first, second]);
        var identity = first.Words[1];
        Check(OcrFieldLayout.Separate(result, source, default) == 2 &&
            result.Text == "From:\r\n0005\r\nAgent:\r\nA-17" && result.RawText == "unaltered" &&
            ReferenceEquals(result.Lines[1].Words[0], identity) && result.Lines[1].Bounds.X == 90,
            "Two aligned fields split only at their empty gutters, preserving original word geometry and leading zeroes");
        Check(OcrFieldLayout.Separate(result, source, default) == 0 && result.Lines.Count == 4,
            "Repeat field separation is idempotent");
        result.Lines.Clear();
        result.Lines.Add(first);
        Check(OcrFieldLayout.Separate(result, source, default) == 0, "A single colon in prose is insufficient");
        result.Lines.Add(Field("Other:", "A-17", 10, 40));
        result.IsCodeLayout = true;
        Check(OcrFieldLayout.Separate(result, source, default) == 0, "Code layout preserves spaces after colons");
        result.IsCodeLayout = false;
        result.ProtectedGraphics.Add(new RectangleF(61, 10, 8, 12));
        Check(OcrFieldLayout.Separate(result, source, default) == 0, "A protected symbol blocks field splitting");
        result.ProtectedGraphics.Clear();
        source.SetPixel(65, 14, Color.Black);
        Check(OcrFieldLayout.Separate(result, source, default) == 0, "Do not split over a missed glyph");
        source.SetPixel(65, 14, Color.White);
        bool canceled = false;
        try { OcrFieldLayout.Separate(result, source, new CancellationToken(true)); }
        catch (System.OperationCanceledException) { canceled = true; }
        Check(canceled && result.Lines.Count == 2, "Canceled layout leaves all original lines intact");
        Check(OcrFieldLayout.Separate(result, source, default) == 2 &&
            result.Lines[3].Text == "A-17", "Aligned label/value columns preserve row order");

        static SnipStudio.TextLineRegion Field(string label, string value, int x, int y)
        {
            var field = new SnipStudio.TextLineRegion { Text = label + "    " + value,
                Bounds = new RectangleF(x, y, 117, 14) };
            field.Words.Add(new SnipStudio.TextWordRegion { Text = label, Bounds = new RectangleF(x, y, 39, 14) });
            field.Words.Add(new SnipStudio.TextWordRegion { Text = value, Bounds = new RectangleF(x + 80, y, 37, 14) });
            return field;
        }
    }
}
