using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SnipStudio.WinUI.Backend;

namespace SnipStudio.WinUI;

public sealed partial class MainWindow
{
    private (uint Argb, PreviewTool Tool)? unrecordedInk;
    private (int Start, int Length)? textInkFlyoutSelection;
    private bool textInkFlyout;
    private bool textInkChipInitialized;
    private uint? shownTextInk;
    private int penOpacity = 100;
    private byte highlighterAlpha = 80;
    private bool syncingStrokeControls;
    private float penWidth = 3, highlighterWidth = 3, shapeWidth = 3;

    private void ShowNibColor(uint argb)
    {
        if (RoundNibInk is null || SquareNibInk is null || ChiselNibInk is null) return;
        var color = InkFromArgb(argb | 0xFF000000u);
        if (RoundNibInk.Fill is SolidColorBrush current && current.Color == color) return;
        RoundNibInk.Fill = SquareNibInk.Fill = ChiselNibInk.Fill = new SolidColorBrush(color);
    }

    private void ShowPenTip(PenTip tip)
    {
        ShowNibColor(session.GetAnnotation(selectedAnnotationIndex)?.Pen?.Argb ?? penColor);
        RoundPenTipButton.IsChecked = tip == PenTip.Round;
        SquarePenTipButton.IsChecked = tip == PenTip.Square;
        ChiselPenTipButton.IsChecked = tip == PenTip.Chisel;
    }

    private async void OnPenTipClicked(object sender, RoutedEventArgs args)
    {
        var selection = session.GetAnnotation(selectedAnnotationIndex);
        ShowPenTip(selection?.Pen?.Tip ?? Viewport.PenTip);
        if (busy || closed) return;
        var tip = ReferenceEquals(sender, SquarePenTipButton) ? PenTip.Square : ReferenceEquals(sender, ChiselPenTipButton) ? PenTip.Chisel : PenTip.Round;
        if (selection?.Pen is { } pen)
        {
            await RunActionAsync("Changing pen tip…", async () =>
            {
                if (!session.IsAnnotationCurrent(selection) || selection.Index != selectedAnnotationIndex ||
                    !session.UpdatePenStyle(selection, pen.Argb, pen.Width, tip)) return false;
                await RefreshPreviewAsync(resetView: false);
                UpdateSelection();
                SetStatus($"{tip} tip applied. Ctrl+Z to undo.");
                return true;
            });
            return;
        }
        if (selectedTool != PreviewTool.Pen) return;
        Viewport.CancelGesture();
        Viewport.PenTip = tip;
        ShowPenTip(tip);
        UpdateInkStrokePreview();
    }

