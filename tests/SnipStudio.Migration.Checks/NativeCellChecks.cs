using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckNativeCells()
    {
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
}
