using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckOcrLineColorAtPanelBoundaryAsync()
    {
        const string sourceText = "A7";
        const uint white = 0xFFFFFFFF, black = 0xFF000000;
        using var glyphs = new Bitmap(120, 72);
        using (Graphics graphics = Graphics.FromImage(glyphs))
        using (var font = new Font("Segoe UI", 28, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            graphics.Clear(Color.Black);
            graphics.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
            graphics.DrawString(sourceText, font, Brushes.White, 24, 17);
        }
        Rectangle ink = Rectangle.Empty;
        for (int y = 0; y < glyphs.Height; y++)
        for (int x = 0; x < glyphs.Width; x++)
        {
            if (glyphs.GetPixel(x, y).ToArgb() != Color.White.ToArgb()) continue;
            var pixel = new Rectangle(x, y, 1, 1);
            ink = ink.IsEmpty ? pixel : Rectangle.Union(ink, pixel);
        }
        Check(ink.Width >= 12 && ink.Height >= 12, "The panel-edge fixture contains independently measured glyphs");

        foreach ((uint foreground, uint background, uint page, int margin) in new[]
            { (white, black, white, 2), (0xFFF3F6FFu, 0xFF161A24u, 0xFFFAFAFAu, 9), (black, white, black, 2) })
        {
            Rectangle panel = Rectangle.Inflate(ink, margin, margin);
            using var image = new Bitmap(glyphs.Width, glyphs.Height);
            Color inkColor = Color.FromArgb(unchecked((int)foreground));
            Color panelColor = Color.FromArgb(unchecked((int)background));
            using (Graphics graphics = Graphics.FromImage(image))
            using (var panelBrush = new SolidBrush(panelColor))
            {
                graphics.Clear(Color.FromArgb(unchecked((int)page)));
                graphics.FillRectangle(panelBrush, panel);
            }
            for (int y = ink.Top; y < ink.Bottom; y++)
            for (int x = ink.Left; x < ink.Right; x++)
                if (glyphs.GetPixel(x, y).ToArgb() == Color.White.ToArgb()) image.SetPixel(x, y, inkColor);

            using var bytes = new MemoryStream();
            image.Save(bytes, ImageFormat.Png);
            byte[] original = bytes.ToArray();
            using var session = new EditorSession();
            session.OpenImageBytes(original);
            var baseline = session.GetCaptureBaseline();
            var native = new TextRecognitionResult { Available = true, Text = sourceText };
            var line = new TextLineRegion { Text = sourceText, Bounds = ink };
            line.Words.Add(new TextWordRegion { Text = sourceText, Bounds = ink });
            native.Lines.Add(line);
            var snapshot = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, native);

            OcrLineEditSnapshot draft = await session.PrepareRecognizedLineEditAsync(snapshot, 0)
                ?? throw new InvalidOperationException("The synthetic panel line must be editable.");
            Check(draft.Argb == foreground && draft.BackgroundArgb == background,
                $"Recognized text keeps #{foreground:X8} on #{background:X8} with {margin}px to the contrasting page");
            Check(session.ApplyRecognizedLineEdit(draft, draft.Text, draft.Rtf, draft.Argb, draft.FontSize) < 0 &&
                session.Revision == baseline.Revision && !session.CanUndo,
                "Closing an unchanged panel text draft does not modify the image or history");

            const string replacement = "H";
            const float size = 12;
            string rtf = session.CreateTextRtf(replacement, draft.FontFamily, size, TextFontStyle.Regular, draft.Argb);
            int index = session.ApplyRecognizedLineEdit(draft, replacement, rtf, draft.Argb, size);
            byte[] rendered = (await session.RenderPreviewAsync()).PngBytes;
            Rectangle mask = new((int)draft.Mask.X, (int)draft.Mask.Y, (int)draft.Mask.Width, (int)draft.Mask.Height);
            Check(session.GetAnnotation(index)?.Text is { } note && note.Text == replacement &&
                note.Argb == foreground && Pixel(rendered, panel.Left, panel.Top) == background &&
                Pixel(rendered, mask.Left, mask.Top) == background && Pixel(rendered, panel.Left - 1, panel.Top) == page &&
                PixelHash(rendered) != PixelHash(original),
                "Committing uses the draft ink and leaves the background and adjacent page pixels intact");
            var (visiblePixels, maximumDelta) = MeasurePanelGlyph(rendered, mask, panelColor, inkColor);
            Check(visiblePixels >= 2,
                $"The #{foreground:X8} glyph on #{background:X8} has visible ink (pixels: {visiblePixels}, peak contrast delta: {maximumDelta:F3})");
            session.Undo();
            Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(original),
                "Undo restores the original raster exactly after a panel text edit");
        }
    }

    private static (int VisiblePixels, float MaximumDelta) MeasurePanelGlyph(byte[] png, Rectangle mask, Color panel, Color ink)
    {
        using var stream = new MemoryStream(png, writable: false);
        using var image = new Bitmap(stream);
        float panelBrightness = panel.GetBrightness();
        int direction = ink.GetBrightness() > panelBrightness ? 1 : -1;
        int visiblePixels = 0;
        float maximumDelta = 0;
        for (int y = mask.Top + 1; y < mask.Bottom - 1; y++)
        for (int x = mask.Left + 1; x < mask.Right - 1; x++)
        {
            // The exported glyph is antialiased over the panel. Check the
            // direction and magnitude of the change against that panel.
            float delta = direction * (image.GetPixel(x, y).GetBrightness() - panelBrightness);
            if (delta >= .2f) visiblePixels++;
            maximumDelta = Math.Max(maximumDelta, delta);
        }
        return (visiblePixels, maximumDelta);
    }
}
