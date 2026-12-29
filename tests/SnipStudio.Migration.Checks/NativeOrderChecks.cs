using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;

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

        using var sparse = new Bitmap(413, 160);
        using (var g = Graphics.FromImage(sparse))
        {
            g.Clear(Color.White);
            foreach (int x in new[] { 92, 192, 292 }) g.FillRectangle(Brushes.Silver, x, 1, 1, 25);
        }
        TextLineRegion[] entries =
        [
            Item("Route", 8, 8), Item("Name", 100, 8), Item("Status", 200, 8), Item("Load", 300, 8),
            Item("North", 8, 38), Item("Kim", 100, 38), Item("Open", 200, 38), Item("Full", 300, 38),
            Item("North", 8, 68), Item("Kim", 100, 68), Item("Full", 300, 68),
            Item("West", 8, 98), Item("Lee", 100, 98), Item("Open", 200, 98),
            Item("West", 8, 128), Item("Lee", 100, 128), Item("Open", 200, 128), Item("Full", 300, 128)
        ];
        var byColumn = entries.OrderBy(l => l.Bounds.Left).ToArray();
        Verify(sparse, byColumn, entries, "Header-only dividers order sparse details without merging repeated entries");
        using (var session = new EditorSession())
        {
            session.OpenImageBytes(CreateImage(sparse.Width, sparse.Height));
            var baseline = session.GetCaptureBaseline();
            var read = new TextRecognitionResult { Available = true };
            read.Lines.AddRange(byColumn);
            OcrFontProof.OrderNativeControls(read, sparse, CancellationToken.None);
            var snapshot = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, read);
            Check(session.PrepareRecognizedTable(snapshot)?.TabSeparatedText ==
                "Route\tName\tStatus\tLoad\r\nNorth\tKim\tOpen\tFull\r\nNorth\tKim\t\tFull\r\nWest\tLee\tOpen\t\r\nWest\tLee\tOpen\tFull",
                "Copy as table retains both interior and trailing blanks in a sparse details list");
        }
        sparse.SetPixel(192, 12, Color.White);
        Verify(sparse, byColumn, byColumn, "Incomplete heading rules cannot prove independent columns are a table");
        sparse.SetPixel(192, 12, Color.Silver);
        using (var g = Graphics.FromImage(sparse)) g.FillRectangle(Brushes.LightBlue, 5, 62, 395, 18);
        var highlighted = new TextRecognitionResult { Available = true };
        highlighted.Lines.AddRange(byColumn);
        OcrFontProof.OrderNativeControls(highlighted, sparse, CancellationToken.None);
        Check(highlighted.Lines.SequenceEqual(entries) &&
            entries[8].RecognitionClipBounds == RectangleF.FromLTRB(0, 63, 92, 79) &&
            entries[10].RecognitionClipBounds.Left == 293 &&
            entries[4].RecognitionClipBounds.Bottom == 62 && entries[11].RecognitionClipBounds.Top == 80 &&
            entries.All(l => l.RecognitionClipBounds.IsEmpty || l.RecognitionClipBounds.Contains(l.Bounds)),
            "Selection bands limit replacement padding and its color sample without crossing blank fields or clipping ink");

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

        using var pairs = new Bitmap(454, 257);
        using (var g = Graphics.FromImage(pairs))
        {
            g.Clear(Color.WhiteSmoke);
            g.DrawRectangle(Pens.Gray, 87, 34, 355, 22);
            foreach (int y in new[] { 65, 96 })
            {
                g.DrawRectangle(Pens.Gray, 87, y, 137, 22);
                g.DrawRectangle(Pens.Gray, 313, y, 129, 22);
            }
            g.DrawRectangle(Pens.Gray, 87, 127, 355, 69);
        }
        TextLineRegion[] editor =
        [
            Item("Ticket", 9, 8), Item("Active", 373, 8),
            Item("Site", 9, 39), Item("North", 92, 39),
            Item("Floor", 9, 70), Item("First", 92, 70), Item("Room", 235, 70), Item("Lobby", 318, 70),
            Item("Owner", 9, 101), Item("Pat", 92, 101), Item("Shift", 235, 101), Item("Morning", 318, 101),
            Item("Notes", 9, 132), Item("Visit", 92, 132), Item("again", 92, 149),
            Item("Back", 23, 227), Item("Send", 331, 227)
        ];
        var splitPanel = editor[..13].OrderBy(l => l.Bounds.Left).Concat(editor[13..]).ToArray();
        Verify(pairs, splitPanel, editor, "Wide and paired framed inputs read across while multiline notes retain order");
        (splitPanel[13], splitPanel[14]) = (splitPanel[14], splitPanel[13]);
        Verify(pairs, splitPanel, splitPanel, "Ambiguous paragraph order stops the form rewrite");

        // A selected status icon and its unselected peer can use completely
        // different colors. Require both silhouettes, even with a clipped ID.
        using var details = new Bitmap(320, 160);
        TextLineRegion[] values =
        [
            Item("State", 8, 8), Item("Ticket", 115, 8), Item("Desk", 216, 8),
            Item("Pending", 27, 39), Item("034", 115, 39), Item("South", 216, 39),
            Item("Review", 27, 69), Item("047", 115, 69), Item("North", 216, 69),
            Item("Pending", 27, 99), Item("049", 115, 99), Item("South", 216, 99),
            Item("Review", 27, 129), Item("055", 115, 129), Item("East", 216, 129)
        ];
        values[7].RecognitionClipBounds = new RectangleF(110, 67, 55, 15);
        var symbol = Item("q", 6, 37);
        symbol.Bounds = symbol.Words[0].Bounds = new RectangleF(6, 37, 16, 16);
        var provider = values.Append(symbol).OrderBy(l => l.Bounds.Left).ToArray();
        using (var g = Graphics.FromImage(details)) g.Clear(Color.White);
        foreach (int top in new[] { 37, 97 })
        for (int y = 0; y < 16; y++)
        for (int x = 0; x < 16; x++)
            if (Math.Pow(x - 7.5, 2) + Math.Pow(y - 7.5, 2) <= 64)
                details.SetPixel(6 + x, top + y, top == 37 ? Color.RoyalBlue : Color.Crimson);
        details.SetPixel(14, 104, Color.White);
        Verify(details, provider, provider, "A hollow peer cannot justify discarding a single letter");
        details.SetPixel(14, 104, Color.Crimson);
        var list = new TextRecognitionResult { Available = true, RawText = "native" };
        list.Lines.AddRange(provider);
        OcrFontProof.OrderNativeControls(list, details, CancellationToken.None);
        Check(list.Lines.SequenceEqual(values) && list.RawText == "native" &&
            list.Text == string.Join(Environment.NewLine, values.Select(l => l.Text)) &&
            list.ProtectedGraphics.SequenceEqual(new[] { symbol.Bounds }) &&
            values[3].ExcludedGraphicBounds == symbol.Bounds && !values[7].RecognitionClipBounds.IsEmpty,
            "Details view separates a tinted status icon while preserving cell order and protection");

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
