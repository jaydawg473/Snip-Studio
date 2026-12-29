using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using SnipStudio;

internal static partial class Program
{
    private static async Task CheckScrollReliabilityAsync()
    {
        // A short timestamp surrounded by whitespace can move between the
        // sampling columns. The second line is outside the first viewport.
        const int width = 1920, height = 1080, travel = 120;
        var viewport = new Rectangle(0, 0, width, height);
        using var page = new Bitmap(width, height + travel, PixelFormat.Format32bppRgb);
        using var font = new Font("Segoe UI", 16, FontStyle.Regular, GraphicsUnit.Pixel);
        foreach (bool dark in new[] { false, true })
        {
            using (var g = Graphics.FromImage(page))
            {
                g.Clear(dark ? Color.FromArgb(28, 28, 28) : Color.White);
                var ink = dark ? Brushes.WhiteSmoke : Brushes.Black;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.DrawString("08:54 PM · 09/23", font, ink, 827, 560);
                g.DrawString("Next", font, ink, 862, height + 60);
            }
            int position = 0;
            long clock = 0;
            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = () => page.Clone(new Rectangle(0, position, width, height), page.PixelFormat),
                ScrollWheel = delta => { position = delta < 0 ? travel : 0; return true; },
                CheckInterruption = () => null!,
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => clock
            };
            using var result = await new ScrollingCaptureService().CaptureSessionAsync(viewport, driver, null!, CancellationToken.None);
            Check(result.FrameCount == 2 && result.EndReason == ScrollingCaptureEndReason.ScrollingStalled &&
                ScrollPixelsMatch(page, result.Image),
                $"A single moving timestamp retains the final line and all blank rows (dark={dark}, views={result.FrameCount}, stop={result.EndReason})");

            // Insert a one-pixel edit on the shared line itself. A plausible
            // translation alone must not authorize replacing that row.
            using var first = page.Clone(viewport, page.PixelFormat);
            using var next = page.Clone(new Rectangle(0, travel, width, height), page.PixelFormat);
            next.SetPixel(804, 569 - travel, Color.Magenta);
            using var previous = (Bitmap)first.Clone();
            previous.SetPixel(width - 1, height - 1, Color.Magenta);
            Check(!ScrollingCaptureService.FramesIdentical(first, previous) && !ScrollPixelsMatch(first, previous),
                "A changed last pixel prevents restoring the previous viewport");
            using var session = new ScrollingStitchSession(first);
            var match = session.Append(next);
            Check(match.Status == ScrollingAppendStatus.Unchanged,
                "The sparse fixture exercises the coarse unchanged path");
            var refused = session.AppendTextOverlap(first, next, match);
            using var retained = session.BuildImage();
            Check(refused.Status != ScrollingAppendStatus.Accepted && session.FrameCount == 1 &&
                ScrollPixelsMatch(first, retained),
                "A changed pixel on a sparse overlap cannot be hidden by matching text");
        }

        // This target overshoots on a full notch. A verified reversal and
        // half-notch advances must recover the exact, ordered ledger.
        var box = new Rectangle(0, 0, 800, 480);
        using var ledger = CreateScrollLedger(box.Width, box.Height + 815);
        int y = 0, reversals = 0;
        long time = 0;
        var ledgerDriver = new ScrollingCaptureDriver
        {
            ReadFrame = () => ledger.Clone(new Rectangle(0, y, box.Width, box.Height), ledger.PixelFormat),
            ScrollWheel = delta =>
            {
                if (delta > 0) reversals++;
                y = Math.Clamp(y - Math.Sign(delta) * (Math.Abs(delta) >= 120 ? 680 : 160), 0, ledger.Height - box.Height);
                return true;
            },
            CheckInterruption = () => null!,
            DelayAsync = (ms, _) => { time += ms; return Task.CompletedTask; },
            ElapsedMilliseconds = () => time
        };
        using (var result = await new ScrollingCaptureService().CaptureSessionAsync(box, ledgerDriver, null!, CancellationToken.None))
        {
            Check(reversals == 1 && result.FrameCount == 7 && result.EndReason == ScrollingCaptureEndReason.ScrollingStalled &&
                ScrollPixelsMatch(ledger, result.Image),
                $"Keep every ledger row after overshoot, five advances and a 15-pixel final advance ({reversals} reversals, {result.FrameCount} views, {result.EndReason})");
        }

        // Both paths must return the original crop when only an optional
        // extension or a later screen read fails. Cancellation still wins.
        foreach (string failure in new[] { "margin", "read", "cancel" })
        {
            using var cancel = new CancellationTokenSource();
            int reads = 0;
            ledgerDriver.ReadFullView = () =>
            {
                if (++reads > 1 && failure == "read") throw new ExternalException("Test screen read");
                return ledger.Clone(new Rectangle(0, 0, box.Width, 720), ledger.PixelFormat);
            };
            ledgerDriver.ScrollWheel = _ => true;
            var service = new ScrollingCaptureService
            {
                FindVisibleBottom = (_, _) =>
                {
                    if (failure == "margin") throw new InvalidOperationException("Test unavailable margin");
                    if (failure == "cancel") cancel.Cancel();
                    return box.Height;
                }
            };
            if (failure == "cancel")
            {
                await ExpectAsync<OperationCanceledException>(async () =>
                {
                    using var ignored = await service.CaptureSessionAsync(box, ledgerDriver, null!, cancel.Token);
                }, "A canceled margin check cannot publish a capture");
                continue;
            }
            using var expected = ledger.Clone(box, ledger.PixelFormat);
            using var result = await service.CaptureSessionAsync(box, ledgerDriver, null!, cancel.Token);
            Check(result.FrameCount == 1 && result.VisibleExtension == null &&
                result.EndReason == (failure == "read" ? ScrollingCaptureEndReason.CaptureFailed : ScrollingCaptureEndReason.ScrollingStalled) &&
                ScrollPixelsMatch(expected, result.Image),
                $"Retain only the original selection on {failure} failure");
            if (failure == "margin")
                Check(result.StoppedEarly && result.Detail.Contains("bottom is not confirmed", StringComparison.OrdinalIgnoreCase),
                    "A single unchanged viewport must not claim the document is complete");
        }

