using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckFileSizeAmountRecovery()
    {
        var size = new Size(460, 178);
        byte[] gray = new byte[size.Width * size.Height];
        Array.Fill(gray, (byte)255);
        var source = new TextRecognitionResult { Available = true, RawText = "Provider output" };
        TextLineRegion firstSize = AddRow("15", "15", 20);
        TextLineRegion secondSize = AddRow("95", "95", 46);
        TextLineRegion target = AddRow("730", "750", 72);
        TextLineRegion genuineThree = AddRow("830", "830", 98);
        TextLineRegion leadingZero = AddRow("030", "030", 124);
        AddRow("56", "56", 150);
        source.Text = string.Join(Environment.NewLine, source.Lines.Select(line => line.Text));
        int targetIndex = source.Lines.IndexOf(target);
        var reviews = OfflineOcrEngine.FindFileSizeAmountReviews(source, size, gray, CancellationToken.None);
        Check(reviews.Count == 1 && ReferenceEquals(reviews[0].Cell, target) && reviews[0].Position == 1 &&
            reviews[0].Digit == '5', "Only an amount with conflicting repeated source glyphs receives a focused review");

        var review = reviews[0];
        OfflineOcrEngine.Response first = Reply("gap-anchor", review.Crop.Width, 10, "750 KB",
            [new("750", Box(372, 72, 18)), new("KB", Box(394, 72, 13))]);
        OfflineOcrEngine.Response second = Reply("gap-row", 310, 6, "750KB", [new("750KB", Box(372, 72, 35))]);
        OfflineOcrEngine.Response disagreed = Reply("gap-row", 310, 6, "730KB", [new("730KB", Box(372, 72, 35))]);
        Check(!OfflineOcrEngine.CorrectFileSizeAmount(source, review, first, disagreed) && target.Text == "730 KB",
            "A differing independent review leaves the originally recognized amount untouched");

        source.ProtectedGraphics.Add(target.Bounds);
        Check(OfflineOcrEngine.FindFileSizeAmountReviews(source, size, gray, CancellationToken.None).Count == 0 &&
            !OfflineOcrEngine.CorrectFileSizeAmount(source, review, first, second),
            "Protected source graphics block amount review and replacement");
        source.ProtectedGraphics.Clear();

        RectangleF originalBounds = target.Bounds;
        Check(OfflineOcrEngine.CorrectFileSizeAmount(source, review, first, second) && target.Text == "750 KB" &&
            target.Words[0].Text == "750" && target.Bounds == originalBounds && source.Lines.IndexOf(target) == targetIndex &&
            firstSize.Text == "15 KB" && secondSize.Text == "95 KB" && genuineThree.Text == "830 KB" &&
            leadingZero.Text == "030 KB" && source.RawText == "Provider output" &&
            source.Text.Split(Environment.NewLine)[targetIndex] == "750 KB",
            "Two verified reads repair only the conflicting digit while preserving cell order, bounds, and other amounts");
        Check(!OfflineOcrEngine.CorrectFileSizeAmount(source, review, first, second) &&
            OfflineOcrEngine.FindFileSizeAmountReviews(source, size, gray, CancellationToken.None).Count == 0,
            "An obsolete plan cannot replace the corrected amount again");

        OfflineOcrEngine.Box Box(int x, int y, int width) => new(x - review.Crop.X, y - review.Crop.Y, width, 9);
        OfflineOcrEngine.Response Reply(string kind, int width, int count, string text, OfflineOcrEngine.Word[] words) =>
            new(kind, new(0, 0, width, review.Crop.Height),
                [new(text, new(2, 2, width - 4, review.Crop.Height - 4), words, .999, count)]);

        TextLineRegion AddRow(string recognized, string actual, int y)
        {
            source.Lines.Add(Line(150, y, ("12/2/2026", 56), ("9:56", 27), ("AM", 16)));
            source.Lines.Add(Line(275, y, ("Application", 56)));
            int start = 390 - recognized.Length * 6;
            var cell = new TextLineRegion { Text = recognized + " KB", Bounds = new RectangleF(start, y, 407 - start, 9) };
            cell.Words.Add(new TextWordRegion { Text = recognized, Bounds = new RectangleF(start, y, recognized.Length * 6, 9) });
            cell.Words.Add(new TextWordRegion { Text = "KB", Bounds = new RectangleF(394, y, 13, 9) });
            source.Lines.Add(cell);
            for (int index = 0; index < actual.Length; index++)
                for (int row = 0; row < 9; row++)
                {
                    gray[(y + row) * size.Width + start + index * 6] = 45;
                    gray[(y + row) * size.Width + start + index * 6 + 1 + (row + actual[index] - '0') % 5] = 55;
                    if (actual[index] >= '5') gray[(y + row) * size.Width + start + index * 6 + 1] = 90;
                }
            for (int row = 0; row < 9; row++)
            {
                gray[(y + row) * size.Width + 394] = 60;
                gray[(y + row) * size.Width + 401 + row % 4] = 85;
                gray[(y + row) * size.Width + 406] = 60;
            }
            return cell;
        }

        static TextLineRegion Line(int x, int y, params (string Text, int Width)[] words)
        {
            var line = new TextLineRegion { Text = string.Join(" ", words.Select(word => word.Text)),
                Bounds = new RectangleF(x, y, words.Sum(word => word.Width), 9) };
            foreach (var word in words)
            {
                line.Words.Add(new TextWordRegion { Text = word.Text, Bounds = new RectangleF(x, y, word.Width, 9) });
                x += word.Width;
            }
            return line;
        }
    }
}
