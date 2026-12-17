using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckDarkOcrPreparation()
    {
        var size = new Size(240, 42);
        CheckDarkInk(Color.Black, Color.Gainsboro, new Point(16, 11));
        CheckDarkInk(Color.FromArgb(30, 30, 30), Color.Blue, new Point(0, 1));

        byte[] light = CreateOcrRaster(size, Color.White);
        DrawOcrGlyphs(light, size, Color.Black, new Point(16, 11));
        CheckUnchanged(light, "Dark OCR preparation leaves dark text on a white background unchanged");
        byte[] faint = CreateOcrRaster(size, Color.White);
        DrawOcrGlyphs(faint, size, Color.FromArgb(217, 217, 217), new Point(16, 11));
        Check(TextRecognition.PrepareTextContrast(faint, size, CancellationToken.None) &&
            faint[0] == 255 && faint[(11 * size.Width + 16) * 4] < 32,
            "Faint strokes on a small light label are normalized without darkening its paper");

        byte[] mixed = CreateOcrRaster(size, Color.Black);
        PaintOcrPixels(mixed, size, new Rectangle(140, 0, 100, size.Height), Color.White);
        DrawOcrGlyphs(mixed, size, Color.White, new Point(16, 11));
        DrawOcrGlyphs(mixed, size, Color.Black, new Point(156, 11));
        CheckUnchanged(mixed, "Dark OCR preparation leaves a capture with substantial light and dark panels unchanged");
        Check(!TextRecognition.PrepareTextContrast(mixed, size, CancellationToken.None),
            "Mixed panels also bypass the light-label contrast pass");

        CheckUnchanged(CreateOcrRaster(size, Color.FromArgb(22, 22, 22)),
            "Dark OCR preparation leaves a blank charcoal frame unchanged");

        byte[] freeform = CreateOcrRaster(size, Color.Black);
        DrawOcrGlyphs(freeform, size, Color.White, new Point(16, 11));
        PaintOcrPixels(freeform, size, new Rectangle(0, 0, size.Width, 5), Color.Transparent);
        CheckUnchanged(freeform, "Dark OCR preparation leaves a transparent capture on the standard rendering path");

        byte[] canceledPixels = CreateOcrRaster(size, Color.Black);
        DrawOcrGlyphs(canceledPixels, size, Color.White, new Point(16, 11));
        byte[] beforeCancel = canceledPixels.ToArray();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Expect<OperationCanceledException>(() => TextRecognition.PrepareDarkText(canceledPixels, size, cancellation.Token),
            "Dark OCR preparation observes a canceled request");
        Check(canceledPixels.AsSpan().SequenceEqual(beforeCancel),
            "A request canceled before dark OCR preparation leaves the pixels unchanged");

        void CheckDarkInk(Color panel, Color ink, Point origin)
        {
            byte[] pixels = CreateOcrRaster(size, panel);
            DrawOcrGlyphs(pixels, size, ink, origin);
            Check(TextRecognition.PrepareDarkText(pixels, size, CancellationToken.None),
                $"Dark OCR preparation normalizes {ink.Name} text over {panel.Name}");

            int stroke = (origin.Y * size.Width + origin.X) * 4;
            int gap = ((origin.Y + 2) * size.Width + origin.X + 4) * 4;
            int background = pixels.Length - 4;
            byte lightLevel = pixels[background];
            byte inkLevel = pixels[stroke];
            Check(lightLevel >= 245 && pixels[background + 1] == lightLevel && pixels[background + 2] == lightLevel &&
                inkLevel <= lightLevel - 96 && pixels[stroke + 1] == inkLevel && pixels[stroke + 2] == inkLevel &&
                pixels.AsSpan(gap, 3).SequenceEqual(pixels.AsSpan(background, 3)),
                "Dark OCR preparation makes glyph strokes dark and keeps the spaces and source pixel positions");
            Check(Enumerable.Range(0, size.Width * size.Height).All(index => pixels[index * 4 + 3] == 255),
                "Dark OCR preparation preserves opaque alpha throughout the recognition pixels");
        }

        void CheckUnchanged(byte[] pixels, string message)
        {
            byte[] before = pixels.ToArray();
            Check(!TextRecognition.PrepareDarkText(pixels, size, CancellationToken.None) &&
                pixels.AsSpan().SequenceEqual(before), message);
        }
    }

    private static byte[] CreateOcrRaster(Size size, Color background)
    {
        var pixels = new byte[size.Width * size.Height * 4];
        PaintOcrPixels(pixels, size, new Rectangle(Point.Empty, size), background);
        return pixels;
    }

    private static void DrawOcrGlyphs(byte[] pixels, Size size, Color color, Point origin)
    {
        for (int index = 0; index < 5; index++)
        {
            int x = origin.X + index * 12;
            PaintOcrPixels(pixels, size, new Rectangle(x, origin.Y, 2, 13), color);
            PaintOcrPixels(pixels, size, new Rectangle(x + 7, origin.Y, 2, 13), color);
            PaintOcrPixels(pixels, size, new Rectangle(x + 2, origin.Y + 6, 5, 2), color);
        }
    }

    private static void PaintOcrPixels(byte[] pixels, Size size, Rectangle area, Color color)
    {
        for (int y = area.Top; y < area.Bottom; y++)
        for (int x = area.Left; x < area.Right; x++)
        {
            int offset = (y * size.Width + x) * 4;
            pixels[offset] = color.B;
            pixels[offset + 1] = color.G;
            pixels[offset + 2] = color.R;
            pixels[offset + 3] = color.A;
        }
    }
}
