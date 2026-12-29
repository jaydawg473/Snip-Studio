using SnipStudio.WinUI.Backend;

namespace SnipStudio.WinUI;

internal readonly record struct DirectCapture(bool Recording, int Seconds)
{
    internal static bool NeedsAnotherEditor(bool hasImage, DesktopPreferences settings) =>
        hasImage && settings.CaptureInNewWindow;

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
        ShowScrollStripOutline = preferences.ShowScrollStripOutline,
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

    // A background listener should stay out of the way on Escape and
    // when another window receives the snip. Always surface a failure.
    internal static bool RevealAfterCapture(bool wasVisible, bool captured, bool newWindow, bool failed) =>
        wasVisible || failed || (captured && !newWindow);

    // Only a standalone, unused setup bar participates in group discard.
    // Never close a live session or a review just because it has no editor.
    internal static bool CanDiscardSetup(bool fromTaskbar, bool canCloseWithoutPrompt, bool started, bool hasVideo) =>
        fromTaskbar && canCloseWithoutPrompt && !started && !hasVideo;

    internal static bool IsOutlineWindow(int extendedStyle)
    {
        // RecordingBoundary.BoundaryStrip uses NOACTIVATE, TOOLWINDOW,
        // TRANSPARENT and LAYERED together. Recorder controls can be topmost.
        const int outline = 0x08000000 | 0x00000080 | 0x00000020 | 0x00080000;
        return (extendedStyle & outline) == outline;
    }
}
