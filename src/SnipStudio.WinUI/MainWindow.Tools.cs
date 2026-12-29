using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SnipStudio.WinUI.Backend;
using Windows.Globalization.NumberFormatting;
using ShapeOutlinePattern = SnipStudio.ShapeOutlinePattern;

namespace SnipStudio.WinUI;

public sealed partial class MainWindow
{
    private int selectedAnnotationIndex = -1;
    private bool changingTextFormat;
    private readonly FontSizeDisplayFormatter textSizeFormatter = new();

    private void ConfigureTextSizeFormatter()
    {
        textSizeFormatter.SetExactValue(TextSizeBox.Value);
        TextSizeBox.NumberFormatter = textSizeFormatter;
    }

    /// <summary>
    /// NumberBox reparses its formatted text on focus loss. Retain the exact
    /// size for that unchanged display round-trip; only different input changes
    /// the value. This formatter belongs only to the text-size control.
    /// </summary>
    private sealed class FontSizeDisplayFormatter : INumberFormatter2, INumberParser
    {
        private readonly DecimalFormatter formatter = new()
        {
            IntegerDigits = 1,
            FractionDigits = 0,
            IsGrouped = false,
            NumberRounder = new IncrementNumberRounder { Increment = 0.01, RoundingAlgorithm = RoundingAlgorithm.RoundHalfUp }
        };
        private double exactValue = 18, formattedExactValue;
        private string? formattedText;

        internal double ExactValue => exactValue;
        internal void SetExactValue(double value) => exactValue = value;

        public string FormatDouble(double value)
        {
            // NumberBox may round its argument before calling the formatter;
            // remember the separately supplied exact Value, not that argument.
            formattedText = formatter.FormatDouble(value);
            formattedExactValue = exactValue;
            return formattedText;
        }

        public double? ParseDouble(string text) => formattedText is not null &&
            formattedExactValue.Equals(exactValue) && string.Equals(text.Trim(), formattedText.Trim(), StringComparison.Ordinal)
            ? exactValue : formatter.ParseDouble(text);

        public string FormatInt(long value) => formatter.FormatInt(value);
        public string FormatUInt(ulong value) => formatter.FormatUInt(value);
        public long? ParseInt(string text) => formatter.ParseInt(text);
        public ulong? ParseUInt(string text) => formatter.ParseUInt(text);
    }

    private async void OnSelectClicked(object sender, RoutedEventArgs args) => await ChooseToolAsync(PreviewTool.Select);
    private async void OnTextClicked(object sender, RoutedEventArgs args) => await ChooseToolAsync(PreviewTool.Text);
    private async void OnEraserClicked(object sender, RoutedEventArgs args) => await ChooseToolAsync(PreviewTool.Eraser);
    private async void OnEmojiClicked(object sender, RoutedEventArgs args)
    {
        if (!session.HasImage) return;
        await RunActionAsync("Choose an emoji sticker…", async () =>
        {
            EmojiStickerSnapshot? chosen = await ChooseEmojiAsync();
            if (chosen is null)
            {
                if (!closed) SetStatus(ToolInstruction());
                return false;
            }
            ActionToken.ThrowIfCancellationRequested();
            if (closed) return false;
            if (Viewport.IsTextEditing)
            {
                CommitTextDraft();
                await RefreshPreviewAsync(resetView: false);
            }
            var center = PreviewIsCurrent ? Viewport.VisibleImageCenter
                : new ImagePoint(session.ImageWidth / 2d, session.ImageHeight / 2d);
            if (!session.PlaceEmoji(chosen.Key, center)) return false;
            selectedAnnotationIndex = session.AnnotationCount - 1;
            SetTool(PreviewTool.Select, whileBusy: true);
            await RefreshPreviewAsync(resetView: false);
            UpdateSelection();
            SetStatus($"{chosen.DisplayName} added. Drag it to move or use the round handle to rotate.");
            return true;
        }, commitDraft: false);
    }
    private async void OnRemoveAreaClicked(object sender, RoutedEventArgs args) => await ChooseToolAsync(PreviewTool.RemoveArea);
    private async void OnDeleteObjectClicked(object sender, RoutedEventArgs args) => await DeleteSelectedAsync();
    private async void OnApplyTextClicked(object sender, RoutedEventArgs args) => await ApplyTextDraftAsync();
    private void OnCancelTextClicked(object sender, RoutedEventArgs args) => CancelTextDraft();
    private async void OnObjectPropertiesClicked(object sender, RoutedEventArgs args) => await ShowObjectPropertiesAsync();

    private async void OnRotateLeftClicked(object sender, RoutedEventArgs args) => await RotateSelectedAsync(-90);
    private async void OnRotateRightClicked(object sender, RoutedEventArgs args) => await RotateSelectedAsync(90);

    private void OnViewportAnnotationSelectionChanged(object? sender, AnnotationSnapshot? selection)
    {
        if (busy || closed) return;
        selectedAnnotationIndex = selection?.Index ?? -1;
        if (selection is ({ Shape: not null } or { Pen: not null } or { Highlight: not null }) && !Viewport.IsDraggingObject) contextDismissed = false;
        UpdateCommands();
    }

