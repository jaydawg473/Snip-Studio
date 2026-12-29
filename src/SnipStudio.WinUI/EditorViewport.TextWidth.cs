using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SnipStudio.WinUI.Backend;

namespace SnipStudio.WinUI;

public sealed partial class EditorViewport
{
    private readonly record struct TextWidthDrag(CanvasPoint Anchor, ObjectGrip Edge, ImageRectangle Frame, float LayoutWidth);

    private TextWidthDrag? textWidthDrag;
    private bool manualTextWidth;
    private TextBlock? widthProbe;

    private void FitOcrTextToContent(string text)
    {
        if (manualTextWidth || textWidthDrag is not null || !TextDraftWithinLimit || HasSourceLineBreak ||
            recognizedDraftWidthLimits is not OcrBounds limits ||
            initialTextDraft is not { } original || textDraft is not { } draft) return;

        float width = original.LayoutWidth;
        if (text != initialNativeText)
        {
            // Measure an unwrapped line without mutating the live RichEdit selection or undo stack.
            var probe = widthProbe ??= new TextBlock { TextWrapping = TextWrapping.NoWrap,
                IsTextScaleFactorEnabled = false };
            probe.FontFamily = draft.FontFamily == original.FontFamily
                ? InlineEditor.FontFamily : new Microsoft.UI.Xaml.Media.FontFamily(draft.FontFamily);
            probe.FontSize = draft.FontSize;
            probe.FontWeight = draft.Style.HasFlag(TextFontStyle.Bold)
                ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
            probe.FontStyle = draft.Style.HasFlag(TextFontStyle.Italic)
                ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal;
            probe.Text = text;
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            width = ObjectTransformGeometry.FitOcrTextWidth(width, probe.DesiredSize.Width,
                draft.Location.X, view.ImageWidth, limits);
        }
        if (width == draft.LayoutWidth) return;
        textDraft = draft with { LayoutWidth = width };
        InlineEditor.Width = width;
        TextEditorFrame.Width = width + 2;
        PositionTextWidthGrip();
    }

    private void OnTextEditorFrameSizeChanged(object sender, SizeChangedEventArgs args) => PositionTextWidthGrip();

    private void PositionTextWidthGrip()
    {
        if (TextLeftWidthGrip is null || TextRightWidthGrip is null || TextEditOutline is null) return;
        if (textDraft is { } current && recognizedDraftWidthLimits is OcrBounds band && double.IsFinite(InlineEditor.Width))
        {
            // Frame-local image coordinates, before zoom. Keep a horizontal
            // resize or a note with a narrow left bearing off the adjacent icon.
            double x = Math.Max(0, band.X - current.Location.X);
            double rightBound = Math.Min(InlineEditor.Width, band.X + band.Width - current.Location.X);
            TextEditorFrame.Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(x + 1, 1, Math.Max(0, rightBound - x), band.Height)
            };
        }
        else TextEditorFrame.Clip = null;
        if (tool != PreviewTool.Text || textDraft is not { } draft || !view.HasImage || textNoteBackdropPending ||
            !(TextEditorFrame.ActualHeight > 0))
        {
            TextEditOutline.Visibility = TextLeftWidthGrip.Visibility = TextRightWidthGrip.Visibility = Visibility.Collapsed;
            return;
        }

        var bounds = ObjectTransformGeometry.TextEditVerticalBounds(recognizedDraftWidthLimits?.Y ?? draft.Location.Y, TextEditorFrame.ActualHeight,
            showOriginalSourceText && sourceCarets.Length > 0 ? sourceTextBounds : null);
        CanvasPoint origin = view.ViewportAt(new CanvasPoint(draft.Location.X, bounds.Top));
        double left = origin.X - view.Scale;
        double right = left + TextEditorFrame.Width * view.Scale;
        double frameTop = origin.Y;
        double frameBottom = frameTop + bounds.Height * view.Scale;
        Canvas.SetLeft(TextEditOutline, left);
        Canvas.SetTop(TextEditOutline, frameTop);
        TextEditOutline.Width = right - left;
        TextEditOutline.Height = frameBottom - frameTop;
        TextEditOutline.Visibility = Visibility.Visible;
        double top = Math.Max(0, frameTop);
        double bottom = Math.Min(view.Height, frameBottom);
        PositionGrip(TextLeftWidthGrip, left);
        PositionGrip(TextRightWidthGrip, right);

