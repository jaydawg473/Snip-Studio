using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrChoiceForms()
    {
        CheckOcrDrawnClose();
        static TextRecognitionResult Sample(bool hole = false, bool clipped = false)
        {
            using var image = new Bitmap(600, 320);
            var read = new TextRecognitionResult { Available = true, RawText = "native order" };
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.Gainsboro);
                g.DrawIcon(SystemIcons.Information, new Rectangle(24, 17, 34, 34));
                g.FillRectangle(Brushes.RoyalBlue, 32, 198, 15, 15);
                g.DrawLines(Pens.White, new Point[] { new(35,205), new(38,209), new(43,202) });
            }
            for (int y = 0; y < 15; y++)
            for (int x = 0; x < 15; x++)
            {
                int r2 = (x-7)*(x-7) + (y-7)*(y-7);
                if (r2 > 56) continue;
                image.SetPixel(32+x, 154+y, r2 < 9 ? (hole ? Color.Gainsboro : Color.White) : Color.RoyalBlue);
                image.SetPixel(218+x, 154+y, r2 < 36 ? Color.WhiteSmoke : Color.DimGray);
            }
            Add("Summary", 72, 26, new Rectangle(26, 19, 30, 30));
            Add("Job", 28, 72);
            Add("13", 28, 110);
            Add("Accept", 52, 154, new Rectangle(32, 154, 15, 15));
            Add("Remember", 52, 198);
            Add("Grade", 210, 72);
            Add("A", 210, 110);
            Add("Defer", 238, 154, new Rectangle(218, 154, 15, 15));
            Add("Apply", 350, 274);
            Add("Back", 463, 274);
            if (clipped) read.Lines[3].RecognitionClipBounds = new Rectangle(28,150,114,22);
            read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            OcrFontProof.ProtectFormChoices(read, image, CancellationToken.None);
            return read;

            void Add(string label, int x, int y, Rectangle mark = default)
            {
                var bounds = new Rectangle(x, y, label.Length*9, 15);
                var line = new TextLineRegion { Text = label, Bounds = bounds };
                if (!mark.IsEmpty)
                {
                    line.Text = "O " + label;
                    line.Bounds = Rectangle.Union(mark, bounds);
                    line.Words.Add(new TextWordRegion { Text = "O", Bounds = mark });
                }
                line.Words.Add(new TextWordRegion { Text = label, Bounds = bounds });
                read.Lines.Add(line);
            }
        }

        var sample = Sample();
        Check(sample.RawText == "native order" && sample.ProtectedGraphics.Count == 4 &&
            sample.Lines[0].Text == "Summary" && sample.Lines[0].Bounds.Left == 72 &&
            sample.Lines[0].ExcludedGraphicBounds.Width == 34 &&
            sample.Lines[3].Words.Single().Text == "Accept" && sample.Lines[7].Text == "Defer" &&
            sample.Lines[4].ExcludedGraphicBounds.Left == 32,
            "A cropped icon and both radio states are graphics, with an unrecognized checkbox protected too");
        var order = Enumerable.Range(0, sample.Lines.Count).OrderBy(i => sample.Lines[i].Bounds.Top).ToArray();
        Check(OcrFontProof.TryOrderChoiceForm(sample, order) && order.Select(i => sample.Lines[i].Text)
            .SequenceEqual(["Summary", "Job", "Grade", "13", "A", "Accept", "Defer", "Remember", "Apply", "Back"]),
            "Protected choices, aligned fields and detached actions justify row order");
        foreach (var skipped in new[] { Sample(hole: true), Sample(clipped: true) })
            Check(skipped.Lines[3].Text == "O Accept" && skipped.Lines[7].Text == "O Defer" &&
                !OcrFontProof.TryOrderChoiceForm(skipped, order),
                "A paper-coloured hole or clipped peer preserves both O tokens and provider order");
    }

    private static void CheckOcrDrawnClose()
    {
        static TextRecognitionResult Sample(bool buttons = true, bool damaged = false)
        {
            using var image = new Bitmap(440, 190);
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.AliceBlue);
                if (buttons)
                {
                    g.DrawRectangle(Pens.SlateGray, 28, 136, 170, 32);
                    g.DrawRectangle(Pens.SlateGray, 232, 136, 170, 32);
                }
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var pen = new Pen(Color.DarkSlateGray, 2);
                g.DrawLine(pen, 405, 20, 419, 34);
                g.DrawLine(pen, 419, 20, 405, 34);
            }
            if (damaged) image.SetPixel(412, 27, Color.Magenta);
            var read = new TextRecognitionResult { Available = true, RawText = "x" };
            Add("Layout", 25, 19, 67, 16);
            Add("6 x 8", 24, 68, 48, 16);
            Add("Apply", 93, 145, 40, 14);
            Add("Today", 317, 20, 40, 14);
            Add("Skip", 302, 145, 30, 14);
            Add("x", 405, 20, 15, 15);
            OcrFontProof.ProtectFormChoices(read, image, CancellationToken.None);
            return read;

            void Add(string text, int x, int y, int width, int height)
            {
                var bounds = new Rectangle(x, y, width, height);
                var line = new TextLineRegion { Text = text, Bounds = bounds };
                line.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
                read.Lines.Add(line);
            }
        }

        var read = Sample();
        Check(read.Lines.Select(l => l.Text).SequenceEqual(["Layout", "Today", "6 x 8", "Apply", "Skip"]) &&
            read.IsCaptionedDialog && read.RawText == "x" && read.ProtectedGraphics.Single().Contains(412, 27),
            "A drawn close button stays protected while its header metadata and real text read in row order");
        foreach (var kept in new[] { Sample(buttons: false), Sample(damaged: true) })
            Check(kept.Lines.Count == 6 && kept.Lines[^1].Text == "x" && !kept.IsCaptionedDialog,
                "A mismatched cross or missing button row preserves a possible literal x and native order");
    }
}