    private void UpdateObjectCommands(AnnotationSnapshot? selection, bool move)
    {
        bool enabled = !busy && !applicationExitPending && PreviewIsCurrent;
        bool hasShape = selection?.Shape is not null;
        bool isInk = selection?.Pen is not null || selection?.Highlight is not null;
        bool canStyle = hasShape || isInk;
        float? inkWidth = selection?.Pen?.Width ?? selection?.Highlight?.Width ?? selection?.Shape?.OutlineWidth;
        RotateLeftButton.Visibility = RotateRightButton.Visibility =
            isInk ? Visibility.Collapsed : Visibility.Visible;
        RotateLeftButton.IsEnabled = RotateRightButton.IsEnabled =
            enabled && (selection is { Shape: not null } or { Emoji: not null });
        MovePropertiesButton.IsEnabled = enabled && selection is not null && (selection.Kind != AnnotationKind.Ink || isInk);
        SelectionColorButton.Visibility = canStyle ? Visibility.Visible : Visibility.Collapsed;
        SelectionWidthButton.Visibility = inkWidth.HasValue ? Visibility.Visible : Visibility.Collapsed;
        SelectionColorButton.IsEnabled = enabled && canStyle;
        SelectionWidthButton.IsEnabled = enabled && inkWidth.HasValue;
        if (canStyle)
            ShowSelectionColor(selection?.Highlight?.Argb ?? selection?.Pen?.Argb ?? selection?.Shape?.OutlineArgb,
                selection?.Highlight is not null ? "Highlight color" : selection?.Pen is not null ? "Pen color" : "Outline color");
        if (inkWidth.HasValue) SelectionWidthLabel.Text = $"Width {inkWidth:0.##} px";
        SelectionLinePatternButton.Visibility = move && !isInk ? Visibility.Visible : Visibility.Collapsed;
        SelectionLinePatternButton.IsEnabled = enabled && hasShape;
        ShowLinePattern(SelectionLinePatternButton, selection?.Shape?.OutlinePattern);
    }

    private Task RotateSelectedAsync(float clockwiseDegrees) => RunActionAsync("Rotating object…", async () =>
    {
        var selection = session.GetAnnotation(selectedAnnotationIndex);
        float? current = selection?.Shape?.RotationDegrees ?? selection?.Emoji?.RotationDegrees;
        if (selection is null || current is not float angle ||
            !session.RotateAnnotation(selection, angle + clockwiseDegrees)) return false;
        await RefreshPreviewAsync(resetView: false);
        UpdateSelection();
        SetStatus("Object rotated. Undo restores its previous angle.");
        return true;
    });

    private async Task ChooseToolAsync(PreviewTool next)
    {
        if (busy || closed) return;
        CancelPendingSnipResize();
        if (next == selectedTool && Viewport.IsTextEditing)
        {
            SetTool(selectedTool);
            return;
        }
        if (Viewport.IsTextEditing && !await ApplyTextDraftAsync())
        {
            SetTool(selectedTool);
            return;
        }
        if (next != PreviewTool.Select && session.GetAnnotation(selectedAnnotationIndex) is ({ Shape: not null } or { Pen: not null } or { Highlight: not null }))
        {
            selectedAnnotationIndex = -1;
            Viewport.SetSelectedAnnotation(null);
        }
        SetTool(next);
    }

    private IReadOnlyList<OcrBounds> PreviewSnappedHighlight(ImagePoint start, ImagePoint end, double tolerance) =>
        CurrentRecognition() is OcrSnapshot snapshot ? session.PreviewSnappedHighlight(snapshot, start, end, tolerance)
            : [new OcrBounds(Math.Min(start.X, end.X) - tolerance, Math.Min(start.Y, end.Y) - tolerance,
                Math.Abs(start.X - end.X) + 2 * tolerance, Math.Abs(start.Y - end.Y) + 2 * tolerance)];

    private void ResetDocumentSelection()
    {
        selectedAnnotationIndex = -1;
        if (ocrSnapshot is null || !session.IsOcrSnapshotFromCurrentImage(ocrSnapshot))
        {
            ocrSnapshot = null;
            ocrTextNavigation = false;
        }
        Viewport.SetSelection(null);
        ClearOcrSelection();
    }

    private void UpdateSelection()
    {
        AnnotationSnapshot? item = session.GetAnnotation(selectedAnnotationIndex);
        if (item is null) selectedAnnotationIndex = -1;
        Viewport.SetSelectedAnnotation(item);
    }

    private async Task CommitGestureAsync(DrawGestureEventArgs args, bool wasEditingText)
    {
        ImagePoint first = args.Points[0], last = args.Points[^1];
        switch (args.Tool)
        {
            case PreviewTool.Select:
            case PreviewTool.Crop:
                return; // Move and Crop commit through their dedicated canvas commands.
            case PreviewTool.Text:
                if (!args.IsDrag)
                {
                    if (TryOpenTextNoteAt(first) || await TryNavigateRecognizedTextAsync(first)) return;
                    if (wasEditingText)
                    {
                        SetStatus(TextNavigationInstruction());
                        return;
                    }
                    last = first;
                }
                BeginTextDraft(first, last);
                return;
            case PreviewTool.OcrSelect:
                await CommitOcrGestureAsync(args);
                return;
            case PreviewTool.Eraser:
                session.ErasePath(args.Points, args.Width / 2, args.SquareEraser, args.PartialEraser);
                selectedAnnotationIndex = -1;
                break;
            case PreviewTool.RemoveArea:
                if (!await ReviewRemoveAreaAsync(first, last)) return;
                ResetDocumentSelection();
                break;
            case PreviewTool.Rectangle:
            case PreviewTool.Ellipse:
            case PreviewTool.Line:
            case PreviewTool.Arrow:
                if (!session.AddShape(args.Tool switch
                {
                    PreviewTool.Ellipse => AnnotationShape.Ellipse,
                    PreviewTool.Line => AnnotationShape.Line,
                    PreviewTool.Arrow => AnnotationShape.Arrow,
                    _ => AnnotationShape.Rectangle
                }, first, last, args.Argb | 0xFF000000u, args.Width, outlinePattern: drawingLinePattern,
                    outlineOpacity: penOpacity)) return;
                selectedAnnotationIndex = session.AnnotationCount - 1;
                break;
            case PreviewTool.Highlighter when args.BlockHighlight:
                if (!session.AddHighlightBlock(first, last, args.Argb)) return;
                selectedAnnotationIndex = -1;
                break;
            case PreviewTool.Highlighter when args.SnapTolerance > 0:
                if (ocrSnapshot is null || !session.IsOcrSnapshotCurrent(ocrSnapshot)) ocrSnapshot = await session.RecognizeTextAsync(ActionToken);
                OcrSnapshot? highlighted = ocrSnapshot.Available ? session.ApplySnappedHighlight(ocrSnapshot, first, last,
                    args.SnapTolerance, args.Argb, (byte)(args.Argb >> 24)) : null;
                if (highlighted is null)
                {
                    SetStatus("No words matched. Choose Block for an area or hold Shift for freehand.");
                    return;
                }
                ocrSnapshot = highlighted;
                selectedAnnotationIndex = -1;
                break;
            default:
                session.AddStroke(args.Points, args.Argb, args.Width, args.Tool == PreviewTool.Highlighter,
                    (byte)(args.Argb >> 24));
                selectedAnnotationIndex = -1;
                break;
        }
        ocrSelection = null;
        Viewport.SetRecognizedBands(null);
        await RefreshPreviewAsync(resetView: false);
        UpdateSelection();
    }

