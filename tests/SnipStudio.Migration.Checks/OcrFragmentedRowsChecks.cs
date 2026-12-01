#nullable enable
using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckFragmentedOcrRowsAsync()
    {
        Size size = new(130, 90);
        var pixels = new byte[size.Width * size.Height];
        PaintRows(44);

        TextLineRegion first = Fragment("TEST-", 12, 8, 30);
        TextLineRegion second = Fragment("0007 .pdf", 44, 8, 51);
        TextLineRegion third = Fragment("TEST-0007", 12, 27, 66);
        TextLineRegion fourth = Fragment(". pdf", 84, 27, 27);
        TextLineRegion intact = Fragment("REAL 00071", 12, 46, 83);
        TextLineRegion protectedLine = Fragment("QTY 0007", 12, 65, 83);
        var primary = new TextRecognitionResult { Text = "original", RawText = "raw", RecoveryRawText = "prior" };
        primary.Lines.AddRange([second, first, fourth, intact, third, protectedLine]);
        primary.ProtectedGraphics.Add(new RectangleF(93, 64, 2, 13));
        TextLineRegion[] original = primary.Lines.ToArray();
        int batches = 0;

        Check(!await Run((firstCrop, _) => [Reply(firstCrop), null]) && batches == 1 &&
            primary.Lines.SequenceEqual(original) && primary.Text == "original" && primary.RecoveryRawText == "prior",
            "A failed late row reread leaves every original fragment and diagnostic untouched");
        Check(!await Run((firstCrop, secondCrop) => [Reply(firstCrop, disagreement: true), Reply(secondCrop)]) &&
            batches == 2 && primary.Lines.SequenceEqual(original), "Competing close OCR readings are left unresolved");
        Check(!await Run((firstCrop, secondCrop) => [Reply(firstCrop, wrongDigit: true), Reply(secondCrop)]) &&
            batches == 3 && primary.Lines.SequenceEqual(original), "The focused read cannot change the native digit sequence");

        PaintRows(74);
        Check(!await Run(ReplyInOrder) && batches == 3 && primary.Lines.SequenceEqual(original),
            "A physical table gutter vetoes the batch before invoking the OCR worker");
        PaintRows(44);
        primary.ProtectedGraphics.Add(new RectangleF(15, 7, 4, 13));
        Check(!await Run(ReplyInOrder) && batches == 3 && primary.Lines.SequenceEqual(original),
            "A protected graphic inside a suspected row stops rereading");
        primary.ProtectedGraphics.RemoveAt(1);

        Check(!await Run((firstCrop, secondCrop) => [Reply(secondCrop), Reply(firstCrop)]) && batches == 4 &&
            primary.Lines.SequenceEqual(original) && primary.Text == "original" && primary.RecoveryRawText == "prior",
            "A reordered anchor batch cannot publish mismatched results for differently shaped source crops");
        Check(!await Run((firstCrop, _) => [Reply(firstCrop)]) && batches == 5 &&
            primary.Lines.SequenceEqual(original) && primary.RecoveryPasses == 0,
            "An incomplete anchor batch leaves every source fragment and diagnostic intact");

        using var cancellation = new CancellationTokenSource();
        bool canceled = false;
        try
        {
            await Run((firstCrop, secondCrop) =>
            {
                cancellation.Cancel();
                return ReplyInOrder(firstCrop, secondCrop);
            }, cancellation.Token);
        }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled && batches == 6 && primary.Lines.SequenceEqual(original) && primary.Text == "original",
            "Cancellation after the worker returns discards the full anchor batch");

        Check(await Run(ReplyInOrder) && batches == 7 &&
            primary.Lines.Select(line => line.Text).SequenceEqual(["TEST-0007.pdf", "TEST-0007 .pdf", "REAL 00071", "QTY 0007"]) &&
            primary.Text == string.Join(Environment.NewLine, primary.Lines.Select(line => line.Text)) &&
            primary.Lines[0].Bounds == new RectangleF(12, 8, 83, 9) &&
            primary.Lines[1].RecognitionClipBounds == new RectangleF(9, 23, 109, 17) &&
            ReferenceEquals(primary.Lines[2], intact) && ReferenceEquals(primary.Lines[3], protectedLine) &&
            primary.ProtectedGraphics.Count == 1 && primary.RawText == "raw" && primary.RecoveryPasses == 2,
            "One focused batch preserves order, literal spacing, leading zeroes, source geometry, and the protected caret");

        static OfflineOcrEngine.Response?[] ReplyInOrder(Rectangle firstCrop, Rectangle secondCrop) =>
            [Reply(firstCrop), Reply(secondCrop)];

        Task<bool> Run(Func<Rectangle, Rectangle, OfflineOcrEngine.Response?[]> reply,
            CancellationToken token = default) =>
            OfflineOcrEngine.RecoverFragmentedRowsBatchAsync(primary, size, pixels, (crops, _) =>
            {
                batches++;
                Check(crops.Length == 2 && crops[0].Width == 93 && crops[1].Width == 109 &&
                    crops.All(crop => crop.Height == 17 && crop.Gray.Length == crop.Width * crop.Height &&
                        crop.Gray[4 * crop.Width + 3] == 20),
                    "The batch receives exactly the two original source crops in raster order");
                var firstCrop = new Rectangle(9, 4, crops[0].Width, crops[0].Height);
                var secondCrop = new Rectangle(9, 23, crops[1].Width, crops[1].Height);
                return Task.FromResult<OfflineOcrEngine.Response?[]?>(reply(firstCrop, secondCrop));
            }, token);

        void PaintRows(int secondColumn)
        {
            Array.Fill(pixels, (byte)255);
            Paint(12, 8, 30);
            Paint(secondColumn, 8, 95 - secondColumn);
            Paint(12, 27, 66);
            Paint(84, 27, 27);
            Paint(12, 46, 83);
            Paint(12, 65, 83);
            Array.Fill(pixels, (byte)20, 19 * size.Width + 76, 4);
        }

        void Paint(int left, int top, int width)
        {
            for (int y = top; y < top + 9; y++)
                Array.Fill(pixels, (byte)20, y * size.Width + left, width);
        }
    }

    private static TextLineRegion Fragment(string text, int left, int top, int width) =>
        new() { Text = text, Bounds = new RectangleF(left, top, width, 9) };

    private static OfflineOcrEngine.Response Reply(Rectangle crop, bool disagreement = false, bool wrongDigit = false)
    {
        var panel = new OfflineOcrEngine.Box(0, 0, crop.Width, crop.Height);
        var first = new OfflineOcrEngine.Word(wrongDigit ? "TEST-0008.pdf" : "TEST-0007.pdf", new OfflineOcrEngine.Box(3, 4, 83, 9));
        OfflineOcrEngine.Word[] words = crop.Top == 4 ? [first] :
            [new("TEST-0007", new(3, 4, 66, 9)), new(".pdf", new(75, 4, 27, 9))];
        var winner = new OfflineOcrEngine.Row(string.Join(" ", words.Select(word => word.Text)), panel, words, .99, 5);
        if (!disagreement) return new OfflineOcrEngine.Response("gap-anchor", panel, [winner]);
        var other = winner with { Text = "TEST-0007 .pdf", Agreement = 4 };
        return new OfflineOcrEngine.Response("gap-anchor", panel, [winner, other]);
    }
}
