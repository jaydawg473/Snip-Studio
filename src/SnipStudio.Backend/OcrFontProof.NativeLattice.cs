#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Data grids may display only one axis of rules. A beveled heading
    // supplies column positions even when the body has only horizontal
    // rules. Alternating fills establish the pitch without horizontal rules.
    private static OcrGridRecovery.Grid? NativeLattice(int width, int height, Func<int,int,int> pixel)
    {
        int shadow = pixel(1, 1), light = pixel(2, 2), paper = pixel(3, 3);
        if (shadow == light || light == paper || shadow == paper ||
            (shadow >>> 24) != 255 || (light >>> 24) != 255 || (paper >>> 24) != 255) return null;
        int last = 1, first = 1;
        while (last < width - 2 && pixel(last + 1, 1) == shadow) last++;
        while (first < height - 2 && pixel(1, first + 1) == shadow) first++;
        if (width - last is < 3 or > 16 || first is < 16 or > 64) return null;
        var xs = new List<int> { 1 };
        for (int x = 3; x < last; x++)
        {
            if (pixel(x, first) != shadow) return null;
            if (pixel(x, 4) != shadow || pixel(x + 1, 4) != light) continue;
            for (int y = 4; y < first - 1; y++)
                if (pixel(x, y) != shadow || pixel(x + 1, y) != light) return null;
            xs.Add(x);
        }
        xs.Add(last);
        if (xs.Count is < 4 or > 17 || xs.Zip(xs.Skip(1)).Any(p => p.Second - p.First is < 30 or > 640))
            return null;
        int fill = pixel(5, first + 1);
        bool vertical = pixel(1, first + 1) != fill;
        int next = first + 2;
        while (next < height - 1 && pixel(5, next) == fill) next++;
        if (next >= height - 1) return null;
        bool horizontal = !vertical || pixel(5, next) == pixel(1, first + 1);
        int pitch = next - first - (horizontal ? 0 : 1);
        if (pitch is < 15 or > 56) return null;
        int count = (height - first - 2) / pitch;
        if (count is < 4 or > 39 || (count + 1) * (xs.Count - 1) > 180) return null;
        var ys = Enumerable.Range(0, count + 1).Select(i => first + pitch * i).Prepend(0).ToArray();
        int rule = vertical ? pixel(1, first + 1) : pixel(1, next);
        if ((rule >>> 24) != 255 || rule == fill) return null;
        for (int r = 1; r <= count; r++)
        {
            int top = ys[r] + 1, bottom = ys[r + 1];
            int background = pixel(5, top);
            if ((background >>> 24) != 255 || background == rule ||
                !horizontal && background == pixel(5, top - 1)) return null;
            // Validate every pixel omitted by Grid.Cell, including the
            // inferred edges along the axis with no visible dividers.
            foreach (int x in xs)
            for (int y = top; y < bottom; y++)
                if (pixel(x, y) != (vertical ? rule : background)) return null;
            int boundary = 0;
            for (int x = 1; x <= last; x++)
            {
                bool edge = x == xs[boundary];
                if (pixel(x, bottom) != (horizontal || edge ? rule : background)) return null;
                if (edge) boundary++;
            }
        }
        return new OcrGridRecovery.Grid(xs.ToArray(), ys);
    }
}
