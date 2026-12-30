using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckNativeCode()
    {
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        const int left = 19, top = 11;
        using var image = new Bitmap(442, 152);
        using var face = new Font("Consolas", 15, GraphicsUnit.Pixel);
        Color paper = Color.FromArgb(32, 34, 38);
        string[] rows = ["var tag = read(\"Mix Valve\");", "if (tag[2] != '_') {", "    sum += n * 07;",
            "    send(tag, \"A-10\");", "}", "write(sum >= 250);"];
        Size cell = Size.Empty;
        TextRecognitionResult Render(bool columns = false)
        {
            var result = new TextRecognitionResult { Available = true, Language = "en-US" };
            using var g = Graphics.FromImage(image);
            g.Clear(paper);
            cell = TextRenderer.MeasureText(g, "M", face, Size.Empty, flags);
            TextLineRegion? tail = null;
            for (int i = 0; i < rows.Length; i++)
            {
                string value = columns ? $"item[{i}]     total={i + 1}" : rows[i];
                int y = top + i * cell.Height;
                int indent = value.Length - value.TrimStart().Length;
                int split = value.IndexOf(' ', indent) + 1;
                if (split == 0) split = value.Length;
                TextRenderer.DrawText(g, value[..split], face, new Point(left, y), Color.LightSkyBlue, paper, flags);
                if (split < value.Length)
                    TextRenderer.DrawText(g, value[split..], face, new Point(left + split * cell.Width, y),
                        Color.Wheat, paper, flags);
                if (value.Length == 1) continue;
                TextLineRegion Fragment(int start, int end, string guess)
                {
                    var box = new Rectangle(left + start * cell.Width + 1, y + 3,
                        (end - start) * cell.Width - 2, cell.Height - 6);
                    return InterruptedLine(guess, box, (guess, box));
                }
                if (!columns && i == 2)
                {
                    // Deliberately drop the operators and return the right
                    // fragment after the last line, as in a column split.
                    result.Lines.Add(Fragment(indent, indent + 3, "sum"));
                    tail = Fragment(value.Length - 3, value.Length, "07");
                }
                else result.Lines.Add(Fragment(indent, value.Length, value.TrimStart()
                    .Replace("!=", "=").Replace(">=", ">").Replace("\"", "").Replace("_", "")));
            }
            if (tail != null) result.Lines.Add(tail);
            result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return result;
        }

        var read = Render();
        string raw = read.RawText;
        bool verified = OcrFontProof.TryReadMonoRows(read, image, default);
        Check(verified && read.RawText == raw && read.Lines.Select(l => l.Text).SequenceEqual(rows) &&
            read.Text == string.Join(Environment.NewLine, rows) && !read.IsCodeLayout,
            "Restore native borderless code in row order, including missing operators, quotes, indentation and braces");
        Check(verified && read.Lines.Select((l, i) => l.Bounds.Top >= top + i * cell.Height &&
            l.Bounds.Bottom <= top + (i + 1) * cell.Height && l.Words.All(w => l.Bounds.Contains(w.Bounds)) &&
            string.Join(" ", l.Words.Select(w => w.Text)) == rows[i].TrimStart()).All(ok => ok),
            "Every restored word belongs to its own line and can be selected without selecting the indentation");

        var cropped=Render();
        int inkBottom=image.Height;
        while(inkBottom>0 && Enumerable.Range(0,image.Width).All(x=>
            image.GetPixel(x,inkBottom-1).ToArgb()==paper.ToArgb())) inkBottom--;
        using(var tightEnd=image.Clone(new Rectangle(0,0,image.Width,inkBottom+2),image.PixelFormat))
        {
            Check(OcrFontProof.TryReadMonoRows(cropped,tightEnd,default) && cropped.Text==read.Text &&
                cropped.Lines.Select(l=>l.Bounds).SequenceEqual(read.Lines.Select(l=>l.Bounds)),
                "Two clear rows below the last character retain every editor line and bound");
        }

        void Reject(TextRecognitionResult native, string reason)
        {
            var before = native.Lines.ToArray();
            Check(!OcrFontProof.TryReadMonoRows(native, image, default) && native.Text == native.RawText &&
                native.Lines.SequenceEqual(before), reason);
        }
        var protectedRead = Render();
        protectedRead.ProtectedGraphics.Add(protectedRead.Lines[1].Bounds);
        Reject(protectedRead, "A borderless code grid cannot overwrite protected artwork");
        // Change alpha only. All three cases retain the same RGB proof
        // as the fully visible editor above.
        var translucent = Render();
        Point ink = Point.Empty;
        for (int y = top; ink.IsEmpty && y < top + cell.Height; y++)
        for (int x = left; x < left + cell.Width; x++)
            if (image.GetPixel(x, y).G > paper.G + 50) { ink = new Point(x, y); break; }
        Check(!ink.IsEmpty, "The first native glyph contains a visible stroke");
        image.SetPixel(ink.X, ink.Y, Color.FromArgb(128, image.GetPixel(ink.X, ink.Y)));
        Reject(translucent, "Partially transparent ink cannot establish an opaque native glyph");
        var invisible = Render();
        for (int y = top + 2 * cell.Height; y < top + 3 * cell.Height; y++)
        for (int x = 0; x < image.Width; x++)
        {
            var pixel = image.GetPixel(x, y);
            if (pixel.ToArgb() != paper.ToArgb()) image.SetPixel(x, y, Color.FromArgb(0, pixel));
        }
        Reject(invisible, "The RGB of an invisible row cannot supply code or operators");
        var transparentPaper = Render();
        image.SetPixel(image.Width - 3, image.Height - 3, Color.FromArgb(0, paper));
        Reject(transparentPaper, "A transparent paper pixel outside the text must block native code recovery");
        var altered = Render();
        image.SetPixel(left + 3 * cell.Width + cell.Width / 2, top + cell.Height / 2, Color.White);
        Reject(altered, "Reject unexplained ink inside the space between two native tokens");
        Reject(Render(columns: true), "Do not convert wide table gutters into literal code spaces");

        var margin = Render();
        var exclusion = new Rectangle(0, top + cell.Height, 10, cell.Height);
        margin.Lines[1].ExcludedGraphicBounds = exclusion;
        margin.ProtectedGraphics.Add(exclusion);
        margin.Lines[2].RecognitionClipBounds = margin.Lines[2].Bounds;
        Check(OcrFontProof.TryReadMonoRows(margin, image, default) &&
            margin.Lines.Select(l => l.Text).SequenceEqual(rows) && margin.Lines[1].ExcludedGraphicBounds == exclusion &&
            margin.Lines[2].RecognitionClipBounds == margin.Lines[2].Bounds,
            "Preserve empty margin exclusions and rebind a clipped fragment to its fully verified console row");

        var padded = Render();
        var prior = read.Lines[1].Bounds;
        var padding = RectangleF.FromLTRB(0, prior.Bottom - 1, prior.Left + 1, top + cell.Height * 3);
        padded.Lines[2].ExcludedGraphicBounds = padding;
        padded.ProtectedGraphics.Add(padding);
        Check(OcrFontProof.TryReadMonoRows(padded, image, default) &&
            padded.Lines.Select(l => l.Text).SequenceEqual(rows) && padded.ProtectedGraphics.Count == 1 &&
            padded.Lines[2].ExcludedGraphicBounds == padded.ProtectedGraphics[0] &&
            !padded.ProtectedGraphics[0].IsEmpty && padding.Contains(padded.ProtectedGraphics[0]) &&
            !padded.Lines.Any(l => l.Bounds.IntersectsWith(padded.ProtectedGraphics[0])),
            "Constrain blank margin padding that reaches into the preceding line to its verified row");
        var marked = Render();
        marked.Lines[2].ExcludedGraphicBounds = padding;
        marked.ProtectedGraphics.Add(padding);
        image.SetPixel((int)prior.Left, (int)prior.Bottom - 1, Color.Wheat);
        Reject(marked, "A margin with visible ink in the overlapping corner cannot be reduced to recover text");
        Check(marked.ProtectedGraphics.Single() == padding && marked.Lines[2].ExcludedGraphicBounds == padding,
            "A rejected margin change leaves all original protection intact");

        // Capital letters and digits have no descenders here. Their
        // underscores form a separate stroke below two blank scanlines.
        string[] settings = ["MAX_SIZE = 2048", "TEMP_VAL = VOLTS", "REF_NUM = 2391", "RATE_HZ = 3600"];
        var detached = new TextRecognitionResult { Available = true, Language = "en-US" };
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(paper);
            for (int i = 0; i < settings.Length; i++)
            {
                int y = top + i * cell.Height;
                TextRenderer.DrawText(g, settings[i], face, new Point(left, y), Color.LightSkyBlue, paper, flags);
                var box = new Rectangle(left, y + 4, cell.Width * settings[i].Length, cell.Height - 8);
                string guess = settings[i].Replace("_", "");
                detached.Lines.Add(InterruptedLine(guess, box, (guess, box)));
            }
        }
        detached.Text = detached.RawText = string.Join(Environment.NewLine, detached.Lines.Select(l => l.Text));
        Check(OcrFontProof.TryReadMonoRows(detached, image, default) &&
            detached.Lines.Select(l => l.Text).SequenceEqual(settings) &&
            detached.Lines.All(l => l.Words[0].Bounds.Bottom == l.Bounds.Bottom &&
                l.Words[0].Bounds.Bottom > l.Words[^1].Bounds.Bottom),
            "Keep detached underscore strokes with their identifier above a two-scanline gap");

        // Rich text can remove leading between consecutive glyph cells.
        // Deliberately omit quotes and slashes from the provider text.
        string[] markup = ["<units scale=\"linear\">", "<length unit=\"cm\">37.1</length>",
            "<speed unit=\"kt\">6</speed>", "<memo lang=\"de\">Wind</memo>", "</units>"];
        using var compact = new Font("Cascadia Mono", 14, GraphicsUnit.Pixel);
        TextRecognitionResult RenderCompact()
        {
            var result = new TextRecognitionResult { Available = true, Language = "en-US" };
            using var g = Graphics.FromImage(image);
            g.Clear(paper);
            var extent = TextRenderer.MeasureText(g, "M", compact, Size.Empty, flags);
            const TextFormatFlags clipped = flags | TextFormatFlags.PreserveGraphicsClipping;
            const int leading = 2;
            int step = extent.Height - leading;
            for (int i = 0; i < markup.Length; i++)
            {
                string row = markup[i];
                int y = top + i * step;
                int split = row.IndexOf(' ') + 1;
                if (split == 0) split = row.Length;
                // Limit the opaque background to this line, just as a
                // compact control does. Repainting its nominal leading
                // would erase descenders from the previous line.
                g.SetClip(new Rectangle(0, y + leading, image.Width, step));
                TextRenderer.DrawText(g, row[..split], compact, new Point(left, y), Color.LightSkyBlue, paper, clipped);
                if (split < row.Length)
                    TextRenderer.DrawText(g, row[split..], compact, new Point(left + split * extent.Width, y),
                        Color.Wheat, paper, clipped);
                g.ResetClip();
                var box = new Rectangle(left, y + 4, extent.Width * row.Length, extent.Height - 5);
                string guess = row.Replace("\"", "").Replace("/", "");
                result.Lines.Add(InterruptedLine(guess, box, (guess, box)));
            }
            result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return result;
        }
        var tight = RenderCompact();
        Check(OcrFontProof.TryReadMonoRows(tight, image, default) &&
            tight.Lines.Select(l => l.Text).SequenceEqual(markup),
            "Verify all channel masks for a compact two-color text grid, including quotes and closing tags");
        var alteredGap = RenderCompact();
        image.SetPixel(left + 1, (int)tight.Lines[1].Bounds.Bottom, Color.Wheat);
        Reject(alteredGap, "Reject extra ink in a compact grid even when every glyph still matches");

        var editor = Render();
        const int paneTop = 26;
        using var window = new Bitmap(image.Width + 20, image.Height + 54);
        using var ui = new Font("Segoe UI", 12, GraphicsUnit.Pixel);
        foreach (var line in editor.Lines)
        {
            var box = line.Bounds;
            box.Offset(2, paneTop);
            line.Bounds = box;
            line.Words[0].Bounds = box;
        }
        using (var g = Graphics.FromImage(window))
        {
            g.Clear(Color.Gainsboro);
            g.FillRectangle(Brushes.Gray, 0, paneTop - 2, window.Width, image.Height + 3);
            g.FillRectangle(Brushes.DimGray, 1, paneTop - 1, window.Width - 2, image.Height + 1);
            g.FillRectangle(Brushes.Silver, 1, paneTop + image.Height, window.Width - 2, 1);
            g.FillRectangle(Brushes.LightGray, 2 + image.Width, paneTop, 16, image.Height);
            g.DrawImageUnscaled(image, 2, paneTop);
            Rectangle Label(string text, int x, int y)
            {
                TextRenderer.DrawText(g, text, ui, new Point(x, y), Color.Black, Color.Gainsboro, flags);
                return new Rectangle(new Point(x, y), TextRenderer.MeasureText(g, text, ui, Size.Empty, flags));
            }
            var open = Label("Open", 14, 4);
            var zoom = Label("Zoom", 83, 4);
            editor.Lines.Add(InterruptedLine("Open Zoom", Rectangle.Union(open, zoom), ("Open", open), ("Zoom", zoom)));
            var ready = Label("Ready", 15, window.Height - 21);
            var row = Label("Row 1", 126, window.Height - 21);
            editor.Lines.Add(InterruptedLine("Ready", ready, ("Ready", ready)));
            editor.Lines.Add(InterruptedLine("Row I", row, ("Row I", row)));
        }
        editor.Text = editor.RawText = string.Join(Environment.NewLine, editor.Lines.Select(l => l.Text));
        Check(OcrFontProof.TryReadMonoRows(editor, window, default) && editor.Lines.Select(l => l.Text)
            .SequenceEqual(new[] { "Open", "Zoom" }.Concat(rows).Concat(["Ready", "Row 1"])),
            "Separate menu commands and verify the status-bar digit outside the editor and scrollbar");

        const int barTop = 124;
        var barColor = Color.FromArgb(34, 72, 104);
        TextRecognitionResult StatusBar()
        {
            var result = Render();
            using var g = Graphics.FromImage(image);
            using var brush = new SolidBrush(barColor);
            g.FillRectangle(brush, 0, barTop, image.Width, image.Height - barTop);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            void Paint(string value, int x, bool known)
            {
                g.DrawString(value, ui, Brushes.White, x, barTop + 5);
                if (!known) return;
                var box = new Rectangle(x + 1, barTop + 7, (int)Math.Ceiling(g.MeasureString(value, ui).Width), 15);
                result.Lines.Add(InterruptedLine(value, box, (value, box)));
            }
            Paint("Saved", 12, false);
            Paint("Page 26", 241, true);
            Paint("Zoom 85%", 337, true);
            result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return result;
        }
        var omitted = StatusBar();
        var known = omitted.Lines.ToArray();
        OcrFontProof.RecoverEditorStatus(omitted, image, default);
        Check(omitted.Lines.Count == known.Length + 1 && omitted.Lines[^3].Text == "Saved" &&
            omitted.Lines[^3].Words.Single().Text == "Saved" && omitted.Lines[^3].Bounds.Top >= barTop &&
            omitted.Lines.Where(l => l.Text != "Saved").SequenceEqual(known),
            "Recover an omitted status label from its own pixels before the existing native labels");
        var damaged = StatusBar();
        image.SetPixel(104, barTop + 10, Color.FromArgb(196, barColor.G, barColor.B));
        OcrFontProof.RecoverEditorStatus(damaged, image, default);
        Check(damaged.Text == damaged.RawText && damaged.Lines.Count == known.Length,
            "Unexplained colored ink with the same green as the status bar blocks recovery");
        var protectedBar = StatusBar();
        protectedBar.ProtectedGraphics.Add(new Rectangle(10, barTop + 2, 48, 20));
        OcrFontProof.RecoverEditorStatus(protectedBar, image, default);
        Check(protectedBar.Text == protectedBar.RawText && protectedBar.Lines.Count == known.Length,
            "Protected status artwork cannot supply a missing label");
    }
}
