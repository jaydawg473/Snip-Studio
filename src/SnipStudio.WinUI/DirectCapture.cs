using SnipStudio.WinUI.Backend;

namespace SnipStudio.WinUI;

internal readonly record struct DirectCapture(bool Recording, int Seconds)
{
    internal static bool TryParse(string[] args, out DirectCapture action)
    {
        if (DesktopJumpList.TryGetCaptureDelay(args, out int screenshot))
        {
            action = new DirectCapture(false, screenshot);
            return true;
        }
        if (DesktopJumpList.TryGetRecordingDelay(args, out int video))
        {
            action = new DirectCapture(true, video);
            return true;
        }
        action = default;
        return false;
    }

    // A taskbar launch has no existing document or owner HWND. Keep
    // selection separate from constructing and activating the first editor.
    internal async Task<bool> RunAsync(Func<DesktopPreferences> load,
        Func<CaptureRequest, Task<CapturedImage?>> select,
        Func<CaptureRequest, Task<CaptureRectangle?>> selectRecording,
        Func<CapturedImage, Task> open, Action<DesktopPreferences, CaptureRectangle, int> record,
        Action<Exception> reportFailure)
    {
        CapturedImage? capture;
        try
        {
            var preferences = load();
            if (Recording)
            {
                // The video countdown starts at Start, after the area and
                // audio have been chosen. Never also delay the selection.
                var area = await selectRecording(CreateRecordingRequest(preferences, CaptureKind.Rectangle));
                if (area is not { } chosen) return false;
                record(preferences, chosen, Seconds);
                return true;
            }
            capture = await select(CreateRequest(preferences, preferences.LastScreenshotCaptureKind, Seconds));
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception failure) when (failure is not OutOfMemoryException and not AccessViolationException)
        {
            reportFailure(failure);
            return true;
        }
        if (capture is null) return false;
        await open(capture);
        return true;
    }

    internal static CaptureRequest CreateRequest(DesktopPreferences preferences, CaptureKind kind, int seconds,
        nint owner = default, bool keepVisible = false, IReadOnlyList<nint>? hidden = null) => new()
    {
        Kind = kind,
        DelaySeconds = seconds,
        OwnerWindow = owner,
        KeepOwnerVisible = keepVisible,
        AdditionalWindowsToHide = hidden ?? Array.Empty<nint>(),
        UseHdrColorCorrection = preferences.UseHdrColorCorrection,
        HideTaskbars = preferences.HideTaskbars,
        KeepPrimaryTaskbarVisible = preferences.KeepPrimaryTaskbarVisible,
        ScreenshotBorderArgb = preferences.AddScreenshotBorder ? preferences.ScreenshotBorderArgb : null,
        ScreenshotBorderWidth = preferences.ScreenshotBorderWidth
    };

    internal static CaptureRequest CreateRecordingRequest(DesktopPreferences preferences, CaptureKind kind,
        nint owner = default, IReadOnlyList<nint>? hidden = null) => new()
    {
        Kind = kind,
        OwnerWindow = owner,
        AdditionalWindowsToHide = hidden ?? Array.Empty<nint>(),
        HideTaskbars = preferences.HideTaskbars,
        KeepPrimaryTaskbarVisible = preferences.KeepPrimaryTaskbarVisible
    };
}
