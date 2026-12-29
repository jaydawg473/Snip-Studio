using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckOcrGreenPlanes()
    {
        using var image = new Bitmap(241, 132, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(image)) g.Clear(Color.FromArgb(11, 132, 37));
        image.SetPixel(13, 11, Color.FromArgb(63, 138, 72));
        var plane = new OcrMonospace.GreenPlane(image);
        var read = new TextRecognitionResult { Available = true, Language = "en-US" };
        for (int i = 0; i < 10; i++)
            read.Lines.Add(new TextLineRegion { Text = "sample", Bounds = new Rectangle(15, 2 + 12 * i, 60, 10) });
        Check(OcrMonospace.TryRead(read, image, default, plane) == null &&
              !OcrFontProof.TryReadMonoRows(read, image, default, plane) && !plane.IsValueCreated,
            "Plain prose must skip green-channel extraction.");

        foreach (var line in read.Lines) line.Text = "sample: value = 1";
        bool canceled = false;
        try { OcrMonospace.TryRead(read, image, new CancellationToken(true), plane); }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled && !plane.IsValueCreated, "Cancellation precedes a new green-channel read.");
        Check(!OcrFontProof.TryVerifyPanel(read, image, default, plane) && plane.IsValueCreated,
            "Do not trust code-looking metadata on a nearly blank panel.");
        var first = plane.Read(image);
        Check(first.Length == image.Width * image.Height && first[0] == 132 && first[11 * image.Width + 13] == 138 &&
              OcrMonospace.TryRead(read, image, default, plane) == null &&
              !OcrFontProof.TryReadMonoRows(read, image, default, plane) &&
              ReferenceEquals(first, plane.Read(image)) && first.AsSpan().SequenceEqual(OcrMonospace.Green(image)),
            "Sequential code probes must reuse an unchanged, exact green channel for the same snapshot.");

        using var trial = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(trial)) g.Clear(Color.White);
        Check(plane.Read(trial)[0] == 255, "A same-sized trial must use its own pixels.");
        trial.SetPixel(0, 0, Color.Black);
        Check(plane.Read(trial)[0] == 0 && plane.Read(image)[0] == 132,
            "Reread a changed trial without replacing the recognition snapshot.");
        using var crop = image.Clone(new Rectangle(13, 11, 2, 1), image.PixelFormat);
        Check(plane.Read(crop).AsSpan().SequenceEqual(new byte[] { 138, 132 }),
            "A derived crop must use its own origin and dimensions.");

        // End the first recognition before changing the source.
        image.SetPixel(1, 1, Color.Transparent);
        var next = new OcrMonospace.GreenPlane(image);
        Check(next.Read(image).All(v => v == 0),
            "A new recognition must recheck transparency even when the caller reuses a bitmap.");
    }
}
