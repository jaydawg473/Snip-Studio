using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckPrintedIdentifiers()
    {
        const string original = "Tx-801905-Z18", printed = "TX-80190S-Z13";
        var bounds = new RectangleF(48, 63, 102, 10);
        TextRecognitionResult Read()
        {
            var result = new TextRecognitionResult { Available = true, Text = original, RawText = original };
            var line = new TextLineRegion { Text = original, Bounds = bounds };
            line.Words.Add(new TextWordRegion { Text = original, Bounds = bounds });
            result.Lines.Add(line);
            return result;
        }

        using var label = new Bitmap(198, 86, PixelFormat.Format32bppRgb);
        using var print = new Bitmap(220, 40, PixelFormat.Format32bppRgb);
        label.SetResolution(96, 96);
        print.SetResolution(96, 96);
        var paper = Color.FromArgb(246, 237, 219);
        using var font = new Font("Cascadia Mono", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using (var g = Graphics.FromImage(print))
        using (var format = (StringFormat)StringFormat.GenericTypographic.Clone())
        using (var brush = new SolidBrush(Color.FromArgb(31, 35, 29)))
        {
            g.Clear(paper);
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            format.FormatFlags |= StringFormatFlags.NoWrap;
            format.Alignment = format.LineAlignment = StringAlignment.Center;
            g.DrawString(printed, font, brush, new RectangleF(4, 0, 212, 40), format);
        }
        using (var g = Graphics.FromImage(label))
        {
            g.Clear(paper);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(print, new Rectangle(0, 50, 198, 36), 0, 0, 220, 40, GraphicsUnit.Pixel);
        }
        for (int y = 50; y < 86; y++)
        for (int x = 0; x < 198; x++)
        {
            int offset = (x * 13 + (y - 50) * 17) % 15 - 7;
            int value = Math.Clamp(label.GetPixel(x, y).G + offset, 0, 255);
            label.SetPixel(x, y, Color.FromArgb(value, value, value));
        }

        var untouched = Read();
        OcrFontProof.RecoverPrintedIdentifiers(untouched, label, CancellationToken.None);
        Check(untouched.Text == original, "An ordinary unmarked line cannot trigger printed identifier review");
        using (var g = Graphics.FromImage(label))
            for (int x = 12; x < 185; x += 6) g.FillRectangle(Brushes.Black, x, 18, 3, 32);

        var guarded = Read();
        guarded.ProtectedGraphics.Add(bounds);
        OcrFontProof.RecoverPrintedIdentifiers(guarded, label, CancellationToken.None);
        Check(guarded.Text == original, "Printed identifier review respects protected graphics");
        var clipped = Read();
        clipped.Lines[0].RecognitionClipBounds = bounds;
        OcrFontProof.RecoverPrintedIdentifiers(clipped, label, CancellationToken.None);
        Check(clipped.Text == original, "A bounded OCR selection cannot claim nearby label pixels");

        bool canceled = false;
        try { OcrFontProof.RecoverPrintedIdentifiers(untouched, label, new CancellationToken(true)); }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled && untouched.Text == original, "Canceled label review leaves recognized text intact");

        var matched = Read();
        OcrFontProof.RecoverPrintedIdentifiers(matched, label, CancellationToken.None);
        if (font.Name == "Cascadia Mono")
            Check(matched.Text == printed && matched.Lines[0].Text == printed &&
                matched.Lines[0].Words[0].Text == printed && matched.Lines[0].Words[0].Bounds == bounds &&
                matched.RawText == original, "Noisy fixed-pitch print preserves case, digits, raw text and source geometry");
        else
            Check(matched.Text == original, "A substituted font cannot establish the expected typeface");

        using (var g = Graphics.FromImage(label))
        using (var brush = new SolidBrush(paper))
            g.FillRectangle(brush, 95, 61, 8, 14);
        var damaged = Read();
        OcrFontProof.RecoverPrintedIdentifiers(damaged, label, CancellationToken.None);
        Check(damaged.Text == original && damaged.Lines[0].Words[0].Text == original,
            "One unreadable character prevents the entire printed identifier correction");
        completedGroups.Add("Offline printed identifier review and ambiguous, unmarked, protected and clipped controls");
    }
}
