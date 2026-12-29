using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SnipStudio.WinUI;

public sealed partial class MainWindow
{
    private void OnStrokeSizeStepClicked(object sender, RoutedEventArgs args) =>
        StepSize(StrokeWidthBox, sender, Viewport.InkWidth);

    private void OnEraserModeClicked(object sender, RoutedEventArgs args)
    {
        bool partial = ReferenceEquals(sender, PartialEraserButton);
        WholeEraserButton.IsChecked = !partial;
        PartialEraserButton.IsChecked = partial;
        Viewport.PartialEraser = partial;
        RememberDrawingPreferences();
    }

    private void OnEraserShapeClicked(object sender, RoutedEventArgs args)
    {
        bool square = ReferenceEquals(sender, SquareEraserButton);
        RoundEraserButton.IsChecked = !square;
        SquareEraserButton.IsChecked = square;
        Viewport.SquareEraser = square;
        RememberDrawingPreferences();
    }

    private void OnEraserStepClicked(object sender, RoutedEventArgs args) =>
        StepSize(EraserSizeBox, sender, Viewport.EraserDiameterDip);

    private void OnEraserSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs args)
    {
        if (Viewport is not null && !closed && EraserSizeBox.Value != args.NewValue)
            EraserSizeBox.Value = args.NewValue;
    }

    private void OnEraserSizeChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (Viewport is null || closed) return;
        if (!double.IsFinite(args.NewValue))
        {
            RestoreSizeValue(sender, Viewport.EraserDiameterDip);
            return;
        }
        double size = Math.Clamp(Math.Round(args.NewValue), sender.Minimum, sender.Maximum);
        Viewport.EraserDiameterDip = size;
        if (sender.Value != size) sender.Value = size;
        if (EraserSizeSlider.Value != size) EraserSizeSlider.Value = size;
        RememberDrawingPreferences();
    }

    private void OnTextSizeStepClicked(object sender, RoutedEventArgs args) =>
        StepSize(TextSizeBox, sender, textSizeFormatter.ExactValue);

    private void StepSize(NumberBox input, object sender, double fallback)
    {
        if (busy || closed || sender is not FrameworkElement { Tag: string direction }) return;
        double baseValue = double.IsFinite(input.Value) ? input.Value : fallback;
        double step = direction == "Up" ? input.SmallChange : -input.SmallChange;
        input.Value = Math.Clamp(baseValue + step, input.Minimum, input.Maximum);
    }

    private void RestoreSizeValue(NumberBox input, double fallback) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!closed && !double.IsFinite(input.Value)) input.Value = fallback;
        });
}
