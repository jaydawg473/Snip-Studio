using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio;

internal static partial class Program
{
    private static void CheckRepeatedRowIcons()
    {
        foreach (bool printer in new[] { false, true })
        {
            using var image = new Bitmap(240, 152, PixelFormat.Format32bppRgb);
            var icon = new Rectangle(8, 34, printer ? 16 : 14, printer ? 16 : 17);
            var names = printer ? new[] { "Studio", "Annex", "Garage", "Ticket", "Office" }
                                : new[] { "alpha.pdf", "beta.txt", "draft.csv", "sample.py", "notes.md" };
            TextRecognitionResult Read(string mark, int icons, bool letter = false)
            {
                var result = new TextRecognitionResult { Available = true };
                void Add(string text, RectangleF bounds)
                {
                    var line = new TextLineRegion { Text = text, Bounds = bounds };
                    line.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
                    result.Lines.Add(line);
                }
                using (var g = Graphics.FromImage(image))
                using (var font = new Font("Segoe UI", 13, GraphicsUnit.Pixel))
                {
                    g.Clear(Color.White);
                    for (int i = 0; i < names.Length; i++)
                    {
                        int x = icon.Left, y = 8 + i * 26;
                        Add(names[i], new Rectangle(34, y + 2, 98, 13));
                        g.DrawString(names[i], font, Brushes.Black, 34, y);
                        if (i >= icons) continue;
                        if (letter && i == 1)
                        {
                            g.DrawString(mark, font, Brushes.Black, x, y);
                            continue;
                        }
                        if (printer)
                        {
                            g.DrawRectangle(Pens.Gray, x + 3, y, 9, 5);
                            g.FillRectangle(Brushes.LightSteelBlue, x, y + 4, 16, 9);
                            g.DrawRectangle(Pens.DarkSlateGray, x, y + 4, 15, 8);
                            g.FillRectangle(Brushes.Gainsboro, x + 3, y + 9, 10, 7);
                            g.DrawRectangle(Pens.Gray, x + 3, y + 9, 9, 6);
                        }
                        else
                        {
                            g.FillRectangle(Brushes.Gainsboro, x + 2, y, 12, 17);
                            g.FillRectangle(Brushes.SlateGray, x + 10, y, 4, 4);
                            g.FillRectangle(i == 1 ? Brushes.DarkGreen : Brushes.Navy, x, y + 6, 12, 8);
                        }
                    }
                }
                // Native recognition can place an icon at the end of the text.
                Add(mark, new RectangleF(icon.X, icon.Y - .5f, icon.Width + .5f, icon.Height + 1));
                result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
                OcrFontProof.SeparateRepeatedRowIcons(result, image, CancellationToken.None);
                return result;
            }

            var recovered = Read(printer ? "ö" : "q", 3);
            Check(recovered.Text == string.Join(Environment.NewLine, names) &&
                recovered.Lines.Select(l => l.Words.Single().Text).SequenceEqual(names) &&
                recovered.RawText != recovered.Text && recovered.ProtectedGraphics.Single() == icon &&
                recovered.Lines[1].ExcludedGraphicBounds == icon &&
                recovered.Lines.Count(l => !l.ExcludedGraphicBounds.IsEmpty) == 1,
                "Matching icons on three rows protect only the misread graphic in a mixed list");
            foreach (var unchanged in new[] { Read("A", 2), Read("7", 5), Read("a", 5, true) })
                Check(unchanged.Text == unchanged.RawText && unchanged.Lines.Count == names.Length + 1 &&
                    unchanged.ProtectedGraphics.Count == 0,
                    "An isolated pair, numeric column or true letter stays editable");
        }
    }
}