    private async void OnSelectionTransformCommitted(object? sender, SelectionTransformEventArgs args)
    {
        bool canvasHadFocus = ReferenceEquals(FocusManager.GetFocusedElement(Root.XamlRoot), Viewport);
        try
        {
            await RunActionAsync("Applying object geometry…", async () =>
            {
                if (!session.IsAnnotationCurrent(args.Selection))
                    throw new InvalidOperationException("This selection changed. Select the object again.");
                bool changed;
                if (args.MoveDelta is ImagePoint delta) changed = session.MoveAnnotation(args.Selection, delta);
                else if (args.Endpoints is { Count: 2 } endpoints)
                    changed = session.UpdateShapeEndpoints(args.Selection, endpoints[0], endpoints[1]);
                else if (args.RotationDegrees is float angle) changed = session.RotateAnnotation(args.Selection, angle);
                else if (args.TextWidthOnly && args.Selection.Text is { } text)
                    changed = session.UpdateText(args.Selection.Index, text.Text, text.Argb, text.FontSize,
                        (float)args.Frame.Width, text.Rtf, text.MinimumHeight, new ImagePoint(args.Frame.X, args.Frame.Y));
                else if (args.Selection.Highlight is { IsBlock: true })
                    changed = session.ResizeHighlightBlock(args.Selection, args.Frame);
                else changed = session.UpdateAnnotationProperties(args.Selection, args.Frame);
                if (!changed) return false;
                selectedAnnotationIndex = args.Selection.Index;
                ocrSelection = null;
                Viewport.SetRecognizedBands(null);
                await RefreshPreviewAsync(resetView: false);
                UpdateSelection();
                SetStatus(ToolInstruction());
                return true;
            });
        }
        finally
        {
            if (!closed)
            {
                Viewport.ClearObjectTransformPreview();
                if (canvasHadFocus && (selectedTool is PreviewTool.Select or PreviewTool.Text || selectedTool.IsShapeTool()) && !busy)
                    Viewport.Focus(FocusState.Programmatic);
            }
        }
    }

    private bool TryOpenTextNoteAt(ImagePoint point)
    {
        if (session.HitTestTextInk(point) is not { Text: { } text } annotation) return false;
        ClearOcrSelection();
        SetTool(PreviewTool.Text, whileBusy: true);
        BeginTextDraft(text.Location, text.Location, annotation);
        SetStatus("Drag either side handle to change text width. Choose Done or press Ctrl+Enter to keep it.");
        return true;
    }

    private void BeginTextDraft(ImagePoint first, ImagePoint last, AnnotationSnapshot? existing = null)
    {
        int index = existing?.Index ?? session.HitTest(first, 3);
        AnnotationSnapshot? annotation = existing ?? session.GetAnnotation(index);
        TextAnnotationSnapshot? text = annotation?.Text;
        TextEditDraft draft;
        if (text is not null)
        {
            selectedAnnotationIndex = index;
            draft = new(index, text.Text, text.Rtf, text.FontFamily, text.FontStyle, text.Location,
                text.Argb, text.FontSize, text.LayoutWidth, text.MinimumHeight);
        }
        else
        {
            selectedAnnotationIndex = -1;
            string family = SelectedFontFamily;
            float size = (float)(double.IsFinite(TextSizeBox.Value) ? TextSizeBox.Value : 18);
            var style = CurrentTextStyle;
            double dragWidth = Math.Abs(last.X - first.X), dragHeight = Math.Abs(last.Y - first.Y);
            bool drewFrame = dragWidth >= 2 && dragHeight >= 2;
            float width = drewFrame ? (float)Math.Round(dragWidth) : Math.Min(320, session.ImageWidth - (float)first.X);
            float minimumHeight = drewFrame ? (float)Math.Round(dragHeight) : 0;
            draft = new(-1, "", session.CreateTextRtf("", family, size, style, textColor), family, style,
                drewFrame ? new ImagePoint(Math.Min(first.X, last.X), Math.Min(first.Y, last.Y)) : first,
                textColor, size, Math.Max(drewFrame ? 1 : 8, width), minimumHeight);
        }
        BeginTextDraft(draft);
    }

