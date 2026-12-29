using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckStationaryPageAsync()
    {
        Rectangle strip = new(-1160, 90, 807, 180);
        Rectangle client = new(-1200, 40, 900, 900);
        Rectangle monitor = new(-1920, 0, 1920, 1080);
        Rectangle pane = new(-1190, 80, 880, 770);
        Check(ScrollingCaptureService.VisiblePaneBounds(strip, client, pane, monitor) ==
            new Rectangle(-1160, 90, 807, 760), "Keep the top and both horizontal edges and stop at the child pane");
        Check(ScrollingCaptureService.VisiblePaneBounds(strip, client, client, monitor).Bottom == client.Bottom &&
            ScrollingCaptureService.VisiblePaneBounds(strip, monitor, monitor, new Rectangle(-1920, 0, 1920, 720)).Bottom == 720,
            "Visible expansion respects client and display limits");
        Check(ScrollingCaptureService.VisiblePaneBounds(strip, client, strip, monitor).IsEmpty &&
            ScrollingCaptureService.VisiblePaneBounds(strip, client, new Rectangle(-1120, 80, 880, 770), monitor).IsEmpty,
            "No extension across panes or below an already complete region");

        using var page = new Bitmap(strip.Width, 760, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.White);
            for (int y = 8; y <= 608; y += 30)
                for (int x = 32; x < 720; x += 10)
                    g.FillRectangle(Brushes.DarkSlateGray, x, y, 3, 14);
        }
        using var first = page.Clone(new Rectangle(Point.Empty, strip.Size), page.PixelFormat);
        foreach (var scenario in new[] { "visible", "changed", "covered", "off", "cancel", "no text" })
        {
            long time = 0;
            int wheels = 0, paneReads = 0;
            using var cts = new CancellationTokenSource();
            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = () => (Bitmap)first.Clone(),
                ScrollWheel = delta => { wheels++; return delta < 0; },
                CheckInterruption = () => null!,
                DelayAsync = (ms, _) => { time += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => time,
                ReadVisiblePane = () =>
                {
                    paneReads++;
                    if (scenario == "covered") throw new InvalidOperationException("Target changed");
                    if (scenario == "cancel") cts.Cancel();
                    var full = (Bitmap)page.Clone();
                    if (scenario == "changed") full.SetPixel(3, 8, Color.Red);
                    if (scenario == "no text")
                    {
                        using var g = Graphics.FromImage(full);
                        g.FillRectangle(Brushes.White, 0, strip.Height, full.Width, full.Height - strip.Height);
                    }
                    return full;
                }
            };
            var service = new ScrollingCaptureService();
            if (scenario != "off") service.FindVisibleBottom = VisibleTextExtent.FindBottom;
            if (scenario == "cancel")
            {
                await ExpectAsync<OperationCanceledException>(() => service.CaptureSessionAsync(strip, driver, null!, cts.Token),
                    "Cancel during visible extent check never returns an extended image");
                continue;
            }
            using var result = await service.CaptureSessionAsync(strip, driver, null!, cts.Token);
            Check(result.FrameCount == 1 && result.EndReason == ScrollingCaptureEndReason.ScrollingStalled &&
                result.StoppedEarly && wheels == 4 && paneReads == (scenario == "off" ? 0 : 1) &&
                ScrollingCaptureService.FramesIdentical(first, result.Image), "Retain the exact original on a stationary page: " + scenario);
            if (scenario == "visible")
            {
                using var expected = page.Clone(new Rectangle(0, 0, 807, 629), page.PixelFormat);
                Check(ScrollingCaptureService.FramesIdentical(expected, result.VisibleExtension),
                    "An 807 x 180 selection at the bottom includes the last line and margin with no missing or repeated pixels");
            }
            else Check(result.VisibleExtension == null, "No extra content for " + scenario);
        }
        completedGroups.Add("Stationary one-view selection, exact visible extension, pane bounds, interruption and fallback");
    }

    private static async Task CheckCaptureFailureRecoveryAsync()
    {
        await CheckCaptureCountdownCancellationAsync();
        completedGroups.Add("Capture countdown honors HUD and operation cancellation on the final tick");
        var region = new Rectangle(-500, 20, 300, 400);
        var neighbor = new Rectangle(-207, 100, 150, 320);
        Check(!ScrollingCaptureService.CoversRegion(region, new Rectangle(-300, 200, 0, 120), null) &&
            !ScrollingCaptureService.CoversRegion(region, neighbor, new Rectangle(-200, 101, 140, 310)),
            "Zero-area windows and invisible resize margins cannot block a scrolling selection");
        Check(ScrollingCaptureService.CoversRegion(region, neighbor, new Rectangle(-201, 101, 140, 310)) &&
            ScrollingCaptureService.CoversRegion(region, neighbor, null) &&
            ScrollingCaptureService.CoversRegion(region, neighbor, Rectangle.Empty) &&
            ScrollingCaptureService.CoversRegion(region, neighbor, new Rectangle(50, 75, 20, 20)),
            "One visible pixel blocks capture and missing or inconsistent frame data uses the original bounds");
        await CheckScrollingFrameTimeoutAsync();
        await CheckScrollingPreviewJoinRowsAsync();
        await CheckLongScrollStepsAsync();
        await CheckTallChatScrollAsync();
        CheckTaskbarCompositorWaits();
        CheckTaskbarRestorationWarning(rejectRestoreRequest: true, observeRestoredTaskbar: false);
        CheckTaskbarRestorationWarning(rejectRestoreRequest: false, observeRestoredTaskbar: false);
        CheckTaskbarRestorationWarning(rejectRestoreRequest: false, observeRestoredTaskbar: true);
        completedGroups.Add("Synthetic scrolling preserves accepted pixels after frame timeout and reports taskbar restoration failures");
    }

    private static async Task CheckCaptureCountdownCancellationAsync()
    {
        (double Elapsed, bool CancelHud, bool CancelOperation, string Outcome)[] scenarios =
        [
            (.999, true, false, "HUD cancel before expiration prevents capture"),
            (1.005, true, false, "HUD cancel during the final wait wins over expiration"),
            (1.005, false, true, "Operation cancel is observed when the final wait completes"),
            (1.005, false, false, "An uncanceled countdown completes at its deadline")
        ];
        foreach (var scenario in scenarios)
        {
            using var cancellation = new CancellationTokenSource();
            var tick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            double elapsed = .980;
            bool canceledByUser = false;
            int updates = 0;
            Task<bool> result = CaptureCoordinator.RunCaptureCountdownAsync(1, () => elapsed, () => canceledByUser,
                (remaining, token) =>
                {
                    if (++updates != 1 || remaining != 1 || token != cancellation.Token)
                        throw new InvalidOperationException("Unexpected capture countdown update.");
                    return tick.Task;
                }, cancellation.Token);
            Check(updates == 1 && !result.IsCompleted, "The capture countdown waits with one second displayed");

            elapsed = scenario.Elapsed;
            canceledByUser = scenario.CancelHud;
            if (scenario.CancelOperation) cancellation.Cancel();
            tick.SetResult();

            if (scenario.CancelOperation)
                await ExpectAsync<OperationCanceledException>(() => result, scenario.Outcome);
            else
                Check(await result == !scenario.CancelHud, scenario.Outcome);
        }
    }

    private static async Task CheckScrollingPreviewJoinRowsAsync()
    {
        const int width = 160, height = 240, footer = 24, firstOffset = 80, secondOffset = 140;
        using var body = new Bitmap(width, height + secondOffset, PixelFormat.Format32bppArgb);
        var random = new Random(473);
        for (int y = 0; y < body.Height; y++)
            for (int x = 0; x < body.Width; x++)
                body.SetPixel(x, y, Color.FromArgb(random.Next(256), random.Next(256), random.Next(256)));
        using Bitmap first = BuildFrame(0);
        using Bitmap next = BuildFrame(firstOffset);
        using Bitmap last = BuildFrame(secondOffset);
        using var session = new ScrollingStitchSession(first);
        Check(session.GetJoinRows().Length == 0, "A single captured view has no stitch marker");
        Check(session.Append(next).Status == ScrollingAppendStatus.Accepted &&
              session.Append(last).Status == ScrollingAppendStatus.Accepted,
            "Synthetic scrolling preview accepts both unique overlaps");
        int added = secondOffset - firstOffset;
        Check(session.LatestStrip == new Rectangle(0, height - footer - added, width, added),
            "Live outline excludes the repeated footer and overlap");
        int[] markerRows = [height - footer, height - footer + firstOffset];
        Check(session.GetJoinRows().SequenceEqual(markerRows),
            "Preview markers follow the actual strip boundaries above a sticky footer");
        Check(session.Append(last).Status == ScrollingAppendStatus.Unchanged &&
              session.GetJoinRows().SequenceEqual(markerRows),
            "Unchanged views leave the accepted stitch markers intact");
        using Bitmap stitched = session.BuildImage();
        Check(markerRows.All(y => stitched.GetPixel(53, y).ToArgb() == body.GetPixel(53, y).ToArgb()) &&
              stitched.Height == height + secondOffset,
            "The exported pixels underneath the displayed stitch markers are untouched");

        foreach (int responseDelay in new[] { 0, 750, int.MaxValue })
        {
            long clock = 0;
            int wheels = 0, reads = 0;
            bool finished = false;
            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = () =>
                {
                    reads++;
                    return BuildFrame(wheels == 0 || clock < responseDelay ? 0 : firstOffset);
                },
                ScrollWheel = _ => { wheels++; return true; },
                CheckInterruption = () => finished
                    ? new ScrollingCaptureInterruption(ScrollingCaptureEndReason.UserStopped, "Finish")
                    : null!,
                DelayAsync = (ms, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    clock += ms;
                    return Task.CompletedTask;
                },
                ElapsedMilliseconds = () => clock
            };
            using var result = await new ScrollingCaptureService().CaptureSessionAsync(
                new Rectangle(0, 0, width, height), driver, update => finished = update.FrameCount >= 2, CancellationToken.None);
            performance.Add(new { Operation = "Scrolling capture scheduled delays", VirtualMilliseconds = clock,
                Response = responseDelay == int.MaxValue ? "stalled" : responseDelay + " ms", Wheels = wheels, Reads = reads });
            if (responseDelay == int.MaxValue)
            {
                Check(clock >= 4800 && wheels == 4 && result.EndReason == ScrollingCaptureEndReason.ScrollingStalled &&
                    result.FrameCount == 1 && result.Image.Size == first.Size, "Unresponsive pages still receive four delayed attempts");
                continue;
            }
            Check(result.EndReason == ScrollingCaptureEndReason.UserStopped && result.FrameCount == 2 && wheels == 1 &&
                result.Image.Height == height + firstOffset && result.JoinRows.SequenceEqual(new[] { height - footer }),
                "Finish preserves a single accepted scroll and the sticky footer");
            Check(Enumerable.Range(0, result.Image.Height).All(y => Enumerable.Range(0, width).All(x =>
                result.Image.GetPixel(x, y).ToArgb() == (y < height + firstOffset - footer
                    ? body.GetPixel(x, y) : Color.DarkGreen).ToArgb())), "The fast and delayed scrolls preserve every pixel");
            Check(responseDelay == 0 ? reads == 4 && clock == 240 : clock >= responseDelay + 240 && clock < 1200,
                "Only immediately stable content gets the faster three-sample path");
        }

        Bitmap BuildFrame(int offset)
        {
            var frame = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using Graphics graphics = Graphics.FromImage(frame);
            graphics.Clear(Color.DarkGreen);
            var content = new Rectangle(0, 0, width, height - footer);
            graphics.DrawImage(body, content, new Rectangle(0, offset, content.Width, content.Height), GraphicsUnit.Pixel);
            return frame;
        }
    }

    private static async Task CheckTallChatScrollAsync()
    {
        const int width = 911, viewport = 794, offset = 120;
        var region = new Rectangle(0, 0, width, viewport);
        using var page = new Bitmap(width, viewport + offset, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.White);
            g.FillRectangle(Brushes.SteelBlue, 4, 0, 670, 3);
            g.FillRectangle(Brushes.Navy, 44, page.Height - 3, 480, 3);
            // Each line and its transitions lie between the 72 probe rows.
            foreach (int y in new[] { 215, 357, 547, 689, 737 })
                g.FillRectangle(Brushes.MidnightBlue, y % 153, y, 110 + y % 317, 5);
        }
        using var first = page.Clone(region, page.PixelFormat);
        using var next = page.Clone(new Rectangle(0, offset, width, viewport), page.PixelFormat);
        using (var session = new ScrollingStitchSession(first) { PredictedOffset = 237 })
        {
            var appended = session.Append(next);
            using var image = session.BuildImage();
            Check(appended.Status == ScrollingAppendStatus.Accepted && appended.Offset == offset &&
                ScrollingCaptureService.FramesIdentical(page, image),
                "Tall sparse lines recover the actual displacement even with an incorrect wheel estimate");
        }

        using (var rounded = new Bitmap(first))
        {
            // The first frame's bottom tips are clipped by the desktop frame.
            // At the next position they are fully visible inside the page.
            for (int y = 1; y <= 7; y++)
                for (int x = 0; x < 8 - y; x++)
                {
                    rounded.SetPixel(x, viewport - y, Color.Gray);
                    rounded.SetPixel(width - 1 - x, viewport - y, Color.Gray);
                }
            using var session = new ScrollingStitchSession(rounded);
            Check(session.Append(next).Status == ScrollingAppendStatus.Accepted &&
                session.LatestStrip.Height == offset, "Overlap repair leaves the new strip height unchanged");
            using var repaired = session.BuildImage();
            Check(ScrollingCaptureService.FramesIdentical(page, repaired),
                "The next view restores every clipped corner pixel at the join");
        }

        // Exercise an ordinary chat with repeated link text, irregular gaps,
        // a right-aligned bubble, and a temporarily incomplete first render.
        using (var g = Graphics.FromImage(page))
        using (var font = new Font("Segoe UI", 16, GraphicsUnit.Pixel))
        {
            g.Clear(Color.White);
            g.DrawString("The report and charts are ready for review.", font, Brushes.Black, 60, 15);
            g.DrawString("Open preview", font, Brushes.Blue, 60, 95);
            g.FillRectangle(Brushes.WhiteSmoke, 460, 193, 366, 48);
            g.DrawString("Are the labels centered?", font, Brushes.Black, 486, 205);
            g.DrawString("Updated the toolbar and preview.", font, Brushes.Black, 60, 344);
            g.DrawString("Open preview", font, Brushes.Blue, 60, 442);
            g.DrawString("Summary of changes", font, Brushes.Black, 60, 627);
            g.DrawString("One more message below the first view.", font, Brushes.Black, 60, 824);
        }
        foreach (bool completes in new[] { true, false })
        {
            int wheels = 0;
            long clock = 0;
            bool done = false;
            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = () =>
                {
                    if (wheels == 0) return page.Clone(region, page.PixelFormat);
                    if (completes && clock >= 650)
                        return page.Clone(new Rectangle(0, offset, width, viewport), page.PixelFormat);
                    var loading = new Bitmap(width, viewport, page.PixelFormat);
                    using var g = Graphics.FromImage(loading);
                    g.Clear(Color.AliceBlue);
                    g.DrawString("Loading…", SystemFonts.DefaultFont, Brushes.Black, 45, 62);
                    return loading;
                },
                ScrollWheel = _ => { wheels++; return true; },
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                CheckInterruption = () => done ? new ScrollingCaptureInterruption(ScrollingCaptureEndReason.UserStopped, "Finish") : null!,
                ElapsedMilliseconds = () => clock
            };
            using var result = await new ScrollingCaptureService().CaptureSessionAsync(region, driver,
                update => done = update.FrameCount == 2, CancellationToken.None);
            using var original = page.Clone(region, page.PixelFormat);
            Check(completes
                ? wheels == 1 && result.FrameCount == 2 && ScrollingCaptureService.FramesIdentical(page, result.Image)
                : wheels == 2 && result.EndReason == ScrollingCaptureEndReason.NoReliableOverlap &&
                    result.FrameCount == 1 && ScrollingCaptureService.FramesIdentical(original, result.Image),
                completes ? "Delayed chat paint is reread without scrolling back" : "Unverifiable reverse preserves only the first view");
        }
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.White);
            for (int y = 0; y < page.Height; y += 40) g.FillRectangle(Brushes.Black, 55, y, 345, 9);
        }
        using var repeated = page.Clone(region, page.PixelFormat);
        using var shifted = page.Clone(new Rectangle(0, 77, width, viewport), page.PixelFormat);
        using var ambiguous = new ScrollingStitchSession(repeated) { PredictedOffset = 77 };
        Check(ambiguous.Append(shifted).Status == ScrollingAppendStatus.NoReliableOverlap && ambiguous.FrameCount == 1,
            "Even a correct prediction cannot authorize a seam between identical repeated rows");

        using var pattern = new Bitmap(855, 490, page.PixelFormat);
        using (var g = Graphics.FromImage(pattern))
        {
            g.Clear(Color.White);
            foreach (int y in new[] { 0, 44, 89, 135, 212, 221 })
                for (int row = y; row < pattern.Height; row += 260)
                    g.FillRectangle(Brushes.Black, 50, row, 200, 9);
        }
        using var before = pattern.Clone(new Rectangle(0, 0, 855, 450), pattern.PixelFormat);
        using var after = pattern.Clone(new Rectangle(0, 40, 855, 450), pattern.PixelFormat);
        using (var g = Graphics.FromImage(before)) g.FillRectangle(Brushes.Black, 50, 102, 640, 1);
        using var disrupted = new ScrollingStitchSession(before) { PredictedOffset = 300 };
        var outcome = disrupted.Append(after);
        Check(outcome.Status == ScrollingAppendStatus.NoReliableOverlap || outcome.Offset == 40,
            "One temporary line cannot turn a 40 pixel step into a 300 pixel jump");
    }

    private static async Task CheckLongScrollStepsAsync()
    {
        const int width = 855, viewport = 450, height = 2397;
        Check(ScrollingCaptureService.ChooseWheelDelta(120, 120, viewport, .85) == 112 &&
            ScrollingCaptureService.ChooseWheelDelta(120, 120, viewport, 1) == 337 &&
            ScrollingCaptureService.ChooseWheelDelta(120, 120, 794, 1) == 595 &&
            ScrollingCaptureService.ChooseWheelDelta(120, 300, viewport, 1) == 135,
            "Animated content keeps conservative steps and fast wheel targets are scaled down");
        // A 1,000 px viewport with 400 px fixed on each side of a 200 px
        // scrolling body needs 100 px of shared content. At half a pixel per
        // wheel unit a two-notch jump would leave only 80 px of overlap.
        Check(ScrollingCaptureService.ChooseWheelDelta(120, 60, 200, 1, 1000) == 200,
            "Large fixed headers and footers retain the stitcher's minimum overlap");
        using var page = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(page))
        {
            graphics.Clear(Color.White);
            var random = new Random(723);
            for (int y = 0; y < height; y += 20)
            {
                graphics.DrawString($"Message {y:D4}   {random.Next():X8}    capture the entire page",
                    SystemFonts.DefaultFont, Brushes.Black, 12, y);
                graphics.FillRectangle(Brushes.SlateBlue, random.Next(320, 700), y + 3, random.Next(20, 120), 12);
            }
        }
        foreach (string mode in new[] { "Previous 25% step", "Two-notch cap", "Adaptive", "Outline off", "Whole wheel notches", "Adaptive with overshoot", "Small step after idle" })
        {
            int y = 0, wheels = 0, reversals = 0, residual = 0;
            long clock = 0;
            bool finish = false;
            bool previous = mode == "Previous 25% step";
            bool showOutline = !previous && mode != "Outline off";
            bool smallStep = mode == "Small step after idle";
            bool overshoot = mode == "Adaptive with overshoot" || smallStep;
            var strips = new List<Rectangle>();
            var driver = new ScrollingCaptureDriver
            {
                ShowStripAsync = !showOutline ? null! : (strip, token) =>
                {
                    strips.Add(strip);
                    clock += mode == "Two-notch cap" ? 120 : ScrollingCaptureService.StripFeedbackMilliseconds;
                    return Task.CompletedTask;
                },
                ReadFrame = () => page.Clone(new Rectangle(0, y, width, viewport), PixelFormat.Format32bppArgb),
                ScrollWheel = delta =>
                {
                    // One pixel per wheel unit, except a target that accelerates large jumps.
                    // Replay the previous 25% policy through the same sampling and stitching loop.
                    if (previous && wheels > 0) delta = -(viewport / 4);
                    if (mode == "Two-notch cap" && wheels > 0) delta = -240;
                    if (delta > 0) reversals++;
                    if (mode == "Adaptive with overshoot" && wheels == 3)
                        Check(delta == -168, "A 337-unit overshoot retries half the jump without collapsing to a single notch");
                    wheels++;
                    int motion = overshoot && Math.Abs(delta) > 120 ? delta * 2 : delta;
                    if (mode == "Whole wheel notches")
                    {
                        residual += delta;
                        motion = residual / 120 * 120;
                        residual -= motion;
                    }
                    if (smallStep)
                    {
                        // First jump overshoots. Once restored, even an idle
                        // sample must not raise the learned half-notch limit.
                        if (wheels > 3) Check(delta == -60, "Recovery ceiling survives an unchanged frame");
                        motion = wheels <= 2 ? delta * 4 : wheels == 4 ? 0 : delta * 2;
                    }
                    y = Math.Clamp(y - motion, 0, height - viewport);
                    return true;
                },
                CheckInterruption = () => finish
                    ? new ScrollingCaptureInterruption(ScrollingCaptureEndReason.UserStopped, "Finish")
                    : null!,
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => clock
            };
            using var result = await new ScrollingCaptureService().CaptureSessionAsync(
                new Rectangle(0, 0, width, viewport), driver, update => finish = update.Height == height, CancellationToken.None);
            performance.Add(new { Operation = "Long scroll", Mode = mode, Width = width, Height = height,
                Viewport = viewport, Views = result.FrameCount, Wheels = wheels, VirtualMilliseconds = clock, Reversals = reversals });
            Check(result.EndReason == ScrollingCaptureEndReason.UserStopped &&
                ScrollingCaptureService.FramesIdentical(page, result.Image), mode + " preserves every source pixel");
            if (!showOutline) Check(strips.Count == 0, mode + " never flashes a strip");
            else
                Check(strips.Count == result.FrameCount - 1 && strips.All(strip =>
                    strip.X == 0 && strip.Width == width && strip.Top >= 0 && strip.Bottom <= viewport && strip.Height > 0)
                    && strips.Sum(strip => strip.Height) == height - viewport,
                    mode + " flashes once per accepted join and only for newly captured rows");
            Check(previous ? result.FrameCount == 19 : overshoot ? reversals == 1 && result.FrameCount < 19 :
                mode == "Whole wheel notches" ? result.FrameCount == 10 && reversals == 0 :
                mode == "Two-notch cap" ? result.FrameCount == 10 && clock == 3240 :
                result.FrameCount == 8 && clock == (showOutline ? 4480 : 1680), mode + " has the expected step and recovery count");
        }
    }

    // Opt in on an interactive desktop. No screen read, wheel input or clipboard access.
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int ReadWindowStyle(nint handle, int index);
    private static bool IsNativeTopMost(nint handle) => (ReadWindowStyle(handle, -20) & 8) != 0;

    private static int CheckScrollReviewWindow()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var image = new Bitmap(240, 800);
        using (Graphics graphics = Graphics.FromImage(image))
        {
            graphics.Clear(Color.AliceBlue);
            graphics.DrawString("Synthetic scroll review", SystemFonts.DefaultFont, Brushes.Navy, 12, 16);
        }
        using var owner = new Form { Text = "Snip Studio review test", ShowInTaskbar = false };
        owner.Opacity = 0;
        owner.Show();
        if (!ScrollingCaptureService.IsFullyInvisible(owner.Handle)) return 1;
        owner.Opacity = 0.75;
        if (ScrollingCaptureService.IsFullyInvisible(owner.Handle)) return 1;
        owner.Opacity = 1;
        if (ScrollingCaptureService.IsFullyInvisible(owner.Handle)) return 1;
        Console.WriteLine("Zero, partial and full window opacity checks passed.");
        using var outline = new CaptureStripOutline();
        bool activated = false, painted = false;
        outline.Activated += (_, _) => activated = true;
        outline.Paint += (_, _) => painted = true;
        foreach (bool cancel in new[] { false, true })
        {
            using var cancellation = new CancellationTokenSource();
            var strip = owner.RectangleToScreen(new Rectangle(20, 30, 200, 50));
            Application.DoEvents();
            var active = Form.ActiveForm;
            painted = false;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Task flash = outline.FlashAsync(strip, cancellation.Token);
            bool placed = outline.IsShowing && outline.Bounds == strip && IsNativeTopMost(outline.Handle) && active == Form.ActiveForm
                && outline.Region?.IsVisible(1, 1) == true && !outline.Region.IsVisible(100, 25);
            Console.WriteLine($"Expected {strip}, actual {outline.Bounds}, topmost={IsNativeTopMost(outline.Handle)}, " +
                $"visible={outline.IsShowing}, focusStable={active == Form.ActiveForm}, activated={activated}, " +
                $"before={active?.GetType().Name}, after={Form.ActiveForm?.GetType().Name}, painted={painted}, " +
                $"rim={outline.Region?.IsVisible(1, 1)}, center={outline.Region?.IsVisible(100, 25)}");
            if (cancel) cancellation.Cancel();
            while (!flash.IsCompleted && clock.ElapsedMilliseconds < 2000)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }
            Console.WriteLine($"Strip cancel={cancel} placed={placed} hidden={!outline.IsShowing} completed={flash.Status}");
            if ((!cancel && clock.ElapsedMilliseconds < 380) || !placed || activated || !painted || outline.IsShowing || !(cancel ? flash.IsCanceled : flash.IsCompletedSuccessfully)) return 1;
        }
        foreach (var screen in Screen.AllScreens)
        {
            using var review = new ScrollingCaptureReview(image, [400], 2, "Synthetic scrolling preview", false,
                ScrollingReviewAppearance.Light, screen.WorkingArea);
            bool raised = false, placed = false, released = false;
            using var timer = new System.Windows.Forms.Timer { Interval = 1550 };
            review.Shown += (_, _) =>
            {
                raised = review.Visible && review.TopMost && review.ContainsFocus;
                placed = screen.WorkingArea.Contains(review.Bounds);
                timer.Start();
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                released = !review.TopMost;
                review.DialogResult = DialogResult.Cancel;
            };
            review.ShowDialog(owner);
            Console.WriteLine($"Scroll review {screen.Bounds.Size} raised={raised} onScreen={placed} released={released}");
            if (!raised || !placed || !released) return 1;
        }
        return 0;
    }

    private static async Task CheckScrollingFrameTimeoutAsync()
    {
        var region = new Rectangle(0, 0, 160, 240);
        using var first = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppRgb);
        using (Graphics graphics = Graphics.FromImage(first)) graphics.Clear(Color.CornflowerBlue);
        first.SetPixel(5, 13, Color.DarkOrange);
        const string timeoutMessage = "The next display frame took too long.";
        int reads = 0;
        int scrolls = 0;
        long clock = 0;
        var driver = new ScrollingCaptureDriver
        {
            ReadFrame = () => ++reads == 1 ? new Bitmap(first) : throw new TimeoutException(timeoutMessage),
            ScrollWheel = _ => { scrolls++; return true; },
            CheckInterruption = () => null!,
            DelayAsync = (milliseconds, token) =>
            {
                token.ThrowIfCancellationRequested();
                clock += Math.Max(1, milliseconds);
                return Task.CompletedTask;
            },
            ElapsedMilliseconds = () => clock
        };
        var service = new ScrollingCaptureService();
        using ScrollingCaptureResult partial = await service.CaptureSessionAsync(region, driver, _ => { }, CancellationToken.None);
        Check(reads == 2 && scrolls == 1, "The timeout happened after an accepted first view and one scroll request");
        Check(partial.EndReason == ScrollingCaptureEndReason.CaptureFailed && partial.StoppedEarly && partial.FrameCount == 1,
            "A later frame timeout returns an explicitly partial scrolling capture");
        Check(partial.Detail.Contains(timeoutMessage, StringComparison.Ordinal) && partial.Image.Size == region.Size,
            "The scrolling partial result reports the timeout and preserves image dimensions");
        Check(partial.Image.GetPixel(5, 13).ToArgb() == first.GetPixel(5, 13).ToArgb() &&
              partial.Image.GetPixel(100, 200).ToArgb() == first.GetPixel(100, 200).ToArgb(),
            "Accepted pixels remain available for review after a later frame timeout");

        await ExpectAsync<TimeoutException>(() => service.CaptureSessionAsync(region, driver, _ => { }, CancellationToken.None),
            "A first-frame timeout cannot return an uninitialized partial capture");

        reads = 0;
        using var cancellation = new CancellationTokenSource();
        driver.ReadFrame = () =>
        {
            if (++reads == 1) return new Bitmap(first);
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The fixture failed to cancel.");
        };
        await ExpectAsync<OperationCanceledException>(() => service.CaptureSessionAsync(region, driver, _ => { }, cancellation.Token),
            "Cancellation discards accepted scrolling pixels instead of returning a partial result");
    }

    private static void CheckTaskbarCompositorWaits()
    {
        var primary = new IntPtr(101);
        bool visible = true;
        int changes = 0, flushes = 0;
        long clock = 0;
        var operations = new TaskbarVisibilityScope.Operations
        {
            Enumerate = () => [primary],
            Exists = window => window == primary,
            Visible = window => window == primary && visible,
            Primary = window => window == primary,
            Process = _ => 123u,
            ClassName = _ => "Shell_TrayWnd",
            Show = (_, command) => { changes++; visible = command != 0; return true; },
            EnumerationError = () => 0,
            Clock = () => clock,
            Delay = milliseconds => clock += milliseconds,
            Flush = () => flushes++
        };
        foreach (bool bestEffort in new[] { true, false })
        {
            using var scope = TaskbarVisibilityScope.HideWithOperations(keepPrimaryVisible: true, bestEffort, operations);
            scope.VerifyHidden();
            Check(scope.HideConfirmed && scope.Warning.Length == 0 && scope.RestoreAfterCapture().Length == 0 &&
                visible && changes == 0 && flushes == 0 && clock == 0,
                "Keeping the only visible taskbar incurs no shell transitions or compositor waits");
        }
        using var active = TaskbarVisibilityScope.HideWithOperations(keepPrimaryVisible: false, bestEffort: true, operations);
        Check(!visible && changes == 1 && flushes == 1 && active.HideConfirmed,
            "A screenshot that hides the primary taskbar waits for the compositor before reading pixels");
        active.VerifyHidden();
        Check(active.RestoreAfterCapture().Length == 0 && visible && changes == 2 && flushes == 2,
            "A hidden primary taskbar is still restored and flushed exactly once");
    }

    private static void CheckTaskbarRestorationWarning(bool rejectRestoreRequest, bool observeRestoredTaskbar)
    {
        var handle = new IntPtr(202);
        bool visible = true;
        long clock = 0;
        int restorationAttempts = 0, flushes = 0;
        var operations = new TaskbarVisibilityScope.Operations
        {
            Enumerate = () => [handle],
            Visible = window => window == handle && visible,
            Exists = window => window == handle,
            Primary = _ => false,
            Process = _ => 123u,
            ClassName = _ => "Shell_SecondaryTrayWnd",
            Show = (_, command) =>
            {
                if (command == 0) { visible = false; return true; }
                restorationAttempts++;
                if (rejectRestoreRequest) return false;
                visible = observeRestoredTaskbar;
                return true;
            },
            EnumerationError = () => 0,
            Clock = () => clock,
            Delay = milliseconds => clock += milliseconds,
            Flush = () => flushes++
        };
        using var scope = TaskbarVisibilityScope.HideWithOperations(keepPrimaryVisible: true, bestEffort: false, operations);
        Check(!visible && scope.HideConfirmed, "The taskbar fixture entered capture with its secondary taskbar hidden");
        string warning = scope.RestoreAfterCapture();
        if (observeRestoredTaskbar)
            Check(visible && warning.Length == 0 && restorationAttempts == 1,
                "Successful taskbar restoration finishes without a warning");
        else
            Check(!visible && warning.Contains(rejectRestoreRequest ? "queue restoration" : "were restored", StringComparison.Ordinal) &&
                  restorationAttempts == 2,
                "An unsuccessful taskbar restoration returns its specific warning after the bounded retry");
        int attempts = restorationAttempts;
        scope.Dispose();
        Check(restorationAttempts == attempts, "Disposing a completed taskbar restoration does not retry or override its capture result");
        Check(flushes == (observeRestoredTaskbar ? 2 : 1),
            "A secondary taskbar flushes after hiding and once after confirmed restoration");
    }
}
