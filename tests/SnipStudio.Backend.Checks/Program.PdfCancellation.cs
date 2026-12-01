using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckPdfCancellationAsync(string output)
    {
        using var image = new Bitmap(512, 320);
        using (Graphics graphics = Graphics.FromImage(image))
            graphics.Clear(Color.Navy);

        // Cancel after the image header reaches the real PDF encoder but
        // before it compresses any rows. The stream itself never throws.
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancelAtPdfImageHeaderStream(cancellation);
        var encode = typeof(SnipStudio.PdfExportService).GetMethod("Write",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        bool canceled = false;
        try { _ = encode.Invoke(null, new object[] { image, stream, cancellation.Token }); }
        catch (TargetInvocationException failure) when (failure.InnerException is OperationCanceledException operation &&
            operation.CancellationToken == cancellation.Token)
        {
            canceled = true;
        }
        string partial = Encoding.ASCII.GetString(stream.ToArray());
        Check(stream.EncounteredImageHeader, "PDF cancellation exercised the encoder after the image header");
        Check(canceled && !partial.Contains("endstream", StringComparison.Ordinal),
            "PDF encoding responds to cancellation before finishing its image stream");

        string path = Path.Combine(output, "canceled-existing-export.pdf");
        byte[] original = "existing destination bytes"u8.ToArray();
        File.WriteAllBytes(path, original);
        using var editor = new EditorSession();
        editor.OpenImageBytes(CreateImage());
        var target = await EditorSession.PrepareSaveTargetAsync(path);
        await ExpectAsync<OperationCanceledException>(() => editor.ExportPreparedAsync(target, cancellation.Token),
            "Canceled PDF export reports cancellation");
        Check(File.ReadAllBytes(path).SequenceEqual(original), "Canceled PDF export preserves the existing file bytes");
        Check(!Directory.EnumerateFiles(output, ".snip-*").Any(), "Canceled PDF export leaves no staging files");
    }

    private sealed class CancelAtPdfImageHeaderStream(CancellationTokenSource cancellation) : MemoryStream
    {
        public bool EncounteredImageHeader { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            if (!EncounteredImageHeader && Encoding.ASCII.GetString(buffer, offset, count)
                .Contains("/Subtype /Image", StringComparison.Ordinal))
            {
                EncounteredImageHeader = true;
                cancellation.Cancel();
            }
        }
    }
}
