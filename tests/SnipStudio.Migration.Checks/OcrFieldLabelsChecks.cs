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
