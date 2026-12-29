using System.Drawing;
using SnipStudio.WinUI.Backend;
using NativeLine = SnipStudio.TextLineRegion;

internal static partial class Program
{
    private static void CheckOcrProgressReadingOrder()
    {
        using var session = new EditorSession();
        session.OpenImageBytes(CreateImage(540, 275));
        var baseline = session.GetCaptureBaseline();
        var source = new global::SnipStudio.TextRecognitionResult { Available = true, RawText = "Original provider text" };
        var title = Row("Upload", 15, 12, 60);
        var label = Row("Transferring files", 16, 49, 118);
        var percent = Row("37,5 %", 460, 51, 45);
        var details = new[] { Row("File 007", 17, 102, 80), Row("File 007", 17, 134, 80), Row("ETA: 02:03", 17, 166, 97) };
        var link = Row("Details", 16, 231, 56);
        var stop = Row("Stop", 337, 232, 40);
        var hide = Row("Hide", 438, 230, 42);
        source.Lines.AddRange([title, label, .. details, link, stop, percent, hide]);
        var expected = new[] { title, label, percent, details[0], details[1], details[2], link, stop, hide };
        string text = string.Join("\r\n", expected.Select(row => row.Text));
        var snapshot = Snapshot();
        Check(snapshot.HasFormControls && snapshot.Text == text && session.PrepareRecognizedTextForCopy(snapshot) == text &&
            snapshot.Lines[2].Bounds.X == 460 && snapshot.RawText == source.RawText && source.Lines[7] == percent,
            "Align a detached progress value with its label and preserve duplicate details, button order and original evidence");
        source.IsCodeLayout = true;
        Check(!Snapshot().HasFormControls && Snapshot().Lines[2].Text == "File 007", "Do not rearrange code containing a percent sign");
        source.IsCodeLayout = false;
        foreach (string value in new[] { "Ref 37", "105%", "3..7%" })
        {
            source.Lines[7] = Row(value, 460, 51, 45);
            var separate = Snapshot();
            Check(!separate.HasFormControls && separate.Lines[7].Text == value,
                "A short right column is insufficient evidence of a progress display");
        }
        source.Lines[7] = Row("100%", 460, 51, 45);
        source.Lines.RemoveAt(0);
        Check(Snapshot().Lines[1].Text == "100%", "Handle progress without a separate title");
        source.Lines.Add(Row("More info", 448, 134, 63));
        Check(!Snapshot().HasFormControls, "Additional right-hand details preserve independent column detection");

        OcrSnapshot Snapshot() => new(session, baseline.ImageIdentity, baseline.Revision, source);

        static NativeLine Row(string text, int x, int y, int width)
        {
            var bounds = new RectangleF(x, y, width, 12);
            var line = new NativeLine { Text = text, Bounds = bounds };
            line.Words.Add(new global::SnipStudio.TextWordRegion { Text = text, Bounds = bounds });
            return line;
        }
    }
}
