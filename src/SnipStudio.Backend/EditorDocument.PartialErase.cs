using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SnipStudio;

public sealed partial class EditorDocument
{
    internal bool ErasePartsAlongPath(PointF[] points, float radius, bool square)
    {
        RequireImage();
        if (points.Length == 0 || AnnotationCount == 0) return false;
        var rows = BuildEraseRows(points, radius, square, out Rectangle sweep);
        if (rows.Count == 0) return false;

        var remaining = new List<Annotation>(AnnotationCount);
        int available = MaximumStoredEraseAreas;
        long pixelBudget = 64_000_000;
        bool changed = false;
        foreach (Annotation item in Current.Annotations)
        {
            RectangleF bounds = item.Bounds;
            bounds.Inflate(2, 2);
            Rectangle visible = Rectangle.Intersect(Rectangle.FromLTRB((int)Math.Floor(bounds.Left),
                (int)Math.Floor(bounds.Top), (int)Math.Ceiling(bounds.Right), (int)Math.Ceiling(bounds.Bottom)),
                new Rectangle(Point.Empty, ImageSize));
            Annotation result = item;
            if (item is not SourceTextMasksAnnotation && visible.IntersectsWith(sweep))
            {
                var areas = new List<RectangleF>();
                bool survives = false;
                // Rasterize only this annotation, never the screenshot. Tile large
                // objects so even a diagonal across a 4K display uses <= 4 MiB.
                for (int y = visible.Top; y < visible.Bottom; y += 1024)
                for (int x = visible.Left; x < visible.Right; x += 1024)
                {
                    var tile = new Rectangle(x, y, Math.Min(1024, visible.Right - x), Math.Min(1024, visible.Bottom - y));
                    if (survives && !tile.IntersectsWith(sweep)) continue;
                    if ((pixelBudget -= tile.Width * tile.Height) < 0)
                        throw new InvalidOperationException("Too many overlapping annotations. Try a shorter eraser stroke.");
                    InspectEraseTile(item, tile, rows, areas, ref survives);
                }
                if (areas.Count != 0)
                {
                    changed = true;
                    if (!survives) continue;
                    if (areas.Count + item.ErasedAreas.Length > MaximumStoredEraseAreasPerObject)
                        throw EraseLimitReached();
                    areas.InsertRange(0, item.ErasedAreas);
                    result = item.WithErasedAreas(areas.ToArray());
                }
            }
            if ((available -= result.ErasedAreas.Length) < 0) throw EraseLimitReached();
            remaining.Add(result);
        }
        if (!changed) return false;
        Current.Frame.AddReference();
        Commit(new DocumentState(Current.Frame, remaining, ++nextRevision));
        return true;
    }

    // A wider whole eraser can reach visible ink even when its center is in a hole.
    private static bool TouchesRemainingInk(Annotation item, Dictionary<int, List<(int Left, int Right)>> rows,
        Rectangle sweep, ref long pixelBudget)
    {
        RectangleF bounds = item.Bounds;
        bounds.Inflate(2, 2);
        Rectangle visible = Rectangle.Intersect(sweep, Rectangle.FromLTRB((int)Math.Floor(bounds.Left),
            (int)Math.Floor(bounds.Top), (int)Math.Ceiling(bounds.Right), (int)Math.Ceiling(bounds.Bottom)));
        var hits = new List<RectangleF>();
        bool survives = true;
        for (int y = visible.Top; y < visible.Bottom; y += 1024)
        for (int x = visible.Left; x < visible.Right; x += 1024)
        {
            var tile = new Rectangle(x, y, Math.Min(1024, visible.Right - x), Math.Min(1024, visible.Bottom - y));
            if ((pixelBudget -= tile.Width * tile.Height) < 0) throw EraseLimitReached();
            InspectEraseTile(item, tile, rows, hits, ref survives);
            if (hits.Count != 0) return true;
        }
        return false;
    }

    private static InvalidOperationException EraseLimitReached() =>
        new("Too many erased regions. Try a shorter stroke or erase whole annotations.");

