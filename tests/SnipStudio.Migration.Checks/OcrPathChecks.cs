using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static async Task CheckPathRecoveryAsync()
    {
        using var image = new Bitmap(640, 60);
        using var font = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
        const string path = "\"D:\\Tools\\Build_0007\\sample.txt\"";
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString("Review", font, Brushes.Gray, 6, 15, StringFormat.GenericTypographic);
            g.DrawString(path, font, Brushes.Gray, 62, 15, StringFormat.GenericTypographic);
        }

        var label = new RectangleF(6, 18, 50, 13);
        var result = new TextRecognitionResult { Available = true, Text = "Review", RawText = "Review" };
        var row = InterruptedLine("Review", label, ("Review", label));
        result.Lines.Add(row);
        int calls = 0;
        string? forced = null;
        Task<TextRecognitionResult> Read(Bitmap bitmap, Rectangle crop, CancellationToken token)
        {
            calls++;
            Check(crop.Left > label.Right && crop.Width > 130 && bitmap.Width >= 2 * crop.Width,
                "A faint omitted path gets a separate enlarged crop");
            string value = forced ?? path.Replace("0007", $"000{calls}");
            var box = Rectangle.Inflate(crop, -5, -4);
            var reply = new TextRecognitionResult { Available = true, RawText = value };
            reply.Lines.Add(InterruptedLine(value, box, (value, box)));
            return Task.FromResult(reply);
        }

        Task<int> Recover() => OcrPathRecovery.RecoverAsync(image, result, 4096, Read, CancellationToken.None);
        result.ProtectedGraphics.Add(new RectangleF(75, 18, 12, 10));
        Check(await Recover() == 0 && calls == 0, "Protected graphics stop suffix recovery");
        result.ProtectedGraphics.Clear();
        Check(await Recover() == 0 && calls == 3 && row.Text == "Review", "Disagreeing digits leave the row untouched");
        forced = "Unrelated content from the same line";
        Check(await Recover() == 0 && row.Words.Count == 1, "Do not attach unrelated prose");
        forced = path;
        var stub = InterruptedLine("Review \"E:", label, ("Review", label), ("\"E:", new RectangleF(62, 18, 16, 13)));
        result.Lines[0] = stub;
        Check(await Recover() == 0 && stub.Words[1].Text == "\"E:", "Recovery cannot change an existing drive letter");
        result.Lines[0] = row;
        image.SetPixel(85, 19, Color.Transparent);
        Check(await Recover() == 0, "Transparent pixels are not evidence for command paths");
        image.SetPixel(85, 19, Color.White);
        calls = 0;
        Check(await Recover() == 1 && calls == 2 && result.Text == "Review " + path &&
            row.Text == result.Text && row.Words.Count == 2 && row.Words[1].Text == path &&
            row.Bounds.Right > 200 && result.RawText == "Review", "Restore visible path, selection bounds and leading zeroes");
        Check(await Recover() == 0 && row.Words.Count == 2, "Rerunning recovery never duplicates an existing path");

        foreach (var expected in new[] { "QA.Report", "QAl.Report", "QAI.Report" })
        {
            string target = @"C:\Example\" + expected + @"\bin\console.exe";
            using var g = Graphics.FromImage(image);
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.DrawString(target, font, Brushes.Gray, 6, 15, StringFormat.GenericTypographic);
            float width = g.MeasureString(target, font, 640, StringFormat.GenericTypographic).Width;
            string candidate = target.Replace("AI.", "Al.");
            Check(PathGlyphProof.Verify(image, new RectangleF(6, 18, width, 14), candidate,
                CancellationToken.None) == target, "A path glyph needs both local and whole-path pixel evidence");
        }

        foreach (string suffix in new[] { "x6...", "x6.-", "_...", "_.-" })
        {
            string target = @"D:\Tools\Example_0007\" + suffix;
            using var g = Graphics.FromImage(image);
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.DrawString(target, font, Brushes.Gray, 8, 15, StringFormat.GenericTypographic);
            float width = g.MeasureString(target, font, 640, StringFormat.GenericTypographic).Width;
            string observed = target.Replace("x6...", ">6„.").Replace("_...", "_.-");
            Check(PathGlyphProof.VerifyClipping(image, new RectangleF(8, 18, width, 14), observed,
                CancellationToken.None) == target, "Distinguish visible ellipses from genuine dashes in a path");
        }

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try
        {
            await OcrPathRecovery.RecoverAsync(image, result, 4096, Read, cancel.Token);
            Check(false, "Cancelled path recovery must stop");
        }
        catch (OperationCanceledException) { Check(calls == 2, "Cancellation happens before another OCR call"); }
    }
}
