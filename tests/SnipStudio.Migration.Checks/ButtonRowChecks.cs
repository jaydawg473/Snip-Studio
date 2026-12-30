using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckButtonRows()
    {
        using var image = new Bitmap(444, 163);
        string[] captions = ["Print two", "Review", "Later"];
        var frames = new List<Rectangle>();
        using (var g = Graphics.FromImage(image))
        using (var font = new Font("Segoe UI", 15, GraphicsUnit.Pixel))
        using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.Clear(Color.WhiteSmoke);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            foreach (var caption in captions)
            {
                var box = new Rectangle(20 + 136 * frames.Count, 109, 120, 34);
                frames.Add(box);
                g.FillRectangle(Brushes.White, box);
                g.DrawRectangle(Pens.Black, box.X, box.Y, box.Width - 1, box.Height - 1);
                g.DrawString(caption, font, Brushes.Black, box, format);
            }
        }

        const string raw = "Paper\r\nQueue";
        TextRecognitionResult Start()
        {
            var read = new TextRecognitionResult { Available = true, Text = raw, RawText = raw, RecoveryRawText = "Queue" };
            foreach (var text in new[] { "Paper", "Queue" })
            {
                var area = new Rectangle(20, 15 + read.Lines.Count * 30, 55, 14);
                read.Lines.Add(InterruptedLine(text, area, (text, area)));
            }
            return read;
        }
        var result = Start();
        OcrFontProof.RecoverButtonLabels(result, image, default);
        OcrFontProof.RecoverButtonLabels(result, image, default);
        var added = result.Lines.Skip(2).ToArray();
        Check(added.Select(l => l.Text).SequenceEqual(captions) &&
            result.Text == raw + "\r\n" + string.Join("\r\n", captions) &&
            result.RawText == raw && result.RecoveryRawText == "Queue",
            "ClearType button captions read once in frame order and preserve both native reads");
        Check(added.Length == 3 && added[0].Words.Count == 2 && added.Zip(frames).All(pair =>
            pair.First.RecognitionClipBounds == Rectangle.Inflate(pair.Second, -4, -4) &&
            pair.First.RecognitionClipBounds.Contains(pair.First.Bounds) &&
            string.Join(" ", pair.First.Words.Select(w => w.Text)) == pair.First.Text &&
            pair.First.Words.All(w => pair.First.Bounds.Contains(w.Bounds))),
            "Button edit regions stay within the frame with individual word locations");

        var canceled = Start();
        bool stopped = false;
        try { OcrFontProof.RecoverButtonLabels(canceled, image, new CancellationToken(true)); }
        catch (OperationCanceledException) { stopped = true; }
        Check(stopped && canceled.Lines.Count == 2 && canceled.Text == raw,
            "A canceled button pass leaves the original result intact");

        var protectedRead = Start();
        protectedRead.ProtectedGraphics.Add(frames[0]);
        // Same green as the white background. A green-only comparison misses this mark.
        image.SetPixel(frames[1].Left + 8, frames[1].Top + 8, Color.Lime);
        OcrFontProof.RecoverButtonLabels(protectedRead, image, default);
        Check(protectedRead.Lines.Skip(2).Select(l => l.Text).SequenceEqual(["Later"]),
            "A protected frame and an unexplained color mark block only their own captions");

        using var night = new Bitmap(314, 150);
        var frame = new Rectangle(102, 91, 119, 39);
        using (var g = Graphics.FromImage(night))
        using (var font = new Font("Segoe UI", 13, GraphicsUnit.Pixel))
        using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.Clear(Color.Black);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.FillRectangle(Brushes.MidnightBlue, frame);
            g.DrawRectangle(Pens.WhiteSmoke, frame.X, frame.Y, frame.Width - 1, frame.Height - 1);
            g.DrawString("Save", font, Brushes.WhiteSmoke, frame, format);
        }
        var inverted = Start();
        inverted.Lines[0].RecognitionClipBounds = new Rectangle(Point.Empty, night.Size);
        OcrFontProof.RecoverButtonLabels(inverted, night, default);
        Check(inverted.Lines.Count == 3 && inverted.Lines[^1].Text == "Save",
            "Bright caption on colored button is recovered outside a full-image recognition clip's text");
        night.SetPixel(110, 100, Color.Red);
        var marked = Start();
        OcrFontProof.RecoverButtonLabels(marked, night, default);
        Check(marked.Lines.Count == 2, "Unrelated ink disqualifies an inverted caption");
    }
}
