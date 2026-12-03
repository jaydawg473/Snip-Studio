using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckMissingFileSizeRecovery()
    {
        var size = new Size(530, 168);
        var ink = new Rectangle(458, 66, 22, 9);
        var token = CancellationToken.None;
        byte[] gray = CreatePixels(190, 46);
        var primary = ExplorerFixture("KB", "KB", "KB", "KB");
        TextLineRegion[] original = primary.Lines.ToArray();
        var plans = OfflineOcrEngine.FindMissingFileSizes(primary, size, gray, token);
        Check(plans.Count == 1 && plans[0].Ink == ink,
            "Only the blank OCR cell with visible size glyphs is eligible for rereading");
        var plan = plans[0];
        var (first, proof) = ExactReads(plan);
        var disagreement = Reply(plan, "gap-row", 310, 6, "7KB", [new("7KB", At(plan, 458, 22))]);
        Check(!OfflineOcrEngine.MergeMissingFileSize(primary, plan, first, disagreement) &&
              primary.Lines.SequenceEqual(original), "A model disagreement cannot invent a file size");
        primary.ProtectedGraphics.Add(ink);
        Check(OfflineOcrEngine.FindMissingFileSizes(primary, size, gray, token).Count == 0 &&
              !OfflineOcrEngine.MergeMissingFileSize(primary, plan, first, proof),
            "Protected graphics cannot be planned or merged as a file size");
        primary.ProtectedGraphics.Clear();
        Check(OfflineOcrEngine.MergeMissingFileSize(primary, plan, first, proof),
            "Independently recognized identical digits and units can recover a file size");
        int expectedIndex = Array.IndexOf(original, plan.Type) + 1;
        Check(primary.Lines[expectedIndex].Text == "1 KB" &&
              primary.Lines[expectedIndex].Words.Select(word => word.Text).SequenceEqual(new[] { "1", "KB" }) &&
              primary.Lines.Where((_, index) => index != expectedIndex).SequenceEqual(original) &&
              primary.Lines.Count(line => line.Text == "2,378 KB") == 4 &&
              primary.Text.Split(Environment.NewLine)[expectedIndex] == "1 KB" &&
              primary.RawText == "Original provider result",
            "The size is inserted after its own type cell without changing other rows or original OCR evidence");
        Check(!OfflineOcrEngine.MergeMissingFileSize(primary, plan, first, proof),
            "Repeating a previously planned read cannot duplicate the recovered cell");

        CheckMisreadAnchors(ExplorerFixture("K8", "K8", "K8", "K8"), CreatePixels(255, 109),
            "Raw Explorer rows with every KB misread as K8");
        CheckMisreadAnchors(ExplorerFixture(null, "KS", "KB", "KB"), gray,
            "Explorer rows with KS above and only two exact KB anchors below");

        void CheckMisreadAnchors(TextRecognitionResult source, byte[] pixels, string scenario)
        {
            TextLineRegion[] prior = source.Lines.ToArray();
            string[] priorText = prior.Select(line => line.Text).ToArray();
            var reads = OfflineOcrEngine.FindMissingFileSizes(source, size, pixels, token);
            Check(reads.Count == 1 && reads[0].Ink == ink, $"{scenario} locate the exact unrecognized ink");
            var gap = reads[0];
            var (proposal, confirmation) = ExactReads(gap);
            Check(OfflineOcrEngine.MergeMissingFileSize(source, gap, proposal, confirmation),
                $"{scenario} allow two exact reads to restore the missing size");
            int index = Array.IndexOf(prior, gap.Type) + 1;
            Check(source.Lines[index].Text == "1 KB" &&
                  source.Lines[index].Words.Select(word => word.Text).SequenceEqual(new[] { "1", "KB" }) &&
                  source.Lines.Where((_, line) => line != index).SequenceEqual(prior) &&
                  source.Lines.Where((_, line) => line != index).Select(line => line.Text).SequenceEqual(priorText),
                $"{scenario} keep neighboring cells verbatim and in order");

            using var editor = new EditorSession();
            var snapshot = new OcrSnapshot(editor, new object(), 0, source);
            var reveal = RecognizedTextSpotlightLayout.CreateAreas(snapshot.Lines, size.Width, size.Height,
                snapshot.ProtectedGraphics);
            Check(reveal.Any(area => area.X <= ink.Left && area.X + area.Width >= ink.Right &&
                                     area.Y <= ink.Top && area.Y + area.Height >= ink.Bottom) &&
                  !reveal.Any(area => area.X <= ink.Left && area.X + area.Width > ink.Left &&
                                     area.Y <= ink.Top + 22 && area.Y + area.Height > ink.Top + 22),
                $"{scenario} reveal all recovered pixels while leaving the next empty size cell dim");
        }

        byte[] CreatePixels(byte background, byte foreground)
        {
            var pixels = new byte[size.Width * size.Height];
            Array.Fill(pixels, background);
            for (int y = ink.Top; y < ink.Bottom; y++)
                for (int x = ink.Left; x < ink.Right; x++)
                    if (x < 461 || (x >= 467 && (x - 467) % 4 < 2) || x == 479)
                        pixels[y * size.Width + x] = foreground;
            return pixels;
        }

        (OfflineOcrEngine.Response First, OfflineOcrEngine.Response Proof) ExactReads(
            OfflineOcrEngine.MissingFileSizeRead read) => (
            Reply(read, "gap-anchor", read.Crop.Width, 9, "1 KB",
                [new("1", At(read, 458, 3)), new("KB", At(read, 467, 13))]),
            Reply(read, "gap-row", 310, 6, "1KB", [new("1KB", At(read, 458, 22))]));

        OfflineOcrEngine.Box At(OfflineOcrEngine.MissingFileSizeRead read, int x, int width) =>
            new(x - read.Crop.X, ink.Y - read.Crop.Y, width, ink.Height);

        static OfflineOcrEngine.Response Reply(OfflineOcrEngine.MissingFileSizeRead read, string kind, int width,
            int agreement, string text, OfflineOcrEngine.Word[] words) =>
            new(kind, new(0, 0, width, read.Crop.Height),
                [new(text, new(2, 2, width - 4, read.Crop.Height - 4), words, .999, agreement)]);

        static TextRecognitionResult ExplorerFixture(params string?[] units)
        {
            var source = new TextRecognitionResult { Available = true, RawText = "Original provider result" };
            int unitIndex = 0;
            for (int row = 0; row < 6; row++)
            {
                int top = 22 + 22 * row;
                source.Lines.Add(Line(new RectangleF(26, top, 95, 10), "Fixture-" + row + ".dll"));
                source.Lines.Add(Line(new RectangleF(180, top, 89, 10), "12/2/2026", "9:56", "AM"));
                source.Lines.Add(Line(new RectangleF(309, top, 77, 10), "Application"));
                if (row is not (2 or 3) && units[unitIndex++] is { } unit)
                    source.Lines.Add(Line(new RectangleF(444, top, 36, 10), "2,378", unit));
            }
            source.Text = string.Join(Environment.NewLine, source.Lines.Select(line => line.Text));
            return source;
        }

        static TextLineRegion Line(RectangleF bounds, params string[] words)
        {
            var line = new TextLineRegion { Bounds = bounds, Text = string.Join(" ", words) };
            float width = bounds.Width / words.Length;
            for (int index = 0; index < words.Length; index++)
                line.Words.Add(new TextWordRegion
                {
                    Text = words[index], Bounds = new RectangleF(bounds.X + index * width, bounds.Y, width, bounds.Height)
                });
            return line;
        }
    }
}
