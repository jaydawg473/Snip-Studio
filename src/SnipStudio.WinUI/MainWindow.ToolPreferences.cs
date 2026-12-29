namespace SnipStudio.WinUI;

public sealed partial class MainWindow
{
    private DrawingChoices? previousDrawingChoices;

    // All editor windows share the UI dispatcher. Keep at most one write and one
    // pending set of changed controls, even while dragging an eraser slider.
    private static DrawingChoices pendingChoices, writingChoices;
    private static Task<Exception?>? drawingWrite;
    private static long drawingSequence;

    private DrawingChoices ReadDrawingControls() => new(penWidth, highlighterWidth, shapeWidth, penOpacity,
        highlighterAlpha, highlightMode.ToString(), (int)Viewport.EraserDiameterDip, Viewport.SquareEraser, Viewport.PartialEraser);

    private void RestoreDrawingPreferences()
    {
        previousDrawingChoices = null;
        var saved = preferences.Clone();
        writingChoices.Apply(saved);
        pendingChoices.Apply(saved);
        penWidth = (float)saved.StrokeWidth;
        highlighterWidth = saved.HighlighterWidth ?? penWidth;
        shapeWidth = saved.ShapeWidth ?? penWidth;
        penOpacity = saved.PenOpacityPercent;
        highlighterAlpha = (byte)saved.HighlighterAlpha;
        SetHighlightMode(saved.HighlightMode switch
        {
            "Block" => HighlightMode.Block,
            "Freehand" => HighlightMode.Freehand,
            _ => HighlightMode.Text
        });
        WholeEraserButton.IsChecked = !saved.PartialEraser;
        PartialEraserButton.IsChecked = Viewport.PartialEraser = saved.PartialEraser;
        RoundEraserButton.IsChecked = !saved.SquareEraser;
        SquareEraserButton.IsChecked = Viewport.SquareEraser = saved.SquareEraser;
        EraserSizeBox.Value = Viewport.EraserDiameterDip = saved.EraserSize;
        EraserSizeSlider.Value = saved.EraserSize;
        previousDrawingChoices = ReadDrawingControls();
    }

    private async void RememberDrawingPreferences()
    {
        if (closed || previousDrawingChoices is not { } previous) return;
        var next = ReadDrawingControls();
        if (previous == next) return;
        previousDrawingChoices = next;
        pendingChoices = pendingChoices.Collect(previous, next);
        long sequence = ++drawingSequence;
        await Task.Delay(200);
        if (sequence != drawingSequence) return;
        if (drawingWrite is { } busyWrite) await busyWrite;
        if (sequence != drawingSequence || pendingChoices == default) return;
        var changes = pendingChoices;
        pendingChoices = default;
        writingChoices = changes;
        var write = drawingWrite = Task.Run(() => SaveDrawingChanges(changes));
        Exception? failure = await write;
        if (!ReferenceEquals(write, drawingWrite)) return;
        drawingWrite = null;
        writingChoices = default;
        if (failure is not null)
        {
            pendingChoices = changes.Collect(default, pendingChoices);
            if (!closed) SetStatus("Drawing options changed for this session only. " + failure.Message);
        }
    }

    private static Exception? SaveDrawingChanges(DrawingChoices changes)
    {
        try
        {
            new DesktopPreferencesStore().RememberDrawingChoices(changes);
            return null;
        }
        catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
        {
            return error;
        }
    }

    private static void FlushDrawingPreferences()
    {
        // A quick exit must not lose the last edit. The worker never awaits the dispatcher.
        ++drawingSequence;
        if (drawingWrite is { } write)
        {
            if (write.GetAwaiter().GetResult() is not null)
                pendingChoices = writingChoices.Collect(default, pendingChoices);
            drawingWrite = null;
            writingChoices = default;
        }
        if (pendingChoices != default && SaveDrawingChanges(pendingChoices) is null) pendingChoices = default;
    }
}
