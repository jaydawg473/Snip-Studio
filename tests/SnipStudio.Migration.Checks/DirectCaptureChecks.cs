using SnipStudio.WinUI;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckDirectCaptureAsync()
    {
        var settings = new DesktopPreferences
        {
            LastScreenshotCaptureKind = CaptureKind.Freeform, CaptureDelaySeconds = 10,
            HideTaskbars = true, KeepPrimaryTaskbarVisible = false, UseHdrColorCorrection = true,
            AddScreenshotBorder = true, ScreenshotBorderArgb = 0xFF234567, ScreenshotBorderWidth = 5
        };
        var png = new CapturedImage([1, 2, 3], 2, 2);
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
                var launch = action.RunAsync(() => settings, input =>
                {
                    Check(!video, "Screenshot overlay only for screenshot tasks");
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
        var existing = DirectCapture.CreateRequest(settings, CaptureKind.Window, 5, 42, true, [66, 77]);
        Check(existing.OwnerWindow == 42 && existing.KeepOwnerVisible && existing.Kind == CaptureKind.Window &&
            existing.AdditionalWindowsToHide.SequenceEqual(new nint[] { 66, 77 }) && settings.CaptureDelaySeconds == 10,
            "Retain editor visibility controls and leave saved delay unchanged");
        var error = new IOException("Simulated capture failure");
        Exception? reported = null;
        bool shown = await new DirectCapture(false, 0).RunAsync(() => settings,
            _ => Task.FromException<CapturedImage?>(error), _ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException(),
            failure => reported = failure);
        Check(shown && ReferenceEquals(reported, error), "Show the actual failure without opening a fake capture");
    }
}
