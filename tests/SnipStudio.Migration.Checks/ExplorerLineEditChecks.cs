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
        int secondOutside = 0, secondChanged = 0;
        float secondWidth = 0;
        RectangleF secondInk = default;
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
            string multiline = replacement + "\n";
            string multilineRtf = session.CreateTextRtf(multiline, draft.FontFamily, draft.FontSize, draft.FontStyle, draft.Argb);
            Expect<InvalidOperationException>(() => session.ApplyRecognizedLineEdit(draft, multiline, multilineRtf,
                draft.Argb, draft.FontSize, width, null, draft.Location), "A trailing line break cannot replace a single source row");
            Check(session.Revision == revision && session.AnnotationCount == 0, "Rejected paste leaves the original image intact");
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

            // The next click opens the committed annotation, without rescanning
            // the picture or creating a second erase mask. Simulate a preview
            // that underestimates the rendered RTF width on this second edit.
            var reopened = session.GetAnnotation(index)?.Text ?? throw new InvalidOperationException("Missing edited name.");
            Check(reopened.EditorWidthLimits == limits, "Reopening the note after Redo retains the original verified band");
            const string second = "SnipStudio-0.7.6-RC01-RC02-Setup.exe";
            string Format(string value) => session.CreateTextRtf(value, reopened.FontFamily, reopened.FontSize,
                reopened.FontStyle, reopened.Argb);
            string secondRtf = Format(second);
            secondWidth = session.FitRecognizedEditorWidth(secondRtf, reopened.LayoutWidth, reopened.Location.X, limits);
            Check(secondWidth > reopened.LayoutWidth && reopened.Location.X + secondWidth <= limits.X + limits.Width &&
                session.UpdateText(index, second, reopened.Argb, reopened.FontSize, secondWidth, secondRtf,
                    reopened.MinimumHeight, reopened.Location), "A second longer name fits without a manual resize");
            var updated = session.GetAnnotation(index)?.Text ?? throw new InvalidOperationException("Missing second edit.");
            secondInk = new RectangleF((float)updated.InkBounds.X, (float)updated.InkBounds.Y,
                (float)updated.InkBounds.Width, (float)updated.InkBounds.Height);
            Check(updated.EditorWidthLimits == limits && updated.FontSize == reopened.FontSize &&
                updated.Text == second && session.AnnotationCount == 2 &&
                secondInk.Width > finalInk.Width && secondInk.Top >= limits.Y && secondInk.Bottom <= limits.Y + limits.Height,
                "The reopened name stays on its own line at the same size with one original mask");
            byte[] twice = (await session.RenderPreviewAsync()).PngBytes;
            File.WriteAllBytes(Path.Combine(output, "explorer-after-second-edit.png"), twice);
            using var secondStream = new MemoryStream(twice);
            using var secondImage = new Bitmap(secondStream);
            for (int y = 0; y < after.Height; y++)
            for (int x = 0; x < after.Width; x++)
            {
                if (after.GetPixel(x, y).ToArgb() == secondImage.GetPixel(x, y).ToArgb()) continue;
                if (cell.Contains(x, y)) secondChanged++;
                else secondOutside++;
            }
            Check(secondChanged > 20 && secondOutside == 0, "No icon, date or adjacent row changes on the second edit");
            long secondRevision = session.Revision;
            foreach (string invalid in new[] { second + "\n", second + second })
            {
                Expect<InvalidOperationException>(() => session.UpdateText(index, invalid, updated.Argb, updated.FontSize,
                    updated.LayoutWidth, Format(invalid), updated.MinimumHeight, updated.Location),
                    "An explicit trailing line break or a replacement requiring wrapping is rejected");
                Check(session.Revision == secondRevision && session.GetAnnotation(index)?.Text == updated,
                    "Rejected text leaves the original edit and history intact");
            }
            Check(session.MoveAnnotation(index, new ImagePoint(0, 28)) &&
                session.GetAnnotation(index)?.Text?.EditorWidthLimits is null, "A moved note releases its old row");
            session.Undo();
            Check(session.GetAnnotation(index)?.Text == updated, "Undoing movement restores row protection");
            session.Undo();
            Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(result),
                "One further Undo restores the first replacement exactly");
            session.Redo();
            Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(twice),
                "Redo restores the second longer filename exactly");
            int ordinary = session.AddText("One\nTwo", new ImagePoint(320, 4), reopened.Argb, 12, 90);
            Check(session.GetAnnotation(ordinary)?.Text is { Text: "One\nTwo", EditorWidthLimits: null },
                "An ordinary multiline note remains independent of OCR row constraints");
            session.Undo();
        }
        finally
        {
            File.WriteAllText(Path.Combine(output, "explorer-edit.json"), JsonSerializer.Serialize(new
            {
                snapshot.Available, snapshot.Lines, Draft = draft, MeasuredBoxWidth = width,
                OriginalInk = priorInk, EditedInk = finalInk, ChangedPixels = changed, OutsideChanges = outside,
                SecondEditorWidth = secondWidth, SecondInk = secondInk, SecondChangedPixels = secondChanged,
                SecondOutsideChanges = secondOutside
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        await CheckSelectedExplorerRowAsync(nearTop: false);
        await CheckSelectedExplorerRowAsync(nearTop: true);
        await CheckSelectedExplorerRowAsync(nearTop: false, corner: true);
    }

    private static async Task CheckSelectedExplorerRowAsync(bool nearTop, bool corner = false)
    {
        // Hold the OCR geometry fixed so this exercises conversion even when
        // Windows changes how it rounds fractional bounds after scaling.
        const string name = "Cooling loop (north).dwg", date = "9/07/2026 1:05 PM";
        var panel = Color.FromArgb(240, 240, 240);
        int rowTop = nearTop ? 23 : 20, drawTop = nearTop ? 23 : 22;
        string edge = corner ? "lower left" : nearTop ? "upper" : "lower";
        using var image = new Bitmap(360, 64);
        using (var g = Graphics.FromImage(image))
        using (var fill = new SolidBrush(panel))
        using (var font = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            g.Clear(Color.White);
            g.FillRectangle(fill, 6, rowTop, 350, 19);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            void Draw(string text, int x, int y, Color paper) => TextRenderer.DrawText(g, text, font,
                new Point(x, y), Color.Black, paper, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            Draw("Previous.csv", 8, 2, Color.White);
            Draw(name, 8, drawTop, panel);
            Draw(date, 218, drawTop, panel);
            Draw("Next.txt", 8, 42, Color.White);
        }
        using var encoded = new MemoryStream();
        image.Save(encoded, ImageFormat.Png);
        byte[] original = encoded.ToArray();
        using var session = new EditorSession();
        session.OpenImageBytes(original);
        var baseline = session.GetCaptureBaseline();
        var read = new SnipStudio.TextRecognitionResult { Available = true, Text = name + " " + date };
        read.Lines.Add(new SnipStudio.TextLineRegion { Text = name, Bounds = new RectangleF(corner ? 7.5f : 8.5f, 24.5f, 134, 13) });
        read.Lines.Add(new SnipStudio.TextLineRegion { Text = date, Bounds = new RectangleF(218, 24.5f, 96.5f, 11) });
        var snapshot = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, read);
        var result = await session.ConvertRecognizedTextAsync(snapshot, [0]);
        Check(result.Applied && result.ConvertedLineCount == 1 && session.AnnotationCount == 2 &&
            session.GetAnnotation(result.LastAnnotationIndex)?.Text is { Text: name, Argb: 0xff000000 } note &&
            note.InkBounds.X >= (corner ? 7 : 8) && note.InkBounds.X + note.InkBounds.Width < 218 &&
            note.InkBounds.Y >= 24 && note.InkBounds.Y + note.InkBounds.Height <= 38,
            $"Selected filename converts verbatim on one line near the {edge} selection edge. " + result.Message);
        byte[] rendered = (await session.RenderPreviewAsync()).PngBytes;
        using var stream = new MemoryStream(rendered);
        using var after = new Bitmap(stream);
        int outside = 0;
        for (int y = 0; y < image.Height; y++)
        for (int x = 0; x < image.Width; x++)
            if ((x < (corner ? 7 : 8) || x >= 218 || y < 24 || y >= 38) && image.GetPixel(x, y) != after.GetPixel(x, y)) outside++;
        Check(outside == 0 && after.GetPixel(6, rowTop) == panel && after.GetPixel(6, rowTop + 18) == panel,
            $"The {edge} selection edge, blank margins, page, adjacent rows and date remain unchanged. Outside changes {outside}");
        session.Undo();
        Check(session.Revision == baseline.Revision && session.AnnotationCount == 0 &&
            PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(original),
            "One Undo restores every original pixel of the selected row");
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
