using System.Drawing;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckOcrRegionDetector()
    {
        var size = new Size(320, 96);
        var gray = new byte[size.Width * size.Height];
        Array.Fill(gray, (byte)250);
        Rectangle[] Detect() => OfflineOcrEngine.DetectTextRegions(size, gray, CancellationToken.None);
        Check(Detect().Length == 0, "No proposed text on a blank capture");
        Check(OfflineOcrEngine.DetectTextRegions(size, [1], CancellationToken.None).Length == 0 &&
            OfflineOcrEngine.DetectTextRegions(new(int.MaxValue, 2), gray, CancellationToken.None).Length == 0,
            "Reject truncated buffers and impossible dimensions before indexing");
        Expect<OperationCanceledException>(() => OfflineOcrEngine.DetectTextRegions(size, gray,
            new CancellationToken(true)), "Cancel the detector even on blank input");

        void Paint(int x, int y, int width, int height, byte shade)
        {
            for (int j = y; j < y + height; j++)
                Array.Fill(gray, shade, j * size.Width + x, width);
        }

        // Distinct H-shaped glyphs with known exact bounds and no font or
        // installed language dependency. Include a gap between two words.
        void Label(int x, int y, byte shade)
        {
            foreach (int offset in new[] { 0, 7, 17, 24 })
            {
                Paint(x + offset, y, 1, 9, shade);
                Paint(x + offset + 4, y, 1, 9, shade);
                Paint(x + offset, y + 4, 5, 1, shade);
            }
        }

        Paint(0, 0, 320, 32, 24);
        Paint(0, 32, 320, 1, 110);
        Paint(0, 64, 320, 1, 110);
        Paint(140, 0, 1, 96, 110);
        Paint(228, 0, 1, 96, 110);
        Paint(20, 40, 10, 10, 100); // solid badge
        Paint(78, 76, 1, 1, 0); // speck
        Paint(180, 78, 14, 1, 60); // separator
        Check(Detect().Length == 0, "No words inferred from table rules, a badge or isolated noise");
        Label(45, 10, 220);
        Label(180, 8, 49);
        Label(45, 41, 225);
        Label(180, 42, 25);
        Paint(272, 42, 2, 8, 35); // a single narrow value with a matching row
        Label(45, 75, 60);
        Paint(46, 72, 2, 2, 60); // detached dot over a stem
        var before = gray.ToArray();
        var rows = Detect();
        Check(rows.SequenceEqual(new Rectangle[]
        {
            new(45, 10, 29, 9), new(180, 8, 29, 9),
            new(45, 41, 29, 9), new(180, 42, 29, 9), new(272, 42, 2, 8),
            new(45, 72, 29, 12)
        }), "Locate faint text, mixed polarity, columns, short values and detached dots in reading order");
        Check(gray.SequenceEqual(before), "Region detection leaves the source raster untouched");
        for (int i = 0; i < gray.Length; i++) gray[i] = (byte)(255 - gray[i]);
        Check(Detect().SequenceEqual(rows), "Inverting the entire screenshot preserves text coordinates");

        Array.Fill(gray, (byte)255);
        Label(0, 0, 10);
        Label(291, 87, 10);
        Check(Detect().SequenceEqual(new Rectangle[] { new(0, 0, 29, 9), new(291, 87, 29, 9) }),
            "Retain text touching opposite capture edges without padding outside the source");
    }
}