    private void BeginTextDraft(TextEditDraft draft, OcrLineEditSnapshot? recognizedLine = null, OcrLineSnapshot? sourceGeometry = null)
    {
        ocrLineDraft = recognizedLine;
        if (recognizedLine is not null) selectedAnnotationIndex = -1;
        changingTextFormat = true;
        try
        {
            bool found = false;
            foreach (ComboBoxItem item in FontFamilyBox.Items)
                if (string.Equals(item.Content?.ToString(), draft.FontFamily, StringComparison.OrdinalIgnoreCase))
                { FontFamilyBox.SelectedItem = item; found = true; break; }
            if (!found) { var item = new ComboBoxItem { Content = draft.FontFamily }; FontFamilyBox.Items.Add(item); FontFamilyBox.SelectedItem = item; }
            TextSizeBox.Value = draft.FontSize;
            BoldButton.IsChecked = draft.Style.HasFlag(TextFontStyle.Bold);
            ItalicButton.IsChecked = draft.Style.HasFlag(TextFontStyle.Italic);
            UnderlineButton.IsChecked = draft.Style.HasFlag(TextFontStyle.Underline);
            textColor = draft.Argb;
            Viewport.InkArgb = draft.Argb;
            changingColor = true;
            InkColorPicker.Color = Windows.UI.Color.FromArgb((byte)(draft.Argb >> 24), (byte)(draft.Argb >> 16), (byte)(draft.Argb >> 8), (byte)draft.Argb);
            changingColor = false;
        }
        finally { changingTextFormat = false; }
        Viewport.SetSelection(null);
        AnnotationSnapshot? existingNote = draft.AnnotationIndex >= 0 ? session.GetAnnotation(draft.AnnotationIndex) : null;
        Viewport.BeginTextEdit(draft, recognizedLine, sourceGeometry, existingNote, session.RenderTextNoteEditBackdropAsync);
        contextDismissed = false;
        UpdateToolContext();
        UpdateTextDraftCommands();
    }

    private Task EditSelectedTextAnnotationAsync()
    {
        if (Viewport.IsTextEditing || session.GetAnnotation(selectedAnnotationIndex) is not { Text: { } text } annotation)
            return Task.CompletedTask;

        return RunActionAsync("Opening text note…", () =>
        {
            SetTool(PreviewTool.Text, whileBusy: true);
            BeginTextDraft(text.Location, text.Location, annotation);
            return Task.FromResult(true);
        });
    }

