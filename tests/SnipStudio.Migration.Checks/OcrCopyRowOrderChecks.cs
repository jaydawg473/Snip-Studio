using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckOcrCopyRowOrder()
    {
        using var session = new EditorSession();
        session.OpenImageBytes(CreateImage(470, 320));
        var baseline = session.GetCaptureBaseline();
        TextLineRegion[] controls = [
            Line("Schedule transfer", 16, 12, 168, 22),
            Line("Destination", 16, 54, 80), Line("Bay #07", 26, 86, 61),
            Line("From", 16, 133, 34), Line("Until", 310, 132, 42),
            Line("09:00", 26, 166, 46), Line("09:00", 324, 165, 42),
            Line("Notify by mail", 16, 214, 101), Line("Yes", 338, 214, 30),
            Line("2 jobs", 16, 282, 46), Line("Queue", 368, 281, 46)];
        string text = string.Join("\r\n", controls.Select(line => line.Text));
        const string tsv = "Schedule transfer\t\r\nDestination\t\r\nBay #07\t\r\nFrom\tUntil\r\n" +
            "09:00\t09:00\r\nNotify by mail\tYes\r\n2 jobs\tQueue";
        foreach (bool columnFirst in new[] { false, true })
        {
            var input = columnFirst ? controls.OrderBy(line => line.Bounds.Left).ToArray() : controls;
            var snapshot = Snapshot(input);
            Check(snapshot.HasFormControls && snapshot.Text == text &&
                session.PrepareRecognizedTextForCopy(snapshot) == text &&
                session.PrepareRecognizedTable(snapshot)?.TabSeparatedText == tsv,
                "Inset controls retain separate lines and duplicate values in either provider order, with table copy still available");
        }

        CheckTable(Snapshot(controls, ruled: true), "A detected grid overrides apparent form spacing");
        CheckTable(Replace(0, Line("Schedule transfer", 16, 12, 168)), "A regular header does not establish a form");
        CheckTable(Replace(6, Line("09:00", 310, 165, 42)), "Both value columns must share the label inset");
        CheckTable(Replace(10, Line("Queue", 322, 281, 46)), "A final cell aligned with the body is not a detached action");

        void CheckTable(OcrSnapshot snapshot, string reason) =>
            Check(!snapshot.HasFormControls && session.PrepareRecognizedTable(snapshot)?.TabSeparatedText == tsv &&
                session.PrepareRecognizedTextForCopy(snapshot) == tsv.Replace("\t\r\n", "\r\n").Replace('\t', ' '), reason);

        OcrSnapshot Replace(int index, TextLineRegion replacement)
        {
            var rows = controls.ToArray();
            rows[index] = replacement;
            return Snapshot(rows);
        }

        OcrSnapshot Snapshot(TextLineRegion[] input, bool ruled = false)
        {
            var source = new TextRecognitionResult { Available = true };
            source.Lines.AddRange(input);
            if (ruled) source.DetectedGrid = new([0, 240, 469], [0, 42, 75, 108, 152, 193, 255, 319]);
            return new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, source);
        }

        static TextLineRegion Line(string text, int x, int y, int width, int height = 12)
        {
            var bounds = new RectangleF(x, y, width, height);
            var line = new TextLineRegion { Text = text, Bounds = bounds };
            line.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
            return line;
        }
    }
}
