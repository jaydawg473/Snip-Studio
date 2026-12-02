using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckOcrNavigationAfterLineEditAsync()
    {
        const string first = "First 0008", second = "Second 0009";
        using var image = new Bitmap(320, 116);
        using (Graphics graphics = Graphics.FromImage(image))
        using (var font = new Font("Segoe UI", 20, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
            graphics.DrawString(first, font, Brushes.Black, 20, 10);
            graphics.DrawString(second, font, Brushes.Black, 20, 62);
        }
        Rectangle firstInk = MeasureInk(new Rectangle(0, 0, 320, 54));
        Rectangle secondInk = MeasureInk(new Rectangle(0, 54, 320, 62));
        Check(firstInk.Width >= 20 && secondInk.Width >= 20, "The navigation fixture has separate source text rows");

        using var bytes = new MemoryStream();
        image.Save(bytes, ImageFormat.Png);
        byte[] original = bytes.ToArray();
        using EditorSession session = new();
        session.OpenImageBytes(original);
        var before = session.GetCaptureBaseline();
        var graphic = new Rectangle(200, 3, 12, 12);
        var native = new TextRecognitionResult { Available = true, Text = first + "\n" + second };
        native.Lines.Add(Line(first, firstInk, graphic));
        native.Lines.Add(Line(second, secondInk, Rectangle.Empty));
        var extracted = new OcrSnapshot(session, before.ImageIdentity, before.Revision, native);

        OcrLineEditSnapshot draft = await session.PrepareRecognizedLineEditAsync(extracted, 0)
            ?? throw new InvalidOperationException("The first source row is editable.");
        int unchanged = session.ApplyRecognizedLineEdit(draft, draft.Text, draft.Rtf, draft.Argb, draft.FontSize);
        Check(unchanged < 0 && !session.CanUndo &&
            ReferenceEquals(extracted, session.PrepareOcrNavigationAfterLineEdit(draft, before.Revision, unchanged)),
            "An untouched source draft keeps its recognized snapshot and creates no Undo step");

        const string replacement = "I";
        string rtf = session.CreateTextRtf(replacement, draft.FontFamily, 12, TextFontStyle.Regular, draft.Argb);
        int noteIndex = session.ApplyRecognizedLineEdit(draft, replacement, rtf, draft.Argb, 12);
        long editedRevision = session.Revision;
        OcrSnapshot navigation = session.PrepareOcrNavigationAfterLineEdit(draft, before.Revision, noteIndex)
            ?? throw new InvalidOperationException("A committed source edit can preserve navigation to the second row.");
        var secondPoint = new ImagePoint(secondInk.Left + 2, secondInk.Top + secondInk.Height / 2);
        Check(!session.IsOcrSnapshotCurrent(extracted) && session.IsOcrSnapshotCurrent(navigation) &&
            navigation.Lines is [{ Text: second }] && session.GetAnnotation(noteIndex)?.Text?.Text == replacement &&
            session.FindRecognizedLineForNavigation(navigation, secondPoint, 2)?.Text == second,
            "Switching rows keeps the first commit and opens adjacent source text without reusing stale copy data");
        Check(navigation.ProtectedGraphics.Contains(new OcrBounds(graphic.X, graphic.Y, graphic.Width, graphic.Height)) &&
            navigation.ProtectedGraphics.Contains(draft.Mask) &&
            session.FindRecognizedLineForNavigation(navigation, new ImagePoint(firstInk.Left + 2, firstInk.Top + 2), 2) is null,
            "Navigation keeps old protected graphics and excludes the edited source pixels");
        OcrLineEditSnapshot? next = await session.PrepareRecognizedLineEditAsync(navigation, 0);
        Check(next is { Text: second } && session.Revision == editedRevision && session.AnnotationCount == 2 &&
            session.PrepareOcrNavigationAfterLineEdit(draft, before.Revision - 1, noteIndex) is null,
            "Preparing the second row creates no additional edit and rejects a mismatched source revision");
        session.Undo();
        Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(original),
            "Undo after switching rows restores the first source row exactly");
        int unrelated = session.AddText(replacement, draft.Location, draft.Argb, 12, draft.LayoutWidth, rtf);
        Check(session.PrepareOcrNavigationAfterLineEdit(draft, before.Revision, unrelated) is null,
            "A normal text annotation cannot stand in for a committed source mask");
        session.OpenImageBytes(original);
        Check(session.PrepareOcrNavigationAfterLineEdit(draft, before.Revision, noteIndex) is null,
            "Opening identical pixels as a new snip invalidates the old navigation snapshot");

        Rectangle MeasureInk(Rectangle scan)
        {
            Rectangle result = Rectangle.Empty;
            for (int y = scan.Top; y < scan.Bottom; y++)
            for (int x = scan.Left; x < scan.Right; x++)
            {
                if (image.GetPixel(x, y).ToArgb() == Color.White.ToArgb()) continue;
                var pixel = new Rectangle(x, y, 1, 1);
                result = result.IsEmpty ? pixel : Rectangle.Union(result, pixel);
            }
            return result;
        }

        static TextLineRegion Line(string text, Rectangle bounds, Rectangle graphic)
        {
            var line = new TextLineRegion { Text = text, Bounds = bounds, ExcludedGraphicBounds = graphic };
            line.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
            return line;
        }
    }
}
