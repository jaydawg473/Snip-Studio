using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckCorroboratedFileSizeUnits()
    {
        var size = new Size(530, 172);
        var gray = new byte[size.Width * size.Height];
        Array.Fill(gray, (byte)255);
        var primary = new TextRecognitionResult { Available = true, RawText = "Unmodified OCR evidence" };
        TextLineRegion anchor = AddRow("1", "KB", 12);
        TextLineRegion exact = AddRow("1,029", "K8", 34);
        TextLineRegion selected = AddRow("0368", "KS", 56, background: 228, dark: 35);
        TextLineRegion different = AddRow("28", "K8", 78, different: true);
        TextLineRegion protectedCell = AddRow("115", "K8", 100);
        TextLineRegion outside = AddRow("46", "K8", 122, offset: 20);
        TextLineRegion wrongTypeOfCode = AddRow("AB", "K8", 144);
        primary.ProtectedGraphics.Add(protectedCell.Words[1].Bounds);
        TextLineRegion[] original = primary.Lines.ToArray();
        RectangleF[] originalBounds = original.SelectMany(line => line.Words.Select(word => word.Bounds)).ToArray();
        primary.Text = string.Join(Environment.NewLine, original.Select(line => line.Text));
        string originalText = primary.Text;

        Expect<OperationCanceledException>(() => OfflineOcrEngine.RecoverCorroboratedFileSizeUnits(primary, size,
                gray, anchor, new CancellationToken(canceled: true)),
            "Canceled size unit verification stops before applying any changes");
        Check(primary.Text == originalText && exact.Text == "1,029 K8" && selected.Text == "0368 KS",
            "Cancellation leaves primary text and file size cells unchanged");

        int corrected = OfflineOcrEngine.RecoverCorroboratedFileSizeUnits(primary, size, gray, anchor, CancellationToken.None);
        Check(corrected == 2 && exact.Text == "1,029 KB" && selected.Text == "0368 KB" &&
              exact.Words[1].Text == "KB" && selected.Words[1].Text == "KB",
            "Independently verified KB glyphs corroborate identical and tinted units without changing the file size digits");
        Check(different.Text == "28 K8" && protectedCell.Text == "115 K8" && outside.Text == "46 K8" &&
              wrongTypeOfCode.Text == "AB K8",
            "Different ink, a graphic, a different column and a nonnumeric code cannot inherit a verified unit");
        Check(primary.Lines.SequenceEqual(original) &&
              primary.Lines.SelectMany(line => line.Words.Select(word => word.Bounds)).SequenceEqual(originalBounds) &&
              primary.Text.Split(Environment.NewLine).Contains("0368 KB") && primary.RawText == "Unmodified OCR evidence",
            "Unit correction changes the recognized strings with original ordering, word bounds and raw OCR evidence intact");
        Check(OfflineOcrEngine.RecoverCorroboratedFileSizeUnits(primary, size, gray, anchor, CancellationToken.None) == 0,
            "Rereading an already reviewed file size column is idempotent");

        TextLineRegion AddRow(string amount, string unit, int y, int background = 255, int dark = 109,
            bool different = false, int offset = 0)
        {
            var date = new TextLineRegion { Text = "12/2/2026 9:56 AM", Bounds = new RectangleF(180, y, 89, 10) };
            date.Words.AddRange([Word("12/2/2026", 180, y, 55), Word("9:56", 240, y, 18), Word("AM", 260, y, 9)]);
            var type = new TextLineRegion { Text = "Application", Bounds = new RectangleF(309, y, 77, 10) };
            type.Words.Add(Word(type.Text, 309, y, 77));
            var cell = new TextLineRegion { Text = amount + " " + unit, Bounds = new RectangleF(445 + offset, y, 35, 9) };
            cell.Words.AddRange([Word(amount, 445 + offset, y, 18), Word(unit, 467 + offset, y, 13)]);
            primary.Lines.AddRange([date, type, cell]);

            for (int row = 0; row < 9; row++)
                for (int x = 0; x < 13; x++)
                {
                    bool stroke = x is 0 or 7 || x == 12 && row % 4 != 0 ||
                        x is >= 8 and <= 11 && row % 4 == 0 || x < 6 && x == Math.Abs(row - 4);
                    int opacity = stroke ? 255 : (x + row) % 6 == 0 ? 50 : 0;
                    if (different && x == 7 && row == 4) opacity = 0;
                    gray[(y + row) * size.Width + 467 + x + offset] =
                        (byte)(background - ((background - dark) * opacity + 127) / 255);
                }
            return cell;
        }

        static TextWordRegion Word(string text, int x, int y, int width) =>
            new() { Text = text, Bounds = new RectangleF(x, y, width, 9) };
    }
}
