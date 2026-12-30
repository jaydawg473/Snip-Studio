using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckOcrFormOrder()
    {
        using var session = new EditorSession();
        session.OpenImageBytes(CreateImage(620, 340));
        var baseline = session.GetCaptureBaseline();
        TextLineRegion[] visual = [
            Cell("Dispatch request", 30, 14, 144, 19),
            Cell("Ticket", 32, 62, 42), Cell("AA-009-03", 206, 61, 86),
            Cell("From", 31, 103, 35), Cell("Port 008", 205, 104, 81),
            Cell("To", 32, 145, 21), Cell("Port 008", 206, 144, 81),
            Cell("Arrival", 32, 187, 59), Cell("09:45", 206, 187, 52),
            Cell("Apply", 379, 268, 44), Cell("Close", 503, 267, 47)];
        string expected = string.Join("\r\n", visual.Select(line => line.Text));
        foreach (bool columnsFirst in new[] { true, false })
        {
            var read = Snapshot(columnsFirst);
            Check(read.HasFormControls && read.Text == expected &&
                session.PrepareRecognizedTextForCopy(read) == expected && read.Lines[4].Bounds.X == 205,
                "A titled form keeps each field with its own label, repeated values and detached actions");
        }
        Check(!Snapshot(true, code: true).HasFormControls && !Snapshot(true, grid: true).HasFormControls,
            "Neither code nor an established grid is reclassified as a paired form");
        Reject(0, Cell("Dispatch request", 30, 14, 144), "No distinct heading");
        Reject(6, Cell("Port 008", 277, 144, 81), "Inconsistent field alignment");
        Reject(9, Cell("Next value", 206, 268, 82), "The footer continues the value column");
        visual[10] = Cell("Close", 503, 228, 47);
        Reject(9, Cell("Apply", 379, 229, 44), "The footer is not detached");

        void Reject(int index, TextLineRegion changed, string why)
        {
            var original = visual[index];
            visual[index] = changed;
            Check(!Snapshot(true).HasFormControls, why + " must prevent paired form detection");
            visual[index] = original;
        }

        OcrSnapshot Snapshot(bool columnsFirst, bool code = false, bool grid = false)
        {
            var source = new TextRecognitionResult { Available = true, IsCodeLayout = code };
            if (grid) source.DetectedGrid = new([0, 180, 619], [0, 50, 90, 133, 175, 220, 339]);
            source.Lines.AddRange(columnsFirst ? visual.OrderBy(l => l.Bounds.Left) : visual);
            return new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, source);
        }

        static TextLineRegion Cell(string text, int x, int y, int width, int height = 12)
        {
            var bounds = new RectangleF(x, y, width, height);
            var line = new TextLineRegion { Text = text, Bounds = bounds };
            line.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
            return line;
        }
    }
}
