using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SnipStudio.WinUI.Backend;
using ShapeOutlinePattern = SnipStudio.ShapeOutlinePattern;

namespace SnipStudio.WinUI;

public sealed partial class MainWindow
{
    private ShapeOutlinePattern drawingLinePattern = ShapeOutlinePattern.Solid;
    private PreviewTool lastShapeTool = PreviewTool.Rectangle;
    private AnnotationSnapshot? colorSelection;
    private uint initialOutlineColor;

    private void ShowSelectionColor(uint? color, string heading)
    {
        SelectionColorChip.Background = new SolidColorBrush(InkFromArgb(color ?? 0));
        SelectionColorHeading.Text = heading;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SelectionColorPicker, SelectionColorHeading.Text);
        string label = color is uint value ? $"{SelectionColorHeading.Text} #{value & 0xFFFFFF:X6}" : "Add outline color";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SelectionColorButton, label);
        SetWorkspaceToolTip(SelectionColorButton, label);
    }

    private void OnSelectionColorOpening(object sender, object args)
    {
        colorSelection = session.GetAnnotation(selectedAnnotationIndex);
        if (colorSelection is not ({ Shape: not null } or { Pen: not null } or { Highlight: not null })) return;
        initialOutlineColor = colorSelection.Pen?.Argb ?? colorSelection.Highlight?.Argb ?? colorSelection.Shape?.OutlineArgb ?? penColor;
        SelectionColorPicker.Color = InkFromArgb(initialOutlineColor);
        ShapeColorScroll.MaxHeight = TryGetWindowSizingWorkArea(out var work)
            ? Math.Clamp(work.Height / WindowSizingRasterScale() - 80, 100, 660) : 660;
        ShapeColorScroll.ChangeView(null, 0, null, true);
        if (ShapeSwatches.Children.Count != 0) return;
        foreach (var (name, color) in new[] { ("Red", 0xFFE02020u), ("Orange", 0xFFFF8C00u),
            ("Yellow", 0xFFFFD700u), ("Green", 0xFF008040u), ("Blue", 0xFF0078D4u),
            ("Purple", 0xFF8040C0u), ("Black", 0xFF000000u), ("White", 0xFFFFFFFFu) })
        {
            var swatch = new Button { Width = 28, Height = 28, MinWidth = 0, MinHeight = 0,
                Background = new SolidColorBrush(InkFromArgb(color)), Padding = new Thickness(0) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(swatch, name);
            ToolTipService.SetToolTip(swatch, name);
            swatch.Click += (_, _) =>
            {
                SelectionColorPicker.Color = InkFromArgb(color);
                initialOutlineColor = 0;
                SelectionColorButton.Flyout.Hide();
            };
            ShapeSwatches.Children.Add(swatch);
        }
    }

    private void OnSelectionColorClosed(object sender, object args)
    {
        var selection = colorSelection;
        colorSelection = null;
        if (closed || busy || selection is not ({ Shape: not null } or { Pen: not null } or { Highlight: not null })) return;
        var color = SelectionColorPicker.Color;
        uint argb = 0xFF000000u | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
        if ((selection.Pen?.Argb ?? selection.Highlight?.Argb) is uint ink)
            argb = (ink & 0xFF000000u) | (argb & 0xFFFFFFu);
        if (argb == initialOutlineColor || argb == (selection.Pen?.Argb ?? selection.Highlight?.Argb ?? selection.Shape?.OutlineArgb)) return;
        DispatcherQueue.TryEnqueue(async () => await RunActionAsync("Changing color…", async () =>
        {
            if (selectedAnnotationIndex != selection.Index || !session.IsAnnotationCurrent(selection)) return false;
            bool changed = selection.Pen is { } pen ? session.UpdatePenStyle(selection, argb, pen.Width)
                : selection.Highlight is not null ? session.UpdateHighlightStyle(selection, argb)
                : session.UpdateShapeOutlineColor(selection, argb);
            if (!changed) return false;
            await RefreshPreviewAsync(resetView: false);
            UpdateSelection();
            SetStatus($"Color changed to #{argb & 0xFFFFFF:X6}. Ctrl+Z to undo.");
            return true;
        }));
    }

    private AnnotationSnapshot? widthSelection;
    private float? pendingSelectionWidth;

    private void UpdateShapeToolIcon(PreviewTool tool)
    {
        var button = ShapeButton(tool);
        ShapesButton.IsChecked = button is not null;
        if (button is not null)
        {
            lastShapeTool = tool;
            // Each rendered PathIcon needs its own geometry instance.
            if (Root.Resources[$"Shape{tool}Icon"] is PathIconSource { Data: { } geometry })
                ShapesModeIcon.Data = geometry;
        }
        string label = button is null ? "Shapes" : $"Shapes, {button.Label} selected";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ShapesButton, label);
        SetWorkspaceToolTip(ShapesButton, label);
    }

    private AppBarToggleButton? ShapeButton(PreviewTool tool) => tool switch
    {
        PreviewTool.Rectangle => RectangleButton,
        PreviewTool.Ellipse => EllipseButton,
        PreviewTool.Line => LineButton,
        PreviewTool.Arrow => ArrowButton,
        _ => null
    };

    private async void OnShapeChoiceClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not AppBarToggleButton button) return;
        if (button == RectangleButton) await ChooseToolAsync(PreviewTool.Rectangle);
        else if (button == EllipseButton) await ChooseToolAsync(PreviewTool.Ellipse);
        else if (button == LineButton) await ChooseToolAsync(PreviewTool.Line);
        else if (button == ArrowButton) await ChooseToolAsync(PreviewTool.Arrow);
    }

    private static void ShowLinePattern(DropDownButton button, ShapeOutlinePattern? pattern)
    {
        button.Content = pattern is ShapeOutlinePattern value ? $"{value} line" : "Line style";
        if (button.Flyout is MenuFlyout flyout)
            foreach (var item in flyout.Items.OfType<ToggleMenuFlyoutItem>())
                item.IsChecked = TryLinePattern(item, out var itemPattern) && itemPattern == pattern;
    }

    private static bool TryLinePattern(object sender, out ShapeOutlinePattern pattern)
    {
        pattern = default;
        return sender is ToggleMenuFlyoutItem { Tag: string name } && Enum.TryParse(name, out pattern);
    }

    private void OnDrawLinePatternClicked(object sender, RoutedEventArgs args)
    {
        if (busy || !TryLinePattern(sender, out var pattern)) return;
        Viewport.CancelGesture();
        drawingLinePattern = pattern;
        Viewport.ShapeLinePattern = pattern;
        ShowLinePattern(DrawLinePatternButton, pattern);
        UpdateInkStrokePreview();
    }

    private async void OnSelectionLinePatternClicked(object sender, RoutedEventArgs args)
    {
        if (!TryLinePattern(sender, out var pattern)) return;
        await RunActionAsync("Changing line style…", async () =>
        {
            if (session.GetAnnotation(selectedAnnotationIndex) is not { Shape: { } shape } selection ||
                !session.UpdateShapeStyle(selection.Index, shape.FillArgb, shape.OutlineArgb, shape.OutlineWidth,
                    shape.FillOpacity, shape.OutlineOpacity, pattern)) return false;
            await RefreshPreviewAsync(resetView: false);
            UpdateSelection();
            SetStatus(shape.OutlineArgb.HasValue ? $"{pattern} line applied." : $"{pattern} line saved. Turn on the outline in Properties to see it.");
            return true;
        });
    }

    private void OnSelectionWidthOpening(object sender, object args)
    {
        widthSelection = session.GetAnnotation(selectedAnnotationIndex);
        SelectionWidthBox.Header = widthSelection?.Highlight is not null ? "Highlight width (px)" :
            widthSelection?.Pen is null ? "Outline width (px)" : "Pen width (px)";
        if ((widthSelection?.Pen?.Width ?? widthSelection?.Highlight?.Width ?? widthSelection?.Shape?.OutlineWidth) is float width)
            SelectionWidthBox.Value = width;
    }

    private void OnApplySelectionWidthClicked(object sender, RoutedEventArgs args)
    {
        double width = SelectionWidthBox.Value;
        if (widthSelection is not ({ Shape: not null } or { Pen: not null } or { Highlight.Width: not null }) || !double.IsFinite(width) || width is < 1 or > 100)
            return;

        pendingSelectionWidth = (float)width;
        SelectionWidthFlyout.Hide();
    }

    private void OnSelectionWidthClosed(object sender, object args)
    {
        AnnotationSnapshot? selection = widthSelection;
        float? width = pendingSelectionWidth;
        widthSelection = null;
        pendingSelectionWidth = null;
        if (selection is ({ Shape: not null } or { Pen: not null } or { Highlight.Width: not null }) && width is float value)
            DispatcherQueue.TryEnqueue(async () => await ApplySelectionWidthAsync(selection, value));
    }

    private Task ApplySelectionWidthAsync(AnnotationSnapshot selection, float width) =>
        RunActionAsync("Changing width…", async () =>
        {
            if (selection.Index != selectedAnnotationIndex || !session.IsAnnotationCurrent(selection)) return false;
            bool changed = selection.Pen is { } pen ? session.UpdatePenStyle(selection, pen.Argb, width)
                : selection.Highlight is { } highlight ? session.UpdateHighlightStyle(selection, highlight.Argb, width)
                : session.UpdateShapeOutlineWidth(selection, width);
            if (!changed) return false;
            await RefreshPreviewAsync(resetView: false);
            UpdateSelection();
            SetStatus(selection.Highlight is not null ? $"Highlight width set to {width:0.##} px." :
                selection.Pen is not null ? $"Pen width set to {width:0.##} px." : selection.Shape!.OutlineArgb.HasValue
                ? $"Outline width set to {width:0.##} px."
                : $"Outline width set to {width:0.##} px. Turn on the outline in Properties to see it.");
            return true;
        });

    private static DoubleCollection StrokePattern(ShapeOutlinePattern pattern) => pattern switch
    {
        ShapeOutlinePattern.Dashed => new DoubleCollection { 3.4, 2.4 },
        ShapeOutlinePattern.Dotted => new DoubleCollection { 0.25, 2.3 },
        _ => new DoubleCollection()
    };
}
