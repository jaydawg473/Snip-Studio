using System;
using System.Drawing;

namespace SnipStudio.WinUI.Backend;

/// <summary>Returns the same clockwise pen outline used for drawing and hit testing.</summary>
public static class PenNib
{
    public static ImagePoint[] Sweep(ImagePoint start, ImagePoint end, float width, PenTip tip)
    {
        if (!float.IsFinite(width) || width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        PointF[] corners = EditorDocument.StrokeAnnotation.NibCorners(width, tip);
        var polygon = new PointF[6];
        EditorDocument.StrokeAnnotation.SweepNib(corners, new PointF((float)start.X, (float)start.Y),
            new PointF((float)end.X, (float)end.Y), polygon);
        if (start == end)
            return [Convert(polygon[0]), Convert(polygon[1]), Convert(polygon[3]), Convert(polygon[4])];
        return Array.ConvertAll(polygon, Convert);
    }

    private static ImagePoint Convert(PointF point) => new(point.X, point.Y);
}
