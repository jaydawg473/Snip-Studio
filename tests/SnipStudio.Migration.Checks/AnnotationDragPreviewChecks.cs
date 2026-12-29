using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckPlacedShapeOutlineColor()
    {
        using var session = new EditorSession();
        const uint newColor = 0xFF0078D4;
        foreach (AnnotationShape kind in Enum.GetValues<AnnotationShape>())
        {
            session.OpenImageBytes(CreateImage(200, 130));
            uint? fill = kind is AnnotationShape.Rectangle or AnnotationShape.Ellipse ? 0xFF008000 : null;
            Check(session.AddShape(kind, new(12, 14), new(40, 26), 0xFF883030, 3, fill,
                    SnipStudio.ShapeOutlinePattern.Dotted, outlineOpacity: 65) && session.RotateAnnotation(0, 37),
                $"Create a styled and rotated {kind} for recoloring");
            AnnotationSnapshot original = session.GetAnnotation(0)!;
            ShapeAnnotationSnapshot before = original.Shape!;
            Check(session.UpdateShapeOutlineColor(original, newColor), $"Recolor the placed {kind}");
            AnnotationSnapshot changed = session.GetAnnotation(0)!;
            ShapeAnnotationSnapshot after = changed.Shape!;
            Check(after == (before with { OutlineArgb = newColor, Endpoints = after.Endpoints }) &&
                before.Endpoints.SequenceEqual(after.Endpoints),
                $"Recoloring preserves {kind} geometry, rotation, width, fill, opacity and pattern");
            Expect<InvalidOperationException>(() => session.UpdateShapeOutlineColor(original, 0xFF000000),
                $"Reject a stale {kind} outline color edit");
            Check(!session.UpdateShapeOutlineColor(changed, newColor) && session.Revision == changed.Revision,
                $"Reapplying the same {kind} color leaves history unchanged");
            session.Undo();
            Check(session.GetAnnotation(0)!.Shape!.OutlineArgb == before.OutlineArgb, $"Undo restores the {kind} color");
            session.Redo();
            Check(session.GetAnnotation(0)!.Shape!.OutlineArgb == newColor, $"Redo restores the edited {kind} color");
        }
    }

    private static async Task CheckAnnotationDragPreviewAsync()
    {
        using var session = new EditorSession();
        CheckPlacedShapeOutlineColor();
        byte[] source = CreateImage(200, 130);
        session.OpenImageBytes(source);
        const uint green = 0xFF00AB00, red = 0xFFB00000, blue = 0xFF0000C0;
        session.AddShape(AnnotationShape.Rectangle, new(12, 12), new(95, 65), green, 3, green);
        session.AddShape(AnnotationShape.Rectangle, new(40, 20), new(135, 86), red, 3, red);
        session.AddShape(AnnotationShape.Rectangle, new(82, 35), new(160, 111), blue, 3, blue);
        AnnotationSnapshot item = session.GetAnnotation(1)!;
        await CheckPropertyPreviewAsync(session, item);
        AnnotationDragPreview preview = await session.RenderAnnotationDragPreviewAsync(item, CancellationToken.None)
            ?? throw new InvalidOperationException("Current object has no drag snapshot.");
        var spriteOffset = preview.ObjectFrame;
        int objectX = 102 - (int)spriteOffset.Left, objectY = 51 - (int)spriteOffset.Top;
        Check(Pixel(preview.BelowPng, 68, 51) == green && Pixel(preview.BelowPng, 102, 51) == Pixel(source, 102, 51),
            "Base and preceding layers render without the dragged pixels or later annotation");
        Check(Pixel(preview.ObjectPng, objectX, objectY) == red && (Pixel(preview.ObjectPng, 0, 0) >> 24) == 0,
            "The selected sprite is correctly positioned and independently transparent");
        Check(preview.AbovePng is { } upper && Pixel(upper, 102, 51) == blue && (Pixel(upper, 68, 51) >> 24) == 0,
            "Later annotations remain above the dragged object");
        Check(session.Revision == item.Revision && session.AnnotationCount == 3 && session.IsAnnotationCurrent(item),
            "Preparing the object layers does not edit the document");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await ExpectAsync<OperationCanceledException>(() => session.RenderAnnotationDragPreviewAsync(item, canceled.Token),
            "Cancellation stops drag preparation without editing the document");
        session.MoveAnnotation(item, new(6, 0));
        Check(await session.RenderAnnotationDragPreviewAsync(item, CancellationToken.None) is null,
            "A stale object selection cannot replace the visible preview");
        await CheckTextNoteEditBackdropAsync();
    }

    private static async Task CheckPropertyPreviewAsync(EditorSession original, AnnotationSnapshot selected)
    {
        var originalPixels = PixelHash((await original.RenderPreviewAsync()).PngBytes);
        using (var draft = original.CreateAnnotationPreviewSession())
        {
            Check(draft.ImageWidth == original.ImageWidth && draft.ImageHeight == original.ImageHeight &&
                draft.AnnotationCount == original.AnnotationCount &&
                PixelHash((await draft.RenderPreviewAsync()).PngBytes) == originalPixels,
                "Properties starts with the complete layered snip");
            for (int index = 0; index < original.AnnotationCount; index++)
            {
                var copy = draft.GetAnnotation(index)!;
                var source = original.GetAnnotation(index)!;
                Check(copy.Index == source.Index && copy.Shape!.GeometryBounds == source.Shape!.GeometryBounds &&
                    copy.Shape.FillArgb == source.Shape.FillArgb, $"Preview preserves stacked shape index {index}");
            }

            const uint fill = 0xFFFFD200, outline = 0xFF660088;
            var frame = new ImageRectangle(100, 20, 80, 60);
            Check(draft.UpdateAnnotationProperties(draft.GetAnnotation(selected.Index)!, frame,
                new ShapeStyleEdit(fill, outline, 4)), "Preview applies both geometry and style to the chosen layer");
            var rendered = (await draft.RenderPreviewAsync()).PngBytes;
            Check(Pixel(rendered, 68, 51) == 0xFF00AB00 && Pixel(rendered, 122, 54) == 0xFF0000C0 &&
                Pixel(rendered, 170, 43) == fill && Pixel(rendered, 100, 27) == outline,
                "Moving and recoloring a preview reveals the old background and preserves the layer above");
            Check(original.IsAnnotationCurrent(selected) &&
                PixelHash((await original.RenderPreviewAsync()).PngBytes) == originalPixels,
                "Uncommitted property changes stay isolated while the preview is open");
        }
        Check(original.IsAnnotationCurrent(selected) && original.CanUndo && !original.CanRedo &&
            PixelHash((await original.RenderPreviewAsync()).PngBytes) == originalPixels,
            "Closing the preview leaves the original selection, pixels and history intact");
    }

    private static async Task CheckTextNoteEditBackdropAsync()
    {
        using var baseImage = new Bitmap(220, 100, PixelFormat.Format32bppArgb);
        using var png = new MemoryStream();
        baseImage.Save(png, ImageFormat.Png);
        byte[] source = png.ToArray();
        using var session = new EditorSession();
        using var comparison = new EditorSession();
        session.OpenImageBytes(source);
        comparison.OpenImageBytes(source);
        const uint green = 0xFF009800, blue = 0xFF0030A0;
        session.AddShape(AnnotationShape.Rectangle, new(24, 20), new(52, 68), green, 2, green);
        comparison.AddShape(AnnotationShape.Rectangle, new(24, 20), new(52, 68), green, 2, green);
        int textIndex = session.AddText("Third row 0010", new(27, 37), 0xFF000000, 18, 150);
        session.AddShape(AnnotationShape.Rectangle, new(73, 16), new(92, 82), blue, 2, blue);
        comparison.AddShape(AnnotationShape.Rectangle, new(73, 16), new(92, 82), blue, 2, blue);
        AnnotationSnapshot text = session.GetAnnotation(textIndex)!;
        byte[] committed = (await session.RenderPreviewAsync()).PngBytes;
        TextNoteEditBackdrop backdrop = await session.RenderTextNoteEditBackdropAsync(text, CancellationToken.None)
            ?? throw new InvalidOperationException("The editable note must have a backdrop.");
        byte[] withoutNote = (await comparison.RenderPreviewAsync()).PngBytes;
        using var detachedStream = new MemoryStream(backdrop.PngBytes);
        using var expectedStream = new MemoryStream(withoutNote);
        using var committedStream = new MemoryStream(committed);
        using var detached = new Bitmap(detachedStream);
        using var expected = new Bitmap(expectedStream);
        using var withNote = new Bitmap(committedStream);
        bool matches = true, noteWasRemoved = false, hasTransparency = false;
        for (int y = 0; y < detached.Height; y++)
            for (int x = 0; x < detached.Width; x++)
            {
                int imageX = (int)backdrop.Region.X + x, imageY = (int)backdrop.Region.Y + y;
                Color pixel = detached.GetPixel(x, y);
                matches &= pixel.ToArgb() == expected.GetPixel(imageX, imageY).ToArgb();
                noteWasRemoved |= pixel.ToArgb() != withNote.GetPixel(imageX, imageY).ToArgb();
                hasTransparency |= pixel.A == 0;
            }
        Check(matches && noteWasRemoved && hasTransparency && backdrop.Revision == text.Revision &&
            detached.Width == backdrop.Region.Width && detached.Height == backdrop.Region.Height &&
            detached.Width < session.ImageWidth && detached.Height < session.ImageHeight,
            "An existing text edit locally replaces its old glyphs while retaining transparency and layers above and below it");
        Check(session.Revision == text.Revision && session.AnnotationCount == 3 && session.IsAnnotationCurrent(text) &&
            PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(committed),
            "Preparing the editing backdrop does not alter the committed snip or add to Undo history");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await ExpectAsync<OperationCanceledException>(() => session.RenderTextNoteEditBackdropAsync(text, canceled.Token),
            "A canceled text edit does not prepare a backdrop");
        session.MoveAnnotation(text, new(3, 0));
        Check(await session.RenderTextNoteEditBackdropAsync(text, CancellationToken.None) is null,
            "A stale text edit cannot display a backdrop over the current document");
    }
}
