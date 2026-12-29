using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckMultipleViewTailAsync()
    {
        const int width = 894, selectionHeight = 405, paneHeight = 760;
        const int lastOffset = 1100, originalHeight = lastOffset + selectionHeight;
        const int lastLine = 1640;
        var selection = new Rectangle(0, 0, width, selectionHeight);
        using var chat = CreateScrollDesktopPage();
        using var page = chat.Clone(new Rectangle(0, 0, width, lastOffset + paneHeight), PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(page))
        {
            // A blank gap separates the last selection from the final visible line.
            g.FillRectangle(Brushes.White, 0, originalHeight, width, page.Height - originalHeight);
            for (int x = 45; x < 300; x += 10)
                g.FillRectangle(Brushes.DarkSlateGray, x, lastLine, 3, 14);
        }
        using var original = page.Clone(new Rectangle(0, 0, width, originalHeight), page.PixelFormat);
        using var extended = page.Clone(new Rectangle(0, 0, width, lastLine + 14 + 7), page.PixelFormat);
        foreach (string scenario in new[] { "current", "changed box", "changed tail" })
        {
            long clock = 0;
            int offset = 0, paneReads = 0;
            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = () => page.Clone(new Rectangle(0, offset, width, selectionHeight), page.PixelFormat),
                ReadReferencePane = () => page.Clone(new Rectangle(0, offset, width, paneHeight), page.PixelFormat),
                ScrollWheel = delta =>
                {
                    // This control advances one 100 px row per request regardless of wheel magnitude.
                    offset = Math.Clamp(offset - Math.Sign(delta) * 100, 0, lastOffset);
                    return true;
                },
                CheckInterruption = () => null!,
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => clock,
                ReadVisiblePane = () =>
                {
                    paneReads++;
                    var pane = page.Clone(new Rectangle(0, offset, width, paneHeight), page.PixelFormat);
                    if (scenario == "changed box") pane.SetPixel(3, 8, Color.Red);
                    if (scenario == "changed tail")
                    {
                        using var paint = Graphics.FromImage(pane);
                        paint.FillRectangle(Brushes.Red, 10, selectionHeight + 40, 250, 14);
                    }
                    return pane;
                }
            };
            var service = new ScrollingCaptureService { FindVisibleBottom = VisibleTextExtent.FindBottom };
            using var result = await service.CaptureSessionAsync(selection, driver, null!, CancellationToken.None);
            Check(result.FrameCount == 12 && result.EndReason == ScrollingCaptureEndReason.ScrollingStalled &&
                result.StoppedEarly && ScrollingCaptureService.FramesIdentical(original, result.Image),
                "Preserve the exact 894 x 1505 capture after eleven joins and a stall");
            Check(paneReads == 1 && offset == lastOffset, "Inspect the visible pane at the final accepted view");
            Check(scenario != "current" ? result.VisibleExtension == null :
                ScrollingCaptureService.FramesIdentical(extended, result.VisibleExtension),
                scenario != "current" ? "Reject a stale extension with a " + scenario :
                "Append only the visible remainder through the final line and its margin without repeating any rows");
        }
        completedGroups.Add("Twelve-view chat capture, exact visible tail after whitespace and changed-pane rejection");
    }
}
