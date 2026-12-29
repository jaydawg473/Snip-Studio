using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrPanelSymbols()
    {
        string[] rows = ["while (slots[k] != 0) {", "  var id = slots[k++];",
            "  if ((flags >> id) > 1) {", "    send(\"Rack-C\", id);", "  }", "  jobs[id] += 2;", "}"];
        Brush[] colors = [Brushes.Wheat, Brushes.LightGreen, Brushes.AliceBlue, Brushes.SteelBlue,
            Brushes.MistyRose, Brushes.LemonChiffon, Brushes.MistyRose];
        const string heading = "dispatch.js", status = "Connected";
        const int top = 44, step = 32;
        const float left = 17.25f;
        using var image = new Bitmap(460, 302);
        image.SetResolution(144, 144);
        using var face = new Font("Consolas", 20.25f, GraphicsUnit.Pixel);
        using var label = new Font("Segoe UI", 15, GraphicsUnit.Pixel);
        using var format = StringFormat.GenericTypographic;
        float pitch;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.FromArgb(36, 32, 43));
            g.FillRectangle(Brushes.DimGray, 0, 0, image.Width, 34);
            g.FillRectangle(Brushes.DarkSlateGray, 0, top + 2 * step, image.Width, step);
            g.FillRectangle(Brushes.Navy, 0, 272, image.Width, 30);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString(heading, label, Brushes.White, 12, 7, format);
            g.DrawString(status, label, Brushes.White, 12, 277, format);
            pitch = g.MeasureString("M", face, 4096, format).Width;
            for (int i = 0; i < rows.Length; i++)
                g.DrawString(rows[i], face, colors[i], left, top + step * i, format);
        }

        // Change one existing edge to a neighboring level in this row's
        // palette. The regression must exercise the retry on either cache state.
        const string symbol = ">>";
        int first = rows[2].IndexOf(symbol, StringComparison.Ordinal);
        int x0 = (int)Math.Round(left + first * pitch), y0 = top + 2 * step;
        var pair = Rectangle.Empty;
        var palette = new SortedSet<byte>();
        for (int y = y0; y < y0 + step; y++)
        for (int x = 0; x < image.Width; x++)
        {
            byte shade = image.GetPixel(x, y).G;
            palette.Add(shade);
            if (x < x0 || x >= x0 + 2 * pitch || shade == Color.DarkSlateGray.G) continue;
            var pixel = new Rectangle(x, y, 1, 1);
            pair = pair.IsEmpty ? pixel : Rectangle.Union(pair, pixel);
        }
        byte[] shades = palette.ToArray();
        Point edge = Point.Empty;
        for (int y = pair.Top + 1; edge.IsEmpty && y < pair.Bottom - 1; y++)
        for (int x = pair.Left + 1; x < pair.Left + pair.Width / 2; x++)
        {
            var color = image.GetPixel(x, y);
            int level = Array.IndexOf(shades, color.G);
            if (level < 1 || level >= shades.Length - 2) continue;
            edge = new Point(x, y);
            image.SetPixel(x, y, Color.FromArgb(color.R, shades[level + 1], color.B));
            break;
        }
        Check(!edge.IsEmpty, "The synthetic operator has a visible intermediate shade");

        TextRecognitionResult Native(string token)
        {
            var native = new TextRecognitionResult { Available = true, Language = "en-US" };
            native.Lines.Add(new TextLineRegion { Text = heading, Bounds = new Rectangle(11, 5, 120, 24) });
            for (int i = 0; i < rows.Length; i++)
            {
                string value = rows[i].TrimStart();
                if (value == "}") continue;
                if (i == 2)
                {
                    native.Lines.Add(InterruptedLine(token, pair, (token, pair)));
                    continue;
                }
                var box = new RectangleF(left + (rows[i].Length - value.Length) * pitch + 2,
                    top + i * step + 5, value.Length * pitch - 4, 16);
                native.Lines.Add(new TextLineRegion { Text = value.Replace("!=", "=").Replace('2', '7'), Bounds = box });
            }
            native.Lines.Add(new TextLineRegion { Text = status, Bounds = new Rectangle(10, 275, 112, 24) });
            native.Text = native.RawText = string.Join(Environment.NewLine, native.Lines.Select(l => l.Text));
            return native;
        }

        var read = Native(symbol);
        string raw = read.RawText;
        var expected = rows.Prepend(heading).Append(status).ToArray();
        bool ok = OcrFontProof.TryReadMonoRows(read, image, default);
        Check(ok && read.Lines.Select(l => l.Text).SequenceEqual(expected) && read.RawText == raw &&
            read.Text == string.Join(Environment.NewLine, expected),
            "Preserve tabs and status around indented code with a confirmed antialiased operator");
        Check(ok && read.Lines[3].Words.Single(w => w.Text == symbol).Bounds == pair &&
            read.Lines.Skip(1).SkipLast(1).All(l => l.Text.TrimStart() == string.Join(" ", l.Words.Select(w => w.Text)) &&
                l.Words.All(w => l.Bounds.Contains(w.Bounds))),
            "Recovered operator, delimiters and words retain exact source bounds");

        void Reject(TextRecognitionResult native, string reason)
        {
            var before = native.Lines.ToArray();
            Check(!OcrFontProof.TryReadMonoRows(native, image, default) && native.Text == native.RawText &&
                native.Lines.SequenceEqual(before), reason);
        }
        Reject(Native("<<"), "Conflicting native symbols cannot authorize a changed edge");
        var protectedRead = Native(symbol);
        protectedRead.ProtectedGraphics.Add(pair);
        Reject(protectedRead, "Confirmed symbols cannot reclaim protected art");
        image.SetPixel(edge.X, edge.Y, Color.DarkSlateGray);
        Reject(Native(symbol), "A deleted stroke cannot be explained by edge shading");
    }
}
