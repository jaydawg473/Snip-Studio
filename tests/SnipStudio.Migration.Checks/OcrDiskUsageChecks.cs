using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckDiskUsageTable()
    {
        CheckDiskUsagePixels();
        CheckDesktopTextRuns();
        using var session = new EditorSession();
        session.OpenImageBytes(CreateImage(1024, 300));
        var baseline = session.GetCaptureBaseline();
        const string tail = @"a701-00be12345678}{11111111-f1e2-4567-b89...";
        var rows = new (string Name, string Physical, string Logical, string Changed)[]
        {
            (@"D:\System Volume Information\{001234ab-1234-4321-" + tail, "34.81 GiB", "34.81 GiB", "12/17/2026 9:37 AM"),
            (@"D:\hiberfil.sys", "24.61 GiB", "24.61 GiB", "12/15/2026 9:40 AM"),
            (@"D:\System Volume Information\{001234ac-1234-4321-" + tail, "24.33 GiB", "24.33 GiB", "12/17/2026 5:40 PM"),
            (@"D:\System Volume Information\{001234ad-1234-4321-" + tail, "22.94 GiB", "22.94 GiB", "12/17/2026 1:39 PM"),
            (@"D:\System Volume Information\{001234ae-1234-4321-" + tail, "18.63 GiB", "18.63 GiB", "12/18/2026 10:49 ..."),
            (@"D:\pagefile.sys", "16.00 GiB", "16.00 GiB", "12/15/2026 9:41 AM"),
            (@"D:\System Volume Information\{001234af-1234-4321-" + tail, "11.37 GiB", "11.37 GiB", "12/17/2026 1:36 AM"),
            (@"D:\ProgramData\Example\Search\Index.db", "10.70 GiB", "10.70 GiB", "12/18/2026 10:48 ..."),
            (@"D:\Users\Sample\AppData\Local\Packages\Example_001\Lo...", "9.14 GiB", "9.16 GiB", "9/8/2026 9:20 AM"),
            (@"D:\Users\Sample\Downloads\Build_001_English_x64_v2.iso", "7.89 GiB", "7.89 GiB", "8/7/2026 7:14 AM"),
            (@"D:\System Volume Information\{001234b0-1234-4321-" + tail, "7.71 GiB", "7.71 GiB", "12/17/2026 5:37 AM")
        };

        // Start with recognized regions in column order, as returned by a multi-column pass.
        // This isolates copy/layout from recognition and makes a fallback to source.Text visible.
        var result = new TextRecognitionResult { Available = true };
        void Add(string text, int x, int y, int width)
        {
            var bounds = new RectangleF(x, y, width, 11);
            result.Lines.Add(InterruptedLine(text, bounds, (text, bounds)));
        }
        Add("Name", 8, 10, 32);
        Add("Largest Files", 28, 32, 68);
        for (int i = 0; i < rows.Length; i++)
        {
            string name = rows[i].Name;
            int y = 54 + i * 22;
            if (name.EndsWith(tail, StringComparison.Ordinal))
            {
                Add(name[..^tail.Length], 51, y, 273);
                Add(tail, 325, y + 1, 250);
            }
            else Add(name, 51, y, 6 * name.Length);
        }
        Add("Physical Size", 598, 10, 68);
        for (int i = 0; i < rows.Length; i++) Add(rows[i].Physical, 616, 54 + i * 22, 50);
        Add("Logical Size", 693, 10, 62);
        for (int i = 0; i < rows.Length; i++) Add(rows[i].Logical, 706, 54 + i * 22, 50);
        Add("Last Change", 765, 10, 68);
        for (int i = 0; i < rows.Length; i++) Add(rows[i].Changed, 768, 54 + i * 22, 108);
        result.Text = string.Join(Environment.NewLine, result.Lines.Select(line => line.Text));
        var source = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, result);
        string tsv = "Name\tPhysical Size\tLogical Size\tLast Change\r\nLargest Files\t\t\t\r\n" +
            string.Join("\r\n", rows.Select(row => $"{row.Name}\t{row.Physical}\t{row.Logical}\t{row.Changed}"));
        Check(session.PrepareRecognizedTable(source) is { RowCount: 13, ColumnCount: 4 } table &&
            table.TabSeparatedText == tsv,
            "Disk usage table preserves 11 files, adjacent GUID fragments, clipped values and both size columns");
        Check(session.PrepareRecognizedTextForCopy(source) ==
            "Name Physical Size Logical Size Last Change\r\nLargest Files\r\n" +
            string.Join("\r\n", rows.Select(row => $"{row.Name} {row.Physical} {row.Logical} {row.Changed}")),
            "Copy all text reads complete disk usage rows in order through the final visible timestamp");

        var partial = new TextRecognitionResult { Available = true };
        partial.Lines.AddRange(result.Lines.Where(line => line.Text != "9.16 GiB"));
        partial.Text = string.Join(Environment.NewLine, partial.Lines.Select(line => line.Text));
        var missing = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, partial);
        Check(session.PrepareRecognizedTable(missing)?.TabSeparatedText ==
            tsv.Replace("\t9.16 GiB\t", "\t\t", StringComparison.Ordinal),
            "An unread logical size stays blank without duplicating the physical size or shifting its timestamp");
    }

    private static void CheckDesktopTextRuns()
    {
        using var image = new Bitmap(480,190);
        using var font = new Font("Segoe UI",14,GraphicsUnit.Pixel);
        using var strong = new Font("Segoe UI",15,FontStyle.Bold,GraphicsUnit.Pixel);
        var result = new TextRecognitionResult { Available = true };
        var rows = new (string Original, string Provider, Font Face)[]
        {
            ("Export_0014-A (draft).pdf", "(draft).pdf", strong),
            ("System.IO.FileSystem.dll", "System.lO.FileSystem.dll", font),
            ("Check totals & tax", "Check totals tax", font),
            ("2 Error(s)", "2 Error(s)", font),
            ("Store.IO.Streams.dll", "Store.lO.Streams.dll", font)
        };
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            for (int i=0;i<rows.Length;i++)
            {
                var row=rows[i];
                int top=12+32*i;
                var ink = Color.FromArgb(30,40,60);
                if (i == rows.Length-1)
                {
                    using var dark = new SolidBrush(Color.FromArgb(32,32,32));
                    g.FillRectangle(dark,0,top-5,480,30);
                    // A file icon forces the tighter scan. The smaller size
                    // label sits above the baseline of the file's descenders.
                    g.FillRectangle(Brushes.Gray,9,top,12,18);
                    using var small = new Font("Segoe UI",12,GraphicsUnit.Pixel);
                    TextRenderer.DrawText(g,"6 KB",small,new Point(350,top),Color.White,flags);
                    var size = new RectangleF(350,top+2,25,9);
                    result.Lines.Add(InterruptedLine("6 KB",size,("6 KB",size)));
                    TextRenderer.DrawText(g,row.Original,row.Face,new Point(30,top),
                        Color.FromArgb(238,238,238),flags);
                }
                else TextRenderer.DrawText(g,row.Original,row.Face,new Point(30,top),ink,Color.White,flags);
                int end=30+TextRenderer.MeasureText(g,row.Original,row.Face,Size.Empty,flags).Width;
                int start=i==0 ? 145 : 30;
                RectangleF bounds = new(start,top+3,end-start,15);
                result.Lines.Add(InterruptedLine(row.Provider,bounds,(row.Provider,bounds)));
            }
        }
        OcrFontProof.Recover(result,image,CancellationToken.None);
        Check(result.Lines.Count == rows.Length+1 && result.Lines[^2].Text == "6 KB" &&
            result.Lines.Where(l=>l.Text != "6 KB").Select(l=>l.Text).SequenceEqual(rows.Select(r=>r.Original)),
            "Re-read missing attachment prefixes, ambiguous file letters and punctuation without dropping a leading count");
        Check(result.Lines[0].Bounds.Left < 35 && result.Lines[0].Words.First().Text == "Export_0014-A",
            "Recovered attachment text and selection extend back to the beginning of the filename");
        var protectedRun = result.Lines[2];
        protectedRun.Text = rows[2].Provider;
        result.ProtectedGraphics.Add(protectedRun.Bounds);
        OcrFontProof.Recover(result,image,CancellationToken.None);
        Check(result.Lines[2] == protectedRun && protectedRun.Text == rows[2].Provider,
            "The run reader leaves protected text areas untouched");
    }

    private static void CheckDiskUsagePixels()
    {
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
            TextFormatFlags.SingleLine;
        using var image = new Bitmap(944, 144);
        using var font = new Font("Segoe UI", 12, GraphicsUnit.Pixel);
        var result = new TextRecognitionResult { Available = true };
        string[] paths =
        {
            @"E:\Samples\Volume\{bf61a772-8a16-4611-b401-8d8f418055f1}{782a938e-1c62-4b...",
            @"E:\Users\julia\Downloads\Version_22R1_English_x64_v2.iso",
            @"E:\Samples\Volume\{aa14bc00-2298-4571-9011-000000000001}",
            @"E:\Samples\Root\Cache\Volume_012-4.7.db",
            @"E:\Users\june\Cache\Index_0014.7.bak"
        };
        var icon = new Rectangle(8, 12, 14, 14);
        result.ProtectedGraphics.Add(icon);
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.FillRectangle(Brushes.Blue, icon);
            for (int i = 0; i < paths.Length; i++)
            {
                int y = 10 + i * 26;
                bool selected = i == paths.Length - 1;
                Color paper = selected ? Color.Silver : Color.White;
                if (selected) g.FillRectangle(Brushes.Silver, 0, y-4, 920, 24);
                void Draw(string text, int x) => TextRenderer.DrawText(g, text, font, new Point(x,y),
                    Color.Black, paper, flags);
                void Read(string text, int x, int width)
                {
                    RectangleF bounds = new(x, y + 3, width, 10);
                    result.Lines.Add(InterruptedLine(text, bounds, (text,bounds)));
                }
                Draw(paths[i], 32);
                if (!selected) Read(paths[i][..15], 32, 84);
                Draw(selected ? "12.71 GiB" : "12.34 GiB", 600);
                if (!selected) Read("12.34 GiB", 600, 48);
                if (i != 3)
                {
                    Draw("18.24 GiB", 686);
                    Read("18.24 GiB", 686, 48);
                }
                Draw("10/28/2026  1:45 PM", 764);
                Read("10/28/2026 1:45 PM", 764, 106);
            }
        }
        // Reproduce the icon detector marking a size unit as the adjacent date's icon.
        RectangleF unit = new Rectangle(630, 13, 18, 9);
        result.ProtectedGraphics.Add(unit);
        result.Lines[3].ExcludedGraphicBounds = unit;
        OcrFontProof.Recover(result, image, CancellationToken.None);
        Check(result.Lines.Where(l => l.Text.StartsWith(@"E:\", StringComparison.Ordinal))
            .Select(l => l.Text).SequenceEqual(paths), "Reconstruct clipped and omitted paths from GDI text, including a selected row");
        Check(result.Lines.Count(l => l.Text == "12.71 GiB") == 1 &&
            result.Lines.Count(l => l.Text == "18.24 GiB") == 4 && result.Lines.Count == 19,
            "Read independently rendered size cells without filling the one empty cell");
        Check(result.ProtectedGraphics.SequenceEqual(new RectangleF[] { icon }) &&
            result.Lines.All(l => l.ExcludedGraphicBounds.IsEmpty),
            "Release the proven size unit while leaving the actual icon protected");
        Check(result.Lines.Count(l => l.Text == "10/28/2026  1:45 PM") == 5,
            "Preserve double spaces in timestamps and recover the row anchored only by a date");
    }
}
