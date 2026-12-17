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

        var suffix = new RectangleF(188, 17, 14, 11);
        var dot = new RectangleF(208, 19, 6, 6);
        using (var g = Graphics.FromImage(source)) g.FillEllipse(Brushes.DodgerBlue, dot);
        async Task<TextRecognitionResult> Summary(bool corroborated)
        {
            var row = new TextRecognitionResult { Available = true };
            row.Lines.Add(InterruptedLine("Saved", a, ("Saved", a)));
            row.Lines.Add(InterruptedLine("+1 -O •", RectangleF.Union(b, dot),
                ("+1", new RectangleF(168, 17, 13, 11)), ("-O", suffix), ("•", dot)));
            await OcrInlineLinkRecovery.RecoverAsync(source, row, 4096, (image, crop, token) =>
            {
                if (crop.Left > 40) return Read(image, crop, token);
                var full = new TextRecognitionResult { Available = true };
                full.Lines.Add(InterruptedLine("Saved release-notes.md +1-" + (corroborated ? "0" : "O"),
                    RectangleF.Union(a, suffix)));
                return Task.FromResult(full);
            }, CancellationToken.None);
            return row;
        }
        var uncertain = await Summary(false);
        Check(uncertain.Text.EndsWith("+1 -O •") && uncertain.ProtectedGraphics.Count == 0,
            "Do not guess a number if a full-row read disagrees");
        var confirmed = await Summary(true);
        Check(confirmed.Text == "Saved release-notes.md +1 -0" && confirmed.ProtectedGraphics.Single() == dot &&
            confirmed.Lines.Single().Words.Last().Bounds == suffix, "Confirm numeric counters and preserve the status dot");

        var original = new TextRecognitionResult { Available = true };
        var native = new TextRecognitionResult { Available = true };
        var word = new RectangleF(20, 4, 18, 10);
        var frame = new RectangleF(20, 4, 105, 10);
        original.Lines.Add(InterruptedLine("Yes we can", frame, ("Yes", word),
            ("we", new RectangleF(43, 4, 12, 10)), ("can", new RectangleF(61, 4, 16, 10))));
        native.Lines.Add(InterruptedLine("Yes, we can", frame, ("Yes,", word)));
        int Recover() => OcrPunctuationRecovery.RecoverCommas(source, original, native, CancellationToken.None);
        Check(Recover() == 0, "An alternate comma without visible ink cannot change the source word");
        source.SetPixel(35, 13, Color.Gray);
        source.SetPixel(36, 11, Color.Gray);
        Check(Recover() == 1 && original.Text == "Yes, we can" && original.Lines[0].Words[0].Text == "Yes," &&
            Recover() == 0, "Keep a pixel-supported comma in both selection and line text exactly once");
    }
}
