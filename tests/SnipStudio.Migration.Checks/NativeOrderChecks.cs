using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckNativeOrder()
    {
        using var grid = new Bitmap(350, 138);
        using (var g = Graphics.FromImage(grid))
        {
            g.Clear(Color.White);
            for (int y = 31; y <= 121; y += 30)
                g.FillRectangle(y == 31 ? Brushes.Navy : Brushes.Silver, 4, y, 340, 1);
            foreach (int x in new[] { 95, 222 })
            {
                g.FillRectangle(Brushes.Navy, x, 2, 1, 30);
                g.FillRectangle(Brushes.Silver, x, 32, 1, 90);
            }
        }
        TextLineRegion[] cells =
        [
            Item("Place", 15, 8), Item("Open", 104, 9), Item("Close", 238, 8),
            Item("Hall", 12, 39), Item("Later", 237, 39),
            Item("Lobby", 13, 69), Item("Early", 103, 68),
            Item("Desk", 12, 99), Item("Early", 103, 99), Item("Later", 238, 99)
        ];
        var columnOrder = cells.OrderBy(l => (int)(l.Bounds.Left / 90)).ToArray();
        Verify(grid, columnOrder, cells, "Sparse ruled grid reads across gaps and preserves repeated labels");
        Verify(grid, columnOrder, columnOrder, "Clipped cells keep provider order", clipped: true);
        Verify(grid, columnOrder, columnOrder, "Code columns keep provider order", code: true);
        grid.SetPixel(95, 58, Color.White);
        Verify(grid, columnOrder, columnOrder, "A broken divider cannot prove row order");

        using var panel = new Bitmap(415, 205);
        using (var g = Graphics.FromImage(panel))
        {
            g.Clear(Color.WhiteSmoke);
            foreach (int y in new[] { 38, 73 }) g.DrawRectangle(Pens.SlateGray, 107, y, 290, 22);
            g.DrawRectangle(Pens.Gray, 14, 117, 12, 12);
        }
        TextLineRegion[] fields =
        [
            Item("Rules", 16, 8), Item("Profile", 86, 7), Item("Alerts", 161, 8),
            Item("User", 17, 44), Item("Test", 111, 43),
            Item("Group", 17, 78), Item("Bench", 111, 79),
            Item("Enable", 31, 117), Item("Default", 210, 118),
            Item("Save", 108, 178), Item("Cancel", 209, 177), Item("Help", 304, 178)
        ];
        fields[7].ExcludedGraphicBounds = new RectangleF(14, 117, 13, 13);
        var unordered = fields[..9].OrderBy(l => l.Bounds.Left).Concat(fields[9..]).ToArray();
        Verify(panel, unordered, fields, "Tab strip, aligned inputs, protected choices and actions read by row");
        panel.SetPixel(248, 73, Color.WhiteSmoke);
        Verify(panel, unordered, unordered, "A single framed value cannot prove a form");

        static TextLineRegion Item(string text, int x, int y)
        {
            var item = new TextLineRegion { Text = text, Bounds = new RectangleF(x, y, 42, 11) };
            item.Words.Add(new TextWordRegion { Text = text, Bounds = item.Bounds });
            return item;
        }

        static void Verify(Bitmap source, TextLineRegion[] initial, TextLineRegion[] expected, string name,
            bool clipped = false, bool code = false)
        {
            string raw = string.Join(Environment.NewLine, initial.Select(l => l.Text));
            var result = new TextRecognitionResult { Available = true, Text = raw, RawText = raw, IsCodeLayout = code };
            result.Lines.AddRange(initial);
            result.ProtectedGraphics.AddRange(initial.Select(l => l.ExcludedGraphicBounds).Where(r => !r.IsEmpty));
            if (clipped) initial[0].RecognitionClipBounds = initial[0].Bounds;
            var geometry = initial.Select(l => (l.Bounds, l.Words[0].Bounds, l.ExcludedGraphicBounds)).ToArray();
            OcrFontProof.OrderNativeControls(result, source, CancellationToken.None);
            Check(result.Lines.SequenceEqual(expected) && result.RawText == raw &&
                result.Text == string.Join(Environment.NewLine, expected.Select(l => l.Text)) &&
                initial.Select(l => (l.Bounds, l.Words[0].Bounds, l.ExcludedGraphicBounds)).SequenceEqual(geometry), name);
            initial[0].RecognitionClipBounds = RectangleF.Empty;
        }
    }
}
