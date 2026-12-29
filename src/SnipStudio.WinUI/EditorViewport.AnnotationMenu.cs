using Microsoft.UI.Xaml.Input;
using SnipStudio.WinUI.Backend;
using Windows.Foundation;

namespace SnipStudio.WinUI;

public sealed partial class EditorViewport
{
    internal AnnotationSnapshot? AnnotationForMenu(ContextRequestedEventArgs args, out Point position)
    {
        position = default;
        // Leave the editor's native copy/paste menu and in-flight gestures alone.
        if (!view.HasImage || !IsEnabled || IsTextEditing || gestureActive || sourceSelectionPointer.HasValue ||
            tool == PreviewTool.Crop) return null;
        if (args.TryGetPosition(this, out position))
        {
            var pointer = new CanvasPoint(position.X, position.Y);
            return view.Contains(pointer) ? PickObject(pointer) : null;
        }

        // Keyboard context requests target the selected annotation, never the last pointer location.
        if (selectedObject is not { } item) return null;
        var frame = ObjectFrame(item);
        CanvasPoint center = view.ViewportAt(new CanvasPoint(frame.X + frame.Width / 2, frame.Y + frame.Height / 2));
        position = new Point(Math.Clamp(center.X, 0, ActualWidth), Math.Clamp(center.Y, 0, ActualHeight));
        return item;
    }
}
