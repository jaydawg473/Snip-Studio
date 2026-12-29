using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio;

internal static partial class Program
{
    private static void CheckCaptionIcons()
    {
        CheckTruncatedBadgeRow();
        using var image = new Bitmap(322, 176, PixelFormat.Format32bppRgb);
        var icon = new Rectangle(11, 10, 21, 15);
        var name = new Rectangle(43, 11, 98, 13);
        var content = new Rectangle(18, 80, 268, 14);
        TextRecognitionResult Recognize(bool joined, string label)
        {
            var result = new TextRecognitionResult { Available = true };
            var first = new TextLineRegion { Bounds = icon, Text = "12]" };
            first.Words.Add(new TextWordRegion { Text = first.Text, Bounds = icon });
            var caption = new TextWordRegion { Text = label, Bounds = name };
            result.Lines.Add(first);
            if (joined)
            {
                first.Text += " " + label;
                first.Words.Add(caption);
                first.Bounds = Rectangle.Union(icon, name);
            }
            else
            {
                var title = new TextLineRegion { Bounds = name, Text = label };
                title.Words.Add(caption);
                result.Lines.Add(title);
            }
            var body = new TextLineRegion { Bounds = content, Text = "Please check the details" };
            body.Words.Add(new TextWordRegion { Text = body.Text, Bounds = content });
            result.Lines.Add(body);
            result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            OcrFontProof.SeparateCaptionIcon(result, image, CancellationToken.None);
            return result;
        }

        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.DrawRectangle(Pens.DarkGreen, icon.X, icon.Y, icon.Width - 1, icon.Height - 1);
        }
        var outline = Recognize(true, "Review");
        Check(outline.Text == outline.RawText && outline.Lines[0].Words.Count == 2 &&
            outline.ProtectedGraphics.Count == 0, "An empty rectangle does not prove an envelope");

        for (int y = 1; y <= 8; y++)
        {
            int dx = (int)Math.Round(y * 10.0 / 8);
            image.SetPixel(icon.Left + dx, icon.Top + y, Color.DarkGreen);
            image.SetPixel(icon.Right - 1 - dx, icon.Top + y, Color.DarkGreen);
        }
        foreach (bool joined in new[] { false, true })
        {
            var read = Recognize(joined, "Review");
            Check(read.Lines.Count == 2 && read.Lines[0].Text == "Review" &&
                read.Lines[0].Words.Single().Text == "Review" && read.Lines[0].Bounds == name &&
                read.ProtectedGraphics.Single() == icon && read.Lines[0].ExcludedGraphicBounds == icon &&
                read.RawText.StartsWith("12]", StringComparison.Ordinal) &&
                read.Text == "Review" + Environment.NewLine + "Please check the details",
                "Only a proven envelope prefix is removed from the editable title");
        }
        image.SetPixel(icon.Left + 3, icon.Bottom - 3, Color.DarkGreen);
        var altered = Recognize(true, "Review");
        Check(altered.ProtectedGraphics.Count == 0 && altered.RawText == altered.Text,
            "Unexpected ink inside a framed prefix preserves the original words");

