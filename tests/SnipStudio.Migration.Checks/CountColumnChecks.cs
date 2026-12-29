using System.Drawing;
using System.Drawing.Text;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckCountColumn()
    {
        string[] values = ["Qty", "0", "12", "3", "", "5", "1", "8", "0", "9"];
        using var image = new Bitmap(318, 240);
        using var font = new Font("Tahoma", 12, GraphicsUnit.Pixel);
        using var format = StringFormat.GenericTypographic;
        var read = new TextRecognitionResult { Available = true, Language = "en-US", RawText = "original" };
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            for (int row = 0; row < values.Length; row++)
            {
                int top = row * 24 + 5;
                void DrawCell(string text, int x, bool present)
                {
                    g.DrawString(text, font, Brushes.Black, x, top, format);
                    if (!present) return;
                    var box = new RectangleF(x, top + 2, g.MeasureString(text, font, 400, format).Width, 11);
                    var line = new TextLineRegion { Text = text, Bounds = box };
                    line.Words.Add(new TextWordRegion { Text = text, Bounds = box });
                    read.Lines.Add(line);
                }
                DrawCell(row == 0 ? "Lane" : $"Lane {row}", 14, true);
                DrawCell(values[row], 128, row is 0 or 2 or 3 or 6);
                DrawCell(row == 0 ? "Status" : "Open", 208, true);
            }
        }
        read.ProtectedGraphics.Add(new Rectangle(126, 7*24 + 3, 20, 18));
        image.SetPixel(130, 9*24 + 11, Color.Red);
        OcrFontProof.RecoverCounts(read, image, CancellationToken.None);
        EditorSession.OrderDenseTableRows(read);
        var column = read.Lines.Where(l => l.Bounds.Left > 100 && l.Bounds.Left < 180).ToList();
        Check(column.Select(l => l.Text).SequenceEqual(["Qty", "0", "12", "3", "5", "1", "0"]) &&
            column.All(l => l.Text == l.Words.Single().Text && l.Bounds == l.Words[0].Bounds) &&
            read.RawText == "original",
            "Two neighbors and matching printed digits recover isolated counts without filling blank, protected or altered cells. " +
            "Observed " + string.Join(",", column.Select(l => l.Text)));
        OcrFontProof.RecoverCounts(read, image, CancellationToken.None);
        Check(read.Lines.Count == 27 && read.Text.Split(Environment.NewLine).Length == 27,
            "A repeated count recovery cannot create duplicates");
        read.Lines.Insert(0, new TextLineRegion { Text = "Lanes", Bounds = new RectangleF(8, 0, 47, 5) });
        int removed = read.Lines.IndexOf(column[^1]);
        read.Lines.RemoveAt(removed);
        OcrFontProof.RecoverCounts(read, image, CancellationToken.None);
        Check(read.Lines[removed].Text == "0" && read.Lines[removed + 1].Text == "Open",
            "Recovered counts stay beside their row labels when a title prevents a full table reorder");
    }
}
