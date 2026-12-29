using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Text.Json;
using System.Windows.Forms;
using SnipStudio.WinUI;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    // Use the production recognizer and style matcher. No seeded OCR coordinates or
    // inferred font override. The second row has a 16 px icon beside 12 px type.
    private static async Task CheckExplorerLineEditAsync(string output)
    {
        Directory.CreateDirectory(output);
        const string original = "SnipStudio-0.7.6-Setup.exe";
        const string replacement = "SnipStudio-0.7.6-RC01-Setup.exe";
        var cell = new Rectangle(21, 37, 238, 28);
        byte[] input = ExplorerInstallerRows();
        File.WriteAllBytes(Path.Combine(output, "explorer-before.png"), input);
        using var session = new EditorSession();
        session.OpenImageBytes(input);
        var revision = session.Revision;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        var snapshot = await session.RecognizeTextAsync(budget.Token);
        var candidates = snapshot.Lines.Where(l => l.Bounds.X < cell.Right &&
            l.Bounds.X + l.Bounds.Width > cell.Left &&
            l.Bounds.Y + l.Bounds.Height / 2 >= cell.Top && l.Bounds.Y + l.Bounds.Height / 2 < cell.Bottom).ToArray();
        var line = candidates.MaxBy(l => l.Bounds.Width);
        OcrLineEditSnapshot? draft = null;
        float width = 0;
        Rectangle priorInk = default, finalInk = default;
        int outside = 0, changed = 0;
        try
        {
            Check(snapshot.Available && line is not null, "The installer name is recognized in its row");
            draft = await session.PrepareRecognizedLineEditAsync(snapshot, line!.Index, budget.Token)
                ?? throw new InvalidOperationException("The raster filename did not open for editing.");
            Check(candidates.Length == 1 && draft.Text == original && line.Text == original,
                $"The icon is not an extra letter and the entire filename is editable. Got '{draft.Text}'");
            Check(draft.FontSize is >= 10 and <= 14 && !draft.FontStyle.HasFlag(TextFontStyle.Bold),
                $"The estimated type stays close to the regular 12 px source. Got {draft.FontSize} px {draft.FontStyle}");
            Check(draft.Mask.X >= cell.Left - 1 && draft.Mask.X + draft.Mask.Width <= cell.Right &&
                draft.Mask.Y >= cell.Top && draft.Mask.Y + draft.Mask.Height <= cell.Bottom,
                "The mask clears the icon, adjacent rows, and date");
            var limits = draft.EditorWidthLimits ?? throw new InvalidOperationException("Missing protected editing limits.");
            using var font = new Font(draft.FontFamily, draft.FontSize, (FontStyle)draft.FontStyle, GraphicsUnit.Pixel);
            int measured = TextRenderer.MeasureText(replacement, font, Size.Empty,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
            width = ObjectTransformGeometry.FitOcrTextWidth(draft.InitialEditorWidth, measured, draft.Location.X,
                session.ImageWidth, limits);
            Check(width >= measured && draft.Location.X + width <= cell.Right,
                "The edited filename fits in the available space before the date");
            string rtf = session.CreateTextRtf(replacement, draft.FontFamily, draft.FontSize, draft.FontStyle, draft.Argb);
            int index = session.ApplyRecognizedLineEdit(draft, replacement, rtf, draft.Argb, draft.FontSize,
                width, null, draft.Location);
            Check(index == 1 && session.GetAnnotation(0)?.Text == null && session.GetAnnotation(index)?.Text is { Text: replacement } note &&
                note.FontSize == draft.FontSize && session.AnnotationCount == 2, "A source mask and one editable note hold the complete replacement");
            byte[] result = (await session.RenderPreviewAsync()).PngBytes;
            File.WriteAllBytes(Path.Combine(output, "explorer-after.png"), result);
            using var inputStream = new MemoryStream(input);
            using var resultStream = new MemoryStream(result);
            using var before = new Bitmap(inputStream);
            using var after = new Bitmap(resultStream);
            Check(before.Size == after.Size, "Editing leaves the screenshot dimensions unchanged");
            for (int y = 0; y < before.Height; y++)
            for (int x = 0; x < before.Width; x++)
            {
                Color a = before.GetPixel(x, y), b = after.GetPixel(x, y);
                bool differs = a.ToArgb() != b.ToArgb();
                if (!cell.Contains(x, y)) { if (differs) outside++; continue; }
                if (differs) changed++;
                var pixel = new Rectangle(x, y, 1, 1);
                if (a.GetBrightness() < .7f) priorInk = priorInk.IsEmpty ? pixel : Rectangle.Union(priorInk, pixel);
                if (b.GetBrightness() < .7f) finalInk = finalInk.IsEmpty ? pixel : Rectangle.Union(finalInk, pixel);
            }
            Check(outside == 0 && changed > 20,
                $"Only the intended name changes, including preservation of all icon pixels. Outside changes {outside}");
            Check(finalInk.Width > priorInk.Width && Math.Abs(finalInk.Height - priorInk.Height) <= 3 &&
                Math.Abs(finalInk.Top - priorInk.Top) <= 3 && Math.Abs(finalInk.Left - priorInk.Left) <= 3,
                $"Replacement keeps a single line and its anchor. Original {priorInk}, edited {finalInk}");
            session.Undo();
            Check(session.Revision == revision && session.AnnotationCount == 0 &&
                PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(input),
                "Undo restores the complete installer list exactly");
            session.Redo();
            Check(session.GetAnnotation(index)?.Text?.Text == replacement &&
                PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(result),
                "Redo restores the edited filename and every unchanged pixel");
        }
        finally
        {
            File.WriteAllText(Path.Combine(output, "explorer-edit.json"), JsonSerializer.Serialize(new
            {
                snapshot.Available, snapshot.Lines, Draft = draft, MeasuredBoxWidth = width,
                OriginalInk = priorInk, EditedInk = finalInk, ChangedPixels = changed, OutsideChanges = outside
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static byte[] ExplorerInstallerRows()
    {
        string[] builds = ["3", "6", "9", "10", "12", "13"];
        string[] dates = ["12/3/2026 9:14 AM", "12/17/2026 1:23 PM", "12/22/2026 4:21 PM",
            "12/28/2026 2:37 PM", "12/28/2026 3:20 PM", "12/29/2026 3:15 PM"];
        string[] sizes = ["244,177 KB", "244,351 KB", "244,563 KB", "244,564 KB", "244,564 KB", "244,620 KB"];
        using var iconStream = typeof(Program).Assembly.GetManifestResourceStream("ExplorerLineEdit.ico")
            ?? throw new InvalidOperationException("Missing embedded Explorer icon");
        using var icon = new Icon(iconStream, 16, 16);
        using var font = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        using var image = new Bitmap(616, 183, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            foreach (int divider in new[] { 257, 401, 521, 600 }) g.DrawLine(Pens.Gainsboro, divider, 0, divider, 4);
            g.FillRectangle(Brushes.LightGray, 0, 151, 598, 24);
            g.DrawRectangle(Pens.DimGray, 0, 151, 597, 23);
            for (int i = 0; i < builds.Length; i++)
            {
                int y = 15 + i * 28;
                Color ink = i == builds.Length - 1 ? Color.Black : Color.FromArgb(66, 78, 94);
                g.DrawIcon(icon, new Rectangle(4, y, 16, 16));
                Color paper = i == builds.Length - 1 ? Color.LightGray : Color.White;
                void Draw(string value, int x, Color color) => TextRenderer.DrawText(g, value, font,
                    new Point(x, y), color, paper, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                Draw($"SnipStudio-0.7.{builds[i]}-Setup.exe", 24, Color.Black);
                Draw(dates[i], 264, ink);
                Draw("Application", 408, ink);
                Draw(sizes[i], 537, ink);
            }
        }
        using var encoded = new MemoryStream();
        image.Save(encoded, ImageFormat.Png);
        return encoded.ToArray();
    }
}
