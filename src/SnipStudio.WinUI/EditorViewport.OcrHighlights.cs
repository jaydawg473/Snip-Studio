using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SnipStudio.WinUI.Backend;
using Windows.Foundation;

namespace SnipStudio.WinUI;

public sealed partial class EditorViewport
{
    private OcrSnapshot? highlightedRecognition;

    internal void SetRecognizedTextHighlights(OcrSnapshot? recognition)
    {
        if (!view.HasImage) recognition = null;
        if (ReferenceEquals(highlightedRecognition, recognition)) return;
        highlightedRecognition = recognition;
        RecognizedTextSpotlight.Data = recognition is { Lines.Count: > 0 }
            ? CreateRecognizedTextSpotlight(recognition, view.ImageWidth, view.ImageHeight)
            : null;
        OcrDoubtTint.Data = null;
        if (recognition is { UncertainCharacters.Count: > 0 } or { PossibleMissingText.Count: > 0 })
        {
            var tint = new GeometryGroup { FillRule = FillRule.Nonzero };
            foreach (var box in recognition.UncertainCharacters.Select(mark => mark.Bounds)
                .Concat(recognition.PossibleMissingText))
            {
                double right = Math.Min(view.ImageWidth, box.X + box.Width);
                double bottom = Math.Min(view.ImageHeight, box.Y + box.Height);
                if (right > box.X && bottom > box.Y)
                    tint.Children.Add(new RectangleGeometry { Rect = new Rect(box.X, box.Y, right - box.X, bottom - box.Y) });
            }
            OcrDoubtTint.Data = tint;
        }
        PositionRecognizedTextHighlights();
    }

    private void PositionRecognizedTextHighlights()
    {
        bool visible = tool == PreviewTool.OcrSelect && Picture.Source is not null &&
            (RecognizedTextSpotlight.Data is not null || OcrDoubtTint.Data is not null);
        RecognizedTextSpotlight.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        OcrDoubtTint.Visibility = visible && OcrDoubtTint.Data != null ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;

        CanvasPoint origin = view.DisplayOrigin;
        Canvas.SetLeft(RecognizedTextSpotlight, origin.X);
        Canvas.SetTop(RecognizedTextSpotlight, origin.Y);
        RecognizedTextSpotlightScale.ScaleX = RecognizedTextSpotlightScale.ScaleY = view.Scale;
        Canvas.SetLeft(OcrDoubtTint, origin.X);
        Canvas.SetTop(OcrDoubtTint, origin.Y);
        OcrDoubtScale.ScaleX = OcrDoubtScale.ScaleY = view.Scale;
    }

    private static GeometryGroup? CreateRecognizedTextSpotlight(OcrSnapshot recognition, int width, int height)
    {
        List<OcrBounds> revealAreas = RecognizedTextSpotlightLayout.CreateAreas(recognition.Lines, width, height,
            recognition.ProtectedGraphics);
        if (revealAreas.Count == 0) return null;

        // The image rectangle is the scrim. Consecutive strips of the reveal-area
        // union cut it out without dimming any overlapping OCR bounds twice.
        var geometry = new GeometryGroup { FillRule = FillRule.EvenOdd };
        geometry.Children.Add(new RectangleGeometry { Rect = new Rect(0, 0, width, height) });
        revealAreas.Sort((first, second) => first.X.CompareTo(second.X));
        var edges = new List<(double Y, int Area, bool Enter)>(revealAreas.Count * 2);
        for (int index = 0; index < revealAreas.Count; index++)
        {
            OcrBounds area = revealAreas[index];
            edges.Add((area.Y, index, true));
            edges.Add((area.Y + area.Height, index, false));
        }

        edges.Sort((first, second) => first.Y.CompareTo(second.Y));
        var active = new SortedSet<int>();
        double previousY = edges[0].Y;
        foreach (var edge in edges)
        {
            if (edge.Y > previousY)
            {
                double left = -1, right = -1;
                foreach (int index in active)
                {
                    OcrBounds area = revealAreas[index];
                    if (area.X > right)
                    {
                        if (right > left) AddStrip(left, right, previousY, edge.Y);
                        left = area.X;
                    }
                    right = Math.Max(right, area.X + area.Width);
                }
                if (right > left) AddStrip(left, right, previousY, edge.Y);
                previousY = edge.Y;
            }

            if (edge.Enter) active.Add(edge.Area);
            else active.Remove(edge.Area);
        }

        return geometry;

        void AddStrip(double left, double right, double top, double bottom) =>
            geometry.Children.Add(new RectangleGeometry { Rect = new Rect(left, top, right - left, bottom - top) });
    }
}
