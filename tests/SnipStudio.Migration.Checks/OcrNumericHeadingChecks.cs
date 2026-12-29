using System.Drawing;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckNumericHeadings()
    {
        using var session = new EditorSession();
        session.OpenImageBytes(CreateImage(520, 180));
        var baseline = session.GetCaptureBaseline();
        static global::SnipStudio.TextLineRegion Run(string text, int x, int row, int width)
        {
            var bounds = new RectangleF(x, 10 + row * 25, width, 12);
            var line = new global::SnipStudio.TextLineRegion { Text = text, Bounds = bounds };
            line.Words.Add(new global::SnipStudio.TextWordRegion { Text = text, Bounds = bounds });
            return line;
        }
        OcrSnapshot Snapshot(params global::SnipStudio.TextLineRegion[] lines)
        {
            var result = new global::SnipStudio.TextRecognitionResult { Available = true };
            result.Lines.AddRange(lines);
            result.Text = string.Join(Environment.NewLine, lines.Select(line => line.Text));
            return new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, result);
        }

        var labels = new[] { Run("Job", 12, 0, 20), Run("Load", 12, 1, 31), Run("Load", 12, 2, 31),
            Run("Save", 12, 3, 31), Run("Print", 12, 4, 31) };
        var headings = new[] { Run("ID", 132, 0, 15), Run("CPU", 223, 0, 25) };
        var values = new[] { Run("0093", 169, 1, 30), Run("258", 177, 2, 22), Run("1,034", 163, 4, 35),
            Run("1.0%", 272, 1, 33), Run("0.0%", 273, 2, 32), Run("15.0%", 266, 3, 39), Run("2.5%", 272, 4, 33) };
        var data = Snapshot([.. labels, .. headings, .. values]);
        var files = Snapshot([.. labels, Run("Size",132,0,24), Run("20 KB",177,1,33),
            Run("1 MiB",178,3,32), Run("1,024 KB",164,4,46)]);
        Check(session.PrepareRecognizedTable(files)?.TabSeparatedText ==
            "Job\tSize\r\nLoad\t20 KB\r\nLoad\t\r\nSave\t1 MiB\r\nPrint\t1,024 KB",
            "Left-aligned size heading applies to right-aligned storage units and leaves empty sizes blank");
        var types = new[] { Run("Kind", 120, 0, 27), Run("Task", 120, 1, 24), Run("Task", 120, 2, 24),
            Run("Data", 120, 3, 24), Run("Item", 120, 4, 24) };
        var amounts = new[] { Run("512 KB", 379, 1, 42), Run("16 MB", 388, 3, 33), Run("3 KB", 393, 4, 28) };
        var wide = Snapshot([.. labels, .. types, Run("Size", 290, 0, 24), .. amounts]);
        Check(session.PrepareRecognizedTable(wide)?.TabSeparatedText ==
            "Job\tKind\tSize\r\nLoad\tTask\t512 KB\r\nLoad\tTask\t\r\nSave\tData\t16 MB\r\nPrint\tItem\t3 KB",
            "A wider final storage column keeps the size heading and the empty cell on the correct row");
        Check(session.PrepareRecognizedTable(Snapshot([.. labels, .. types, Run("Size", 290, 0, 24),
            Run("Bytes", 381, 0, 36), .. amounts]))?.ColumnCount == 4,
            "An independent header above the values protects the preceding column");
        Check(session.PrepareRecognizedTable(Snapshot([.. labels, .. types, Run("Qty", 290, 0, 24),
            Run("001", 392, 1, 29), Run("200", 392, 3, 29), Run("036", 392, 4, 29)])) == null,
            "Unlabeled bare numbers cannot bridge the same large gutter");
        const string expected = "Job\tID\tCPU\r\nLoad\t0093\t1.0%\r\nLoad\t258\t0.0%\r\nSave\t\t15.0%\r\nPrint\t1,034\t2.5%";
        Check(session.PrepareRecognizedTable(data)?.TabSeparatedText == expected &&
            session.PrepareRecognizedTextForCopy(data) == expected.Replace("\t\t", " ").Replace('\t', ' '),
            "Adjacent right-aligned number columns share their own left-aligned headings and preserve a missing ID");
        var native = Snapshot([.. labels, .. headings, .. values]).NativeResult;
        native.RawText = "native text";
        var original = native.Lines.ToArray();
        var ordered = new[] { 0, 5, 6, 1, 7, 10, 2, 8, 11, 3, 12, 4, 9, 13 }.Select(i => original[i]).ToArray();
        EditorSession.OrderDenseTableRows(native);
        Check(native.Lines.SequenceEqual(ordered) && native.RawText == "native text" &&
            native.Text == string.Join(Environment.NewLine, ordered.Select(line => line.Text)),
            "A dense numeric table uses row order without cloning cells, filling blanks, or changing raw evidence");
        EditorSession.OrderDenseTableRows(native);
        Check(native.Lines.SequenceEqual(ordered), "An already ordered table preserves all region identities");
        var mixed = Snapshot([.. original, Run("Notes", 15, 5, 40)]).NativeResult;
        var panels = mixed.Lines.ToArray();
        EditorSession.OrderDenseTableRows(mixed);
        Check(mixed.Lines.SequenceEqual(panels), "An unrelated footer prevents whole-image table reordering");
        var code = Snapshot(original).NativeResult;
        code.IsCodeLayout = true;
        var before = code.Lines.ToArray();
        EditorSession.OrderDenseTableRows(code);
        Check(code.Lines.SequenceEqual(before), "Code indentation is not interpreted as a dense table");
        var separate = Snapshot([.. labels, .. headings, .. values, Run("Port", 165, 0, 30)]);
        Check(session.PrepareRecognizedTable(separate)?.TabSeparatedText ==
            "Job\tID\tPort\tCPU\r\nLoad\t\t0093\t1.0%\r\nLoad\t\t258\t0.0%\r\nSave\t\t\t15.0%\r\nPrint\t\t1,034\t2.5%",
            "A real heading over the values keeps a neighboring empty column intact");
        Check(session.PrepareRecognizedTable(Snapshot([.. labels, headings[0], values[0], values[1],
            Run("345", 177, 4, 46)])) is null,
            "Scattered values without a common right alignment cannot inherit an isolated label");
        var paths = new[] { Run(@"Q:\Source", 12, 1, 58), Run(@"Q:\Logs", 12, 2, 47),
            Run(@"R:\folder", 12, 3, 52), Run("2 MB", 255, 1, 33), Run("6 MB", 255, 2, 33), Run("3 MB", 255, 3, 33) };
        Check(session.PrepareRecognizedTable(Snapshot([.. paths, Run(@"files\image.dat", 74, 1, 97),
            Run("01.zip", 60, 2, 35)]))?.TabSeparatedText ==
            "Q:\\Source files\\image.dat\t2 MB\r\nQ:\\Logs01.zip\t6 MB\r\nR:\\folder\t3 MB",
            "Several drive paths support adjacent filename fragments and visible spaces inside folder names");
        Check(session.PrepareRecognizedTable(Snapshot([.. paths, Run(@"S:\Other", 71, 1, 50)])) is null,
            "An adjacent second drive root cannot be merged into a path");
    }
}
