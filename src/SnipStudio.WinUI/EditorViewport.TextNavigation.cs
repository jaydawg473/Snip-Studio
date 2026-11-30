using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SnipStudio.WinUI.Backend;
using Windows.Foundation;
using Windows.UI;

namespace SnipStudio.WinUI;

public sealed partial class EditorViewport
{
    private const double TextNavigationFrameMargin = 2;
    private OcrBounds? textNavigationHoverBounds;
    private Grid? textNavigationOutline;

    internal Func<ImagePoint, double, OcrBounds?>? TextNavigationProbe { get; set; }
    internal double TextNavigationTolerance => Math.Clamp(3 / view.Scale, .25, 24);

    private bool UpdateTextNavigationHover(CanvasPoint pointer)
    {
        OcrBounds? bounds = null;
        if (!gestureActive && !IsTextEditing && TextNavigationProbe is { } probe && view.Contains(pointer))
        {
            CanvasPoint pixel = view.ClampedImageAt(pointer);
            bounds = probe(new ImagePoint(pixel.X, pixel.Y), TextNavigationTolerance);
        }
        if (bounds != textNavigationHoverBounds)
        {
            textNavigationHoverBounds = bounds;
            PositionTextNavigationHover();
        }
        return bounds is not null;
    }

    internal void ClearTextNavigationHover()
    {
        textNavigationHoverBounds = null;
        if (textNavigationOutline is { } outline) outline.Visibility = Visibility.Collapsed;
    }

    private void PositionTextNavigationHover()
    {
        if (tool != PreviewTool.Text || !IsEnabled || IsTextEditing || !view.HasImage ||
            textNavigationHoverBounds is not { Width: > 0, Height: > 0 } bounds)
        {
            ClearTextNavigationHover();
            return;
        }

        CanvasPoint origin = view.ViewportAt(new CanvasPoint(bounds.X, bounds.Y));
        double left = origin.X - TextNavigationFrameMargin;
        double top = origin.Y - TextNavigationFrameMargin;
        double width = bounds.Width * view.Scale + TextNavigationFrameMargin * 2;
        double height = bounds.Height * view.Scale + TextNavigationFrameMargin * 2;
        double insetLeft = Math.Max(0, view.DisplayOrigin.X - left);
        double insetTop = Math.Max(0, view.DisplayOrigin.Y - top);
        double clipWidth = Math.Min(width, view.DisplayOrigin.X + view.DisplayWidth - left) - insetLeft;
        double clipHeight = Math.Min(height, view.DisplayOrigin.Y + view.DisplayHeight - top) - insetTop;
        if (clipWidth <= 0 || clipHeight <= 0)
        {
            ClearTextNavigationHover();
            return;
        }

        Grid outline = textNavigationOutline ??= CreateTextNavigationOutline();
        Canvas.SetLeft(outline, left);
        Canvas.SetTop(outline, top);
        outline.Width = width;
        outline.Height = height;
        outline.Clip = new RectangleGeometry { Rect = new Rect(insetLeft, insetTop, clipWidth, clipHeight) };
        outline.Visibility = Visibility.Visible;
    }

    private Grid CreateTextNavigationOutline()
    {
        var outline = new Grid { IsHitTestVisible = false };
        outline.Children.Add(new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 15, 35, 63)),
            BorderThickness = new Thickness(3),
            CornerRadius = new CornerRadius(3)
        });
        outline.Children.Add(new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 242, 253, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(1)
        });
        Scene.Children.Add(outline);
        return outline;
    }
}
