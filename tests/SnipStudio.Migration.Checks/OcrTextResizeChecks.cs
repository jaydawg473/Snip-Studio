using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using SnipStudio.WinUI;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckOcrTextResizeAsync()
    {
        var column = new OcrBounds(80, 20, 150, 16);
        Check(ObjectTransformGeometry.FitOcrTextWidth(65, 48, 100, 320, column) == 65 &&
            ObjectTransformGeometry.FitOcrTextWidth(65, 88.2, 100, 320, column) == 95,
            "Typing preserves the starting width for short text and adds caret room for longer text");
        Check(ObjectTransformGeometry.FitOcrTextWidth(65, 300, 100, 320, column) == 130 &&
            ObjectTransformGeometry.FitOcrTextWidth(65, 300, 100, 210, column) == 110,
            "Automatic growth stops at the protected column boundary or the earlier image edge");
        var smallLine = new OcrBounds(12, 28, 110, 10);
        var outline = ObjectTransformGeometry.TextEditVerticalBounds(25, 34, smallLine);
        Check(outline == (25d, 16d) && outline.Top + outline.Height < 58,
            "A small OCR row keeps centered handles and clears the following row despite a taller hidden editor.");
        Check(ObjectTransformGeometry.TextEditVerticalBounds(25, 56, null) == (24d, 56d),
            "Typing or wrapping restores the full measured editor frame.");
        var frame = new ImageRectangle(100, 30, 65, 1);
        ImageRectangle growLeft = ObjectTransformGeometry.ResizeTextWidth(frame, ObjectGrip.Left, -18.2, 80, 188);
        ImageRectangle growRight = ObjectTransformGeometry.ResizeTextWidth(frame, ObjectGrip.Right, 18.2, 80, 188);
        Check(growLeft == new ImageRectangle(82, 30, 83, 1) && growLeft.Right == frame.Right &&
            growRight == new ImageRectangle(100, 30, 83, 1),
            "Either handle expands the box while the opposite text edge stays fixed");
        Check(ObjectTransformGeometry.ResizeTextWidth(frame, ObjectGrip.Left, 100, 80, 188) == new ImageRectangle(157, 30, 8, 1) &&
            ObjectTransformGeometry.ResizeTextWidth(frame, ObjectGrip.Right, -100, 80, 188) == new ImageRectangle(100, 30, 8, 1) &&
            ObjectTransformGeometry.ResizeTextWidth(frame, ObjectGrip.Left, -100, 80, 188).Left == 80 &&
            ObjectTransformGeometry.ResizeTextWidth(frame, ObjectGrip.Right, 100, 80, 188).Right == 188,
            "Both handles can shrink without crossing and stop at their verified outer boundaries");

        const string originalText = "Source label";
        using var image = new Bitmap(340, 96, PixelFormat.Format32bppArgb);
        using (Graphics paint = Graphics.FromImage(image))
        using (var font = new Font("Segoe UI", 18, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            paint.Clear(Color.White);
            paint.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
            paint.DrawString(originalText, font, Brushes.Black, 98, 34);
            paint.FillRectangle(Brushes.Navy, 35, 30, 7, 32);
            paint.FillRectangle(Brushes.Maroon, 268, 30, 7, 32);
        }
        using var png = new MemoryStream();
        image.Save(png, ImageFormat.Png);
        using EditorSession session = new();
        session.OpenImageBytes(png.ToArray());
        var current = session.GetCaptureBaseline();
        byte[] before = (await session.RenderPreviewAsync()).PngBytes;
        // Seed the visible line geometry while letting the normal editor
        // measure its style and independently check the blank pixels.
        var line = new global::SnipStudio.TextLineRegion { Text = originalText, Bounds = new RectangleF(100, 37, 99, 20) };
        line.Words.Add(new global::SnipStudio.TextWordRegion { Text = "Source", Bounds = new RectangleF(100, 37, 50, 20) });
        line.Words.Add(new global::SnipStudio.TextWordRegion { Text = "label", Bounds = new RectangleF(153, 37, 46, 20) });
        var native = new global::SnipStudio.TextRecognitionResult { Available = true, Text = originalText };
        native.Lines.Add(line);
        var source = new OcrSnapshot(session, current.ImageIdentity, current.Revision, native);
        var draft = await session.PrepareRecognizedLineEditAsync(source, 0)
            ?? throw new InvalidOperationException("The fixture's original raster line must be editable.");
        OcrBounds limits = draft.EditorWidthLimits ?? throw new InvalidOperationException("Expected protected margins.");
        Check(limits.X >= 42 && limits.X < draft.Mask.X - 12 && limits.X + limits.Width <= 268 &&
            limits.X + limits.Width > draft.Location.X + draft.InitialEditorWidth + 12,
            "A raster draft starts with room to expand on both sides and excludes visible neighboring artwork");
        Check(session.ApplyRecognizedLineEdit(draft, draft.Text, draft.Rtf, draft.Argb, draft.FontSize,
            draft.InitialEditorWidth, null, draft.Location) == -1 && session.Revision == current.Revision && !session.CanUndo,
            "The compact initial editing frame does not replace untouched source pixels");

        Expect<ArgumentOutOfRangeException>(() => session.ApplyRecognizedLineEdit(draft, draft.Text, draft.Rtf, draft.Argb,
            draft.FontSize, draft.InitialEditorWidth, null, new ImagePoint(limits.X - 1, draft.Location.Y)),
            "A left handle cannot move text onto unverified pixels");
        var moved = new ImagePoint(draft.Location.X - 12, draft.Location.Y);
        int index = session.ApplyRecognizedLineEdit(draft, draft.Text, draft.Rtf, draft.Argb, draft.FontSize,
            draft.InitialEditorWidth + 12, null, moved);
        var note = session.GetAnnotation(index)?.Text;
        Check(note is not null && Math.Abs(note.Location.X - moved.X) <= 1 &&
            Math.Abs(note.Location.X + note.LayoutWidth - (draft.Location.X + draft.InitialEditorWidth)) <= 1,
            "Applying a left-edge resize persists the horizontal position and keeps the right edge fixed");
        byte[] after = (await session.RenderPreviewAsync()).PngBytes;
        Check(Pixel(after, 39, 42) == Pixel(before, 39, 42) && Pixel(after, 271, 42) == Pixel(before, 271, 42),
            "Applying the resized box leaves neighboring artwork intact");
        var committed = note ?? throw new InvalidOperationException("Expected the applied OCR annotation.");
        var selectionFrame = new ImageRectangle(committed.Location.X, committed.Location.Y, committed.LayoutWidth, 32);
        var selectedHandles = ObjectTransformGeometry.TextWidthHandles(selectionFrame);
        Check(selectedHandles.Left == new ImagePoint(selectionFrame.Left, selectionFrame.Top + 16) &&
            selectedHandles.Right == new ImagePoint(selectionFrame.Right, selectionFrame.Top + 16),
            "After Done, the committed text selection has a width handle on each side of its frame");
        long appliedRevision = session.Revision;
        foreach (var (edge, delta) in new[] { (ObjectGrip.Left, -8), (ObjectGrip.Right, 8) })
        {
            var resized = ObjectTransformGeometry.ResizeTextWidth(selectionFrame, edge, delta, 0, session.ImageWidth);
            bool saved = session.UpdateText(index, committed.Text, committed.Argb, committed.FontSize,
                (float)resized.Width, committed.Rtf, committed.MinimumHeight, new ImagePoint(resized.X, resized.Y));
            var transformed = session.GetAnnotation(index)?.Text;
            Check(saved && transformed is not null && transformed.LayoutWidth == resized.Width &&
                transformed.Location.X == resized.X && transformed.Location.Y == selectionFrame.Y &&
                transformed.MinimumHeight == committed.MinimumHeight &&
                (edge == ObjectGrip.Left ? transformed.Location.X + transformed.LayoutWidth == selectionFrame.Right :
                    transformed.Location.X == selectionFrame.Left),
                "Resizing committed text applies horizontal geometry while the opposite edge stays fixed");
            session.Undo();
            Check(session.Revision == appliedRevision && session.GetAnnotation(index)?.Text is { } restored &&
                restored.Location == committed.Location && restored.LayoutWidth == committed.LayoutWidth,
                "One Undo rolls back the selected text resize without undoing Done");
        }
        session.Undo();
        Check(session.Revision == current.Revision && PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(before),
            "One Undo restores the exact source after resizing in either direction");

        OcrLineEditSnapshot rightDraft = await session.PrepareRecognizedLineEditAsync(source, 0)
            ?? throw new InvalidOperationException("The restored source line must be editable.");
        int rightIndex = session.ApplyRecognizedLineEdit(rightDraft, rightDraft.Text, rightDraft.Rtf, rightDraft.Argb,
            rightDraft.FontSize, rightDraft.InitialEditorWidth + 12, null, rightDraft.Location);
        Check(session.GetAnnotation(rightIndex)?.Text is { } rightNote && rightNote.Location == rightDraft.Location &&
            rightNote.LayoutWidth == rightDraft.InitialEditorWidth + 12,
            "Applying a right-edge resize persists expansion without shifting the left edge");
        session.Undo();

        int ordinary = session.AddText(originalText, new ImagePoint(100, 65), 0xFF000000, 12, 87);
        var untouched = session.GetAnnotation(ordinary)?.Text ?? throw new InvalidOperationException("Expected a text annotation.");
        long beforeOrdinary = session.Revision;
        Check(session.UpdateText(ordinary, untouched.Text, untouched.Argb, untouched.FontSize, 97, untouched.Rtf,
            untouched.MinimumHeight, new ImagePoint(90, 65)) && session.GetAnnotation(ordinary)?.Text?.Location.X == 90,
            "Resizing an existing note from its left edge updates location and width together");
        session.Undo();
        Check(session.Revision == beforeOrdinary && session.GetAnnotation(ordinary)?.Text is { Location.X: 100, LayoutWidth: 87 },
            "One Undo restores both the previous editable-note location and its width");
    }
}