    private string SelectedFontFamily => !string.IsNullOrWhiteSpace(FontFamilyBox.Text) ? FontFamilyBox.Text.Trim()
        : (FontFamilyBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Segoe UI";
    private TextFontStyle CurrentTextStyle => (BoldButton.IsChecked == true ? TextFontStyle.Bold : 0)
        | (ItalicButton.IsChecked == true ? TextFontStyle.Italic : 0)
        | (UnderlineButton.IsChecked == true ? TextFontStyle.Underline : 0);

    private void CommitTextDraft()
    {
        TextEditDraft? draft = Viewport.CaptureTextDraft();
        if (draft is null) return;
        if (!Viewport.TextDraftWithinLimit)
            throw new InvalidOperationException("Text is longer than 16,000 native characters. Your draft is kept. Shorten it or split it into text objects before applying.");
        if (Viewport.HasSourceLineBreak || Viewport.SourceLineLimits.HasValue && EditorSession.HasLineBreak(draft.Text))
            throw new InvalidOperationException("This source edit must stay on one line. Your draft is kept. Remove the line breaks or undo the paste.");
        if (Viewport.AutoFitSourceLine && Viewport.SourceLineLimits is OcrBounds band && draft.Text.Length > 0 &&
            draft.Rtf != (ocrLineDraft?.Rtf ?? session.GetAnnotation(draft.AnnotationIndex)?.Text?.Rtf))
            draft = draft with { LayoutWidth = session.FitRecognizedEditorWidth(draft.Rtf, draft.LayoutWidth, draft.Location.X, band) };
        if (ocrLineDraft is OcrLineEditSnapshot recognizedLine)
            selectedAnnotationIndex = session.ApplyRecognizedLineEdit(recognizedLine, draft.Text, draft.Rtf, draft.Argb,
                draft.FontSize, draft.LayoutWidth, draft.ReplacementBackground, draft.Location);
        else if (draft.AnnotationIndex >= 0)
        {
            session.UpdateText(draft.AnnotationIndex, draft.Text, draft.Argb, draft.FontSize, draft.LayoutWidth,
                draft.Rtf, draft.MinimumHeight, draft.Location);
            if (draft.Text.Length == 0) selectedAnnotationIndex = -1;
        }
        else if (draft.Text.Length > 0)
            selectedAnnotationIndex = session.AddText(draft.Text, draft.Location, draft.Argb, draft.FontSize, draft.LayoutWidth, draft.Rtf, draft.MinimumHeight);
        ocrLineDraft = null;
        Viewport.EndTextEdit();
        ocrSelection = null;
        Viewport.SetRecognizedBands(null);
        UpdateToolContext();
        UpdateSelection();
    }

    private Task<bool> ApplyTextDraftAsync() => RunActionAsync("Keeping text…", () =>
    {
        SetStatus("Text kept. Click text to edit it again.");
        return Task.FromResult(true);
    });

    private void CancelTextDraft()
    {
        if (busy || !Viewport.IsTextEditing) return;
        ocrLineDraft = null;
        Viewport.EndTextEdit();
        UpdateSelection();
        UpdateTextDraftCommands();
        SetStatus("Text draft canceled. " + TextNavigationInstruction());
    }

    private void UpdateTextDraftCommands()
    {
        if (closed || ApplyTextButton is null || Viewport is null) return;
        RefreshTextInkChip();
        ApplyTextButton.IsEnabled = !busy && Viewport.IsTextEditing && Viewport.TextDraftWithinLimit && !Viewport.HasSourceLineBreak;
        CancelTextButton.IsEnabled = !busy && Viewport.IsTextEditing;
        UndoButton.IsEnabled = !busy && (Viewport.IsTextEditing ? Viewport.TextCanUndo : session.CanUndo);
        RedoButton.IsEnabled = !busy && (Viewport.IsTextEditing ? Viewport.TextCanRedo : session.CanRedo);
        if (Viewport.IsTextEditing && !Viewport.TextDraftWithinLimit) SetStatus("Text exceeds 16,000 native characters. Shorten the draft before applying; no text has been removed.");
        else if (Viewport.HasSourceLineBreak) SetStatus("This source edit must stay on one line. Remove the line breaks or undo the paste. Your draft is kept.");
    }

    private void OnTextFormatChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!changingTextFormat && !busy && !closed && Viewport is not null && FontFamilyBox is not null)
            Viewport.FormatText((FontFamilyBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? SelectedFontFamily, null, null, null);
    }
    private void OnFontFamilySubmitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        args.Handled = true;
        if (changingTextFormat || busy || closed) return;
        string family = args.Text.Trim();
        if (family.Length is < 1 or > 128 || family.Any(char.IsControl))
        { SetStatus("Enter a font family name containing 1 to 128 characters."); return; }
        ComboBoxItem? selected = sender.Items.Cast<ComboBoxItem>().FirstOrDefault(item => string.Equals(item.Content?.ToString(), family, StringComparison.OrdinalIgnoreCase));
        if (selected is null) { selected = new ComboBoxItem { Content = family }; sender.Items.Add(selected); }
        if (ReferenceEquals(sender.SelectedItem, selected)) Viewport.FormatText(family, null, null, null);
        else sender.SelectedItem = selected;
    }
    private void OnTextFormatClicked(object sender, RoutedEventArgs args)
    {
        if (changingTextFormat || busy || closed || Viewport is null || sender is not AppBarToggleButton button) return;
        Viewport.FormatTextStyle(button == BoldButton ? TextFontStyle.Bold : button == ItalicButton ? TextFontStyle.Italic : TextFontStyle.Underline, button.IsChecked == true);
    }
    private void OnTextSizeChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!double.IsFinite(args.NewValue))
        {
            RestoreSizeValue(sender, textSizeFormatter.ExactValue);
            return;
        }
        textSizeFormatter.SetExactValue(args.NewValue);
        if (!changingTextFormat && !busy && !closed && Viewport is not null)
            Viewport.FormatText(null, (float)Math.Clamp(args.NewValue, 1, 1024), null, null);
    }

    private async Task DeleteSelectedAsync()
    {
        if (!busy && selectedTool == PreviewTool.OcrSelect && ocrSnapshot is not null && ocrSelection is not null && ocrSelection.Text.Length > 0)
        {
            await RunActionAsync("Deleting selected source text…", async () =>
            {
                if (!session.IsOcrSnapshotCurrent(ocrSnapshot)) throw new InvalidOperationException("Recognize this image again before deleting selected words.");
                session.DeleteRecognizedSelection(ocrSnapshot, ocrSelection);
                ResetDocumentSelection();
                await RefreshPreviewAsync(resetView: false);
                SetStatus("Selected source text removed. Other source pixels are kept; Undo restores the deletion."); return true;
            });
            return;
        }
        if (selectedAnnotationIndex < 0 || busy) return;
        await RunActionAsync("Deleting annotation…", async () =>
        {
            session.RemoveAnnotation(selectedAnnotationIndex);
            selectedAnnotationIndex = -1;
            await RefreshPreviewAsync(resetView: false);
            UpdateSelection();
            SetStatus("Annotation deleted. Undo restores it.");
            return true;
        });
    }

    private async void OnEraseAllClicked(object sender, RoutedEventArgs args) => await RunActionAsync("Review annotations…", async () =>
    {
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "Erase all annotations?", Content = "The original screenshot pixels are kept. Undo can restore the annotations.", PrimaryButtonText = "Erase annotations", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
        session.EraseAllAnnotations(); ResetDocumentSelection();
        await RefreshPreviewAsync(resetView: false);
        SetStatus("Annotations erased. Undo restores them."); return true;
    });

    private static NumberBox PixelNumber(string label, double value, double max) => new StudioNumberStepper
    {
        Header = label, Value = value, Minimum = Math.Min(0, value), Maximum = Math.Max(value, Math.Max(1, max))
    };

    private async Task<bool> ReviewRemoveAreaAsync(ImagePoint first, ImagePoint last)
    {
        var x = PixelNumber("Left (px)", Math.Min(first.X, last.X), session.ImageWidth - 1);
        var y = PixelNumber("Top (px)", Math.Min(first.Y, last.Y), session.ImageHeight - 1);
        var width = PixelNumber("Width (px)", Math.Abs(last.X - first.X), session.ImageWidth);
        var height = PixelNumber("Height (px)", Math.Abs(last.Y - first.Y), session.ImageHeight);
        var color = new ColorPicker { Color = Windows.UI.Color.FromArgb(255, 255, 255, 255), IsAlphaEnabled = true, IsAlphaSliderVisible = true };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = "Choose the source pixels to replace. Annotations remain editable.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(x); panel.Children.Add(y); panel.Children.Add(width); panel.Children.Add(height); panel.Children.Add(color);
        Viewport.SetSelection(new ImageRectangle(x.Value, y.Value, width.Value, height.Value));
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "Remove image area", Content = new ScrollViewer { Content = panel, MaxHeight = 440 }, PrimaryButtonText = "Replace area", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
        bool apply = await dialog.ShowAsync() == ContentDialogResult.Primary;
        Viewport.SetSelection(null);
        if (!apply) return false;
        foreach (double number in new[] { x.Value, y.Value, width.Value, height.Value })
            if (!double.IsFinite(number)) throw new ArgumentException("Enter finite pixel coordinates for the area.");
        var start = new ImagePoint(x.Value, y.Value); var end = new ImagePoint(Math.Min(session.ImageWidth, x.Value + width.Value), Math.Min(session.ImageHeight, y.Value + height.Value));
        var c = color.Color;
        session.RemoveArea(start, end, ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B);
        return true;
    }

    private async Task<EmojiStickerSnapshot?> ChooseEmojiAsync()
    {
        const int columns = 5;
        var picker = new Grid { ColumnSpacing = 4, RowSpacing = 4, HorizontalAlignment = HorizontalAlignment.Left };
        for (int index = 0; index < columns; index++)
            picker.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = "Add an emoji",
            Content = new ScrollViewer { Content = picker, MaxHeight = 250 }, CloseButtonText = "Cancel"
        };
        EmojiStickerSnapshot? chosen = null;
        foreach (EmojiStickerSnapshot sticker in session.EmojiCatalog)
        {
            int index = picker.Children.Count;
            if (index % columns == 0) picker.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var tile = new Button
            {
                Content = sticker.Glyph, FontSize = 24, Width = 46, Height = 42, MinWidth = 0,
                Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tile, sticker.DisplayName);
            if (preferences.ShowTooltips) ToolTipService.SetToolTip(tile, sticker.DisplayName);
            tile.Click += (_, _) => { chosen = sticker; dialog.Hide(); };
            Grid.SetRow(tile, index / columns);
            Grid.SetColumn(tile, index % columns);
            picker.Children.Add(tile);
        }
        await dialog.ShowAsync();
        return chosen;
    }

    private async Task ShowObjectPropertiesAsync()
    {
        await RunActionAsync("Selected object properties", async () =>
        {
            AnnotationSnapshot? item = session.GetAnnotation(selectedAnnotationIndex);
            if (item is null) return false;
            if (item.Text is not null) { SetTool(PreviewTool.Text, whileBusy: true); BeginTextDraft(item.Text.Location, item.Text.Location, item); return true; }
            if (item.Kind == AnnotationKind.Ink && item.Pen is null && item.Highlight is null) { SetStatus("This mark can be moved, erased or deleted."); return false; }
            PropertiesHeading.Text = item.Highlight is not null ? "Highlight properties" : item.Pen is not null ? "Pen properties" : "Object properties";
            ImageRectangle bounds = item.Emoji?.Frame ?? item.Shape?.GeometryBounds ?? item.Bounds;
            var x = PixelNumber("Left (px)", bounds.X, session.ImageWidth);
            var y = PixelNumber("Top (px)", bounds.Y, session.ImageHeight);
            var width = PixelNumber("Width (px)", bounds.Width, session.ImageWidth);
            var height = PixelNumber("Height (px)", bounds.Height, session.ImageHeight);
            bool hasEndpoints = item.Shape?.Endpoints.Count == 2;
            var tailX = PixelNumber("Tail X (px)", hasEndpoints ? item.Shape!.Endpoints[0].X : 0, session.ImageWidth);
            var tailY = PixelNumber("Tail Y (px)", hasEndpoints ? item.Shape!.Endpoints[0].Y : 0, session.ImageHeight);
            var headX = PixelNumber("Head X (px)", hasEndpoints ? item.Shape!.Endpoints[1].X : 0, session.ImageWidth);
            var headY = PixelNumber("Head Y (px)", hasEndpoints ? item.Shape!.Endpoints[1].Y : 0, session.ImageHeight);
            bool supportsFrameRotation = !hasEndpoints && (item.Emoji is not null || item.Shape is not null);
            var rotation = new StudioNumberStepper { Header = "Rotation (degrees)", Minimum = -360, Maximum = 360,
                SmallChange = 1, LargeChange = 15,
                Value = item.Emoji?.RotationDegrees ?? item.Shape?.RotationDegrees ?? 0 };
            var outlineWidth = new StudioNumberStepper { Header = "Outline width (px)", Minimum = 1, Maximum = 100, Value = item.Shape?.OutlineWidth ?? 3 };
            var outlineOpacity = new StudioNumberStepper { Header = "Outline opacity (%)", Minimum = 0, Maximum = 100, Value = item.Shape?.OutlineOpacity ?? 100, SmallChange = 1 };
            var linePattern = new ComboBox { Header = "Line style", ItemsSource = Enum.GetValues<ShapeOutlinePattern>(),
                SelectedItem = item.Shape?.OutlinePattern ?? ShapeOutlinePattern.Solid, HorizontalAlignment = HorizontalAlignment.Stretch };
            var fillOpacity = new StudioNumberStepper { Header = "Fill opacity (%)", Minimum = 0, Maximum = 100, Value = item.Shape?.FillOpacity ?? 100, SmallChange = 1 };
            var fill = new CheckBox { Content = "Fill shape", IsChecked = item.Shape?.FillArgb.HasValue == true };
            var outline = new CheckBox { Content = "Show outline", IsChecked = item.Shape?.OutlineArgb.HasValue == true };
            uint colorArgb = item.Highlight?.Argb ?? item.Pen?.Argb ?? item.Shape?.OutlineArgb ?? penColor;
            var outlineColor = new ColorPicker { Color = Windows.UI.Color.FromArgb((byte)(colorArgb >> 24), (byte)(colorArgb >> 16), (byte)(colorArgb >> 8), (byte)colorArgb), IsAlphaEnabled = true };
            uint fillArgb = item.Shape?.FillArgb ?? 0x400078D4u;
            var fillColor = new ColorPicker { Color = Windows.UI.Color.FromArgb((byte)(fillArgb >> 24), (byte)(fillArgb >> 16), (byte)(fillArgb >> 8), (byte)fillArgb), IsAlphaEnabled = true };
            const int columns = 2;
            var panel = new StackPanel { Spacing = 10 };
            void AddRow(params FrameworkElement[] fields)
            {
                var grid = new Grid { ColumnSpacing = 12, RowSpacing = 10 };
                int count = columns;
                for (int i = 0; i < count; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (int i = 0; i < fields.Length; i++)
                {
                    if (i % count == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    Grid.SetColumn(fields[i], i % count);
                    Grid.SetRow(fields[i], i / count);
                    fields[i].VerticalAlignment = VerticalAlignment.Bottom;
                    grid.Children.Add(fields[i]);
                }
                panel.Children.Add(grid);
            }

            Button ColorAction(string label, ColorPicker picker, CheckBox? toggle = null)
            {
                var chip = new Border { Width = 18, Height = 18, BorderThickness = new Thickness(1),
                    BorderBrush = SelectionColorChip.BorderBrush,
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(picker.Color) };
                var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                content.Children.Add(chip);
                content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
                var button = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
                    Flyout = new Flyout { ShouldConstrainToRootBounds = false, Content = new ScrollViewer
                    {
                        Content = picker, MaxHeight = TryGetWindowSizingWorkArea(out var area)
                            ? Math.Clamp(area.Height / WindowSizingRasterScale() - 80, 100, 660) : 660
                    } } };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
                picker.ColorChanged += (_, change) =>
                {
                    chip.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(change.NewColor);
                    if (toggle is not null) toggle.IsChecked = true;
                };
                return button;
            }

            int originalOpacity = 100;
            float? inkWidth = item.Pen?.Width ?? item.Highlight?.Width;
            if (item.Pen is not null || item.Highlight is not null)
            {
                originalOpacity = Math.Max(1, (int)Math.Round((colorArgb >> 24) * 100d / 255));
                outlineOpacity.Header = "Opacity (%)";
                outlineOpacity.Minimum = 1;
                outlineOpacity.Value = originalOpacity;
                outlineColor.IsAlphaEnabled = false;
                outlineColor.Color = InkFromArgb(colorArgb);
                string toolName = item.Highlight is null ? "Pen" : "Highlight";
                var colorAction = ColorAction($"{toolName} color", outlineColor);
                if (inkWidth is float thickness)
                {
                    outlineWidth.Header = $"{toolName} width (px)";
                    outlineWidth.Minimum = Math.Min(1f, thickness);
                    outlineWidth.Maximum = Math.Max(100f, thickness);
                    outlineWidth.Value = thickness;
                    AddRow(colorAction, outlineWidth, outlineOpacity);
                }
                else AddRow(colorAction, outlineOpacity);
                if (item.Highlight is { IsBlock: true }) AddRow(x, y, width, height);
            }
            else if (hasEndpoints) AddRow(tailX, tailY, headX, headY);
            else AddRow(x, y, width, height);
            if (item.Shape is not null)
            {
                AddRow(outline, ColorAction("Outline color", outlineColor, outline), outlineWidth, outlineOpacity);
                if (item.Shape.Shape is AnnotationShape.Rectangle or AnnotationShape.Ellipse)
                    AddRow(fill, ColorAction("Fill color", fillColor, fill), fillOpacity);
                if (supportsFrameRotation) AddRow(linePattern, rotation);
                else AddRow(linePattern);
            }
            else if (supportsFrameRotation) AddRow(rotation);
            var error = new InfoBar { Severity = InfoBarSeverity.Error, IsOpen = false, IsClosable = false };
            panel.Children.Add(error);
            bool Change(EditorSession target)
            {
                var current = target.GetAnnotation(item.Index) ?? throw new InvalidOperationException("Select the object again.");
                if (supportsFrameRotation && (!double.IsFinite(rotation.Value) || rotation.Value is < -360 or > 360))
                    throw new ArgumentException("Enter a rotation from −360 to 360 degrees.");
                if (item.Pen is not null || item.Highlight is not null)
                {
                    double percent = outlineOpacity.Value;
                    if (!double.IsFinite(percent) || percent is < 1 or > 100 || percent != Math.Truncate(percent))
                        throw new ArgumentException("Enter a whole-number opacity from 1 to 100 percent.");
                    uint alpha = percent == originalOpacity ? colorArgb >> 24 : OpacityAlpha((int)percent);
                    var color = outlineColor.Color;
                    uint argb = (alpha << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
                    if (item.Highlight is { } highlight)
                        return target.UpdateHighlightStyle(current, argb, inkWidth.HasValue ? (float)outlineWidth.Value : null,
                            highlight.IsBlock ? new ImageRectangle(x.Value, y.Value, width.Value, height.Value) : null);
                    return target.UpdatePenStyle(current, argb, (float)outlineWidth.Value);
                }
                ShapeStyleEdit? style = null;
                if (item.Shape is { } original)
                {
                    foreach (double opacity in new[] { outlineOpacity.Value, fillOpacity.Value })
                        if (!double.IsFinite(opacity) || opacity < 0 || opacity > 100 || opacity != Math.Truncate(opacity))
                            throw new ArgumentException("Enter a whole-number opacity from 0 to 100 percent.");
                    static uint Argb(Windows.UI.Color c) => ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
                    uint? newFill = fill.IsChecked == true ? Argb(fillColor.Color) : null;
                    uint? newOutline = outline.IsChecked == true ? Argb(outlineColor.Color) : null;
                    var pattern = linePattern.SelectedItem is ShapeOutlinePattern edited ? edited : original.OutlinePattern;
                    if (newFill != original.FillArgb || newOutline != original.OutlineArgb || outlineWidth.Value != original.OutlineWidth ||
                        fillOpacity.Value != original.FillOpacity || outlineOpacity.Value != original.OutlineOpacity || pattern != original.OutlinePattern)
                        style = new ShapeStyleEdit(newFill, newOutline, (float)outlineWidth.Value, (int)fillOpacity.Value, (int)outlineOpacity.Value, pattern);
                }
                if (hasEndpoints) return target.UpdateShapeEndpoints(current, new ImagePoint(tailX.Value, tailY.Value), new ImagePoint(headX.Value, headY.Value), style);
                return target.UpdateAnnotationProperties(current, new ImageRectangle(x.Value, y.Value, width.Value, height.Value),
                    style, supportsFrameRotation ? (float)rotation.Value : null);
            }

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ActionToken);
            var token = lifetime.Token;
            using var registration = token.Register(() => completion.TrySetResult(false));
            int version = 0;
            bool updating = false;
            void ShowIssue(Exception ex)
            {
                error.Message = ex.Message;
                error.IsOpen = true;
                PropertyFields.ChangeView(null, double.MaxValue, null, true);
            }
            async void SchedulePreview()
            {
                if (token.IsCancellationRequested || completion.Task.IsCompleted) return;
                ++version;
                if (updating) return;
                updating = true;
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        int requested = version;
                        await Task.Delay(85, token);
                        if (requested != version) continue;
                        try
                        {
                            using var draft = session.CreateAnnotationPreviewSession();
                            Change(draft);
                            var snapshot = await draft.RenderPreviewAsync(token);
                            if (requested != version) continue;
                            var bitmap = await EditorViewport.DecodeAnnotationDragLayerAsync(snapshot.PngBytes, token);
                            if (requested != version) continue;
                            if (!token.IsCancellationRequested && !closed)
                            {
                                PropertiesPreview.Source = bitmap;
                                error.IsOpen = false;
                            }
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException and not OperationCanceledException)
                        {
                            if (requested != version) continue;
                            if (!token.IsCancellationRequested && !closed) ShowIssue(ex);
                        }
                        break;
                    }
                }
                catch (OperationCanceledException) { }
                finally { updating = false; }
            }
            foreach (var field in new NumberBox[] { x, y, width, height, tailX, tailY, headX, headY, rotation, outlineWidth, outlineOpacity, fillOpacity })
                field.ValueChanged += (_, _) => SchedulePreview();
            foreach (var toggle in new[] { outline, fill })
            {
                toggle.Checked += (_, _) => SchedulePreview();
                toggle.Unchecked += (_, _) => SchedulePreview();
            }
            outlineColor.ColorChanged += (_, _) => SchedulePreview();
            fillColor.ColorChanged += (_, _) => SchedulePreview();
            linePattern.SelectionChanged += (_, _) => SchedulePreview();
            void Apply(object sender, RoutedEventArgs args)
            {
                if (completion.Task.IsCompleted || token.IsCancellationRequested) return;
                try
                {
                    if (!session.IsAnnotationCurrent(item)) throw new InvalidOperationException("Select the object again.");
                    completion.TrySetResult(Change(session));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { ShowIssue(ex); }
            }
            void Cancel(object sender, RoutedEventArgs args) => completion.TrySetResult(false);
            void KeyDown(object sender, KeyRoutedEventArgs args)
            {
                if (args.Key != Windows.System.VirtualKey.Escape) return;
                args.Handled = true;
                completion.TrySetResult(false);
            }
            var restoreWindow = MakeRoomForProperties();
            try
            {
                PropertyFields.Content = panel;
                ApplyProperties.Click += Apply;
                CancelProperties.Click += Cancel;
                PropertiesHost.KeyDown += KeyDown;
                StatusGrid.Visibility = Visibility.Collapsed;
                PropertiesHost.Visibility = Visibility.Visible;
                PropertyFields.ChangeView(null, 0, null, true);
                if (inkWidth.HasValue) outlineWidth.Focus(FocusState.Programmatic);
                else if (item.Highlight is not null) outlineOpacity.Focus(FocusState.Programmatic);
                else (hasEndpoints ? tailX : x).Focus(FocusState.Programmatic);
                SchedulePreview();
                if (!await completion.Task) return false;
            }
            finally
            {
                lifetime.Cancel();
                ApplyProperties.Click -= Apply;
                CancelProperties.Click -= Cancel;
                PropertiesHost.KeyDown -= KeyDown;
                PropertiesHost.Visibility = Visibility.Collapsed;
                PropertyFields.Content = null;
                PropertiesPreview.Source = null;
                StatusGrid.Visibility = Visibility.Visible;
                restoreWindow();
            }
            await RefreshPreviewAsync(resetView: false);
            UpdateSelection();
            SetStatus("Object properties applied. Ctrl+Z to undo.");
            return true;
        });
    }
}
