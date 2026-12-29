using SnipStudio.WinUI;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckDirectCaptureAsync()
    {
        Check(Enumerable.Range(0, 8).Where(id => DesktopIntegrationService.TrayCommandNeedsEditor((uint)id))
            .SequenceEqual(new[] { 1, 5, 7 }),
            "Only Open, the in-editor update dialog and Print Screen status need a visible editor");
        Check(!DirectCapture.RevealAfterCapture(false, false, false, false) &&
            !DirectCapture.RevealAfterCapture(false, true, true, false) &&
            DirectCapture.RevealAfterCapture(false, true, false, false) &&
            DirectCapture.RevealAfterCapture(true, false, false, false) &&
            DirectCapture.RevealAfterCapture(false, false, false, true),
            "Keep a hidden listener hidden after cancel or a separate handoff, but show the result or error");
        foreach (var (delay, available, calls, accepted) in new[] {
            (0, true, 1, 1), (3, true, 1, 1), (5, true, 1, 1), (10, true, 1, 1),
            (3, false, 1, 0), (255, true, 0, 0) })
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var server = new System.IO.Pipes.NamedPipeServerStream(
                "AutomationForge.SnipStudio.Screenshot." + Environment.ProcessId, System.IO.Pipes.PipeDirection.InOut,
                1, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
            int count = 0;
            Task receive = TaskbarEditorCloseRequest.ReceiveScreenshotAsync((uint)Environment.ProcessId, value =>
            {
                count++;
                return value == delay && available;
            });
            await server.WaitForConnectionAsync(limit.Token);
            await server.WriteAsync(new byte[] { (byte)delay }, limit.Token);
            byte[] answer = new byte[1];
            await server.ReadExactlyAsync(answer, limit.Token);
            await receive;
            Check(count == calls && answer[0] == accepted, $"Taskbar screenshot delay {delay}, available {available}");
        }

        var windows = new DesktopPreferences();
        Check(!DirectCapture.NeedsAnotherEditor(true, windows), "New and Ctrl+N reuse the current editor by default");
        windows.CaptureInNewWindow = true;
        Check(!DirectCapture.NeedsAnotherEditor(false, windows) && DirectCapture.NeedsAnotherEditor(true, windows),
            "Separate windows preserve a snip without opening an extra blank editor");
        windows.CaptureInNewWindow = false;
        Check(!DirectCapture.NeedsAnotherEditor(true, windows), "Switching separate windows off restores reuse");
        var settings = new DesktopPreferences
        {
            LastScreenshotCaptureKind = CaptureKind.Freeform, CaptureDelaySeconds = 10,
            HideTaskbars = true, KeepPrimaryTaskbarVisible = false, UseHdrColorCorrection = true,
            AddScreenshotBorder = true, ScreenshotBorderArgb = 0xFF234567, ScreenshotBorderWidth = 5
        };
        var png = new CapturedImage([1, 2, 3], 2, 2);
        var remembered = new DesktopPreferences { Theme = "Dark", CaptureDelaySeconds = 10 };
        Check(ScreenshotMode.TrySelect("Scrolling", false, out var chosen) && chosen.Scrolling &&
            chosen.Kind == CaptureKind.Rectangle && chosen.Tag == "Scrolling", "Scrolling is a distinct selection from rectangle");
        chosen.ApplyTo(remembered);
        Check(ScreenshotMode.From(remembered) == chosen && !ScreenshotMode.TrySelect("Scrolling", true, out _) &&
            !ScreenshotMode.TrySelect("0", false, out _) && !ScreenshotMode.TrySelect("Unknown", false, out _),
            "Only screenshot mode accepts scrolling and delay tags cannot select a shape");
        foreach (var kind in Enum.GetValues<CaptureKind>())
        {
            Check(ScreenshotMode.TrySelect(kind.ToString(), false, out var shape) && shape.Kind == kind &&
                !shape.Scrolling && shape.Tag == kind.ToString(), $"Switch from scrolling to {kind}");
            Check(ScreenshotMode.TrySelect(kind.ToString(), true, out _) == (kind is CaptureKind.Rectangle or CaptureKind.Window),
                $"Recording picker availability for {kind}");
        }
        foreach (int seconds in new[] { 0, 3 })
        {
            int starts = 0, results = 0;
            bool completed = await new DirectCapture(false, seconds).RunAsync(() => remembered,
                (request, scrolling, theme) =>
                {
                    starts++;
                    Check(scrolling && theme == "Dark" && request.Kind == CaptureKind.Rectangle &&
                        request.AllowScreenshotModeChange && request.DelaySeconds == seconds, "Quick screenshot uses saved scrolling mode and its requested timer");
                    return Task.FromResult<CapturedImage?>(seconds == 0 ? png with { IsScrolling = true } : null);
                }, _ => throw new InvalidOperationException(), image =>
                {
                    Check(image.IsScrolling, "Scrolling handoff preserves actual mode even with only one frame");
                    results++;
                    return Task.CompletedTask;
                }, (_, _, _) => throw new InvalidOperationException(), failure => throw failure);
            Check(starts == 1 && results == (seconds == 0 ? 1 : 0) && completed == (seconds == 0) &&
                remembered.LastScreenshotScrolling && remembered.CaptureDelaySeconds == 10, "Finish or cancel a scrolling task without changing preferences");
        }
        var region = new CaptureRectangle(-500, 200, 300, 140);
        foreach (var (video, delay, args) in new (bool, int, string[])[]
        {
            (false, 0, ["studio", "--capture", "0"]),
            (false, 3, ["studio", "--capture", "3"]),
            (true, 0, ["studio", "--record"]),
            (true, 3, ["studio", "--record", "3"]),
            (false, 5, ["studio", "--capture", "--delay", "5"]),
            (false, 10, ["studio", "--capture", "10"])
        })
        {
            Check(DirectCapture.TryParse(args, out var action) && action == new DirectCapture(video, delay),
                "Route the taskbar entry before constructing the main window");
            foreach (bool canceled in new[] { false, true })
            {
                var selection = new TaskCompletionSource<CapturedImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var area = new TaskCompletionSource<CaptureRectangle?>(TaskCreationOptions.RunContinuationsAsynchronously);
                CaptureRequest? request = null;
                int selections = 0, opened = 0;
                var launch = action.RunAsync(() => settings, (input, scrolling, theme) =>
                {
                    Check(!video && !scrolling && theme == settings.Theme, "Screenshot overlay only for screenshot tasks");
                    request = input;
                    selections++;
                    return selection.Task;
                }, input =>
                {
                    Check(video, "Recording overlay only for recording tasks");
                    request = input;
                    selections++;
                    return area.Task;
                }, image =>
                {
                    Check(!video && ReferenceEquals(image, png), "Hand off the original image once");
                    opened++;
                    return Task.CompletedTask;
                }, (preferences, selected, seconds) =>
                {
                    Check(video && ReferenceEquals(preferences, settings) && selected == region && seconds == delay,
                        "Recorder receives selected monitor coordinates and requested Start delay");
                    opened++;
                }, failure => throw new InvalidOperationException("Unexpected capture failure", failure));

                Check(selections == 1 && opened == 0 && !launch.IsCompleted &&
                    request is { OwnerWindow: 0, HideTaskbars: true, KeepPrimaryTaskbarVisible: false } &&
                    request.AdditionalWindowsToHide.Count == 0,
                    "Wait for selection without constructing, hiding or activating an editor");
                if (video)
                {
                    Check(request!.Kind == CaptureKind.Rectangle && request.DelaySeconds == 0,
                        "Video countdown must not delay selection");
                    area.SetResult(canceled ? null : region);
                }
                else
                {
                    Check(request!.Kind == CaptureKind.Freeform && request.AllowScreenshotModeChange &&
                        request.DelaySeconds == delay && request.UseHdrColorCorrection &&
                        request.ScreenshotBorderArgb == 0xFF234567 && request.ScreenshotBorderWidth == 5,
                        "Taskbar overrides only screenshot delay, retaining settings and the mode bar");
                    selection.SetResult(canceled ? null : png);
                }
                Check(await launch == !canceled && opened == (canceled ? 0 : 1),
                    "Canceled tasks exit without an editor and successful tasks open one result");
            }
        }

        foreach (string argument in new[] { "--close-all-without-saving", "--refresh-taskbar", "--background", "test.png" })
            Check(!DirectCapture.TryParse(["studio", argument], out _), "Do not redirect existing noncapture commands");
        Check(!DirectCapture.TryParse(["studio", "--record", "8"], out _) &&
            !DirectCapture.TryParse(["studio", "--capture", "3", "extra"], out _),
            "Malformed commands cannot trigger a quick capture");
        var editor = DirectCapture.CreateRequest(settings, CaptureKind.Rectangle, 0, 42, fromEditorNew: true);
        var shell = DirectCapture.CreateRequest(settings, CaptureKind.Rectangle, 0, 42);
        Check(!CaptureCoordinator.NeedsTransitionWait(editor, true, true) &&
            CaptureCoordinator.NeedsTransitionWait(shell, true, true),
            "Only direct editor New skips the animation grace even when taskbar dispatch reuses the same window");
        var existing = DirectCapture.CreateRequest(settings, CaptureKind.Window, 5, 42, true, [66, 77]);
        Check(existing.OwnerWindow == 42 && existing.KeepOwnerVisible && existing.Kind == CaptureKind.Window &&
            existing.AdditionalWindowsToHide.SequenceEqual(new nint[] { 66, 77 }) && settings.CaptureDelaySeconds == 10,
            "Retain editor visibility controls and leave saved delay unchanged");
        var error = new IOException("Simulated capture failure");
        Exception? reported = null;
        bool shown = await new DirectCapture(false, 0).RunAsync(() => settings,
            (_, _, _) => Task.FromException<CapturedImage?>(error), _ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(),
            failure => reported = failure);
        Check(shown && ReferenceEquals(reported, error), "Show the actual failure without opening a fake capture");
        Check(DirectCapture.CanDiscardSetup(true, true, false, false) &&
            !DirectCapture.CanDiscardSetup(false, true, false, false) &&
            !DirectCapture.CanDiscardSetup(true, false, false, false) &&
            !DirectCapture.CanDiscardSetup(true, true, true, false) &&
            !DirectCapture.CanDiscardSetup(true, true, false, true),
            "Group discard closes only unused standalone bars and keeps busy sessions and video reviews");
        Check(DirectCapture.IsOutlineWindow(0x080800A8) &&
            !DirectCapture.IsOutlineWindow(0x00000008) && !DirectCapture.IsOutlineWindow(0x08080088),
            "Transparent boundary strips cannot consume recorder close requests or suppress real topmost controls");

        reported = null;
        bool handled = await new DirectCapture(true, 0).RunAsync(() => settings,
            (_, _, _) => throw new InvalidOperationException(), _ => Task.FromResult<CaptureRectangle?>(region),
            _ => throw new InvalidOperationException(), (_, _, _) => throw error, failure => reported = failure);
        Check(handled && ReferenceEquals(reported, error), "A failed recorder handoff shows a recoverable error");
    }
}
