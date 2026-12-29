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

        var picker = new[] { title, Row("Output", 18, 45, 51), Row(@"D:\Screen captures", 30, 78, 126),
            Row("Select…", 432, 79, 49), Row("Preserve dates", 45, 115, 106), Row("Verify", 45, 155, 48),
            Row("12 files", 18, 190, 55), stop, hide };
        CheckLayout(picker, "A path picker stays beside its field and before the checkboxes");
        picker[2] = Row("Earlier records", 30, 78, 126);
        CheckLayout(picker, "An ellipsis alone is insufficient evidence of a path picker", false);

        var settings = new[] { Row("Network", 13, 8, 110, 18), Row("Adapter", 13, 35, 70),
            Row("Link", 26, 69, 37), Row("250 Mbps", 331, 68, 79), Row("Connection speed", 26, 92, 149),
            Row("Duplex", 26, 125, 55), Row("Full", 331, 124, 30), Row("Cable", 26, 163, 41),
            Row("CAT6", 331, 165, 40), Row("Automatic", 26, 200, 83), Row("Reset", 13, 229, 43) };
        CheckLayout(settings, "Settings values stay with their labels and above explanatory text");
        settings[0] = Row("Data", 13, 8, 45);
        CheckLayout(settings, "Two columns with no distinct heading preserve the provider's layout", false);

        CheckLayout([Row("Edit", 23, 9, 30), Row("Attach", 130, 9, 60), Row("Draft", 415, 8, 40),
            Row("To", 16, 49, 16), Row("team@example.org", 92, 48, 134),
            Row("Copy", 16, 84, 32), Row("desk@example.org", 92, 83, 134),
            Row("Topic", 16, 115, 36), Row("Test", 92, 116, 41),
            Row("Hello,", 16, 151, 75), Row("Review the form.", 16, 182, 143)],
            "A toolbar, address fields and message body stay in visual order");

        var chat = new[] { title, Row("Lee", 26, 45, 24), Row("2:15 PM", 110, 44, 54),
            Row("Please send the file.", 28, 67, 163), Row("2:19 PM", 436, 99, 54),
            Row("Ready", 123, 127, 40), Row("Order 52.csv", 146, 157, 92), Row("10 KB", 410, 159, 45),
            Row("Lee", 26, 195, 24), Row("2:20 PM", 110, 196, 54), Row("Got the attachment.", 28, 223, 170) };
        CheckLayout(chat, "Chat timestamps and attachment sizes keep the original message sequence");
        chat[6] = Row("Status", 146, 157, 44);
        CheckLayout(chat, "A size beside an unrelated word does not establish an attachment", false);

        void CheckLayout(NativeLine[] visual, string reason, bool controls = true)
        {
            source.Lines.Clear();
            source.Lines.AddRange(visual.OrderBy(line => line.Bounds.Left));
            var actual = Snapshot();
            string ordered = string.Join("\r\n", visual.Select(line => line.Text));
            Check(actual.HasFormControls == controls && (!controls || actual.Text == ordered &&
                session.PrepareRecognizedTextForCopy(actual) == ordered), reason);
        }

        OcrSnapshot Snapshot() => new(session, baseline.ImageIdentity, baseline.Revision, source);

        static NativeLine Row(string text, int x, int y, int width, int height = 12)
        {
            var bounds = new RectangleF(x, y, width, height);
            var line = new NativeLine { Text = text, Bounds = bounds };
            line.Words.Add(new global::SnipStudio.TextWordRegion { Text = text, Bounds = bounds });
            return line;
        }
    }
}
