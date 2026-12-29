using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckFullPaneCaptureAsync()
    {
        const int width = 890, paneHeight = 848, step = 120, travel = 5 * step;
        var selection = new Rectangle(0, 0, width, 240);
        using var chat = CreateScrollDesktopPage();
        using var page = chat.Clone(new Rectangle(0, 0, width, travel + paneHeight), PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(page))
        {
            // At the second advance the entire small selection is blank.
            // The rest of the pane still shows distinctive messages.
            g.FillRectangle(Brushes.White, 0, 210, width, 280);
            foreach (int offset in new[] { 0, travel })
            {
                g.FillRectangle(Brushes.White, 0, offset + 760, width, 88);
                for (int x = 54; x < 280; x += 10)
                    g.FillRectangle(Brushes.DarkSlateGray, x, offset + 804, 3, 14);
            }
        }
        foreach (string scenario in new[] { "moving", "redraw", "unmatched", "unavailable" })
        {
            long clock = 0;
            int position = 0, wheels = 0, smallReads = 0, paneReads = 0;
            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = () =>
                {
                    smallReads++;
                    return page.Clone(new Rectangle(0, position, width, selection.Height), page.PixelFormat);
                },
                ReadFullView = () =>
                {
                    paneReads++;
                    if (scenario == "unavailable") return null!;
                    var pane = page.Clone(new Rectangle(0, position, width, paneHeight), page.PixelFormat);
                    if (scenario == "redraw" && wheels != 0) pane.SetPixel(8, 601, Color.Red);
                    if (scenario == "unmatched" && position > 0)
                    {
                        using var paint = Graphics.FromImage(pane);
                        paint.Clear(Color.LightGray);
                    }
                    return pane;
                },
                ScrollWheel = delta =>
                {
                    wheels++;
                    if (scenario is "moving" or "unmatched")
                        position = Math.Clamp(position - Math.Sign(delta) * step, 0, travel);
                    return true;
                },
                CheckInterruption = () => null!,
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => clock
            };
            var service = new ScrollingCaptureService { FindVisibleBottom = VisibleTextExtent.FindBottom };
            using var result = await service.CaptureSessionAsync(selection, driver, null!, CancellationToken.None);
            int distance = scenario == "moving" ? travel : 0;
            using var cropped = page.Clone(new Rectangle(0, 0, width, selection.Height + distance), page.PixelFormat);
            Check(result.FrameCount == 1 + distance / step && result.StoppedEarly &&
                ScrollingCaptureService.FramesIdentical(cropped, result.Image),
                $"The original box and accepted movement remain pixel-exact ({scenario}, {result.FrameCount} views, {result.EndReason})");
            Check(result.EndReason == (scenario == "unmatched" ? ScrollingCaptureEndReason.NoReliableOverlap :
                ScrollingCaptureEndReason.ScrollingStalled), $"Automatic completion reports the actual stop reason ({scenario})");
            if (scenario == "unavailable")
            {
                Check(paneReads > 0 && smallReads > 0 && result.VisibleExtension == null,
                    "An inaccessible pane falls back to the original selection without inventing extra content");
                continue;
            }
            using var extended = page.Clone(new Rectangle(0, 0, width, distance + 804 + 14 + 7), page.PixelFormat);
            Check(paneReads > 1 && smallReads == 0 &&
                ScrollingCaptureService.FramesIdentical(extended, result.VisibleExtension),
                $"Retain the accepted full pane through the final text and margin even after {scenario}");
        }
        completedGroups.Add("Full-height capture across blank boxes, redraw, rejected next view and safe selection fallback");
    }
}
