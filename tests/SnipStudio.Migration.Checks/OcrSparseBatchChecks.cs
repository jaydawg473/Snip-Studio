using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;
using OcrBox = SnipStudio.WinUI.Backend.OfflineOcrEngine.Box;
using OcrResponse = SnipStudio.WinUI.Backend.OfflineOcrEngine.Response;
using OcrRow = SnipStudio.WinUI.Backend.OfflineOcrEngine.Row;
using OcrWord = SnipStudio.WinUI.Backend.OfflineOcrEngine.Word;
using SparseColumn = SnipStudio.RecognizedTextRecovery.SparseColumnRecovery;

internal static partial class Program
{
    private static async Task CheckSparseOcrBatchesAsync()
    {
        const int rowCount = 42, nameLeft = 43, dateLeft = 342, rowHeight = 12;
        const string date = "11/23/2026 4:38 PM", raw = "Original provider result";
        const string unsolicited = "Wrong 0099.pdf";
        Size size = new(540, 800);
        string[] names = Enumerable.Range(0, rowCount)
            .Select(row => row % 5 == 0 ? "Asset 0007.pdf" : $"Item {row:0000}.pdf").ToArray();
        int[] knownNames = [0, 1, 2, 40, 41];
        int[] missingNames = Enumerable.Range(0, rowCount).Except(knownNames).ToArray();

        var (complete, plan) = CreateFixture();
        var visited = new List<int>();
        int batches = 0;
        await OfflineOcrEngine.RecoverSparseBatchesAsync(complete, plan, size, (batch, slots, token) =>
        {
            token.ThrowIfCancellationRequested();
            Check(slots.Length is > 0 and <= 24, "Each sparse OCR request respects the worker's slot limit");
            int[] rows = ReadSlotIndices(slots);
            visited.AddRange(rows);
            OcrRow[] reply = rows.Select(index => WorkerLine(names[index], index)).ToArray();
            if (batches++ == 0)
            {
                int outside = missingNames.First(index => !rows.Contains(index));
                // A geometrically plausible row from a different batch must not
                // take the place of the result from its own requested read.
                reply = [.. reply, WorkerLine(unsolicited, outside)];
            }
            else Check(!complete.Lines.Any(line => line.Text == unsolicited),
                "A worker response cannot populate a slot outside its request");
            return Task.FromResult<OcrResponse?>(Response(batch, reply));
        }, CancellationToken.None);

        Check(batches >= 2 && visited.SequenceEqual(missingNames),
            "Dense OCR schedules every missing row exactly once and in source order, including rows after slot 24");
        string[] expected = [.. names, .. Enumerable.Repeat(date, rowCount)];
        AssertExact(complete, expected, "All recognized names, repeated filenames and dates retain literal text and column order");

        var (interrupted, interruptedPlan) = CreateFixture();
        using var budget = new CancellationTokenSource();
        int readCount = 0;
        int[] accepted = [];
        await ExpectAsync<OperationCanceledException>(() => OfflineOcrEngine.RecoverSparseBatchesAsync(
            interrupted, interruptedPlan, size, (batch, slots, token) =>
            {
                if (readCount++ == 0)
                {
                    accepted = ReadSlotIndices(slots);
                    return Task.FromResult<OcrResponse?>(Response(batch,
                        accepted.Select(index => WorkerLine(names[index], index)).ToArray()));
                }

                budget.Cancel();
                return Task.FromCanceled<OcrResponse?>(token);
            }, budget.Token), "A later sparse OCR request observes the time budget cancellation");
        Check(readCount == 2 && accepted.Length is > 0 and <= 24, "The timeout occurred after a nonempty verified batch");
        string[] partialExpected = [.. knownNames.Concat(accepted).Order().Select(index => names[index]),
            .. Enumerable.Repeat(date, rowCount)];
        AssertExact(interrupted, partialExpected, "A timeout preserves verified earlier rows and leaves unread rows absent");

        (TextRecognitionResult, SparseColumn) CreateFixture()
        {
            var primary = new TextRecognitionResult { Available = true, Language = "en-US", RawText = raw };
            foreach (int index in knownNames) primary.Lines.Add(NativeLine(names[index], nameLeft, index, 76));
            for (int index = 0; index < rowCount; index++) primary.Lines.Add(NativeLine(date, dateLeft, index, 108));
            primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(line => line.Text));
            var detected = RecognizedTextRecovery.FindSparseColumnRecovery(primary, size, CancellationToken.None, reviewExisting: true);
            Check(detected is not null && detected.MissingRows.Count == missingNames.Length && detected.MissingRows.Count > 24,
                "A real sparse-column plan retains more missing rows than one worker request can read");
            return (primary, detected!);
        }

        int[] ReadSlotIndices(OcrBox[] slots) => slots.Select(slot => missingNames.Single(index =>
            Top(index) >= slot.Y && Top(index) + rowHeight <= slot.Y + slot.Height)).ToArray();

        void AssertExact(TextRecognitionResult primary, string[] lines, string label)
        {
            Check(primary.Lines.Select(line => line.Text).SequenceEqual(lines) &&
                  primary.Text == string.Join(Environment.NewLine, lines) && primary.RawText == raw, label);
        }

        static int Top(int index) => 20 + index * 18;

        TextLineRegion NativeLine(string text, int x, int row, int width)
        {
            RectangleF bounds = new(x, Top(row), width, rowHeight);
            var line = new TextLineRegion { Text = text, Bounds = bounds };
            line.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
            return line;
        }

        static OcrResponse Response(SparseColumn batch, OcrRow[] rows)
        {
            Rectangle panel = batch.Column;
            return new OcrResponse("sparse-column", new OcrBox(panel.X, panel.Y, panel.Width, panel.Height), rows);
        }

        OcrRow WorkerLine(string text, int row)
        {
            var bounds = new OcrBox(nameLeft, Top(row), 76, rowHeight);
            return new OcrRow(text, bounds, [new OcrWord(text, bounds)], .999, 3);
        }
    }
}
