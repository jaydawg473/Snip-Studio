using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SnipStudio
{
    internal enum ScrollingAppendStatus { Accepted, Unchanged, NoReliableOverlap, Limit }

    internal sealed class ScrollingAppendResult
    {
        internal ScrollingAppendStatus Status { get; private set; }
        internal int AddedHeight { get; private set; }
        internal int Offset { get; private set; }
        internal double Confidence { get; private set; }
        internal string Message { get; private set; }

        internal ScrollingAppendResult(ScrollingAppendStatus status, int addedHeight, int offset, double confidence, string message)
        {
            Status = status; AddedHeight = addedHeight; Offset = offset;
            Confidence = confidence; Message = message;
        }
    }

    // Pure image processing: this class neither captures a screen nor scrolls a window.
    // Inputs remain caller-owned. Only a uniquely supported downward translation is
    // accepted. Repeating rows, blank overlaps, reflow, horizontal motion, large fixed
    // overlays and substantial animation deliberately stop rather than guess.
    internal sealed class ScrollingStitchSession : IDisposable
    {
        internal const long MaximumPixels = 64L * 1000 * 1000;
        internal const int MaximumWidth = 16384;
        internal const int MaximumHeight = 30000;
        internal const int MaximumFrames = 100;
        private const int MaximumSampleColumns = 128;
        private static readonly ScrollingAppendResult MemoryLimitResult = new ScrollingAppendResult(
            ScrollingAppendStatus.Limit, 0, 0, 0,
            "There is not enough image memory to add another section. The accepted image has been kept.");
        private List<Strip> strips = new List<Strip>();
        private SampleFrame previous;
        private bool disposed;

        internal int Width { get; private set; }
        internal int Height { get; private set; }
        internal int FrameCount { get; private set; }
        // The last uniquely aligned moving body excludes fixed toolbars and
        // composers. The scroll driver uses this conservative height for its
        // next step instead of treating all captured chrome as scrolling space.
        internal int ScrollableHeight { get; private set; }
        internal Rectangle LatestStrip { get; private set; }
        internal int PredictedOffset { get; set; }

        internal ScrollingStitchSession(Bitmap firstFrame)
        {
            if (firstFrame == null) throw new ArgumentNullException("firstFrame");
            ValidateInitialSize(firstFrame.Width, firstFrame.Height);
            Bitmap owned = Normalize(firstFrame);
            try
            {
                previous = SampleFrame.Read(owned);
                strips.Add(new Strip(owned, owned.Height));
                Width = owned.Width; Height = owned.Height; FrameCount = 1;
                ScrollableHeight = owned.Height;
            }
            catch { owned.Dispose(); throw; }
        }

        // Only sampled rows survive a reference read. No out-of-selection
        // image is held by the session or added to the exported strips.
        internal sealed class Reference
        {
            private readonly SampleFrame sample;
            private readonly int selectionTop;

            internal Reference(Bitmap pane, int top)
            {
                sample = SampleFrame.Read(pane);
                selectionTop = top;
            }

            internal bool Restored(Reference current)
            {
                return current != null && current.selectionTop == selectionTop &&
                    current.sample.Height == sample.Height && current.sample.Columns == sample.Columns &&
                    IsUnchanged(sample, current.sample);
            }

            internal bool MatchesVisibleTail(Bitmap pane)
            {
                if (pane.Height != sample.Height - selectionTop) return false;
                SampleFrame current = SampleFrame.Read(pane);
                if (current.Columns != sample.Columns) return false;
                int start = selectionTop * sample.Columns * 3;
                for (int i = 0; i < current.Pixels.Length; i++)
                    if (current.Pixels[i] != sample.Pixels[start + i]) return false;
                return true;
            }

            internal static int Displacement(Reference before, Reference after, int predicted)
            {
                if (before == null || after == null || before.selectionTop != after.selectionTop) return 0;
                SampleFrame a = before.sample, b = after.sample;
                if (a.Height != b.Height || a.Columns != b.Columns || IsUnchanged(a, b)) return 0;
                // Try the entire pane first. Long stretches of white can look
                // like a stationary header to the fixed-edge detector.
                Match match = FindMatch(a, b, 0, 0, false, MeasureDisplacement(a, b, 0, 0, predicted));
                if (match == null)
                {
                    int top = StableEdge(a, b, true), bottom = StableEdge(a, b, false);
                    if (top == 0 && bottom == 0) return 0;
                    match = FindMatch(a, b, top, bottom, false, MeasureDisplacement(a, b, top, bottom, predicted));
                }
                return match != null && match.Confidence >= .95 ? match.Offset : 0;
            }
        }

        internal ScrollingAppendResult Append(Bitmap nextFrame, int verifiedOffset = 0)
        {
            return AppendCore(nextFrame, verifiedOffset, 0, 0);
        }

        internal ScrollingAppendResult AppendTextOverlap(Bitmap lastFrame, Bitmap nextFrame, ScrollingAppendResult failure,
            int expectedOffset = 0)
        {
            if (lastFrame.Size != nextFrame.Size || lastFrame.Height > 4096 ||
                (long)lastFrame.Width * lastFrame.Height > 16000000) return failure;
            int offset, top, bottom;
            bool redrawn = false;
            bool sparse = failure.Status == ScrollingAppendStatus.Unchanged;
            if (!TryTextOverlap(lastFrame, nextFrame, lastFrame.Height, out offset, out top, out bottom, sparse))
            {
                // A sampled "unchanged" view may simply contain a blinking
                // caret. Do not use any redraw or floating-control allowance
                // unless the ordinary motion detector also saw a change.
                if (sparse) return failure;
                var next = SampleFrame.Read(nextFrame);
                if (!TryAboveFooter(lastFrame, nextFrame, next, out offset, out top, out bottom))
                {
                    if (!TryRedrawnOverlap(lastFrame, nextFrame, next, out offset, out top, out bottom)) return failure;
                    redrawn = true;
                }
            }
            if (expectedOffset != 0 && offset != expectedOffset) return failure;
            return AppendCore(nextFrame, offset, top, bottom, redrawn);
        }

        private bool TryAboveFooter(Bitmap first, Bitmap second, SampleFrame next,
            out int offset, out int top, out int bottom)
        {
            offset = top = bottom = 0;
            int stationary = StableEdge(previous, next, false);
            int guard = FooterGuard(previous, next, stationary);
            if (guard <= stationary) return false;
            int height = first.Height;
            if (!TryTextOverlap(first, second, height - guard, out offset, out top, out bottom))
            {
                // A lone line just above the button can fall inside the
                // margin. Recover it only if all exposed rows agree.
                int narrow = stationary + Math.Max(1, height / 20);
                if (narrow >= guard ||
                    !TryTextOverlap(first, second, height - narrow, out offset, out top, out bottom)) return false;
                guard = narrow;
            }
            bottom += guard;
            return offset <= MaximumOffset(height, height - top - bottom);
        }

        private ScrollingAppendResult AppendCore(Bitmap nextFrame, int verifiedOffset, int verifiedTop,
            int verifiedBottom, bool redrawn = false)
        {
            ThrowIfDisposed();
            if (nextFrame == null) throw new ArgumentNullException("nextFrame");
            if (nextFrame.Width != Width || nextFrame.Height != previous.Height)
                return Result(ScrollingAppendStatus.NoReliableOverlap, 0, 0, 0, "The captured area changed size. The accepted image has been kept.");
            if (FrameCount >= MaximumFrames)
                return Result(ScrollingAppendStatus.Limit, 0, 0, 0, "The 100-frame capture limit has been reached.");

            Bitmap normalized = null;
            Bitmap addition = null;
            Bitmap retainedTail = null;
            try
            {
                // Native captures are already opaque RGB. Sample those in
                // place and copy only the strip we commit, never the entire
                // viewport on a retry, stall or rejected join.
                if (nextFrame.PixelFormat != PixelFormat.Format32bppRgb)
                    normalized = Normalize(nextFrame);
                Bitmap source = normalized ?? nextFrame;
                SampleFrame next = SampleFrame.Read(source);
                if (verifiedOffset == 0 && IsUnchanged(previous, next))
                    return Result(ScrollingAppendStatus.Unchanged, 0, 0, 1, "No further movement was detected.");

                int top = verifiedTop, bottom = verifiedBottom;
                Match best;
                if (verifiedOffset > 0 && verifiedOffset <= MaximumOffset(next.Height, next.Height - top - bottom))
                    best = new Match(verifiedOffset, 0) { Confidence = redrawn ? .85 : 1 };
                else
                {
                    top = StableEdge(previous, next, true);
                    bottom = StableEdge(previous, next, false);
                    best = null;
                    int guard = FooterGuard(previous, next, bottom);
                    if (guard > bottom)
                    {
                        // A floating button immediately above a composer hides
                        // different glyphs in each view. Verify translation on
                        // the unobstructed body, then replace the covered rows
                        // from the new frame. No pixels are scaled or skipped.
                        var candidate = FindMatch(previous, next, top, guard, false,
                            MeasureDisplacement(previous, next, top, guard, PredictedOffset));
                        if (candidate != null && candidate.Confidence >= .90)
                        {
                            best = candidate;
                            bottom = guard;
                        }
                    }
                    if (best == null)
                    {
                        Match measured = MeasureDisplacement(previous, next, top, bottom, PredictedOffset);
                        best = FindMatch(previous, next, top, bottom, false, measured);
                        if (best == null && measured == null) best = FindMatch(previous, next, top, bottom, true, null);
                    }
                }
                if (best == null || LostLineBelowJoin(previous, next, bottom, best.Offset))
                    return Result(ScrollingAppendStatus.NoReliableOverlap, 0, 0, 0, "A unique overlap could not be confirmed. The accepted image has been kept.");

                long proposedHeight = (long)Height + best.Offset;
                if (proposedHeight > MaximumHeight || proposedHeight * Width > MaximumPixels)
                    return Result(ScrollingAppendStatus.Limit, 0, best.Offset, best.Confidence, "The image size limit has been reached (30,000 pixels high or 64 million pixels).");

                // Replace the previous fixed footer and append the newly revealed body.
                // A conservative overestimate of a blank edge merely moves the seam
                // into the already verified overlap; it does not discard body pixels.
                int start = next.Height - bottom - best.Offset;
                // Move the seam above rounded window corners only when the
                // same rows are unobstructed inside the following frame.
                int repair = CornerOverlap(strips[strips.Count - 1].Image, source, start, bottom, best.Offset);
                addition = normalized == null ? Normalize(source, start - repair) :
                    normalized.Clone(new Rectangle(0, start - repair, Width, bottom + best.Offset + repair), PixelFormat.Format32bppArgb);
                List<Strip> replacement = new List<Strip>(strips.Count + 1);
                int remaining = Height - bottom - repair;
                int retainedWholeStrips = 0;
                foreach (Strip strip in strips)
                {
                    if (remaining == 0) break;
                    if (remaining >= strip.Height)
                    {
                        replacement.Add(strip);
                        retainedWholeStrips++;
                        remaining -= strip.Height;
                    }
                    else
                    {
                        // Physically crop the tail; retaining a large bitmap behind
                        // a short logical strip would defeat the pixel memory cap.
                        retainedTail = strip.Image.Clone(new Rectangle(0, 0, Width, remaining), PixelFormat.Format32bppArgb);
                        replacement.Add(new Strip(retainedTail, remaining));
                        remaining = 0;
                    }
                }
                replacement.Add(new Strip(addition, addition.Height));
                ScrollingAppendResult accepted = Result(ScrollingAppendStatus.Accepted, best.Offset, best.Offset, best.Confidence, "The next section was added.");

                // Everything that can allocate has finished. Commit atomically from
                // the caller's perspective, leaving accepted pixels intact on failure.
                List<Strip> oldStrips = strips;
                strips = replacement;
                addition = null;
                retainedTail = null;
                previous = next;
                Height = (int)proposedHeight;
                FrameCount++;
                ScrollableHeight = next.Height - top - bottom;
                LatestStrip = new Rectangle(0, start, Width, best.Offset);
                for (int i = retainedWholeStrips; i < oldStrips.Count; i++) oldStrips[i].Image.Dispose();
                return accepted;
            }
            catch (OutOfMemoryException)
            {
                return MemoryLimitResult;
            }
            finally
            {
                if (addition != null) addition.Dispose();
                if (retainedTail != null) retainedTail.Dispose();
                if (normalized != null) normalized.Dispose();
            }
        }

        // The returned bitmap is independent of this session and belongs to the caller.
        // Retained strips use at most MaximumPixels * 4 bytes, plus one sampled frame;
        // rendering a result temporarily needs another output-sized bitmap.
        internal Bitmap BuildImage()
        {
            ThrowIfDisposed();
            Bitmap result = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
            try
            {
                using (Graphics graphics = Graphics.FromImage(result))
                {
                    graphics.CompositingMode = CompositingMode.SourceCopy;
                    int y = 0;
                    foreach (Strip strip in strips)
                    {
                        graphics.DrawImage(strip.Image, new Rectangle(0, y, Width, strip.Height),
                            new Rectangle(0, 0, Width, strip.Height), GraphicsUnit.Pixel);
                        y += strip.Height;
                    }
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        internal int[] GetJoinRows()
        {
            ThrowIfDisposed();
            int[] joins = new int[strips.Count - 1];
            int row = 0;
            for (int index = 0; index < joins.Length; index++)
            {
                row += strips[index].Height;
                joins[index] = row;
            }
            return joins;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            foreach (Strip strip in strips) strip.Image.Dispose();
            strips.Clear(); previous = null;
        }

        private static void ValidateInitialSize(int width, int height)
        {
            if (width < 32 || height < 64)
                throw new ArgumentException("Choose a scrolling area at least 32 pixels wide and 64 pixels high.");
            if (width > MaximumWidth || height > MaximumHeight || (long)width * height > MaximumPixels)
                throw new ArgumentException("The selected image exceeds the scrolling capture size limit.");
        }

        private static Bitmap Normalize(Bitmap source, int start = 0)
        {
            Bitmap result = new Bitmap(source.Width, source.Height - start, PixelFormat.Format32bppArgb);
            try
            {
                using (Graphics graphics = Graphics.FromImage(result))
                {
                    graphics.CompositingMode = CompositingMode.SourceCopy;
                    graphics.DrawImageUnscaled(source, 0, -start);
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        private static int CornerOverlap(Bitmap tail, Bitmap next, int start, int bottom, int offset)
        {
            const int margin = 12;
            if (bottom != 0 || offset < margin || start <= margin || tail.Height <= margin || tail.Width < 4 * margin)
                return 0;
            // Require a change at both bottom tips. All other pixels in the
            // band, outside the two corner triangles, must be identical.
            int right = tail.Width - 1;
            if (tail.GetPixel(0, tail.Height - 1) == next.GetPixel(0, start - 1) ||
                tail.GetPixel(right, tail.Height - 1) == next.GetPixel(right, start - 1)) return 0;
            for (int row = 1; row <= margin; row++)
            {
                int inset = margin - row;
                for (int x = inset; x <= right - inset; x++)
                    if (tail.GetPixel(x, tail.Height - row) != next.GetPixel(x, start - row)) return 0;
            }
            return margin;
        }

        private static bool IsUnchanged(SampleFrame a, SampleFrame b)
        {
            long total = 0;
            int changed = 0;
            for (int i = 0; i < a.Pixels.Length; i += 3)
            {
                int error = Math.Abs(a.Pixels[i] - b.Pixels[i]) + Math.Abs(a.Pixels[i + 1] - b.Pixels[i + 1]) + Math.Abs(a.Pixels[i + 2] - b.Pixels[i + 2]);
                total += error;
                if (error > 18) changed++;
            }
            return total <= a.Pixels.Length * 0.15 && changed <= a.Height * a.Columns * 0.002;
        }

        private static int FooterGuard(SampleFrame a, SampleFrame b, int stationary)
        {
            // Matching white space alone cannot establish a pinned control.
            // This margin moves the join only. Never crop output based on
            // stationary ink, which can also appear in repeating table rows.
            int first = a.Height, rows = 0;
            for (int y = a.Height - stationary; y < a.Height; y++)
            {
                if (a.Energy[y] < .6 || b.Energy[y] < .6) continue;
                first = Math.Min(first, y);
                if (++rows >= 5)
                    return Math.Min(a.Height * 45 / 100, Math.Max(a.Height / 4, a.Height - first + a.Height / 9));
            }
            return 0;
        }

        // The seam can be above a floating button. Do not replace a line
        // below it if the ink neither moved with the document nor stayed
        // pinned on screen. Ignore narrow transients such as the arrow.
        private static bool LostLineBelowJoin(SampleFrame a, SampleFrame b, int bottom, int shift)
        {
            if (bottom == 0) return false;
            int stride = a.Columns * 3, missing = 0, last = -4;
            for (int y = a.Height - bottom; y < a.Height; y++)
            {
                int start = a.Columns, end = 0, count = 0;
                for (int x = 1; x < a.Columns; x++)
                {
                    int p = y * stride + x * 3;
                    int value = Brightness(a.Pixels, p);
                    if (Math.Abs(value - Brightness(a.Pixels, p - 3)) < 4 * 48 ||
                        Math.Abs(value - Brightness(b.Pixels, p)) < 4 * 36) continue;
                    int moved = p - shift * stride;
                    if (Math.Abs(value - Brightness(b.Pixels, moved)) < 4 * 72) continue;
                    start = Math.Min(start, x);
                    end = x;
                    count++;
                }
                if (count < 5 || end - start < a.Columns / 7) continue;
                if (y - last > 3) missing = 0;
                if (++missing >= 4) return true;
                last = y;
            }
            return false;
        }

        private static int Brightness(byte[] pixels, int p)
        {
            return pixels[p] + 2 * pixels[p + 1] + pixels[p + 2];
        }

        private static int StableEdge(SampleFrame a, SampleFrame b, bool fromTop)
        {
            // A chat composer can occupy more than a quarter of the viewport.
            // Trim only rows that stayed visually fixed; FindMatch still
            // requires a substantial feature-rich moving body and unique fit.
            int limit = a.Height * 45 / 100;
            int length = 0;
            for (int i = 0; i < limit; i++)
            {
                int row = fromTop ? i : a.Height - 1 - i;
                int changed;
                double error = RowError(a, row, b, row, 1, out changed);
                // A few changed pixels (for example a caret) must not make a
                // static toolbar repeat in the middle of the resulting image.
                if (error > 0.8 || changed > Math.Max(1, a.Columns / 50)) break;
                length++;
            }
            return length;
        }

        // A browser can paint the same glyphs on a different fraction of a
        // scanline after scrolling. Find landmarks independently in the moving
        // interior, away from the top fade and floating controls. The margins
        // only determine where to join. Keep the first top and the final tail.
        private bool TryRedrawnOverlap(Bitmap first, Bitmap second, SampleFrame next,
            out int offset, out int top, out int bottom)
        {
            int height = first.Height;
            offset = 0;
            top = Math.Max(Math.Min(48, height / 16), StableEdge(previous, next, true));
            bottom = Math.Max(height / 4, StableEdge(previous, next, false));
            int body = height - top - bottom;
            if (height < 160 || previous.Columns < 48) return false;
            var a = new EdgeProfile(previous);
            var b = new EdgeProfile(next);
            int winner = body < 96 ? 0 : MovingBands(a, b, height, top, bottom);
            if (winner == 0)
            {
                // In a sparse chat the only common line may be near the
                // bottom. Search beyond the normal control margin and check
                // the entire newly exposed overlap, including blank rows.
                bottom = Math.Max(1, StableEdge(previous, next, false));
                top = Math.Max(1, StableEdge(previous, next, true));
                winner = SingleMovingLine(a, b, height, top, bottom);
            }
            if (winner <= 0 || !RedrawnRowsAgree(first, second, top, bottom, winner)) return false;
            offset = winner;
            return true;
        }

        private static int MovingBands(EdgeProfile a, EdgeProfile b, int height, int top, int bottom)
        {
            int body = height - top - bottom;
            int maximum = Math.Min(MaximumOffset(height, body), body - 64);
            int[] votes = new int[maximum + 1], firstRow = new int[maximum + 1], lastRow = new int[maximum + 1];
            int step = Math.Max(8, (body + 47) / 48);
            int winner = 0;
            // Pick one textured patch per band. Search every possible shift,
            // including zero. Identical lines at two positions cannot vote.
            for (int start = top + 3; start < height - bottom - 3; start += step)
            {
                int row = start;
                for (int y = start + 1; y < Math.Min(start + step, height - bottom - 3); y++)
                    if (b.Power[y] > b.Power[row]) row = y;
                if (b.Power[row] < 12000) continue;
                int limit = Math.Min(maximum, height - bottom - 4 - row);
                int shift = a.UniqueShift(b, row, limit);
                if (shift <= 0) continue;
                if (++votes[shift] == 1) firstRow[shift] = row;
                lastRow[shift] = row;
                if (votes[shift] > votes[winner]) winner = shift;
            }
            if (votes[winner] < 3 || lastRow[winner] - firstRow[winner] < Math.Min(80, body / 6)) return 0;
            for (int shift = 1; shift <= maximum; shift++)
                if (Math.Abs(shift - winner) > 1 && votes[shift] >= 2 && votes[shift] * 3 >= votes[winner])
                    return 0;
            return winner;
        }

        private static int SingleMovingLine(EdgeProfile a, EdgeProfile b, int height, int top, int bottom)
        {
            int maximum = MaximumOffset(height, height - top - bottom);
            if (maximum < 1) return 0;
            int examined = 0, winner = 0, votes = 0;
            for (int row = Math.Max(3, top); row < height - bottom; row++)
            {
                if (b.Power[row] < 12000) continue;
                if (++examined > 96) return 0;
                // Require a one-to-one match across BOTH entire views. Near
                // the bottom, even a periodic list has a last occurrence with
                // no other match below it. Check above and below in each view.
                int shift = a.UniqueShift(b, row, height - row - 4, 3 - row);
                if (shift <= 0 || shift > maximum || row + shift >= height - bottom) continue;
                int prior = row + shift;
                if (b.UniqueShift(a, prior, height - prior - 4, 3 - prior) != -shift) continue;
                if (winner != 0 && winner != shift) return 0;
                winner = shift;
                votes++;
            }
            return votes >= 6 ? winner : 0;
        }

        // Keep signed horizontal edges instead of hashes of thresholded
        // pixels. A short vertical filter dampens changes in glyph shading.
        // Never filter or resample the pixels that go into the output.
        private sealed class EdgeProfile
        {
            private readonly int columns;
            private readonly float[] edges;
            internal readonly double[] Power;

            internal EdgeProfile(SampleFrame frame)
            {
                columns = frame.Columns;
                edges = new float[columns * frame.Height];
                Power = new double[frame.Height];
                int stride = columns * 3;
                double[] energy = new double[frame.Height];
                for (int y = 1; y < frame.Height - 1; y++)
                {
                    int last = 0;
                    for (int x = 0; x < columns; x++)
                    {
                        int p = y * stride + 3 * x;
                        int value = Brightness(frame.Pixels, p - stride) + 2 * Brightness(frame.Pixels, p) + Brightness(frame.Pixels, p + stride);
                        float edge = x == 0 ? 0 : (value - last) / 16f;
                        edges[y * columns + x] = edge;
                        energy[y] += edge * edge;
                        last = value;
                    }
                }
                for (int y = 3; y < frame.Height - 3; y++)
                    for (int r = y - 2; r <= y + 2; r++) Power[y] += energy[r];
            }

            internal int UniqueShift(EdgeProfile other, int row, int limit, int minimum = 0)
            {
                int best = 0;
                double peak = 0, second = 0;
                int start = (row - 2) * columns;
                for (int shift = minimum; shift <= limit; shift++)
                {
                    double power = Power[row + shift], target = other.Power[row];
                    if (power < target / 3 || power > target * 3) continue;
                    double dot = 0;
                    int index = start + shift * columns;
                    for (int i = 0; i < 5 * columns; i++) dot += edges[index + i] * other.edges[start + i];
                    double similarity = 2 * dot / (power + target);
                    if (similarity > peak)
                    {
                        second = peak;
                        peak = similarity;
                        best = shift;
                    }
                    else if (similarity > second) second = similarity;
                }
                return peak >= .91 && peak - second >= .025 ? best : 0;
            }
        }

        // The patch votes only propose a displacement. Check the entire
        // overlapping body at native resolution. Allow changes in edge
        // shading between adjacent scanlines, not inserted or displaced text.
        private static bool RedrawnRowsAgree(Bitmap first, Bitmap second, int top, int bottom, int shift)
        {
            int width = first.Width - Math.Min(3, first.Width / 300);
            int rows = first.Height - bottom - top - shift;
            Rectangle area = new Rectangle(0, top - 1, width, rows + 2);
            BitmapData a = null, b = null;
            try
            {
                b = second.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                area.Y += shift;
                a = first.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                int[][] oldRows = { new int[width], new int[width], new int[width] };
                int[][] newRows = { new int[width], new int[width], new int[width] };
                int different = 0;
                for (int y = 0; y < rows + 2; y++)
                {
                    Marshal.Copy(IntPtr.Add(a.Scan0, y * a.Stride), oldRows[y % 3], 0, width);
                    Marshal.Copy(IntPtr.Add(b.Scan0, y * b.Stride), newRows[y % 3], 0, width);
                    if (y < 2) continue;
                    int middle = (y - 1) % 3, above = (y - 2) % 3, below = y % 3;
                    int changed = 0;
                    for (int x = 0; x < width; x++)
                    {
                        int p = oldRows[middle][x], q = newRows[middle][x];
                        if (p == q) continue;
                        for (int channel = 0; channel < 24; channel += 8)
                        {
                            int left = (p >> channel) & 255, right = (q >> channel) & 255;
                            if (Math.Abs(left - right) <= 16) continue;
                            if (BetweenRows(left, right, oldRows[above][x], oldRows[below][x], channel) ||
                                BetweenRows(right, left, newRows[above][x], newRows[below][x], channel)) continue;
                            if (++changed > Math.Max(2, width / 100) || ++different > width * rows / 1000) return false;
                            break;
                        }
                    }
                }
                return true;
            }
            finally
            {
                if (a != null) first.UnlockBits(a);
                if (b != null) second.UnlockBits(b);
            }
        }

        private static bool BetweenRows(int center, int value, int above, int below, int channel)
        {
            int a = (above >> channel) & 255, b = (below >> channel) & 255;
            return value > center ? 2 * value <= center + Math.Max(a, b) + 24 :
                2 * value >= center + Math.Min(a, b) - 24;
        }

        // A single text line may be shorter than the normal matcher's required
        // feature span. Look for its ink at native resolution before backing up.
        // The thresholded rows only propose motion. Check actual RGB values
        // across the entire overlap before using the proposed displacement.
        private static bool TryTextOverlap(Bitmap first, Bitmap second, int height, out int offset, out int top, out int bottom,
            bool exact = false)
        {
            offset = top = bottom = 0;
            Rectangle bounds = new Rectangle(0, 0, first.Width, height);
            BitmapData a = null, b = null;
            try
            {
                a = first.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                b = second.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                // Leave the narrow right-hand scroll thumb out of alignment.
                int width = exact ? first.Width : first.Width - Math.Min(3, first.Width / 300);
                int[] left = new int[width], right = new int[width];
                var oldRows = UniqueInkRows(a, left);
                var newRows = UniqueInkRows(b, right);
                int firstAnchor = height, lastAnchor = -1, anchors = 0;
                foreach (var row in newRows)
                {
                    int prior;
                    if (row.Value < 0 || !oldRows.TryGetValue(row.Key, out prior) || prior < 0 || prior == row.Value) continue;
                    int movement = prior - row.Value;
                    if (movement <= 0 || (offset != 0 && movement != offset)) return false;
                    offset = movement;
                    firstAnchor = Math.Min(firstAnchor, row.Value);
                    lastAnchor = Math.Max(lastAnchor, row.Value);
                    anchors++;
                }
                if (anchors < 6 || offset > MaximumOffset(height, height)) return false;
                int length = height - offset;
                for (int y = 0; y < length; y++)
                {
                    if (RowsAgree(a, y + offset, b, y, left, right,
                        anchors >= 32 && lastAnchor - firstAnchor >= 64, exact)) continue;
                    if (y < firstAnchor) top = y + 1;
                    else if (y > lastAnchor) { bottom = length - y; break; }
                    else return false;
                }
                // An unmatched end is only a header or footer if every excluded
                // row actually remained stationary. Never infer it from padding.
                if (top > height * 45 / 100 || bottom > height * 45 / 100 ||
                    offset > MaximumOffset(height, height - top - bottom)) return false;
                for (int y = 0; y < top; y++)
                    if (!RowsAgree(a, y, b, y, left, right, false, exact)) return false;
                for (int y = height - bottom; y < height; y++)
                    if (!RowsAgree(a, y, b, y, left, right, false, exact)) return false;
                return true;
            }
            finally
            {
                if (b != null) second.UnlockBits(b);
                if (a != null) first.UnlockBits(a);
            }
        }

        private static Dictionary<ulong, int> UniqueInkRows(BitmapData image, int[] row)
        {
            var positions = new Dictionary<ulong, int>();
            for (int y = 0; y < image.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(image.Scan0, y * image.Stride), row, 0, row.Length);
                ulong signature = 17;
                int transitions = 0;
                bool dark = false;
                for (int x = 0; x < row.Length; x++)
                {
                    int rgb = row[x];
                    bool ink = ((rgb >> 16) & 255) + 2 * ((rgb >> 8) & 255) + (rgb & 255) < 4 * 150;
                    if (ink == dark) continue;
                    dark = ink;
                    signature = unchecked(signature * 65599 + (uint)x);
                    transitions++;
                }
                if (transitions >= 16)
                    positions[signature] = positions.ContainsKey(signature) ? -1 : y;
            }
            return positions;
        }

        private static bool RowsAgree(BitmapData a, int ay, BitmapData b, int by, int[] left, int[] right,
            bool multipleLines = false, bool exact = false)
        {
            Marshal.Copy(IntPtr.Add(a.Scan0, ay * a.Stride), left, 0, left.Length);
            Marshal.Copy(IntPtr.Add(b.Scan0, by * b.Stride), right, 0, right.Length);
            int inkChanges = 0;
            for (int x = 0; x < left.Length; x++)
            {
                int p = left[x], q = right[x];
                if (p == q) continue;
                if (exact && ((p ^ q) & 0x00ffffff) != 0) return false;
                int delta = Math.Max(Math.Abs((p & 255) - (q & 255)),
                    Math.Max(Math.Abs(((p >> 8) & 255) - ((q >> 8) & 255)),
                        Math.Abs(((p >> 16) & 255) - ((q >> 16) & 255))));
                if (delta <= 8) continue;
                // Minor edge shading can vary across separately rendered glyphs.
                // Never waive a solid block, new stroke or large color change.
                // Multiple independently aligned lines can contain a full row
                // of antialiased bold type. Keep the single-line check strict.
                if (!multipleLines || delta > 20 || ++inkChanges > left.Length / 4 || x == 0 || x == left.Length - 1)
                    return false;
                int start = Math.Max(0, x - 5), end = Math.Min(left.Length - 1, x + 5);
                bool edge = false;
                for (int i = start; i <= end && !edge; i++)
                    edge = Math.Abs((left[i] & 255) - (p & 255)) >= 32 &&
                           Math.Abs((right[i] & 255) - (q & 255)) >= 32;
                if (!edge) return false;
            }
            return true;
        }

        internal static int MaximumOffset(int frameHeight, int bodyHeight)
        {
            int minimumOverlap = Math.Max(24, frameHeight / 10);
            return Math.Min(frameHeight * 4 / 5, bodyHeight - minimumOverlap);
        }

        // Use the response to the previous wheel command as a prediction, not
        // a guaranteed distance. Correlate vertical contrast profiles to measure
        // actual motion, including a clipped final step. The old 72-row probe
        // can miss entire lines in a tall view with widely spaced chat bubbles.
#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
#endif
        private static Match MeasureDisplacement(SampleFrame a, SampleFrame b, int top, int bottom, int predicted)
        {
            int body = a.Height - top - bottom;
            int maximum = MaximumOffset(a.Height, body);
            if (body < Math.Max(64, a.Height / 5) || body > 4096 || maximum < 1) return null;
            int best = 0;
            double peak = 0, runnerUp = 0;
            if (predicted < 1 || predicted > maximum) predicted = 1;
            for (int step = 0; step < maximum; step++)
            {
                int offset = (predicted - 1 + step) % maximum + 1;
                int length = body - offset;
                double xy = 0, xx = 0, yy = 0, sx = 0, sy = 0;
                for (int row = top; row < top + length; row++)
                {
                    double x = a.Energy[row + offset], y = b.Energy[row];
                    sx += x; sy += y;
                    xy += x * y; xx += x * x; yy += y * y;
                }
                // Normalized cross-correlation removes constant background.
                double varianceX = length * xx - sx * sx, varianceY = length * yy - sy * sy;
                if (varianceX <= 0.001 || varianceY <= 0.001) continue;
                double score = (length * xy - sx * sy) / Math.Sqrt(varianceX * varianceY);
                if (score > peak) { runnerUp = peak; peak = score; best = offset; }
                else if (score > runnerUp) runnerUp = score;
                // Two nearly identical displacements cannot yield a unique peak.
                if (runnerUp > .97) return null;
            }
            if (best == 0 || peak < .97 || peak - runnerUp < .03) return null;
            // Never use the projection by itself. Validate both boundaries and
            // all rows at the measured offset before any history is mutated.
            if (!OverlapBoundariesMatch(a, b, best, top, bottom)) return null;
            double error = Score(a, b, best, top, bottom, true, false);
            if (error > .35) return null;
            return new Match(best, error) { Confidence = Math.Min(1.0, peak - error / 4.0) };
        }

        private static Match FindMatch(SampleFrame a, SampleFrame b, int top, int bottom, bool tolerateLocalizedAnimation, Match measured)
        {
            int bodyHeight = a.Height - top - bottom;
            if (bodyHeight < Math.Max(64, a.Height / 5)) return null;
            int maximumOffset = MaximumOffset(a.Height, bodyHeight);
            if (maximumOffset < 1) return null;
            List<Match> candidates = new List<Match>();
            // Process one offset at a time. Each score overwrites the used
            // prefix, so a single workspace covers every probe and full pass.
            double[] errors = tolerateLocalizedAnimation ? null : new double[bodyHeight];
            for (int offset = 1; offset <= maximumOffset; offset++)
            {
                // A measured peak can supply a candidate missed by the 72-row
                // probe. It must still beat every competing alignment.
                if (measured != null && offset == measured.Offset)
                {
                    candidates.Add(measured);
                    continue;
                }
                double score = Score(a, b, offset, top, bottom, false, tolerateLocalizedAnimation, errors);
                if (!double.IsPositiveInfinity(score)) candidates.Add(new Match(offset, score));
            }
            candidates.Sort(delegate(Match x, Match y) { return x.Score.CompareTo(y.Score); });
            if (candidates.Count == 0 || candidates[0].Score > 4.0) return null;

            // Verify several distinct basins, so a repeating pattern cannot be
            // accepted merely because one occurrence happened to sort first.
            List<Match> verified = new List<Match>();
            foreach (Match candidate in candidates)
            {
                bool close = false;
                foreach (Match existing in verified)
                    if (Math.Abs(existing.Offset - candidate.Offset) <= 2) { close = true; break; }
                if (close) continue;
                candidate.Score = Score(a, b, candidate.Offset, top, bottom, true, tolerateLocalizedAnimation, errors);
                if (!double.IsPositiveInfinity(candidate.Score) &&
                    !OverlapBoundariesMatch(a, b, candidate.Offset, top, bottom))
                    candidate.Score = double.PositiveInfinity;
                verified.Add(candidate);
                if (verified.Count == 16) break;
            }
            verified.Sort(delegate(Match x, Match y) { return x.Score.CompareTo(y.Score); });
            Match best = verified[0];
            if (double.IsPositiveInfinity(best.Score) || best.Score > 2.0) return null;
            double second = verified.Count > 1 ? verified[1].Score : double.PositiveInfinity;
            if (second < best.Score + Math.Max(0.65, best.Score * 0.65)) return null;
            best.Confidence = Math.Min(best == measured ? measured.Confidence : 1.0, Math.Max(0.0, 1.0 - best.Score / 4.0));
            if (tolerateLocalizedAnimation) best.Confidence = Math.Min(0.85, best.Confidence);
            return best;
        }

        // Tolerating a few interior changed rows is different from appending
        // through an unverified seam. Apply this to strict matches as well:
        // even a short late paragraph reflow can otherwise omit source rows.
        private static bool OverlapBoundariesMatch(SampleFrame a, SampleFrame b, int offset, int top, int bottom)
        {
            int length = a.Height - bottom - top - offset;
            int band = Math.Max(8, Math.Min(24, length / 16));
            for (int edge = 0; edge < 2; edge++)
                for (int index = 0; index < band; index++)
                {
                    int row = top + (edge == 0 ? index : length - band + index);
                    int changed;
                    double error = RowError(a, row + offset, b, row, 1, out changed);
                    if (error > 0.8 || changed > Math.Max(1, a.Columns / 50)) return false;
                }
            return true;
        }

        // A single selection can enter these two loops millions of times
        // before tiered compilation catches up. Optimize on the first call.
#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
#endif
        private static double Score(SampleFrame a, SampleFrame b, int offset, int top, int bottom, bool full,
            bool tolerateLocalizedAnimation, double[] workspace = null)
        {
            if (tolerateLocalizedAnimation) return ScoreStableAnchors(a, b, offset, top, bottom, full);
            int length = a.Height - bottom - top - offset;
            int rows = full ? length : Math.Min(72, length);
            int stride = full ? 1 : 4;
            double[] errors = workspace ?? new double[rows];
            int features = 0, firstFeature = -1, lastFeature = -1, badRows = 0;
            long badPixels = 0;
            double total = 0;
            for (int i = 0; i < rows; i++)
            {
                int y = top + (rows == 1 ? 0 : i * (length - 1) / (rows - 1));
                int changed;
                double error = RowError(a, y + offset, b, y, stride, out changed);
                total += error; badPixels += changed;
                if (error > 5) badRows++;
                if (full && (badRows > Math.Max(2, rows / 25) || badPixels > (long)rows * a.Columns / 40))
                    return double.PositiveInfinity;
                if (Math.Max(a.Energy[y + offset], b.Energy[y]) >= 0.6)
                {
                    errors[features++] = error;
                    if (firstFeature < 0) firstFeature = y;
                    lastFeature = y;
                }
            }
            if (features < Math.Min(8, Math.Max(4, rows / 4)) || lastFeature - firstFeature < Math.Min(48, length / 3))
                return double.PositiveInfinity;
            if (total == 0) return 0;
            Array.Sort(errors, 0, features);
            int keep = Math.Max(1, features - (full ? features / 50 : features / 10));
            double featureError = 0;
            for (int i = 0; i < keep; i++) featureError += errors[i];
            featureError /= keep;
            return Math.Max(featureError, total / rows);
        }

        // Only used after strict matching found no safe offset. A small animated
        // part must not discard an otherwise independently proven translation.
        // Blank rows cannot dilute the outlier fraction: informative rows have
        // their own bound, and anchors must cover every quarter and both ends.
        private static double ScoreStableAnchors(SampleFrame a, SampleFrame b, int offset, int top, int bottom, bool full)
        {
            int length = a.Height - bottom - top - offset;
            int rows = full ? length : Math.Min(72, length);
            int stride = full ? 1 : 4;
            int columns = (a.Columns + stride - 1) / stride;
            int informative = 0, informativeOutliers = 0, outliers = 0;
            int anchors = 0, firstAnchor = -1, lastAnchor = -1;
            int endpointBand = Math.Max(8, Math.Min(24, length / 16));
            int firstBandAnchors = 0, lastBandAnchors = 0;
            int[] quarterAnchors = new int[4];
            long changedPixels = 0;
            double anchorError = 0;
            for (int index = 0; index < rows; index++)
            {
                int local = rows == 1 ? 0 : index * (length - 1) / (rows - 1);
                int y = top + local, changed;
                double error = RowError(a, y + offset, b, y, stride, out changed);
                bool endpoint = local < endpointBand || local >= length - endpointBand;
                // A mismatch at either overlap boundary may be a missed fixed
                // footer or a reflow, rather than animation. Appending through
                // it could skip rows, so no outlier allowance applies there.
                if (endpoint && (error > 0.8 || changed > Math.Max(1, columns / 50)))
                    return double.PositiveInfinity;
                changedPixels += changed;
                bool feature = Math.Max(a.Energy[y + offset], b.Energy[y]) >= 0.6;
                bool outlier = error > 1.2 || changed > Math.Max(1, columns / 50);
                if (outlier) outliers++;
                if (feature || outlier)
                {
                    informative++;
                    if (outlier) informativeOutliers++;
                }
                if (!feature || outlier) continue;
                anchors++;
                anchorError += error;
                if (firstAnchor < 0) firstAnchor = local;
                lastAnchor = local;
                if (local < endpointBand) firstBandAnchors++;
                if (local >= length - endpointBand) lastBandAnchors++;
                quarterAnchors[Math.Min(3, local * 4 / length)]++;
            }
            if (anchors < (full ? 12 : 8) || informative == 0 ||
                outliers > rows * 0.15 || informativeOutliers > informative * 0.15 ||
                changedPixels > (long)rows * columns * 0.15 ||
                firstAnchor >= endpointBand || lastAnchor < length - endpointBand ||
                firstBandAnchors < 2 || lastBandAnchors < 2)
                return double.PositiveInfinity;
            for (int quarter = 0; quarter < quarterAnchors.Length; quarter++)
                if (quarterAnchors[quarter] < 2) return double.PositiveInfinity;
            return anchorError / anchors + 2.0 * informativeOutliers / informative;
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
#endif
        private static double RowError(SampleFrame a, int rowA, SampleFrame b, int rowB, int stride, out int changed)
        {
            int startA = rowA * a.Columns * 3, startB = rowB * b.Columns * 3;
            long sum = 0; int count = 0; changed = 0;
#if NET8_0_OR_GREATER
            if (stride == 1 && a.Pixels.AsSpan(startA, a.Columns * 3).SequenceEqual(b.Pixels.AsSpan(startB, b.Columns * 3)))
                return 0;
#endif
            for (int x = 0; x < a.Columns; x += stride)
            {
                int p = startA + x * 3, q = startB + x * 3;
                int error = Math.Abs(a.Pixels[p] - b.Pixels[q]) + Math.Abs(a.Pixels[p + 1] - b.Pixels[q + 1]) + Math.Abs(a.Pixels[p + 2] - b.Pixels[q + 2]);
                sum += error; count++;
                if (error > 18) changed++;
            }
            return (double)sum / (count * 3);
        }

        private static ScrollingAppendResult Result(ScrollingAppendStatus status, int addedHeight, int offset, double confidence, string message)
        {
            return new ScrollingAppendResult(status, addedHeight, offset, confidence, message);
        }

        private void ThrowIfDisposed()
        {
            if (disposed) throw new ObjectDisposedException("ScrollingStitchSession");
        }

        private sealed class Strip
        {
            internal readonly Bitmap Image;
            internal int Height;
            internal Strip(Bitmap image, int height) { Image = image; Height = height; }
        }

        private sealed class Match
        {
            internal readonly int Offset;
            internal double Score;
            internal double Confidence;
            internal Match(int offset, double score) { Offset = offset; Score = score; }
        }

        private sealed class SampleFrame
        {
            internal int Height;
            internal int Columns;
            internal byte[] Pixels;
            internal double[] Energy;

#if NET8_0_OR_GREATER
            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
#endif
            internal static SampleFrame Read(Bitmap bitmap)
            {
                int left = Math.Max(1, bitmap.Width / 100);
                int right = bitmap.Width - 1 - Math.Max(1, bitmap.Width / 50);
                int columns = Math.Min(MaximumSampleColumns, right - left + 1);
                SampleFrame result = new SampleFrame();
                result.Height = bitmap.Height; result.Columns = columns;
                result.Pixels = new byte[bitmap.Height * columns * 3];
                result.Energy = new double[bitmap.Height];
                byte[] row = new byte[bitmap.Width * 4];
                PixelFormat format = bitmap.PixelFormat == PixelFormat.Format32bppRgb ?
                    PixelFormat.Format32bppRgb : PixelFormat.Format32bppArgb;
                BitmapData data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, format);
                try
                {
                    for (int y = 0; y < bitmap.Height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                        int destination = y * columns * 3;
                        for (int i = 0; i < columns; i++)
                        {
                            int x = left + i * (right - left) / Math.Max(1, columns - 1);
                            result.Pixels[destination++] = row[x * 4];
                            result.Pixels[destination++] = row[x * 4 + 1];
                            result.Pixels[destination++] = row[x * 4 + 2];
                        }
                    }
                }
                finally { bitmap.UnlockBits(data); }
                for (int y = 0; y < bitmap.Height; y++)
                {
                    long energy = 0;
                    int start = y * columns * 3;
                    for (int x = 1; x < columns; x++)
                        for (int c = 0; c < 3; c++)
                        {
                            energy += Math.Abs(result.Pixels[start + x * 3 + c] - result.Pixels[start + (x - 1) * 3 + c]);
                            if (y > 0) energy += Math.Abs(result.Pixels[start + x * 3 + c] - result.Pixels[start + x * 3 + c - columns * 3]);
                        }
                    result.Energy[y] = (double)energy / (Math.Max(1, columns - 1) * 6);
                }
                return result;
            }
        }
    }
}
