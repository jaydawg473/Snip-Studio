using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SnipStudio.WinUI.Backend;
using Windows.Foundation;

namespace SnipStudio.WinUI;

public sealed partial class EditorViewport
{
    private CancellationTokenSource? textNoteBackdropCancellation;
    private Canvas? textNoteBackdropLayer;
    private Image? textNoteBackdrop;
    private Image[] textNoteOutside = [];
    private ImageRectangle textNoteBackdropRegion;
    private bool textNoteBackdropPending;
    private bool HasTextNoteBackdrop => textNoteBackdropLayer is { Visibility: Visibility.Visible };

    private void BeginTextNoteBackdrop(AnnotationSnapshot existingNote,
        Func<AnnotationSnapshot, CancellationToken, Task<TextNoteEditBackdrop?>> prepare)
    {
        // Keep the original note visible until its replacement backdrop is ready.
        // Never show the live editor on top of the same flattened note.
        textNoteBackdropPending = true;
        TextEditorFrame.Opacity = 0;
        TextEditorFrame.IsHitTestVisible = false;
        InlineEditor.IsReadOnly = true;
        var lifetime = new CancellationTokenSource();
        textNoteBackdropCancellation = lifetime;
        _ = LoadTextNoteBackdropAsync(existingNote, prepare, lifetime);
    }

    private async Task LoadTextNoteBackdropAsync(AnnotationSnapshot existingNote,
        Func<AnnotationSnapshot, CancellationToken, Task<TextNoteEditBackdrop?>> prepare, CancellationTokenSource lifetime)
    {
        CancellationToken token = lifetime.Token;
        try
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            TextNoteEditBackdrop? backdrop = await prepare(existingNote, token);
            if (backdrop is null || backdrop.Revision != cropImageRevision)
                throw new InvalidOperationException("The text note no longer matches the visible snip.");
            if (!backdrop.Region.IsEmpty)
            {
                var image = await DecodeAnnotationDragLayerAsync(backdrop.PngBytes, token);
                token.ThrowIfCancellationRequested();
                if (backdrop.Revision != cropImageRevision)
                    throw new InvalidOperationException("The text note no longer matches the visible snip.");
                EnsureTextNoteBackdropLayer();
                textNoteBackdrop!.Source = image;
                textNoteBackdropRegion = backdrop.Region;
                textNoteBackdropLayer!.Visibility = Visibility.Visible;
                Picture.Opacity = 0;
            }
            textNoteBackdropPending = false;
            InlineEditor.IsReadOnly = false;
            TextEditorFrame.Opacity = 1;
            TextEditorFrame.IsHitTestVisible = true;
            UpdateScene();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            if (ReferenceEquals(textNoteBackdropCancellation, lifetime))
                GestureFeedback?.Invoke(this, "Could not open the text preview. Press Esc and try again.");
        }
        finally
        {
            if (ReferenceEquals(textNoteBackdropCancellation, lifetime)) textNoteBackdropCancellation = null;
            lifetime.Dispose();
        }
    }

    private void PositionTextNoteBackdrop()
    {
        if (textNoteBackdropLayer is not { Visibility: Visibility.Visible } layer || textNoteBackdrop is not { } image) return;
        CanvasPoint origin = view.DisplayOrigin;
        Canvas.SetLeft(layer, origin.X);
        Canvas.SetTop(layer, origin.Y);
        double width = view.DisplayWidth, height = view.DisplayHeight;
        double left = textNoteBackdropRegion.Left * view.Scale, top = textNoteBackdropRegion.Top * view.Scale;
        double right = Math.Min(width, textNoteBackdropRegion.Right * view.Scale);
        double bottom = Math.Min(height, textNoteBackdropRegion.Bottom * view.Scale);
        Canvas.SetLeft(image, left);
        Canvas.SetTop(image, top);
        image.Width = right - left;
        image.Height = bottom - top;
        // Outside clips reuse the existing image. Excluding the patch from
        // that image also prevents old ink from showing through transparent PNGs.
        ClipOutside(0, new Rect(0, 0, width, top));
        ClipOutside(1, new Rect(0, bottom, width, height - bottom));
        ClipOutside(2, new Rect(0, top, left, bottom - top));
        ClipOutside(3, new Rect(right, top, width - right, bottom - top));

        void ClipOutside(int index, Rect region)
        {
            Image outside = textNoteOutside[index];
            outside.Source = Picture.Source;
            outside.Width = width;
            outside.Height = height;
            ((RectangleGeometry)outside.Clip).Rect = region;
        }
    }

    private void EnsureTextNoteBackdropLayer()
    {
        if (textNoteBackdropLayer is not null) return;
        textNoteBackdropLayer = new Canvas { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        textNoteOutside = new Image[4];
        for (int index = 0; index < textNoteOutside.Length; index++)
        {
            var outside = new Image { Stretch = Stretch.Fill, Clip = new RectangleGeometry() };
            textNoteOutside[index] = outside;
            textNoteBackdropLayer.Children.Add(outside);
        }
        textNoteBackdrop = new Image { Stretch = Stretch.Fill };
        textNoteBackdropLayer.Children.Add(textNoteBackdrop);
        Scene.Children.Insert(Scene.Children.IndexOf(ImageFrame) + 1, textNoteBackdropLayer);
    }

    private void ClearTextNoteBackdrop()
    {
        CancellationTokenSource? pending = textNoteBackdropCancellation;
        textNoteBackdropCancellation = null;
        pending?.Cancel();
        if (textNoteBackdropLayer is not null)
        {
            textNoteBackdropLayer.Visibility = Visibility.Collapsed;
            textNoteBackdrop!.Source = null;
            foreach (Image outside in textNoteOutside) outside.Source = null;
            if (!HasAnnotationDragPreview) Picture.Opacity = 1;
        }
        if (!textNoteBackdropPending) return;
        textNoteBackdropPending = false;
        InlineEditor.IsReadOnly = false;
        TextEditorFrame.Opacity = 1;
        TextEditorFrame.IsHitTestVisible = true;
    }
}