        void PositionGrip(Border grip, double edge)
        {
            double halfWidth = grip.Width / 2;
            if (edge < -halfWidth || edge > view.Width + halfWidth || bottom <= top)
            {
                grip.Visibility = Visibility.Collapsed;
                return;
            }
            Canvas.SetLeft(grip, Math.Clamp(edge - halfWidth, 0, Math.Max(0, view.Width - grip.Width)));
            Canvas.SetTop(grip, (top + bottom - grip.Height) / 2);
            grip.Visibility = Visibility.Visible;
        }
    }

    private ObjectGrip HitTextWidthGrip(CanvasPoint pointer)
    {
        bool leftHit = Hits(TextLeftWidthGrip), rightHit = Hits(TextRightWidthGrip);
        if (leftHit && rightHit)
        {
            double middle = (Canvas.GetLeft(TextLeftWidthGrip) + Canvas.GetLeft(TextRightWidthGrip) + TextLeftWidthGrip.Width) / 2;
            return pointer.X < middle ? ObjectGrip.Left : ObjectGrip.Right;
        }
        return leftHit ? ObjectGrip.Left : rightHit ? ObjectGrip.Right : ObjectGrip.None;

        bool Hits(Border grip)
        {
            if (grip.Visibility != Visibility.Visible) return false;
            double left = Canvas.GetLeft(grip), top = Canvas.GetTop(grip);
            return pointer.X >= left && pointer.X <= left + grip.Width && pointer.Y >= top && pointer.Y <= top + grip.Height;
        }
    }

    private bool TryBeginTextWidthDrag(CanvasPoint position, PointerRoutedEventArgs args)
    {
        ObjectGrip edge = HitTextWidthGrip(position);
        if (textDraft is not { } draft || edge == ObjectGrip.None || !Host.CapturePointer(args.Pointer))
            return false;
        textWidthDrag = new(position, edge, new(draft.Location.X, draft.Location.Y, InlineEditor.Width, 1), draft.LayoutWidth);
        pointerId = args.Pointer.PointerId;
        gestureActive = true;
        SetObjectCursor(InputSystemCursorShape.SizeWestEast);
        args.Handled = true;
        return true;
    }

    private void AdvanceTextWidthDrag(CanvasPoint position)
    {
        if (textWidthDrag is not { } drag || textDraft is null) return;
        double distance = position.X - drag.Anchor.X;
        if (!gestureDragged && Math.Abs(distance) < ObjectTransformGeometry.DragThreshold) return;
        gestureDragged = true;

        double left = 0, right = view.ImageWidth;
        if (recognizedDraftWidthLimits is OcrBounds limits)
        {
            left = Math.Max(left, limits.X);
            right = Math.Min(right, limits.X + limits.Width);
        }
        // Returning to the starting position also preserves the auto-width
        // setting of older text annotations.
        ImageRectangle frame = ObjectTransformGeometry.ResizeTextWidth(drag.Frame, drag.Edge, distance / view.Scale, left, right);
        float layoutWidth = frame == drag.Frame ? drag.LayoutWidth : (float)frame.Width;
        SetInlineTextWidth(frame, layoutWidth);
        GestureFeedback?.Invoke(this, $"Text width {frame.Width:0.#} px. Esc cancels resizing.");
    }

    private void RestoreTextWidthBeforeDrag()
    {
        if (textWidthDrag is not { } drag) return;
        textWidthDrag = null;
        SetInlineTextWidth(drag.Frame, drag.LayoutWidth);
    }

    private void SetInlineTextWidth(ImageRectangle frame, float layoutWidth)
    {
        var location = new ImagePoint(frame.X, frame.Y);
        if (textDraft is not { } draft || InlineEditor.Width == frame.Width && draft.LayoutWidth == layoutWidth && draft.Location == location)
            return;
        textDraft = draft with { Location = location, LayoutWidth = layoutWidth };
        InlineEditor.Width = frame.Width;
        TextEditorFrame.Width = frame.Width + 2;
        Canvas.SetLeft(TextEditorFrame, view.ViewportAt(new CanvasPoint(location.X, location.Y)).X - view.Scale);
        PositionTextWidthGrip();
        UpdateTextDraftState();
    }
}
