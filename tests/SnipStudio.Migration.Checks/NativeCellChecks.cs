using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckNativeCells()
    {
        CheckNativeLattice();
        CheckFramedGrid();
        string[][] table =
        [
            ["Zone", "Class", "Rate", "Note"],
            ["007", "P III", "15 / 25", "Good"],
            ["008", "D II", "3 / 25", "Ready"],
            ["009", "Mixed", "3/25", "Hold"],
            ["010", "Mixed", "", "Idle"],
            ["011", "Glass", "26 / 31", "Good"]
        ];
        using var body = new Font("Segoe UI", 13, GraphicsUnit.Pixel);
        using var heading = new Font("Segoe UI Semibold", 13, GraphicsUnit.Pixel);
        foreach (bool ruled in new[] { false, true })
        {
            int[] xs = [ruled ? 1 : 0, 115, 246, 360, 489];
            int first = ruled ? 31 : 26, pitch = 24, bottom = first + pitch * (table.Length - 1);
            using var image = new Bitmap(494, bottom + (ruled ? 4 : 14));
            var native = new List<TextLineRegion>();
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.LightGray);
                g.FillRectangle(Brushes.White, 1, 1, image.Width - 2, image.Height - 2);
                if (ruled) g.FillRectangle(Brushes.LightSteelBlue, 1, 1, xs[^1], bottom);
                else foreach (int x in xs.Skip(1)) g.FillRectangle(Brushes.Gainsboro, x, 1, 1, first);
                const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
                for (int row = 0; row < table.Length; row++)
                for (int col = 0; col < xs.Length - 1; col++)
                {
                    int x = xs[col] + 1;
                    int y = row == 0 ? 1 : first + pitch * (row - 1) + 1;
                    int h = row == 0 ? first - 1 : pitch - 1;
                    var bg = !ruled ? Brushes.White : row == 0 ? Brushes.DarkSlateBlue :
                        row % 2 == 0 ? Brushes.AliceBlue : Brushes.White;
                    g.FillRectangle(bg, x, y, xs[col + 1] - x, h);
                    string text = table[row][col];
                    if (text == "") continue;
                    var font = ruled && row == 0 ? heading : body;
                    var ink = ruled && row == 0 ? Color.White : Color.Black;
                    var paper = ((SolidBrush)bg).Color;
                    var origin = new Point(x + 10, y + (h - 16) / 2);
                    if (row == 0 && !ruled)
                        TextRenderer.DrawText(g, text, font, new Rectangle(origin, new Size(xs[col+1]-origin.X, h)),
                            ink, paper, flags);
                    else TextRenderer.DrawText(g, text, font, origin, ink, paper, flags);
                    if (ruled ? row == 0 && col == 2 : row == 2 && col == 1) continue;
                    string hint = (row, col) switch
                    {
                        (1, 1) when !ruled => "P Ill",
                        (1, 2) when !ruled => "15/25",
                        _ => text
                    };
                    int width = TextRenderer.MeasureText(g, text, font, Size.Empty, flags).Width;
                    var bounds = new RectangleF(origin.X, origin.Y + 2, width, 14);
                    native.Add(InterruptedLine(hint, bounds, (hint, bounds)));
                }
            }
            TextRecognitionResult Read()
            {
                var result = new TextRecognitionResult { Available = true };
                result.Lines.AddRange(native.OrderBy(l => l.Bounds.Left).ThenBy(l => l.Bounds.Top));
                result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
                return result;
            }
            var success = Read();
            OcrFontProof.Recover(success, image, CancellationToken.None);
            Check(success.DetectedGrid != null && success.Lines.Select(l => l.Text)
                .SequenceEqual(table.SelectMany(r => r).Where(t => t != "")) &&
                success.Lines.Single(l => l.Text == "15 / 25").Words.Count == 3 &&
                success.Lines.Single(l => l.Text == "3/25").Words.Count == 1 &&
                !success.RawText.Contains(ruled ? "Rate" : "D II"),
                $"Native grid recovers missing ink, exact stems and slash spacing while preserving empty cells (ruled {ruled})");

            bool Verify(TextRecognitionResult target, Bitmap sample) => OcrFontProof.TryReadNativeCells(target, sample,
                TextRecognition.ReadPixels(sample), CancellationToken.None);
            var protectedRead = Read();
            protectedRead.ProtectedGraphics.Add(native[0].Bounds);
            Check(!Verify(protectedRead, image) && protectedRead.Text == protectedRead.RawText,
                "A protected graphic blocks native table reconstruction");

            var clipped = Read();
            var original = clipped.Lines[^1];
            var clip = original.Bounds;
            original.RecognitionClipBounds = clip;
            Check(!Verify(clipped, image) && clipped.DetectedGrid == null && clipped.Text == clipped.RawText &&
                ReferenceEquals(original, clipped.Lines[^1]) && original.RecognitionClipBounds == clip,
                "A preexisting recognition clip prevents replacement by inferred cell boundaries");
            original.RecognitionClipBounds = RectangleF.Empty;

            using var translucent = (Bitmap)image.Clone();
            using (var g = Graphics.FromImage(translucent))
            using (var tint = new SolidBrush(Color.FromArgb(128, Color.White)))
            {
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                g.FillRectangle(tint, success.DetectedGrid!.Cell(2, 4));
            }
            var blank = Read();
            Check(!Verify(blank, translucent) && blank.DetectedGrid == null && blank.Text == blank.RawText,
                "A uniformly translucent cell is not a verified blank");

            // Add a red-channel stem inside the one-pixel ClearType fringe.
            // Neither its green mask nor its advance changes.
            using var extra = (Bitmap)image.Clone();
            var wordBounds = Rectangle.Round(success.Lines.First(l => l.Text == "Good").Bounds);
            for (int y = wordBounds.Top; y < wordBounds.Bottom; y++)
            {
                var p = extra.GetPixel(wordBounds.Right, y);
                extra.SetPixel(wordBounds.Right, y, Color.FromArgb(0, p.G, p.B));
            }
            var colored = Read();
            Check(!Verify(colored, extra) && colored.DetectedGrid == null && colored.Text == colored.RawText,
                "A color-only extra stem next to a valid word blocks the table correction");

            var failed = Read();
            var restored = success.Lines.Single(l => l.Text == (ruled ? "Rate" : "D II"));
            int dx = (int)restored.Bounds.Left + 1, dy = (int)restored.Bounds.Top + 1;
            var pixel = image.GetPixel(dx, dy);
            image.SetPixel(dx, dy, Color.FromArgb(pixel.R ^ 1, pixel.G, pixel.B));
            Check(!Verify(failed, image) && failed.DetectedGrid == null && failed.Text == failed.RawText &&
                failed.Lines.SequenceEqual(native.OrderBy(l => l.Bounds.Left).ThenBy(l => l.Bounds.Top)),
                "A one-channel change in the missing cell blocks both replacement and reordering");
        }
    }

    private static void CheckFramedGrid()
    {
        string[][] data =
        [
            ["Part", "Width", "Count"],
            ["Disc", "26.5 cm", "8"],
            ["Plate", "17.3 cm", "4"],
            ["Bar", "15.7 cm", "0"],
            ["Pin", "11.9 cm", ""]
        ];
        int[] xs = [1, 111, 244, 347];
        const int head = 28, pitch = 26;
        int bottom = head + (data.Length - 1) * pitch;
        using var image = new Bitmap(xs[^1] + 1, bottom + 2);
        using var font = new Font("Consolas", 14, GraphicsUnit.Pixel);
        var hints = new List<TextLineRegion>();
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Black);
            g.FillRectangle(Brushes.SlateGray, 1, 1, xs[^1] - 1, bottom);
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            for (int r = 0; r < data.Length; r++)
            for (int c = 0; c < data[r].Length; c++)
            {
                int x = xs[c] + 1, y = r == 0 ? 2 : head + (r - 1) * pitch + 1;
                var background = r == 0 ? Brushes.DarkSlateBlue : r % 2 == 0 ? Brushes.AliceBlue : Brushes.White;
                g.FillRectangle(background, x, y, xs[c + 1] - x, r == 0 ? head - 2 : pitch - 1);
                string value = data[r][c];
                if (value.Length == 0) continue;
                var color = r == 0 ? Color.White : value == "0" ? Color.Firebrick : Color.Black;
                var origin = new Point(x + 11, y + 4);
                TextRenderer.DrawText(g, value, font, origin, color, ((SolidBrush)background).Color, flags);
                if (value == "0") continue;
                var bounds = new RectangleF(origin.X, origin.Y + 2,
                    TextRenderer.MeasureText(g, value, font, Size.Empty, flags).Width, 14);
                hints.Add(InterruptedLine(value, bounds, (value, bounds)));
            }
        }
        var cross = new RectangleF(xs[1] - 6, head + pitch * 2 - 6, 12, 12);
        hints.Add(InterruptedLine("+", cross, ("+", cross)));
        bool Read(out TextRecognitionResult result, RectangleF mark = default)
        {
            result = new TextRecognitionResult { Available = true };
            result.Lines.AddRange(hints.OrderBy(l => l.Bounds.Left));
            result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            if (!mark.IsEmpty) result.ProtectedGraphics.Add(mark);
            return OcrFontProof.TryReadNativeCells(result, image, TextRecognition.ReadPixels(image),
                CancellationToken.None, early: true);
        }
        Check(Read(out var complete) && complete.Lines.Select(l => l.Text).SequenceEqual(
                data.SelectMany(row => row).Where(t => t.Length != 0)) && complete.RawText.Contains('+'),
            "A framed grid recovers a colored zero and removes only the spurious rule crossing");
        foreach(int edge in new[]{0,image.Width-1})
        {
            image.SetPixel(edge,head+2,Color.FromArgb(254,0,0,0));
            Check(!Read(out var clipped) && clipped.DetectedGrid==null && clipped.RawText==clipped.Text,
                "A translucent side pixel prevents early acceptance of a complete grid");
            image.SetPixel(edge,head+2,Color.Black);
        }
        var width = complete.Lines.Single(l => l.Text == "17.3 cm").Bounds;
        var suffix = new RectangleF(width.Right - 12, width.Top, 12, width.Height);
        var neighbor = hints.Single(l => l.Text == "4");
        neighbor.ExcludedGraphicBounds = suffix;
        Check(Read(out var confirmed, suffix) && confirmed.ProtectedGraphics.Count == 0 &&
            confirmed.Lines.All(l => l.ExcludedGraphicBounds.IsEmpty),
            "Exact aligned measurements can prove a repeated unit belongs to the amount");
        image.SetPixel(xs[1] + 2, head + pitch * 2 - 2, Color.Crimson);
        Check(!Read(out var blocked, suffix) && blocked.ProtectedGraphics.Single() == suffix &&
            blocked.Text == blocked.RawText && blocked.DetectedGrid == null && neighbor.ExcludedGraphicBounds == suffix,
            "An extra mark near a rule crossing blocks all changes to the native cells");
    }

    private static void CheckNativeLattice()
    {
        string[][] contents =
        [
            ["Ref", "Rate", "Band", "Flag"],
            ["A14", "-3.7", "H6", "Valid"],
            ["B34", "38.5", "", "Valid"],
            ["C27", "22.3", "R1", "Wait"],
            ["D30", "850", "W9", "Check"],
            ["E41", "41.0", "", "Valid"]
        ];
        using var font = new Font("Consolas", 14, GraphicsUnit.Pixel);
        using var bold = new Font("Consolas", 14, FontStyle.Bold, GraphicsUnit.Pixel);
        using var accent = new Font("Segoe UI Semibold", 13, GraphicsUnit.Pixel);
        foreach (var (vertical, horizontal) in new[] { (false, true), (true, false), (true, true) })
        {
            bool fullGrid = vertical && horizontal;
            int[] xs = [1, 96, 209, 301, 424];
            const int first = 28, pitch = 26;
            int bottom = first + pitch * (contents.Length - 1);
            using var image = new Bitmap(xs[^1] + 7, bottom + 5);
            var hints = new List<TextLineRegion>();
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.Black);
                g.FillRectangle(Brushes.White, 1, 1, image.Width - 2, image.Height - 2);
                g.FillRectangle(Brushes.DimGray, 1, 1, xs[^1], first);
                g.FillRectangle(Brushes.White, 2, 2, xs[^1] - 2, first - 2);
                g.FillRectangle(Brushes.MidnightBlue, 3, 3, xs[^1] - 3, first - 3);
                foreach (int x in xs[1..^1])
                {
                    g.FillRectangle(Brushes.DimGray, x, 4, 1, first - 5);
                    g.FillRectangle(Brushes.White, x + 1, 4, 1, first - 5);
                }
                const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
                for (int r = 0; r < contents.Length; r++)
                {
                    int top = r == 0 ? 1 : first + (r - 1) * pitch + 1;
                    var bg = r == 0 ? Brushes.MidnightBlue : r % 2 == 0 ? Brushes.AliceBlue : Brushes.White;
                    if (r != 0)
                    {
                        g.FillRectangle(bg, 1, top, xs[^1], pitch);
                        if (vertical)
                            foreach (int x in xs) g.FillRectangle(Brushes.SlateGray, x, top, 1, pitch);
                        if (horizontal) g.FillRectangle(Brushes.SlateGray, 1, top + pitch - 1, xs[^1], 1);
                        if (fullGrid && r == contents.Length - 1)
                            g.FillRectangle(Brushes.SlateGray, 1, bottom - 1, xs[^1], 1);
                    }
                    for (int c = 0; c < contents[r].Length; c++)
                    {
                        string text = contents[r][c];
                        if (text.Length == 0) continue;
                        var origin = new Point(xs[c] + 9, top + 4);
                        var face = c == 3 && r != 0 ? accent : fullGrid && r == contents.Length - 1 ? bold : font;
                        var ink = r == 0 ? Color.White : c == 3 ? Color.SaddleBrown : Color.Black;
                        TextRenderer.DrawText(g, text, face, origin, ink, ((SolidBrush)bg).Color, flags);
                        if (r == 3 && c == 2) continue;
                        int width = TextRenderer.MeasureText(g, text, face, Size.Empty, flags).Width;
                        void Add(string value, int x, int span)
                        {
                            var b = new RectangleF(x, origin.Y + 2, span, 14);
                            hints.Add(InterruptedLine(value, b, (value, b)));
                        }
                        if (r == 1 && c == 1)
                        {
                            Add(text[..^1], origin.X, width - 8);
                            Add(text[^1..], origin.X + width - 8, 8);
                        }
                        else Add(r == 2 && c == 1 ? "385" : text, origin.X, width);
                    }
                }
            }
            bool Verify(out TextRecognitionResult result, RectangleF mark = default)
            {
                result = new TextRecognitionResult { Available = true };
                result.Lines.AddRange(hints.OrderBy(l => l.Bounds.Left));
                result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
                if (!mark.IsEmpty) result.ProtectedGraphics.Add(mark);
                return OcrFontProof.TryReadNativeCells(result, image, TextRecognition.ReadPixels(image), CancellationToken.None);
            }
            Check(Verify(out var recovered) && recovered.Lines.Select(l => l.Text).SequenceEqual(
                    contents.SelectMany(row => row).Where(s => s.Length > 0)) &&
                recovered.Lines.Single(l => l.Text == "-3.7").Words.Count == 1,
                $"Grid rules recover split decimals while retaining integers, codes and blanks (vertical {vertical}, horizontal {horizontal})");
            if (fullGrid)
            {
                var amount = recovered.Lines.Single(l => l.Text == "38.5").Bounds;
                var suffix = new RectangleF(amount.Right - 10, amount.Top, 10, amount.Height);
                var neighbor = hints.Single(l => l.Text == "Valid" && l.Bounds.Top < amount.Bottom && l.Bounds.Bottom > amount.Top);
                neighbor.ExcludedGraphicBounds = suffix;
                Check(Verify(out var corrected, suffix) && corrected.ProtectedGraphics.Count == 0 &&
                    corrected.Lines.All(l => l.ExcludedGraphicBounds.IsEmpty) &&
                    corrected.Lines.Any(l => l.Text == "38.5") && corrected.Lines.Any(l => l.Text == "850"),
                    "A proven decimal suffix can be released from its neighbor without adding punctuation to a genuine integer");
                var number = hints.Single(l => l.Text == "385");
                number.Text = "395";
                Check(!Verify(out var conflict, suffix) && conflict.ProtectedGraphics.Single() == suffix &&
                    conflict.DetectedGrid == null && conflict.RawText == conflict.Text && neighbor.ExcludedGraphicBounds == suffix,
                    "A protected suffix survives disagreement on a digit");
                number.Text = "385";
                neighbor.ExcludedGraphicBounds = RectangleF.Empty;
                Check(!Verify(out var graphic, amount) && graphic.ProtectedGraphics.Single() == amount &&
                    graphic.DetectedGrid == null && graphic.Text == graphic.RawText,
                    "Whole protected cells remain untouched even when their text looks numeric");
            }
            image.SetPixel(xs[1], first + pitch, Color.Fuchsia);
            Check(!Verify(out var untouched) && untouched.DetectedGrid == null && untouched.Text == untouched.RawText,
                "A damaged rule blocks reconstruction without merging any original fragments");
        }
    }
}