    private static void InspectEraseTile(Annotation item, Rectangle tile,
        Dictionary<int, List<(int Left, int Right)>> rows, List<RectangleF> areas, ref bool survives)
    {
        using var bitmap = new Bitmap(tile.Width, tile.Height, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TranslateTransform(-tile.Left, -tile.Top);
            item.DrawVisible(graphics);
        }
        var data = bitmap.LockBits(new Rectangle(Point.Empty, tile.Size), ImageLockMode.ReadOnly, bitmap.PixelFormat);
        try
        {
            int[] pixels = new int[tile.Width];
            for (int y = tile.Top; y < tile.Bottom; y++)
            {
                rows.TryGetValue(y, out var spans);
                if (spans == null && survives) continue;
                Marshal.Copy(data.Scan0 + (y - tile.Top) * data.Stride, pixels, 0, tile.Width);
                int index = 0;
                for (int x = tile.Left; x < tile.Right; x++)
                {
                    if ((pixels[x - tile.Left] >>> 24) == 0) continue;
                    while (spans != null && index < spans.Count && spans[index].Right <= x) index++;
                    if (spans == null || index == spans.Count || spans[index].Left > x)
                    {
                        survives = true;
                        if (spans == null || index == spans.Count) break;
                        continue;
                    }
                    int left = Math.Max(tile.Left, spans[index].Left);
                    int right = Math.Min(tile.Right, spans[index].Right);
                    if (areas.Count != 0 && areas[^1].Bottom == y && areas[^1].Left == left && areas[^1].Right == right)
                        areas[^1] = RectangleF.FromLTRB(left, areas[^1].Top, right, y + 1);
                    else if (areas.Count < MaximumStoredEraseAreasPerObject)
                        areas.Add(new RectangleF(left, y, right - left, 1));
                    else throw EraseLimitReached();
                    x = right - 1;
                }
            }
        }
        finally { bitmap.UnlockBits(data); }
    }

    private Dictionary<int, List<(int Left, int Right)>> BuildEraseRows(PointF[] points, float radius,
        bool square, out Rectangle sweep)
    {
        var rows = new Dictionary<int, List<(int Left, int Right)>>();
        Size size = ImageSize;
        sweep = Rectangle.Empty;
        // At high zoom a tip may be smaller than a source pixel. A circle
        // centered exactly at a pixel corner must still reach a pixel center.
        double r = Math.Max(square ? .5 : .707107, radius);
        int budget = 1_000_000;
        for (int i = points.Length == 1 ? 0 : 1; i < points.Length; i++)
        {
            PointF a = points[Math.Max(0, i - 1)], b = points[i];
            if (a.Y > b.Y) (a, b) = (b, a);
            double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y;
            double length = Math.Sqrt(dx * dx + dy * dy);
            int first = (int)Math.Clamp(Math.Ceiling(a.Y - r - .5), 0, size.Height);
            int end = (int)Math.Clamp(Math.Ceiling(b.Y + r - .5), 0, size.Height);
            if ((budget -= end - first) < 0)
                throw new ArgumentException("This eraser gesture is too long. Use shorter strokes.", nameof(points));
            for (int y = first; y < end; y++)
            {
                double offset = y + .5 - a.Y;
                // Extremes of the swept tip at this pixel center. Clamp the
                // tangent points to the segment to account for the end caps.
                double Edge(int side)
                {
                    double t = dy == 0 ? (side * dx > 0 ? 1 : 0) :
                        Math.Clamp((offset + side * (square ? Math.CopySign(r, dx) : r * dx / length)) / dy, 0, 1);
                    double gap = offset - dy * t;
                    return a.X + dx * t + side * (square ? r : Math.Sqrt(Math.Max(0, r * r - gap * gap)));
                }
                int left = (int)Math.Clamp(Math.Ceiling(Edge(-1) - .5), 0, size.Width);
                int right = (int)Math.Clamp(Math.Ceiling(Edge(1) - .5), 0, size.Width);
                if (right <= left) continue;
                if (!rows.TryGetValue(y, out var spans)) rows.Add(y, spans = new());
                spans.Add((left, right));
                var strip = new Rectangle(left, y, right - left, 1);
                sweep = sweep.IsEmpty ? strip : Rectangle.Union(sweep, strip);
            }
        }
        foreach (var spans in rows.Values)
        {
            spans.Sort();
            int last = 0;
            for (int i = 1; i < spans.Count; i++)
            {
                if (spans[i].Left > spans[last].Right) spans[++last] = spans[i];
                else spans[last] = (spans[last].Left, Math.Max(spans[last].Right, spans[i].Right));
            }
            spans.RemoveRange(last + 1, spans.Count - last - 1);
        }
        return rows;
    }
}
