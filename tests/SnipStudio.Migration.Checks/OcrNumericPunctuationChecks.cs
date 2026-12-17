using System.Drawing;
using SnipStudio.WinUI.Backend;
using Line = global::SnipStudio.TextLineRegion;
using Result = global::SnipStudio.TextRecognitionResult;

internal static partial class Program
{
    private static void CheckOcrNumericPunctuation()
    {
        using var image = new Bitmap(180, 42);

        static Result Read(string text, params (string Text, int X, int Width)[] tokens)
        {
            var read = new Result { Available = true, Text = text, RawText = text };
            var line = new Line { Text = text };
            foreach (var (word, x, width) in tokens)
            {
                var bounds = new RectangleF(x, 8, width, 12);
                line.Words.Add(new() { Text = word, Bounds = bounds });
                line.Bounds = line.Bounds.IsEmpty ? bounds : RectangleF.Union(line.Bounds, bounds);
            }
            read.Lines.Add(line);
            return read;
        }

        // Measure controlled ink and whitespace on both polarities without
        // relying on a particular machine's installed typefaces or DPI.
        Result Counts(int gap, bool minus, bool dark)
        {
            using var g = Graphics.FromImage(image);
            g.Clear(dark ? Color.Black : Color.White);
            var ink = dark ? Brushes.White : Brushes.Black;
            g.FillRectangle(ink, 44, 13, 7, 2);
            g.FillRectangle(ink, 47, 10, 2, 8);
            g.FillRectangle(ink, 53, 8, 6, 12);
            g.FillRectangle(ink, 61, 8, 6, 12);
            g.FillRectangle(ink, 67 + gap, minus ? 13 : 8, 5, minus ? 2 : 12);
            g.FillRectangle(ink, 74 + gap, 8, 6, 12);
            return Read("Diff +09-2", ("Diff", 4, 30), ("+09-2", 44, 36 + gap));
        }
        int Recover(Result read) => OcrNumericPunctuation.Recover(read, image, CancellationToken.None);
        foreach (bool dark in new[] { false, true })
        {
            var read = Counts(6, true, dark);
            Check(Recover(read) == 1 && read.Text == "Diff +09 -2" && read.RawText == "Diff +09-2" &&
                read.Lines[0].Words[1].Text == "+09 -2" && read.Lines[0].Words[1].Bounds.X == 44 &&
                Recover(read) == 0, "An ink-backed space separates counters, preserving digits, bounds and raw text");
        }
        Check(Recover(Counts(1, true, false)) == 0 && Recover(Counts(6, false, false)) == 0,
            "Do not split compact arithmetic or a gap that does not precede a visible minus");
        var protectedRead = Counts(6, true, true);
        protectedRead.ProtectedGraphics.Add(new RectangleF(71, 8, 9, 12));
        Check(Recover(protectedRead) == 0, "Keep protected regions intact");

        Result Amount(int gap)
        {
            using var g = Graphics.FromImage(image);
            g.Clear(Color.White);
            int x = 10;
            foreach (char c in "$4,051.32")
            {
                bool mark = c is ',' or '.';
                if (c == ',') x += gap;
                int width = mark ? 2 : 6;
                g.FillRectangle(Brushes.Black, x, mark ? 17 : 8, width, mark ? 3 : 12);
                x += width + 1;
            }
            return Read("$4 ,051.32", ("$4", 10, 13), (",051.32", 24 + gap, x - 25 - gap));
        }
        var money = Amount(1);
        Check(Recover(money) == 1 && money.Text == "$4,051.32" && money.Lines[0].Words[1].Text == ",051.32" &&
            money.RawText == "$4 ,051.32" && Recover(money) == 0, "Remove only a phantom space before the grouping mark");
        Check(Recover(Amount(6)) == 0 && Recover(Read("4 ,051.32", ("4 ,051.32", 10, 56))) == 0,
            "Preserve visible whitespace and ambiguous non-currency numbers");
        Result Fee(int gap)
        {
            using var g = Graphics.FromImage(image);
            g.Clear(Color.White);
            g.FillRectangle(Brushes.Black, 90, 13, 7, 2);
            g.FillRectangle(Brushes.Black, 93, 10, 2, 8);
            g.FillRectangle(Brushes.Black, 97 + gap, 8, 18, 12);
            return Read("39.50 CAD +fee (5%)", ("39.50", 4, 39), ("CAD", 50, 26),
                ("+fee", 90, 25 + gap), ("(5%)", 130, 35));
        }
        var fee = Fee(4);
        Check(Recover(fee) == 1 && fee.Text == "39.50 CAD + fee (5%)" && Recover(Fee(1)) == 0,
            "Require a measured gap after a currency surcharge plus");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        bool interrupted = false;
        var unmodified = Counts(6, true, false);
        try { OcrNumericPunctuation.Recover(unmodified, image, canceled.Token); }
        catch (OperationCanceledException) { interrupted = true; }
        Check(interrupted && unmodified.Text == unmodified.RawText, "Cancellation leaves the input untouched");
    }
}
