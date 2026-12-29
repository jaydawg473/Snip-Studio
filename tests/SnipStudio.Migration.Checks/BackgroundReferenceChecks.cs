using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio;

internal static partial class Program
{
    private static async Task CheckBackgroundReferenceAsync()
    {
        const int width = 894, height = 400, paneHeight = 1150, step = 100;
        var selection = new Rectangle(0, 0, width, height);
        var viewport = new Rectangle(-1000, 50, width, paneHeight);
        var box = new Rectangle(-1000, 800, width, height);
        Check(ScrollingCaptureService.VisiblePaneBounds(box, viewport, viewport, viewport, true) == viewport &&
            ScrollingCaptureService.VisiblePaneBounds(box, viewport, viewport, viewport).IsEmpty,
            "Use reference rows above the box even when the selection ends at the pane bottom");
        using var chat = CreateScrollDesktopPage();
        foreach (string scenario in new[] { "chat", "above", "stale", "blank" })
        {
            int inset = scenario == "above" ? paneHeight - height : 0;
            int lastOffset = scenario == "stale" ? step : 6 * step;
            using var page = chat.Clone(new Rectangle(0, 0, width, paneHeight + lastOffset), PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(page))
                g.FillRectangle(Brushes.White, 0, inset, width, scenario == "blank" ? page.Height : 550);
            int offset = 0, referenceReads = 0;
            long clock = 0;
            var driver = new ScrollingCaptureDriver
            {
                SelectionTop = inset,
                ReadFrame = () => page.Clone(new Rectangle(0, inset + offset, width, height), page.PixelFormat),
                ReadReferencePane = () =>
                {
                    referenceReads++;
                    var pane = page.Clone(new Rectangle(0, offset, width, paneHeight), page.PixelFormat);
                    // The moving content below still aligns. The selected pixels must match too.
                    if (scenario == "stale" && offset > 0) pane.SetPixel(17, 23, Color.Red);
                    return pane;
                },
                ScrollWheel = delta =>
                {
                    offset = Math.Clamp(offset - Math.Sign(delta) * step, 0, lastOffset);
                    return true;
                },
                CheckInterruption = () => null!,
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => clock
            };
            using var result = await new ScrollingCaptureService().CaptureSessionAsync(selection, driver, null!, CancellationToken.None);
            bool tracked = scenario == "chat" || scenario == "above";
            int expectedOffset = tracked ? lastOffset : 0;
            using var expected = page.Clone(new Rectangle(0, inset, width, height + expectedOffset), page.PixelFormat);
            Check(referenceReads >= 2 && result.EndReason == ScrollingCaptureEndReason.ScrollingStalled &&
                result.FrameCount == 1 + expectedOffset / step && result.JoinRows.Length == expectedOffset / step,
                "Only a current, distinctive reference can establish movement through whitespace (" + scenario + ")");
            Check(result.VisibleExtension == null && result.Image.Size == expected.Size &&
                ScrollingCaptureService.FramesIdentical(expected, result.Image),
                "Keep every selected row exactly once and exclude the background reference below the last box (" + scenario + ")");
        }
        await CheckReferenceRollbackAsync(chat);
        await CheckAcceleratedPageAsync();
        completedGroups.Add("Chat movement across whitespace, stale reference rejection, rollback and accelerated scrolling");
    }

    private static async Task CheckReferenceRollbackAsync(Bitmap chat)
    {
        const int width = 894, height = 400;
        using var page = (Bitmap)chat.Clone();
        using (var g = Graphics.FromImage(page)) g.FillRectangle(Brushes.White, 0, 0, width, 550);
        int position = 0, wheels = 0;
        long clock = 0;
        var driver = new ScrollingCaptureDriver
        {
            ReadFrame = () => page.Clone(new Rectangle(0, position, width, height), page.PixelFormat),
            ReadReferencePane = () => page.Clone(new Rectangle(0, position, width, 1150), page.PixelFormat),
            ScrollWheel = delta =>
            {
                // Overshoot and then return to a *different* blank area.
                position = delta < 0 ? 600 : 90;
                wheels++;
                return true;
            },
            CheckInterruption = () => null!,
            DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
            ElapsedMilliseconds = () => clock
        };
        using var original = driver.ReadFrame();
        using var result = await new ScrollingCaptureService().CaptureSessionAsync(
            new Rectangle(0, 0, width, height), driver, null!, CancellationToken.None);
        Check(wheels == 2 && result.FrameCount == 1 && result.EndReason == ScrollingCaptureEndReason.NoReliableOverlap &&
            ScrollingCaptureService.FramesIdentical(original, result.Image),
            "Identical white boxes do not prove rollback when the surrounding page has moved");
    }

    private static async Task CheckAcceleratedPageAsync()
    {
        const int width = 400, height = 800;
        using var page = new Bitmap(width, 3000);
        using (var g = Graphics.FromImage(page))
        {
            var random = new Random(741);
            g.Clear(Color.White);
            for (int y = 0; y < page.Height; y += 17)
                g.FillRectangle(Brushes.SlateBlue, random.Next(100), y, random.Next(20, 295), 11);
        }
        long clock = 0;
        int position = 0;
        var steps = new List<int>();
        bool finished = false;
        var driver = new ScrollingCaptureDriver
        {
            ReadFrame = () => page.Clone(new Rectangle(0, position, width, height), page.PixelFormat),
            ScrollWheel = delta =>
            {
                steps.Add(delta);
                position -= Math.Abs(delta) > 120 ? 3 * delta : delta;
                return true;
            },
            CheckInterruption = () => finished || steps.Count > 6
                ? new ScrollingCaptureInterruption(ScrollingCaptureEndReason.UserStopped, "Finish") : null!,
            DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
            ElapsedMilliseconds = () => clock
        };
        using var result = await new ScrollingCaptureService().CaptureSessionAsync(
            new Rectangle(0, 0, width, height), driver, p => finished = p.Height == height + 240, CancellationToken.None);
        using var expected = page.Clone(new Rectangle(0, 0, width, height + 240), page.PixelFormat);
        Check(steps.SequenceEqual(new[] { -120, -600, 600, -300, 300, -120 }) &&
            ScrollingCaptureService.FramesIdentical(expected, result.Image),
            "After two accelerated overshoots a safe single notch still recovers every pixel");
    }
}