        icon = new Rectangle(12, 9, 13, 17);
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.DarkSlateGray);
            g.FillRectangle(Brushes.White, icon.Left + 1, icon.Top, icon.Width - 1, icon.Height);
            g.DrawRectangle(Pens.Gray, icon.Left + 1, icon.Top, icon.Width - 2, icon.Height - 1);
            g.FillRectangle(Brushes.RoyalBlue, icon.Left, icon.Top + 9, 10, 5);
        }
        var file = Recognize(false, "models.sql");
        Check(file.Lines.Count == 2 && file.Lines[0].Text == "models.sql" &&
            file.ProtectedGraphics.Single() == icon, "A detached document badge is not a code line");
        Check(Recognize(false, "42").Lines.Count == 3, "A number alongside a document is not a filename");

        foreach (var printed in new[] { "Tools-4.0.8-agent.exe", "Tools-4.O.8 -agent.exe" })
        {
            // Render once with an actual space, once without. A plausible
            // file extension alone must never authorize a spelling change.
            using var font = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                System.Windows.Forms.TextRenderer.DrawText(g, printed, font, new Point(6, 14),
                    Color.Black, Color.White, System.Windows.Forms.TextFormatFlags.NoPadding |
                    System.Windows.Forms.TextFormatFlags.NoPrefix | System.Windows.Forms.TextFormatFlags.SingleLine);
            }
            var line = new TextLineRegion { Text = "Tools-4.O.8 -agent.exe", Bounds = new Rectangle(5, 14, 220, 20) };
            line.Words.Add(new TextWordRegion { Text = "Tools-4.O.8", Bounds = new Rectangle(5, 14, 77, 20) });
            line.Words.Add(new TextWordRegion { Text = "-agent.exe", Bounds = new Rectangle(85, 14, 140, 20) });
            var result = new TextRecognitionResult { Available = true, Text = line.Text };
            result.Lines.Add(line);
            OcrFontProof.VerifyFileVersions(result, image, CancellationToken.None);
            Check(result.Text == printed && string.Join(" ", line.Words.Select(w => w.Text)) == printed,
                "Filename version and punctuation changes require actual source pixels");
        }

        using (var g = Graphics.FromImage(image))
        using (var font = new Font("Segoe UI", 18, GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(Color.FromArgb(23, 35, 54)))
        {
            g.Clear(Color.FromArgb(248, 250, 252));
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.DrawString("Add notes 2024-Q1.pdf", font, brush, 8, 10);
        }
        var label = new TextLineRegion { Text = "Add notes 2024-QI .pdf", Bounds = new Rectangle(7, 10, 247, 24) };
        foreach (var value in label.Text.Split(' '))
            label.Words.Add(new TextWordRegion { Text = value,
                Bounds = new Rectangle(9 + label.Words.Count * 55, 10, 50, 24) });
        var link = new TextRecognitionResult { Available = true, Text = label.Text };
        link.Lines.Add(label);
        OcrFontProof.VerifyFileVersions(link, image, CancellationToken.None);
        Check(link.Text == "Add notes 2024-Q1.pdf" && label.Words.Count == 3 && label.Words[2].Text == "2024-Q1.pdf",
            "ClearType checkbox caption keeps label word breaks and joins only the proven extension");
    }

    private static void CheckTruncatedBadgeRow()
    {
        using var image = new Bitmap(244, 108, PixelFormat.Format32bppRgb);
        const string filename = "Bench test_002.csv";
        string[] names = ["Upper.txt", filename, "Backup.zip", "Bottom.csv"];
        using (var draw = Graphics.FromImage(image))
        using (var face = new Font("Segoe UI", 12, GraphicsUnit.Pixel))
        using (var format = StringFormat.GenericTypographic)
        {
            draw.Clear(Color.White);
            draw.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            for (int i = 0; i < names.Length; i++)
            {
                int y = 6 + 25 * i;
                if (i == 1 || i == 3)
                {
                    draw.FillRectangle(Brushes.AliceBlue, 9, y, 12, 16);
                    draw.DrawRectangle(Pens.Gray, 9, y, 11, 15);
                    draw.FillRectangle(i == 1 ? Brushes.ForestGreen : Brushes.RoyalBlue, 7, y + 7, 12, 6);
                    draw.FillRectangle(Brushes.White, 9, y + 9, 6, 1);
                }
                draw.DrawString(names[i], face, Brushes.Black, 30, y, format);
            }
        }
        TextRecognitionResult Read()
        {
            var result = new TextRecognitionResult { Available = true };
            for (int i = 0; i < names.Length; i++)
            {
                int y = 6 + 25 * i;
                var line = new TextLineRegion { Text = names[i], Bounds = new Rectangle(30, y + 3, 68, 11) };
                if (i == 1)
                {
                    line.Text = "2] Bench";
                    var graphic = new Rectangle(7, y, 14, 16);
                    line.Words.Add(new TextWordRegion { Text = "2]", Bounds = graphic });
                    int right = 30;
                    for (int x = 30; x < 80; x++)
                    {
                        bool ink = Enumerable.Range(y, 17).Any(t => image.GetPixel(x, t).G != 255);
                        if (ink) right = x + 1;
                        if (right > 45 && x - right >= 2) break;
                    }
                    line.Words.Add(new TextWordRegion { Text = "Bench", Bounds = new Rectangle(30, y + 3, right - 30, 10) });
                    line.Bounds = RectangleF.Union(graphic, line.Words[1].Bounds);
                }
                else line.Words.Add(new TextWordRegion { Text = names[i], Bounds = line.Bounds });
                result.Lines.Add(line);
            }
            result.RawText = result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            OcrFontProof.SeparateFileBadges(result, image, CancellationToken.None);
            return result;
        }
        var read = Read();
        Check(read.Lines.Select(l => l.Text).SequenceEqual(names) &&
            read.RawText.Contains("2] Bench", StringComparison.Ordinal) &&
            read.ProtectedGraphics.Single() == new Rectangle(7, 31, 14, 16) &&
            read.Lines[1].Bounds.Left >= 30 && read.Lines[1].Words.Count == 2,
            "A repeated sheet icon and full filename raster recover missing text without touching its neighbors");
        image.SetPixel(9, 81, Color.Black);
        var altered = Read();
        Check(altered.ProtectedGraphics.Count == 0 && altered.RawText == altered.Text,
            "An unmatched page outline leaves the original recognition and protection untouched");
    }
}
