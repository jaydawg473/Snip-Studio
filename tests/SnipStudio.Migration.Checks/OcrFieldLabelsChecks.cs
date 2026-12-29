using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrFieldLabels()
    {
        static TextRecognitionResult Sample(bool protect = false, bool rules = true, bool alter = false)
        {
            string[] labels = ["From", "By", "Group"];
            string[] values = ["Zone 2", "Casey", "Second shift"];
            var read = new TextRecognitionResult { Available = true, RawText = "provider" };
            using var image = new Bitmap(400, 136);
            using (var draw = Graphics.FromImage(image))
            using (var format = StringFormat.GenericTypographic)
            using (var font = new Font("Segoe UI", 14, GraphicsUnit.Pixel))
            {
                draw.Clear(Color.White);
                draw.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                for (int i = 0; i < labels.Length; i++)
                {
                    int y = 10 + 40*i;
                    draw.DrawString(labels[i], font, Brushes.Black, 20, y, format);
                    draw.DrawString(values[i], font, Brushes.Black, 110, y, format);
                    if (rules) draw.DrawLine(Pens.LightGray, 8, y+27, 380, y+27);
                    if (i != 1) Add(labels[i], new Rectangle(20, y+3, 48, 14));
                    Add(values[i], new Rectangle(110, y+3, 86, 14));
                }
            }
            if (protect) read.ProtectedGraphics.Add(new Rectangle(19, 48, 38, 21));
            if (alter) image.SetPixel(22, 56, Color.Magenta);
            read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            OcrFontProof.RecoverFieldLabels(read, image, CancellationToken.None);
            return read;

            void Add(string text, Rectangle bounds)
            {
                var line = new TextLineRegion { Text = text, Bounds = bounds };
                line.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
                read.Lines.Add(line);
            }
        }

        var restored = Sample();
        Check(restored.Lines.Select(l => l.Text).SequenceEqual(["From", "Zone 2", "By", "Casey", "Group", "Second shift"]) &&
            restored.RawText == "provider" && restored.Lines[2].Words.Single().Bounds == restored.Lines[2].Bounds &&
            restored.Lines[2].Bounds.Right < 55, "A verified short field label is independently selectable before its own value");
        Check(Sample(protect: true).Lines.Count == 5 && Sample(rules: false).Lines.Count == 5 &&
            Sample(alter: true).Lines.Count == 5, "Protected, unruled and changed raster labels are left alone");
        CheckOcrFolderRows();
        CheckOcrChoiceForms();
        CheckUnderlinedFields();
    }

    private static void CheckUnderlinedFields()
    {
        const string first = "engineering@shop.ag";
        const string second = "luna@cell.biz; staff@floor.ag";
        static TextRecognitionResult Sample(bool altered = false, bool protect = false, bool reverse = false)
        {
            using var image = new Bitmap(420, 192);
            image.SetResolution(96, 96);
            var read = new TextRecognitionResult { Available = true, RawText = "provider" };
            string address = reverse ? "service@floor.aq" : first;
            using (var draw = Graphics.FromImage(image))
            using (var fmt = (StringFormat)StringFormat.GenericTypographic.Clone())
            using (var label = new Font("Segoe UI", 13, GraphicsUnit.Pixel))
            using (var link = new Font("Segoe UI", 13, FontStyle.Underline, GraphicsUnit.Pixel))
            using (var textInk = new SolidBrush(Color.Black))
            using (var linkInk = new SolidBrush(Color.Navy))
            {
                draw.Clear(Color.White);
                draw.TextRenderingHint = TextRenderingHint.AntiAlias;
                fmt.FormatFlags |= StringFormatFlags.NoWrap;
                fmt.LineAlignment = fmt.Alignment = StringAlignment.Center;
                draw.DrawString("At", label, textInk, new RectangleF(60, 10, 60, 28), fmt);
                draw.DrawString("By", label, textInk, new RectangleF(60, 48, 60, 28), fmt);
                fmt.Alignment = StringAlignment.Near;
                draw.DrawString(address, link, linkInk, new RectangleF(140, 10, 260, 28), fmt);
                draw.DrawString(second, link, linkInk, new RectangleF(140, 48, 260, 28), fmt);
                draw.DrawString("Save", label, textInk, new RectangleF(10, 48, 45, 28), fmt);
                draw.DrawString("Topic", label, textInk, new RectangleF(65, 86, 50, 28), fmt);
                draw.DrawString("Testing", label, textInk, new RectangleF(140, 86, 80, 28), fmt);
                draw.Flush();
                Add("Save", 10, 57, 32);
                Add("At", 81, 19, 18);
                Add("by", 81, 57, 18);
                Add("Topic", 65, 95, 38);
                Add(reverse ? "service@floor.ag" : "engineering@shop.aq", 140, 19,
                    draw.MeasureString(address, link, 1024, fmt).Width);
                Add("luna@cell.biz: staff@floor.aq", 140, 57, draw.MeasureString(second, link, 1024, fmt).Width);
                Add("Testing", 140, 95, 48);
            }
            if (altered) image.SetPixel(151, 62, Color.Magenta);
            if (protect) read.ProtectedGraphics.Add(new Rectangle(140, 20, 20, 9));
            read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            OcrFontProof.RecoverFieldLabels(read, image, CancellationToken.None);
            return read;

            void Add(string value, int x, int y, float width)
            {
                var line = new TextLineRegion { Text = value, Bounds = new RectangleF(x, y, width, 13) };
                foreach (var word in value.Split(' '))
                    line.Words.Add(new TextWordRegion { Text = word, Bounds = line.Bounds });
                read.Lines.Add(line);
            }
        }
        static void CheckReading(bool reverse)
        {
            var restored = Sample(reverse: reverse);
            string expected = reverse ? "service@floor.aq" : first;
            Check(restored.Lines.Select(l => l.Text).SequenceEqual(["At", expected, "Save", "By", second, "Topic", "Testing"]),
                $"Centered labels and underlined addresses reproduce the exact header for {expected}. Read {restored.Text}");
            Check(restored.Text == string.Join(Environment.NewLine, restored.Lines.Select(l => l.Text)) &&
                restored.Lines[4].Words.Select(w => w.Text).SequenceEqual(second.Split(' ')) &&
                restored.RawText == "provider",
                "Address recovery preserves native text, editable words and punctuation in reading order");
        }
        CheckReading(false);
        CheckReading(true);
        foreach (var read in new[] { Sample(altered: true), Sample(protect: true) })
            Check(read.Lines[0].Text == "Save" && read.Lines[2].Text == "by" &&
                read.Lines[4].Text == "engineering@shop.aq" && read.Lines[5].Text.Contains(':'),
                "Overlapping graphics and changed link pixels prevent partial address corrections or reordering");
        CheckReading(true);
        CheckReading(false);
    }

    private static void CheckOcrFolderRows()
    {
        string[] folders = [@"C:\Parts\", @"Q:\Factory\Room 4\", @"M:\North\Area_04-82\",
            @"R:\Parts\Case [draft]\", @"\\depot\packing\", @"T:\Orders\"];
        const string prefix = @"R:\Parts\Case";
        TextRecognitionResult Sample(bool protect = false, bool unrelated = false)
        {
            var read = new TextRecognitionResult
            {
                Available = true, RawText = "provider", RecoveryRawText = @"[draftl\"
            };
            using var image = new Bitmap(420, 220);
            using (var draw = Graphics.FromImage(image))
            using (var format = StringFormat.GenericTypographic)
            using (var font = new Font("Segoe UI", 14, GraphicsUnit.Pixel))
            {
                draw.Clear(Color.White);
                draw.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                for (int i = 0; i < folders.Length; i++)
                {
                    int y = 10 + 34*i;
                    string raster = unrelated && i == 2 ? @"M:\North\receipt.pdf" :
                        unrelated && i == 3 ? prefix : folders[i];
                    draw.DrawString(raster, font, Brushes.MidnightBlue, 28, y, format);
                    if (i == 2) continue;
                    string text = i == 3 ? prefix : raster;
                    float width = draw.MeasureString(text, font, 4096, format).Width;
                    var bounds = new RectangleF(28, y+4, width, 13);
                    var line = new TextLineRegion { Text = text, Bounds = bounds };
                    line.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
                    read.Lines.Add(line);
                }
            }
            if (protect) read.ProtectedGraphics.Add(new Rectangle(32, 83, 42, 52));
            read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            OcrFontProof.RecoverPathList(read, image, CancellationToken.None);
            return read;
        }

        var restored = Sample();
        Check(restored.Lines.Select(l => l.Text).SequenceEqual(folders) &&
            restored.Text == string.Join(Environment.NewLine, folders) &&
            restored.RawText == "provider" && restored.RecoveryRawText == @"[draftl\" &&
            restored.Lines[2].Words.Single().Bounds == restored.Lines[2].Bounds &&
            restored.Lines[3].Words.Select(w => w.Text).SequenceEqual([prefix, @"[draft]\"]),
            "Folder lists recover independently verified drive rows and split trailing words in reading order");
        foreach (var skipped in new[] { Sample(protect: true), Sample(unrelated: true) })
            Check(skipped.Lines.Count == 5 && skipped.Lines[2].Text == prefix,
                "A protected row, unrelated file or detached reread without ink cannot complete a folder list");
    }
}
