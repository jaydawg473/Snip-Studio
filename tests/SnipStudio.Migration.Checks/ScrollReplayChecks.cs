using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    // Offline only. Do not save user frames or print their paths or contents.
    private static int CheckScrollReplay(string file1, string file2, int xShift, int yShift)
    {
        try
        {
            using var first = new Bitmap(file1);
            using var second = new Bitmap(file2);
            const int viewport = 411;
            if (xShift <= -first.Width || xShift >= second.Width || yShift <= 0 ||
                yShift >= first.Height || second.Height < first.Height || second.Height <= viewport)
                return 2;

            int x1 = Math.Max(0, -xShift), x2 = Math.Max(0, xShift);
            int width = Math.Min(first.Width - x1, second.Width - x2);
            if (width < ScrollingCaptureService.MinimumWidth || first.Height < ScrollingCaptureService.MinimumHeight)
                return 2;
            Console.WriteLine($"Input sizes {first.Width}x{first.Height} and {second.Width}x{second.Height}, horizontal crop adjustment {xShift}");
            const PixelFormat format = PixelFormat.Format32bppRgb;
            using var original = first.Clone(new Rectangle(x1, 0, width, first.Height), format);
            using var moved = second.Clone(new Rectangle(x2, 0, width, first.Height), format);

            // Present the two independent views exactly as cropped. Only the
            // oracle knows the vertical shift, never the matching algorithm.
            using var expected = new Bitmap(width, first.Height + yShift, format);
            using (var tail = moved.Clone(new Rectangle(0, first.Height - yShift, width, yShift), format))
            using (var g = Graphics.FromImage(expected))
            {
                g.DrawImageUnscaled(original, 0, 0);
                g.DrawImageUnscaled(tail, 0, first.Height);
            }
            bool passed = ReplayStationaryPane(second, viewport);
            passed &= ReplayStationaryPane(second, first.Height - yShift);
            // The two captures are independently framed, not known adjacent
            // scroll samples. Their stitch and rolling probes are diagnostic.
            bool joins = ReplayViews("pair", original.Size, 1, i => (Bitmap)(i == 0 ? original : moved).Clone(),
                expected, yShift);
            foreach (int step in new[] { 120, 60, 30, 101, 300 })
            {
                int end = second.Height - viewport;
                int last = (end + step - 1) / step;
                joins &= ReplayViews($"rolling-{step}", new Size(second.Width, viewport), last,
                    i => second.Clone(new Rectangle(0, Math.Min(i * step, end), second.Width, viewport), format),
                    second, step);
            }
            Console.WriteLine($"Stationary extension checks pass={passed}. Independent stitch diagnostics pass={joins}.");
            return passed && joins ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Offline replay failed ({ex.GetType().Name}).");
            return 2;
        }
    }

    private static bool ReplayStationaryPane(Bitmap pane, int height)
    {
        int bottom = VisibleTextExtent.FindBottom(pane, height);
        var area = new Rectangle(0, 0, pane.Width, height);
        using var initial = pane.Clone(area, PixelFormat.Format32bppRgb);
        int reads = 0, boxReads = 0;
        long clock = 0;
        var driver = new ScrollingCaptureDriver
        {
            ReadFrame = () => { boxReads++; return (Bitmap)initial.Clone(); },
            ReadFullView = () =>
            {
                var live = (Bitmap)pane.Clone();
                if (++reads > 1) live.SetPixel(50, height + 10, Color.Red);
                return live;
            },
            ScrollWheel = delta => delta < 0,
            CheckInterruption = () => null!,
            DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
            ElapsedMilliseconds = () => clock
        };
        var service = new ScrollingCaptureService { FindVisibleBottom = VisibleTextExtent.FindBottom };
        var timer = Stopwatch.StartNew();
        using var result = service.CaptureSessionAsync(area, driver, null!, CancellationToken.None).GetAwaiter().GetResult();
        timer.Stop();
        using var expected = pane.Clone(new Rectangle(0, 0, pane.Width, bottom), PixelFormat.Format32bppRgb);
        bool exact = ScrollingCaptureService.FramesIdentical(initial, result.Image) &&
            ScrollingCaptureService.FramesIdentical(expected, result.VisibleExtension);
        // The supplied 848-row pane has text ending within the last 8 rows.
        bool pass = result.FrameCount == 1 && result.EndReason == ScrollingCaptureEndReason.ScrollingStalled &&
            reads > 1 && boxReads == 0 && bottom > height && bottom >= pane.Height - 8 && exact;
        Console.WriteLine($"stationary pass={pass} box={area.Width}x{height} paneHeight={pane.Height} " +
            $"detectedBottom={bottom} extendedHeight={result.VisibleExtension?.Height ?? 0} " +
            $"views={result.FrameCount} reads={reads} exactRGB={exact} end={result.EndReason} elapsedMs={timer.ElapsedMilliseconds}");
        return pass;
    }

    private static bool ReplayViews(string name, Size viewport, int last, Func<int, Bitmap> read,
        Bitmap expected, int expectedStep)
    {
        int index = 0, wheels = 0;
        long clock = 0;
        var offsets = new List<int>();
        var driver = new ScrollingCaptureDriver
        {
            ReadFrame = () => read(index),
            ScrollWheel = delta =>
            {
                wheels++;
                index = Math.Clamp(index - Math.Sign(delta), 0, last);
                return true;
            },
            ShowStripAsync = (strip, _) => { offsets.Add(strip.Height); return Task.CompletedTask; },
            CheckInterruption = () => null!,
            DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
            ElapsedMilliseconds = () => clock
        };
        var timer = Stopwatch.StartNew();
        using var result = new ScrollingCaptureService().CaptureSessionAsync(
            new Rectangle(Point.Empty, viewport), driver, null!, CancellationToken.None).GetAwaiter().GetResult();
        timer.Stop();
        bool exact = ScrollingCaptureService.FramesIdentical(expected, result.Image);
        bool steps = offsets.SequenceEqual(Enumerable.Range(0, last)
            .Select(i => Math.Min(expectedStep, expected.Height - viewport.Height - i * expectedStep)));
        bool pass = exact && steps && result.FrameCount == last + 1 && index == last &&
            result.EndReason == ScrollingCaptureEndReason.ScrollingStalled;
        Console.WriteLine($"{name} pass={pass} viewport={viewport.Width}x{viewport.Height} " +
            $"output={result.Image.Width}x{result.Height} expected={expected.Width}x{expected.Height} " +
            $"views={result.FrameCount}/{last + 1} offsets=[{string.Join(",", offsets)}] " +
            $"steps={steps} exactRGB={exact} end={result.EndReason} wheels={wheels} elapsedMs={timer.ElapsedMilliseconds}");
        return pass;
    }
}
