#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    // Deliberately independent of both readers. The result is a set of places
    // to look, never evidence of a character or permission to erase a pixel.
    internal static Rectangle[] DetectTextRegions(Size size, byte[] gray, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int width = size.Width, height = size.Height;
        if (width < 3 || height < 5 || (long)width * height > 16_777_216 ||
            gray.Length != width * height) return [];

        byte[] ink = FindLocalInk(size, gray, token);
        var pieces = new List<Rectangle>();
        var stack = new int[Math.Min(ink.Length, 32768)];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int start = y * width + x;
                byte polarity = ink[start];
                if (polarity == 0) continue;
                // Flood one connected shape. Cap work on texture and large
                // artwork rather than treating a photograph as thousands of words.
                int left = x, right = x, bottom = y, count = 0, pending = 1;
                stack[0] = start;
                ink[start] = 0;
                while (pending > 0)
                {
                    int index = stack[--pending];
                    int py = index / width, px = index - py * width;
                    if ((++count & 4095) == 0) token.ThrowIfCancellationRequested();
                    left = Math.Min(left, px);
                    right = Math.Max(right, px);
                    bottom = Math.Max(bottom, py);
                    for (int yy = Math.Max(y, py - 1); yy <= Math.Min(height - 1, py + 1); yy++)
                    for (int xx = Math.Max(0, px - 1); xx <= Math.Min(width - 1, px + 1); xx++)
                    {
                        int next = yy * width + xx;
                        if (ink[next] != polarity) continue;
                        if (pending == stack.Length) return [];
                        ink[next] = 0;
                        stack[pending++] = next;
                    }
                }
                var box = Rectangle.FromLTRB(left, y, right + 1, bottom + 1);
                if (count < 2 || box.Height > 72 || box.Width > Math.Max(12, box.Height * 8) ||
                    box.Height > Math.Max(24, box.Width * 12) ||
                    (box.Width > 5 && count > box.Width * box.Height * .94)) continue;
                if (pieces.Count >= 65536) return [];
                pieces.Add(box);
            }
        }
        return GroupTextPieces(pieces, token);
    }

    // Estimate the local paper shade instead of applying one light/dark
    // decision across a whole capture. Ignore blocks without a stable paper
    // color. A tiny trailing tile borrows context from its neighbor.
    private static byte[] FindLocalInk(Size size, byte[] gray, CancellationToken token)
    {
        byte[] ink = new byte[gray.Length];
        Span<int> histogram = stackalloc int[64];
        int width = size.Width;
        for (int top = 0; top < size.Height; top += 16)
        {
            token.ThrowIfCancellationRequested();
            int end = Math.Min(top + 16, size.Height);
            int start = Math.Max(0, end - 16);
            for (int left = 0; left < width; left += 48)
            {
                int right = Math.Min(left + 48, width);
                int from = Math.Max(0, right - 48);
                histogram.Clear();
                for (int y = start; y < end; y++)
                for (int i = y * width + from; i < y * width + right; i++)
                    histogram[gray[i] >> 2]++;
                int peak = 0;
                for (int k = 1; k < histogram.Length; k++)
                    if (histogram[k] > histogram[peak]) peak = k;
                if (histogram[peak] * 3 < (right - from) * (end - start)) continue;
                int paper = peak * 4 + 2;
                for (int y = top; y < end; y++)
                for (int i = y * width + left; i < y * width + right; i++)
                {
                    int delta = gray[i] - paper;
                    if (delta <= -16) ink[i] = 1;
                    if (delta >= 16) ink[i] = 2;
                }
            }
        }
        return ink;
    }

    private sealed class TextRun(Rectangle first)
    {
        internal Rectangle Bounds = first;
        internal Rectangle Anchor = first;
        internal int Glyphs = 1;
    }

    private static Rectangle[] GroupTextPieces(List<Rectangle> pieces, CancellationToken token)
    {
        pieces.Sort((a, b) => a.Left != b.Left ? a.Left.CompareTo(b.Left) : a.Top.CompareTo(b.Top));
        var runs = new List<TextRun>();
        var active = new List<TextRun>();
        int comparisons = 0;
        foreach (var piece in pieces)
        {
            token.ThrowIfCancellationRequested();
            if (piece.Height < 5) continue;
            TextRun? match = null;
            int best = int.MaxValue;
            for (int i = active.Count - 1; i >= 0; i--)
            {
                if (++comparisons > 4_000_000) return [];
                var run = active[i];
                var anchor = run.Anchor;
                int gap = piece.Left - run.Bounds.Right;
                if (gap > Math.Max(8, anchor.Height * 1.25))
                {
                    active.RemoveAt(i);
                    continue;
                }
                int overlap = Math.Min(piece.Bottom, anchor.Bottom) - Math.Max(piece.Top, anchor.Top);
                int small = Math.Min(piece.Height, anchor.Height), large = Math.Max(piece.Height, anchor.Height);
                if (small * 2 < large || overlap < small * .55 || gap < -small / 2) continue;
                int distance = Math.Abs(piece.Top + piece.Bottom - anchor.Top - anchor.Bottom);
                if (distance >= best || distance > large * .9) continue;
                match = run;
                best = distance;
            }
            if (match == null)
            {
                var run = new TextRun(piece);
                active.Add(run);
                runs.Add(run);
                continue;
            }
            match.Glyphs++;
            match.Bounds = Rectangle.Union(match.Bounds, piece);
            if (piece.Height > match.Anchor.Height) match.Anchor = piece;
        }

        // Include dots, commas and dotted stems after locating the line.
        // Punctuation alone must not bridge adjacent rows or columns.
        var rows = new List<Rectangle>();
        var singles = new List<Rectangle>();
        int cursor = 0;
        foreach (var run in runs)
        {
            token.ThrowIfCancellationRequested();
            var bounds = run.Bounds;
            int pad = Math.Clamp(run.Anchor.Height / 3, 3, 10);
            while (cursor < pieces.Count && pieces[cursor].Left < bounds.Left - 20) cursor++;
            var search = Rectangle.Inflate(bounds, pad, pad);
            for (int i = cursor; i < pieces.Count && pieces[i].Left < search.Right; i++)
            {
                if (++comparisons > 5_000_000) return [];
                var piece = pieces[i];
                if (piece.Height < 5 && search.IntersectsWith(piece) && piece.Width <= run.Anchor.Height)
                    bounds = Rectangle.Union(bounds, piece);
            }
            if (run.Glyphs >= 2 && bounds.Width >= run.Anchor.Height * .7)
                rows.Add(bounds);
            else if (bounds.Width >= 2 && bounds.Width <= bounds.Height * .8)
                singles.Add(bounds);
        }
        // Only consider isolated short values when another column provides
        // a text baseline. This excludes standalone icons and vertical rules.
        int groupCount = rows.Count;
        foreach (var box in singles)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < groupCount; i++)
            {
                if (++comparisons > 6_000_000) return [];
                var row = rows[i];
                if (Math.Abs(row.Bottom - box.Bottom) <= 3 && Math.Abs(row.Height - box.Height) <= 4)
                {
                    rows.Add(box);
                    break;
                }
            }
        }
        rows.Sort((a, b) => a.Top != b.Top ? a.Top.CompareTo(b.Top) : a.Left.CompareTo(b.Left));
        // Small differences in cap heights should not reorder columns.
        for (int i = 0; i < rows.Count;)
        {
            int end = i + 1;
            while (end < rows.Count && rows[end].Top - rows[i].Top <= Math.Min(4, rows[i].Height / 2)) end++;
            rows.Sort(i, end - i, Comparer<Rectangle>.Create((a, b) => a.Left.CompareTo(b.Left)));
            i = end;
        }
        return rows.ToArray();
    }
}
