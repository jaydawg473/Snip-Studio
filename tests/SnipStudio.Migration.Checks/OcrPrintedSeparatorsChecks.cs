using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrPrintedSeparators()
    {
        using var image = new Bitmap(450, 250);
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.FloralWhite);
            g.FillRectangle(Brushes.Gray, 32, 50, 360, 2);
            g.FillRectangle(Brushes.Black, 32, 22, 60, 12);
            g.FillRectangle(Brushes.Black, 109, 22, 114, 12);
            g.FillRectangle(Brushes.Black, 150, 100, 45, 12);
            g.FillRectangle(Brushes.Black, 212, 100, 30, 12);
            for (int y = 0; y < 12; y++)
            {
                g.FillRectangle(Brushes.Black, 98 + (11 - y) / 3, 22 + y, 2, 1);
                g.FillRectangle(Brushes.Black, 201 + (11 - y) / 3, 100 + y, 2, 1);
            }
        }
        var title = Row("Run 1 line", 32, 22, 191);
        title.Words.Clear();
        title.Words.AddRange([Word("Run", 32, 22, 60), Word("1", 98, 22, 5), Word("line", 109, 22, 114)]);
        var first = Row("Station", 32, 72, 60);
        var second = Row("Batch", 32, 100, 54);
        var third = Row("Rack", 32, 128, 50);
        var station = Row("007", 150, 72, 32);
        var batch = Row("A9-03/Z4", 150, 100, 92);
        var rack = Row("2", 150, 128, 12);
        var serial = Row("AX-00974", 180, 215, 78);
        serial.Bounds = serial.Words[0].Bounds = new RectangleF(180, 215, 78, 10);
        var result = new TextRecognitionResult { Available = true, RecoveryRawText = "A9-03 / Z4" };
        TextLineRegion[] columns = [title, first, second, third, station, batch, rack, serial];
        result.Lines.AddRange(columns);
        OcrFontProof.RecoverPrintedSeparators(result, image, CancellationToken.None);
        Check(result.Lines.SequenceEqual(columns) && title.Text == "Run 1 line" && batch.Text == "A9-03/Z4",
            "Column order and digits survive without an independent printed stripe band");
        using (var g = Graphics.FromImage(image))
            for (int x = 82; x < 351; x += 7) g.FillRectangle(Brushes.Black, x, 174, 3, 32);
        OcrFontProof.RecoverPrintedSeparators(result, image, CancellationToken.None);
        Check(result.Lines.SequenceEqual([title, first, station, second, batch, third, rack, serial]) &&
            title.Words[1].Text == "/" && batch.Words.Count == 3 && batch.Words[1].Bounds.X == 201 &&
            result.Text == string.Join(Environment.NewLine, "Run / line", "Station", "007", "Batch", "A9-03 / Z4", "Rack", "2", "AX-00974"),
            "The physical tag keeps correct row pairs, slash positions, leading zeroes and separate words");
        using (var g = Graphics.FromImage(image))
        {
            g.FillRectangle(Brushes.FloralWhite, 98, 22, 5, 12);
            g.FillRectangle(Brushes.Black, 99, 22, 2, 12);
            g.FillRectangle(Brushes.Black, 195, 100, 5, 12);
        }
        title.Text = "Run 1 line";
        title.Words[1].Text = "1";
        batch.Text = "A9-03/Z4";
        batch.Words.Clear();
        batch.Words.Add(Word(batch.Text, 150, 100, 92));
        OcrFontProof.RecoverPrintedSeparators(result, image, CancellationToken.None);
        Check(title.Text == "Run 1 line" && batch.Text == "A9-03/Z4" && batch.Words.Count == 1,
            "A vertical stem stays numeric, and a slash without two word gaps remains joined");

        static TextWordRegion Word(string value, int x, int y, int width) =>
            new() { Text = value, Bounds = new RectangleF(x, y, width, 12) };
        static TextLineRegion Row(string value, int x, int y, int width)
        {
            var word = Word(value, x, y, width);
            var row = new TextLineRegion { Text = value, Bounds = word.Bounds };
            row.Words.Add(word);
            return row;
        }
    }
}
