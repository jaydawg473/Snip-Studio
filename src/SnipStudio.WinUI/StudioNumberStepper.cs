using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace SnipStudio.WinUI;

public sealed class StudioNumberStepper : NumberBox
{
    public StudioNumberStepper() => SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline;

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        string? name = Header as string ?? AutomationProperties.GetName(this);
        StyleStep(GetTemplateChild("DownSpinButton") as RepeatButton, 1, "−", "Decrease", name);
        StyleStep(GetTemplateChild("UpSpinButton") as RepeatButton, 2, "+", "Increase", name);
    }

    private static void StyleStep(RepeatButton? button, int column, string glyph, string action, string? name)
    {
        if (button is null) return;
        Grid.SetColumn(button, column);
        button.Content = glyph;
        button.FontFamily = new FontFamily("Segoe UI");
        button.FontSize = 16;
        button.Width = button.MinWidth = 28;
        button.MinHeight = 28;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(3, 1, 0, 1);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.BorderThickness = new Thickness(1);
        string label = string.IsNullOrWhiteSpace(name) ? $"{action} value" : $"{action} {name}";
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }
}