    private void OnInkFlyoutOpening(object sender, object args)
    {
        // The picker can extend outside the editor, but must fit the monitor at its current DPI.
        InkFlyoutLayout.MaxHeight = TryGetWindowSizingWorkArea(out var work)
            ? Math.Clamp(work.Height / WindowSizingRasterScale() - 80, 100, 660)
            : 660;
        InkOptionsScroll.ChangeView(null, 0, null, true);
        unrecordedInk = null;
        textInkFlyout = selectedTool == PreviewTool.Text;
        textInkFlyoutSelection = textInkFlyout ? Viewport.CaptureInlineSelection() : null;
        ApplyTextInkButton.Visibility = textInkFlyout ? Visibility.Visible : Visibility.Collapsed;
        if (textInkFlyout)
        {
            changingColor = true;
            try { InkColorPicker.Color = InkFromArgb(Viewport.ActiveTextArgb ?? textColor); }
            finally { changingColor = false; }
        }
        SyncInkStrokeControls();
        RecentInkSwatches.Children.Clear();
        foreach (uint argb in preferences.RecentInkColors)
        {
            string name = $"#{argb & 0xFFFFFF:X6}";
            var swatch = new Button
            {
                Width = 28, Height = 28, MinWidth = 0, MinHeight = 0,
                Background = new SolidColorBrush(InkFromArgb(argb)),
                Padding = new Thickness(0)
            };
            AutomationProperties.SetName(swatch, name);
            ToolTipService.SetToolTip(swatch, name);
            swatch.Click += (_, _) =>
            {
                if (textInkFlyout)
                {
                    ApplyTextInkFromFlyout(argb);
                    return;
                }
                InkColorPicker.Color = InkFromArgb(argb);
                ColorButton.Flyout.Hide();
            };
            RecentInkSwatches.Children.Add(swatch);
        }
        RecentInkPanel.Visibility = RecentInkSwatches.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnInkFlyoutClosed(object sender, object args)
    {
        bool restoreTextFocus = textInkFlyout;
        textInkFlyout = false;
        textInkFlyoutSelection = null;
        if (unrecordedInk is { } sample)
        {
            unrecordedInk = null;
            RememberInk(sample.Argb, sample.Tool);
        }
        if (restoreTextFocus && !busy && !closed) Viewport.RestoreTextFocus();
    }

    private void OnTextColorClicked(object sender, RoutedEventArgs args)
    {
        if (!busy && !closed && selectedTool == PreviewTool.Text)
            ColorButton.Flyout.ShowAt(TextColorButton);
    }

    private void OnApplyTextInkClicked(object sender, RoutedEventArgs args)
    {
        var color = InkColorPicker.Color;
        ApplyTextInkFromFlyout(0xFF000000u | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B);
    }

    private void ApplyTextInkFromFlyout(uint argb)
    {
        if (!textInkFlyout || busy || closed || selectedTool != PreviewTool.Text) return;
        if (textInkFlyoutSelection is { } selection) Viewport.SelectInlineText(selection.Start, selection.Length);
        ApplyInk(argb);
        unrecordedInk = (argb, PreviewTool.Text);
        ColorButton.Flyout.Hide();
    }

    private async void OnInkEyedropperClicked(object sender, RoutedEventArgs args)
    {
        if (busy || closed || (!HasStrokeWidth && selectedTool != PreviewTool.Text)) return;
        if (allRecordingWindows.Any(window => window.IsRecording))
        {
            SetStatus("Stop the recording before sampling a color.");
            return;
        }
        PreviewTool tool = selectedTool;
        long revision = session.Revision;
        bool editingText = Viewport.IsTextEditing;
        var selection = tool == PreviewTool.Text ? Viewport.CaptureInlineSelection() : null;
        ColorButton.Flyout.Hide();
        await RunActionAsync("Pick a screen color. Esc cancels.", async () =>
        {
            uint? color = await CaptureCoordinator.PickDesktopInkAsync(ActionToken);
            if (color is not { } argb) { SetStatus("Color sampling canceled."); return false; }
            if (closed || session.Revision != revision || selectedTool != tool || Viewport.IsTextEditing != editingText)
                return false;
            if (selection is { } range) Viewport.SelectInlineText(range.Start, range.Length);
            changingColor = true;
            try { InkColorPicker.Color = InkFromArgb(argb); }
            finally { changingColor = false; }
            ApplyInk(argb);
            SetStatus($"Selected color #{argb & 0xFFFFFF:X6}.");
            RememberInk(argb, tool);
            return true;
        }, commitDraft: false);
    }

    private void ApplyInk(uint argb)
    {
        Viewport.CancelGesture();
        if (selectedTool == PreviewTool.Highlighter) highlighterColor = argb;
        else if (selectedTool == PreviewTool.Text) textColor = argb;
        else { penColor = argb; ShowNibColor(argb); }
        Viewport.InkArgb = EffectiveInk(argb, selectedTool);
        if (selectedTool == PreviewTool.Text) Viewport.FormatText(null, null, argb, null);
        RefreshTextInkChip();
        RefreshStrokeInkChip(argb);
        UpdateInkStrokePreview();
        RefreshInkToolIcons();
    }

    private void RefreshStrokeInkChip(uint argb)
    {
        if (!HasStrokeWidth) return;
        var brush = new SolidColorBrush(InkFromArgb(argb));
        StrokeInkChip.Background = brush;
        string target = selectedTool switch
        {
            PreviewTool.Pen => "Pen",
            PreviewTool.Highlighter => "Highlighter",
            _ => "Shape outline"
        };
        string label = $"{target} color #{argb & 0xFFFFFF:X6}";
        AutomationProperties.SetName(ColorButton, label);
        SetWorkspaceToolTip(ColorButton, label);
        StrokeEyedropperButton.Label = $"{target} eyedropper";
        SetWorkspaceToolTip(StrokeEyedropperButton, $"Pick the {target.ToLowerInvariant()} color anywhere on the screen");
    }

    private void RefreshTextInkChip()
    {
        if (closed || Viewport is null || TextInkChip is null || selectedTool != PreviewTool.Text) return;
        uint? color = Viewport.IsTextEditing ? Viewport.ActiveTextArgb : textColor;
        if (textInkChipInitialized && shownTextInk == color) return;
        textInkChipInitialized = true;
        shownTextInk = color;
        TextInkChip.Visibility = color.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (color is uint argb) TextInkChip.Background = new SolidColorBrush(InkFromArgb(argb));
        string label = color is uint ink ? $"Text color #{ink & 0xFFFFFF:X6}" : "Mixed text colors";
        AutomationProperties.SetName(TextColorButton, label);
        SetWorkspaceToolTip(TextColorButton, label);
    }

    private int ChosenInkPercent => selectedTool == PreviewTool.Highlighter
        ? (int)Math.Round(highlighterAlpha * 100d / 255) : penOpacity;

    private static byte OpacityAlpha(int percent) => (byte)Math.Round(percent * 255 / 100d);

    private uint EffectiveInk(uint argb, PreviewTool tool) => tool == PreviewTool.Text
        ? argb : ((uint)(tool == PreviewTool.Highlighter ? highlighterAlpha : OpacityAlpha(penOpacity)) << 24) | (argb & 0xFFFFFFu);

    private bool HasStrokeWidth => selectedTool is PreviewTool.Pen or PreviewTool.Highlighter || selectedTool.IsShapeTool();

    private void RestoreToolStrokeWidth()
    {
        if (!HasStrokeWidth) return;
        Viewport.InkWidth = selectedTool switch
        {
            PreviewTool.Pen => penWidth,
            PreviewTool.Highlighter => highlighterWidth,
            _ => shapeWidth
        };
        syncingStrokeControls = true;
        try { StrokeWidthBox.Value = Viewport.InkWidth; }
        finally { syncingStrokeControls = false; }
    }

    private void OnStrokeWidthChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (Viewport is null || closed || syncingStrokeControls || !HasStrokeWidth) return;
        if (!double.IsFinite(args.NewValue))
        {
            RestoreSizeValue(sender, Viewport.InkWidth);
            return;
        }
        Viewport.CancelGesture();
        float width = (float)Math.Clamp(args.NewValue, 1, 100);
        if (selectedTool == PreviewTool.Pen) penWidth = width;
        else if (selectedTool == PreviewTool.Highlighter) highlighterWidth = width;
        else shapeWidth = width;
        Viewport.InkWidth = width;
        SyncInkStrokeControls();
    }

