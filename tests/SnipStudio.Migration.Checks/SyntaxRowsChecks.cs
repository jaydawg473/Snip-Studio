using System.Drawing;
using System.Drawing.Text;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckSyntaxRows()
    {
        using var image = new Bitmap(471, 207);
        using var font = new Font("Cascadia Mono", 17, GraphicsUnit.Pixel);
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        const int first = 29, pitch = 25;
        string[] rows = ["fix(a, b);", "let path = \"B\";", "if test[2] >= 9:", "cost -= price[i]",
            "set(key[7], 2);", "print(value);"];
        int[] indent = [0, 0, 2, 4, 2, 0];
        TextRecognitionResult Render()
        {
            var read = new TextRecognitionResult { Available = true, Language = "en-US" };
            using var g = Graphics.FromImage(image);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.White);
            g.FillRectangle(Brushes.LightGray, 0, 0, image.Width, 22);
            g.FillRectangle(Brushes.SteelBlue, 0, 185, image.Width, 22);
            g.DrawLine(Pens.Silver, 19, 26, 19, 181);
            g.FillRectangle(Brushes.AliceBlue, 19, first + 2 * pitch, 446, pitch);
            var cell = TextRenderer.MeasureText(g, "M", font, Size.Empty, flags);
            read.Lines.Add(InterruptedLine("Editor", new Rectangle(25, 4, 44, 14)));
            read.ProtectedGraphics.Add(new Rectangle(4, 5, 11, 11));
            TextLineRegion? tail = null;
            for (int i = 0; i < rows.Length; i++)
            {
                int x = 32 + indent[i] * cell.Width, y = first + i * pitch;
                Color fill = i == 2 ? Color.AliceBlue : Color.White;
                void Draw(string text, int start, Color pen)
                {
                    var box = new Rectangle(x + start * cell.Width, y, text.Length * cell.Width, pitch);
                    TextRenderer.DrawText(g, text, font, box, pen, fill, flags | TextFormatFlags.VerticalCenter);
                }
                Draw(rows[i][..4], 0, Color.FromArgb(12, 36, 99));
                Draw(rows[i][4..], 4, Color.FromArgb(100, 42, 37));
                var box = new Rectangle(x + 1, y + 5, cell.Width * 4 - 2, cell.Height - 8);
                read.Lines.Add(InterruptedLine(rows[i][..4], box, (rows[i][..4], box)));
                if (i == 2)
                {
                    read.Lines[^1].RecognitionClipBounds = box;
                    box.Offset(11 * cell.Width, 0);
                    tail = InterruptedLine("> 9", box, (">", box));
                }
            }
            read.Lines.Add(InterruptedLine("Ready", new Rectangle(15, 188, 42, 14)));
            read.Lines.Add(tail!);
            read.RawText = read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            return read;
        }

        var result = Render();
        var header = result.Lines[0];
        var footer = result.Lines[^2];
        string raw = result.RawText;
        OcrFontProof.RecoverSyntaxRows(result, image, default);
        var body = result.Lines.Skip(1).SkipLast(1).ToArray();
        Check(result.Lines[0] == header && result.Lines[^1] == footer && result.RawText == raw &&
            result.ProtectedGraphics.Count == 1 && body.Select(l => l.Text).SequenceEqual(rows) &&
            result.Text == string.Join(Environment.NewLine, rows.Prepend(header.Text).Append(footer.Text)),
            "Restore mixed-color operators and punctuation in visual order while preserving editor controls and raw OCR");
        Check(body.Length == rows.Length && body[2].RecognitionClipBounds == body[2].Bounds &&
            body.Select((line, i) => line.Bounds.Top >= first + i * pitch &&
                line.Bounds.Bottom <= first + (i + 1) * pitch &&
                line.Words.All(w => line.Bounds.Contains(w.Bounds)) &&
                string.Join(" ", line.Words.Select(w => w.Text)) == rows[i]).All(ok => ok),
            "Rebind clipped syntax fragments and place every selectable word in its original source row");

        void Reject(TextRecognitionResult read, string message)
        {
            var before = read.Lines.ToArray();
            var marks = read.ProtectedGraphics.ToArray();
            OcrFontProof.RecoverSyntaxRows(read, image, default);
            Check(read.Lines.SequenceEqual(before) && read.Text == read.RawText &&
                read.ProtectedGraphics.SequenceEqual(marks), message);
        }
        var marked = Render();
        marked.ProtectedGraphics.Add(marked.Lines[3].Bounds);
        Reject(marked, "Keep protected graphics in a highlighted editor row");
        var altered = Render();
        image.SetPixel(356, first + 2 * pitch + 9, Color.Black);
        Reject(altered, "A stray pixel in the active line prevents replacement of the entire pane");
        var translucent = Render();
        image.SetPixel(342, first + 1, Color.FromArgb(160, Color.White));
        Reject(translucent, "A transparent pixel in blank line spacing cannot be packed away");
        var canceled = Render();
        bool interrupted = false;
        try { OcrFontProof.RecoverSyntaxRows(canceled, image, new CancellationToken(true)); }
        catch (OperationCanceledException) { interrupted = true; }
        Check(interrupted && canceled.Text == canceled.RawText, "Cancel before committing syntax row changes");
    }
}
