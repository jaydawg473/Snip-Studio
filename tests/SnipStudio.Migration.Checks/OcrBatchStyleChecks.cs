using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckOcrBatchStylesAsync()
    {
        using var session = new EditorSession();
        using var image = new Bitmap(300, 204);
        var native = new TextRecognitionResult { Available = true };
        // The first recognized string cannot fit. The next row has a
        // transparent source pixel. Neither failure may modify the image.
        string[] labels = ["0000", "0001", "8379", "8379", "1162"];
        using (Graphics graphics = Graphics.FromImage(image))
        {
            graphics.Clear(Color.White);
            for (int i = 0; i < labels.Length; i++)
            {
                string rtf = session.CreateTextRtf(labels[i], "Segoe UI", 18, TextFontStyle.Regular, 0xff101010);
                PointF origin = new(12, 8 + 40 * i);
                RichTextLayout.Draw(graphics, rtf, 240, origin);
                RectangleF ink = RichTextLayout.Measure(rtf, 240).InkBounds;
                ink.Offset(origin);
                string text = i == 0 ? new string('X', 180) : labels[i];
                var line = new TextLineRegion { Text = text, Bounds = ink };
                line.Words.Add(new TextWordRegion { Text = text, Bounds = ink });
                native.Lines.Add(line);
            }
        }
        native.Text = string.Join(Environment.NewLine, native.Lines.Select(line => line.Text));
        RectangleF second = native.Lines[1].Bounds;
        image.SetPixel((int)second.Left + 1, (int)second.Top + 1, Color.Transparent);
        using var stream = new MemoryStream();
        image.Save(stream, ImageFormat.Png);
        byte[] original = stream.ToArray();
        session.OpenImageBytes(original);
        var baseline = session.GetCaptureBaseline();
        string before = PixelHash((await session.RenderPreviewAsync()).PngBytes);
        var snapshot = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, native);

        // No line qualifies for the six-character family sampling pass.
        // Request cancellation during row matching, without a timer.
        using (var cancel = new CancellationTokenSource())
        {
            var pending = session.ConvertRecognizedTextAsync(snapshot, [2, 4], cancel.Token);
            cancel.Cancel();
            try { await pending; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Check(pending.IsCanceled && session.AnnotationCount == 0 && session.Revision == baseline.Revision,
                "Canceling source-style work leaves both rows uncommitted");
        }
        var failed = await session.ConvertRecognizedTextAsync(snapshot, [0, 1]);
        Check(!failed.Applied && failed.Message.Contains("line 1 does not fit", StringComparison.Ordinal),
            "An unfit first row takes precedence over a later row's transparency error");
        bool transparencyRejected = false;
        try { await session.ConvertRecognizedTextAsync(snapshot, [1, 2]); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("transparent", StringComparison.Ordinal))
        { transparencyRejected = true; }
        Check(transparencyRejected && session.AnnotationCount == 0 && !session.CanUndo &&
            session.Revision == baseline.Revision && PixelHash((await session.RenderPreviewAsync()).PngBytes) == before,
            "Retrying the transparent row preserves its error and all source pixels");

        var converted = await session.ConvertRecognizedTextAsync(snapshot, [4, 2, 3, 2]);
        Check(converted.Applied && converted.ConvertedLineCount == 3 && session.CanUndo,
            "Retry commits three unique rows: " + converted.Message);
        // The grouped source mask is a separate layer below the text notes.
        var layers = session.GetAnnotations();
        var notes = layers.Where(a => a.Text is not null).Select(a => a.Text!).ToArray();
        Check(layers.Count == 4 && layers[0].Text is null && notes.Length == 3 &&
            converted.LastAnnotationIndex == layers[^1].Index,
            "The batch creates one background mask below exactly three text annotations");
        Check(notes.Select(note => note.Text).SequenceEqual(labels.Skip(2), StringComparer.Ordinal) &&
            notes[0].Location.Y < notes[1].Location.Y && notes[1].Location.Y < notes[2].Location.Y,
            "Retry preserves repeated cells in source order and deduplicates repeated indices");
        string batch = PixelHash((await session.RenderPreviewAsync()).PngBytes);
        using var serial = new EditorSession();
        serial.OpenImageBytes(original);
        for (int i = 2; i < labels.Length; i++)
        {
            var state = serial.GetCaptureBaseline();
            var row = new OcrSnapshot(serial, state.ImageIdentity, state.Revision, native);
            Check((await serial.ConvertRecognizedTextAsync(row, [i])).Applied, "The scalar reference row fits");
        }
        Check(PixelHash((await serial.RenderPreviewAsync()).PngBytes) == batch,
            "Batched source-style rendering is pixel identical to individual row conversions");
        session.Undo();
        Check(session.AnnotationCount == 0 && session.Revision == baseline.Revision &&
            PixelHash((await session.RenderPreviewAsync()).PngBytes) == before,
            "One Undo restores every original batch pixel after cancellation and retries");
    }
}
