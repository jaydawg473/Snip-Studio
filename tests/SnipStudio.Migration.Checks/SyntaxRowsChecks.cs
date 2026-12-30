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
        CheckCodeUnderscores();
    }

    private static void CheckCodeUnderscores()
    {
        using var image = new Bitmap(462, 185);
        using var font = new Font("Courier New", 17, GraphicsUnit.Pixel);
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        string[] printed = ["bind(unit_id, index);", "slot = rack_code + 4;", "sum = total * 3;",
            "read(deck_slot, t);", "send(tag_a, tag_b);", "wrap(ticket, key);"];
        TextRecognitionResult Render()
        {
            using var g = Graphics.FromImage(image);
            g.Clear(Color.DimGray);
            g.FillRectangle(Brushes.Black, 9, 12, 444, 160);
            g.DrawRectangle(Pens.White, 9, 12, 444, 160);
            g.FillRectangle(Brushes.Gainsboro, 435, 13, 18, 159);
            var cell = TextRenderer.MeasureText(g, "M", font, Size.Empty, flags);
            var read = new TextRecognitionResult { Available = true, IsCodeLayout = true };
            for (int i = 0; i < printed.Length; i++)
            {
                int y = 16 + i * cell.Height;
                TextRenderer.DrawText(g, printed[i], font, new Point(17, y), Color.White, Color.Black, flags);
                string guess = printed[i].Replace('_', ' ');
                var bounds = new Rectangle(18, y + 3, cell.Width * guess.Length - 2, cell.Height - 6);
                var line = InterruptedLine(guess, bounds);
                int column = 0;
                foreach (string word in guess.Split(' '))
                {
                    line.Words.Add(new TextWordRegion { Text = word,
                        Bounds = new Rectangle(18 + column * cell.Width, bounds.Top,
                            cell.Width * word.Length - 2, bounds.Height) });
                    column += word.Length + 1;
                }
                read.Lines.Add(line);
            }
            read.RawText = read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            return read;
        }

        var code = Render();
        var unchanged = code.Lines[2];
        var raw = code.RawText;
        OcrFontProof.RecoverSyntaxRows(code, image, default);
        Check(code.IsCodeLayout && code.RawText == raw && code.Lines[2] == unchanged &&
            code.Text == string.Join(Environment.NewLine, printed) && code.Lines.Select(l => l.Text).SequenceEqual(printed),
            "A framed code pane restores detached underscores while keeping actual spaces and the existing code layout");
        Check(code.Lines.All(line => line.Words.All(w => line.Bounds.Contains(w.Bounds)) &&
            string.Join(" ", line.Words.Select(w => w.Text)) == line.Text),
            "Restored identifiers have complete editable word bounds and preserve punctuation");

        void Reject(TextRecognitionResult read, string message)
        {
            var before = read.Lines.ToArray();
            string text = read.Text;
            OcrFontProof.RecoverSyntaxRows(read, image, default);
            Check(read.IsCodeLayout && read.Lines.SequenceEqual(before) && read.Text == text, message);
        }
        var conflict = Render();
        conflict.Lines[0].Text = conflict.Lines[0].Text.Replace('b', 'd');
        conflict.Text = string.Join(Environment.NewLine, conflict.Lines.Select(l => l.Text));
        Reject(conflict, "An unrelated character disagreement blocks the complete code separator repair");
        var graphic = Render();
        graphic.ProtectedGraphics.Add(graphic.Lines[1].Bounds);
        Reject(graphic, "A protected code region prevents replacement of a code pane");
        var stray = Render();
        image.SetPixel(387, 87, Color.White);
        Reject(stray, "Unexplained pixels outside the code prevent a detached underscore proof");

        // A second, independently rendered input has a missing opening
        // quote and a typographic dash alongside detached underscores.
        printed[0] = "bind(unit_id, 'AX-3');";
        TextRecognitionResult MixedPunctuation()
        {
            var read = Render();
            var first = read.Lines[0];
            first.Text = first.Text.Replace("'A", " A").Replace('-', '\u2014');
            first.Words[^1].Text = first.Words[^1].Text.TrimStart('\'').Replace('-', '\u2014');
            read.Text = read.RawText = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            return read;
        }
        var mixed = MixedPunctuation();
        string mixedRaw = mixed.RawText;
        OcrFontProof.RecoverSyntaxRows(mixed, image, default);
        Check(mixed.IsCodeLayout && mixed.RawText == mixedRaw && mixed.Lines.Select(l => l.Text).SequenceEqual(printed) &&
            mixed.Text == string.Join(Environment.NewLine, printed) &&
            string.Join(" ", mixed.Lines[0].Words.Select(w => w.Text)) == printed[0],
            "Reproduce quotes, ASCII punctuation and detached underscores without consuming the actual word space");
        var alteredInk = MixedPunctuation();
        var box = Rectangle.Ceiling(alteredInk.Lines[0].Bounds);
        var stroke = Enumerable.Range(box.Left, box.Width)
            .SelectMany(x => Enumerable.Range(box.Top, box.Height).Select(y => new Point(x, y)))
            .First(p => image.GetPixel(p.X, p.Y).ToArgb() == Color.White.ToArgb());
        image.SetPixel(stroke.X, stroke.Y, Color.FromArgb(254, 255, 255));
        Reject(alteredInk, "A channel mismatch with identical ink coverage blocks the full punctuation replay");
        var digit = MixedPunctuation();
        digit.Lines[0].Text = digit.Lines[0].Text.Replace('3', '8');
        digit.Text = string.Join(Environment.NewLine, digit.Lines.Select(l => l.Text));
        Reject(digit, "A digit conflict cannot be resolved by code punctuation recovery");
    }
}
