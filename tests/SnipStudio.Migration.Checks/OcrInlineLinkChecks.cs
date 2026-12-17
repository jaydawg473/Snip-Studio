using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static async Task CheckInlineLinkRecoveryAsync()
    {
        using var source = new Bitmap(300, 52);
        using (var g = Graphics.FromImage(source))
        {
            g.Clear(Color.White);
            using var font = new Font("Segoe UI", 12, GraphicsUnit.Pixel);
            g.DrawString("release-notes.md", font, Brushes.Gray, 55, 14);
        }
        var a = new RectangleF(10, 16, 40, 12);
        var b = new RectangleF(168, 17, 26, 11);
        var link = new RectangleF(55, 16, 108, 13);
        var result = new TextRecognitionResult { Available = true, Text = "Saved    now", RawText = "Saved    now" };
        result.Lines.Add(InterruptedLine("Saved", a, ("Saved", a)));
        result.Lines.Add(InterruptedLine("now", b, ("now", b)));
        int reads = 0;
        bool disagree = true;
        Task<TextRecognitionResult> Read(Bitmap image, Rectangle crop, CancellationToken token)
        {
            reads++;
            Check(crop.Contains(56, 30) && image.Width == crop.Width * (reads % 2 == 1 ? 2 : 3),
                "Use two distinct scales on the gap alone");
            var label = disagree && reads % 2 == 0 ? "release-note5.md" : "release-notes.md";
            var pass = new TextRecognitionResult { Available = true, RawText = label };
            pass.Lines.Add(InterruptedLine(label, link, (label, link)));
            return Task.FromResult(pass);
        }
        Task<int> Run() => OcrInlineLinkRecovery.RecoverAsync(source, result, 4096, Read, CancellationToken.None);
        Check(await Run() == 0 && reads == 0, "An unmarked gap requires no OCR retry");
        for (int x = 55; x < 163; x++) source.SetPixel(x, 30, Color.Gray);
        Check(await Run() == 0 && reads == 0, "Never join neighbors across a solid rule");
        for (int x = 56; x < 163; x += 2) source.SetPixel(x, 30, Color.White);
        result.ProtectedGraphics.Add(link);
        Check(await Run() == 0 && reads == 0, "Keep protected artwork outside link recovery");
        result.ProtectedGraphics.Clear();
        await ExpectAsync<OperationCanceledException>(
            () => OcrInlineLinkRecovery.RecoverAsync(source, result, 4096, Read, new CancellationToken(true)),
            "Canceled inline link recovery skips recognition");
        Check(await Run() == 0 && reads == 2 && result.Lines.Count == 2 && result.Text == result.RawText,
            "Conflicting filenames preserve the original row fragments");
        disagree = false;
        Check(await Run() == 1 && reads == 4 && result.Text == "Saved release-notes.md now" &&
            result.Lines.Single().Words.Select(w => w.Bounds).SequenceEqual([a, link, b]),
            "Recover a confirmed filename in reading order with original word positions");
        Check(result.RawText == "Saved    now" && source.GetPixel(55, 30).ToArgb() == Color.Gray.ToArgb() &&
            await Run() == 0 && reads == 4, "Keep the source underline and original OCR intact without duplicates");
    }
}