    private void SyncInkStrokeControls()
    {
        if (Viewport is null) return;
        bool isStroke = HasStrokeWidth;
        if (isStroke) UpdateInkStrokePreview();
        if (InkStrokeControls is null) return;
        InkStrokeControls.Visibility = isStroke ? Visibility.Visible : Visibility.Collapsed;
        if (!isStroke) return;
        syncingStrokeControls = true;
        try
        {
            PickerStrokeWidth.Value = Viewport.InkWidth;
            PickerStrokeWidth.Header = selectedTool == PreviewTool.Highlighter && SnapHighlighterButton.IsChecked == true
                ? "Freehand width (px)" : "Width (px)";
            PickerStrokeOpacity.Value = ChosenInkPercent;
        }
        finally { syncingStrokeControls = false; }
    }

    private void OnPickerStrokeWidthChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (syncingStrokeControls || Viewport is null || busy || closed || InkStrokeControls?.Visibility != Visibility.Visible) return;
        if (!double.IsFinite(args.NewValue)) { RestoreSizeValue(sender, Viewport.InkWidth); return; }
        StrokeWidthBox.Value = Math.Clamp(args.NewValue, 1, 100);
    }

    private void OnPickerOpacityChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (syncingStrokeControls || Viewport is null || busy || closed || InkStrokeControls?.Visibility != Visibility.Visible) return;
        if (!double.IsFinite(args.NewValue)) { RestoreSizeValue(sender, ChosenInkPercent); return; }
        Viewport.CancelGesture();
        int percent = (int)Math.Round(Math.Clamp(args.NewValue, 1, 100));
        if (selectedTool == PreviewTool.Highlighter) highlighterAlpha = OpacityAlpha(percent);
        else penOpacity = percent;
        uint baseColor = selectedTool == PreviewTool.Highlighter ? highlighterColor : penColor;
        Viewport.InkArgb = EffectiveInk(baseColor, selectedTool);
        SyncInkStrokeControls();
    }

    private (PenTip Tip, double Width)? previewedNib;

    private void ShowNibSamples(PenTip tip, double width, SolidColorBrush brush)
    {
        bool round = tip == PenTip.Round;
        InlineNibPreview.Visibility = InkNibPreview.Visibility = round ? Visibility.Collapsed : Visibility.Visible;
        InlineStrokePreviewLine.Visibility = InkSampleLine.Visibility = round ? Visibility.Visible : Visibility.Collapsed;
        if (round) return;
        InlineNibPreview.Fill = InkNibPreview.Fill = brush;
        if (previewedNib == (tip, width)) return;

        PathGeometry Sample(int segments, Func<int, ImagePoint> point)
        {
            var path = new PathGeometry { FillRule = FillRule.Nonzero };
            for (int i = 0; i < segments; i++)
            {
                var polygon = PenNib.Sweep(point(i), point(i + 1), (float)width, tip);
                var figure = new PathFigure { StartPoint = new(polygon[0].X, polygon[0].Y), IsClosed = true, IsFilled = true };
                var edges = new PolyLineSegment();
                for (int j = 1; j < polygon.Length; j++) edges.Points.Add(new(polygon[j].X, polygon[j].Y));
                figure.Segments.Add(edges);
                path.Figures.Add(figure);
            }
            return path;
        }
        InlineNibPreview.Data = Sample(32, i => new(9 + 90d * i / 32, 15 - 6 * Math.Sin(i * Math.PI / 8)));
        InkNibPreview.Data = Sample(1, i => new(width / 2 + 150 * i, width / 2));
        previewedNib = (tip, width);
    }

    private void UpdateInkStrokePreview()
    {
        if (Viewport is null) return;
        uint argb = Viewport.InkArgb;
        var color = Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        var brush = new SolidColorBrush(color);
        double width = Viewport.InkWidth;
        if (InlineStrokePreviewLine is not null && (selectedTool is PreviewTool.Pen or PreviewTool.Highlighter))
        {
            InlineStrokePreviewLine.Stroke = brush;
            InlineStrokePreviewLine.StrokeThickness = width;
        }
        if (InkSampleLine is null) return;
        ShowNibSamples(selectedTool == PreviewTool.Pen ? Viewport.PenTip : PenTip.Round, width, brush);
        InkSampleLine.Stroke = brush;
        InkSampleLine.StrokeThickness = width;
        InkSampleLine.StrokeDashArray = StrokePattern(selectedTool.IsShapeTool() ? drawingLinePattern : SnipStudio.ShapeOutlinePattern.Solid);
        InkSampleBackground.Height = Math.Max(32, width + 12);
    }

    private void RememberInk(uint argb, PreviewTool tool)
    {
        if (closed) return;
        try
        {
            var store = new DesktopPreferencesStore();
            bool highlighter = tool == PreviewTool.Highlighter;
            bool pen = tool is not (PreviewTool.Text or PreviewTool.Highlighter);
            var current = store.RememberInk(argb, pen, highlighter);
            if (highlighter) preferences.HighlighterArgb = current.HighlighterArgb;
            if (pen) preferences.InkArgb = current.InkArgb;
            preferences.RecentInkColors = current.RecentInkColors;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            SetStatus("The color was selected. Recent colors could not be saved. " + error.Message);
        }
    }

    private static Windows.UI.Color InkFromArgb(uint argb) =>
        Windows.UI.Color.FromArgb(255, (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