        // Without an expanded viewport a failed read ordinarily returns a
        // partial capture. Cancellation during either callback must win.
        foreach (string stage in new[] { "initial", "second", "margin" })
        {
            using var stop = new CancellationTokenSource();
            int reads = 0, wheelRequests = 0, marginChecks = 0;
            long clock = 0;
            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = () =>
                {
                    reads++;
                    if (stage == "initial" || (stage == "second" && reads == 2))
                    {
                        stop.Cancel();
                        throw new InvalidOperationException("Test canceled screen read");
                    }
                    return ledger.Clone(box, ledger.PixelFormat);
                },
                ReadVisiblePane = () => ledger.Clone(new Rectangle(0, 0, box.Width, 720), ledger.PixelFormat),
                ScrollWheel = _ => { wheelRequests++; return true; },
                CheckInterruption = () => null!,
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => clock
            };
            var service = new ScrollingCaptureService
            {
                FindVisibleBottom = (_, _) =>
                {
                    marginChecks++;
                    stop.Cancel();
                    throw new TimeoutException("Test canceled margin check");
                }
            };
            try
            {
                using var unexpected = await service.CaptureSessionAsync(box, driver, null!, stop.Token);
                throw new InvalidOperationException($"A canceled {stage} read returned {unexpected.FrameCount} view(s)");
            }
            catch (OperationCanceledException error)
            {
                Check(stop.IsCancellationRequested && error.CancellationToken == stop.Token &&
                    (stage == "margin" ? marginChecks == 1 && wheelRequests >= 4 :
                        marginChecks == 0 && reads == (stage == "initial" ? 1 : 2) && wheelRequests == reads - 1),
                    $"The original token cancels the selection-only {stage} path without publishing a partial capture");
            }
        }
        completedGroups.Add("Scrolling across short timestamps, overshoot, partial reads and canceled margin detection");
    }

    // Independent oracle: compare every visible BGR byte via a 24-bit read,
    // excluding only stride padding. Do not call the recovery comparator.
    private static bool ScrollPixelsMatch(Bitmap expected, Bitmap actual)
    {
        if (expected.Size != actual.Size) return false;
        var rect = new Rectangle(Point.Empty, expected.Size);
        var left = expected.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var right = actual.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var a = new byte[expected.Width * 3];
                var b = new byte[a.Length];
                for (int y = 0; y < rect.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(left.Scan0, y * left.Stride), a, 0, a.Length);
                    Marshal.Copy(IntPtr.Add(right.Scan0, y * right.Stride), b, 0, b.Length);
                    if (!a.AsSpan().SequenceEqual(b)) return false;
                }
                return true;
            }
            finally { actual.UnlockBits(right); }
        }
        finally { expected.UnlockBits(left); }
    }

    private static Bitmap CreateScrollLedger(int width, int height)
    {
        var page = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(page);
        g.Clear(Color.White);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var font = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel);
        var random = new Random(14271);
        for (int i = 0, y = 0; y < height; i++)
        {
            int rowHeight = random.Next(22, 31);
            if (i % 2 == 0) g.FillRectangle(Brushes.AliceBlue, 0, y, width, rowHeight);
            g.DrawString($"Report-{i:D4}-{random.Next(100000):D5}.pdf", font, Brushes.Black, 16, y + 2);
            g.DrawString($"{random.Next(1, 9999)} KB", font, Brushes.DarkSlateGray, width / 2, y + 2);
            g.FillRectangle(Brushes.SteelBlue, width * 2 / 3, y + 4, random.Next(8, width / 4), 12);
            y += rowHeight;
        }
        return page;
    }

    // Offline diagnostic. Time the stitcher, including rendering the final
    // image, separately from desktop waits, fixture setup and the pixel oracle.
    private static int CheckScrollSpeed()
    {
        foreach (int width in new[] { 640, 1280, 1920 })
        {
            int height = width * 9 / 16, shift = height / 2;
            using var expected = CreateScrollLedger(width, height + 2 * shift);
            using var first = expected.Clone(new Rectangle(0, 0, width, height), expected.PixelFormat);
            using var middle = expected.Clone(new Rectangle(0, shift, width, height), expected.PixelFormat);
            using var last = expected.Clone(new Rectangle(0, shift * 2, width, height), expected.PixelFormat);
            for (int run = 0; run <= 7; run++)
            {
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                using var session = new ScrollingStitchSession(first);
                var a = session.Append(middle);
                var b = session.Append(last);
                using var actual = session.BuildImage();
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                bool exact = a.Offset == shift && b.Offset == shift && session.FrameCount == 3 &&
                    ScrollPixelsMatch(expected, actual);
                Console.WriteLine(FormattableString.Invariant($"scroll {width}x{height} run={run} ms={ms:F3} managedBytes={allocated} exact={exact}"));
                if (!exact) return 1;
            }
        }
        return 0;
    }
}
