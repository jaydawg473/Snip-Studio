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
        completedGroups.Add("Chat movement across whitespace, stale reference rejection and blank reference safety");
    }
}
