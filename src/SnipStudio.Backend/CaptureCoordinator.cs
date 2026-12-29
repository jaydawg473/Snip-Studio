#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SnipStudio.WinUI.Backend;

/// <summary>
/// Owns one capture at a time, including selection, hidden-window lifetime and
/// bitmap disposal. The legacy pixel overlay and stitcher run on an isolated
/// STA with a real WinForms message pump, never on the WinUI dispatcher.
/// No executable, global input hook or security setting is created/changed.
/// </summary>
public static partial class CaptureCoordinator
{
    private static readonly SemaphoreSlim captureGate = new(1, 1);
    private static readonly object flushGate = new();
    private static Task<int>? compositorFlush;

    public static Task<CapturedImage?> CaptureAsync(CaptureRequest request, CancellationToken cancellationToken = default) =>
        CaptureCoreAsync(request, false, null, null, cancellationToken, null);

    public static Task<CapturedImage?> CaptureInteractiveAsync(CaptureRequest request, bool startScrolling,
        ScrollingReviewAppearance appearance, IProgress<CaptureProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        CaptureCoreAsync(request, startScrolling, progress, null, cancellationToken, appearance);

    public static Task<CaptureRectangle?> SelectRecordingRegionAsync(CaptureRequest request, CancellationToken cancellationToken = default) =>
        SelectRecordingRegionAsync(request, null, cancellationToken);

    public static Task<CaptureRectangle?> AdjustRecordingRegionAsync(nint ownerWindow, RecordingRegion initialRegion,
        CancellationToken cancellationToken = default)
    {
        if (initialRegion.Width < 2 || initialRegion.Height < 2)
            throw new ArgumentException("Select a recording area at least 2 × 2 pixels.", nameof(initialRegion));
        return SelectRecordingRegionAsync(new CaptureRequest { OwnerWindow = ownerWindow }, initialRegion, cancellationToken);
    }

    private static Task<CaptureRectangle?> SelectRecordingRegionAsync(CaptureRequest request, RecordingRegion? initialRegion,
        CancellationToken cancellationToken)
    {
        Validate(request, recording: true);
        return RunOnCaptureThreadAsync<CaptureRectangle?>(async token =>
        {
            using var windows = await HiddenCaptureWindows.HideAsync(request, token);
            if (!await WaitForDelayAsync(request.DelaySeconds, token)) return null;
            await SettleCompositorAsync(token, windows.WaitForTransition);
            using var options = new CaptureOptionScope(request, token);
            ValidateDesktopSize();
            Rectangle? bounds = initialRegion is { } selected
                ? global::SnipStudio.CaptureService.AdjustRecordingRegion(selected.Rectangle)
                : global::SnipStudio.CaptureService.SelectRecordingRegion(ToLegacyMode(request.Kind),
                    request.HideTaskbars, request.KeepPrimaryTaskbarVisible);
            token.ThrowIfCancellationRequested();
            return bounds is { } region ? new CaptureRectangle(region.X, region.Y, region.Width, region.Height) : null;
        }, cancellationToken);
    }

    public static Task<CapturedImage?> CaptureScrollingAsync(CaptureRequest request,
        IProgress<CaptureProgress>? progress = null, Func<bool>? finishRequested = null,
        CancellationToken cancellationToken = default, ScrollingReviewAppearance? previewAppearance = null) =>
        CaptureCoreAsync(request, true, progress, finishRequested, cancellationToken, previewAppearance);

    private static Task<CapturedImage?> CaptureCoreAsync(CaptureRequest request, bool startScrolling,
        IProgress<CaptureProgress>? progress, Func<bool>? finishRequested,
        CancellationToken cancellationToken, ScrollingReviewAppearance? previewAppearance)
    {
        Validate(request, recording: false);
        return RunOnCaptureThreadAsync(async token =>
        {
            using var windows = await HiddenCaptureWindows.HideAsync(request, token);
            if (!await WaitForDelayAsync(request.DelaySeconds, token)) return null;
            await SettleCompositorAsync(token, windows.WaitForTransition);
            using var options = new CaptureOptionScope(request, token);
            ValidateDesktopSize();
            token.ThrowIfCancellationRequested();
            Rectangle? chosen = null;
            string? pickerWarning = null;
            // The picker returns either frozen screenshot pixels or a live region.
            // Keep the same capture lease, hidden windows and countdown for both.
            if (request.AllowScreenshotModeChange && previewAppearance.HasValue)
            {
                var mode = startScrolling ? global::SnipStudio.CaptureMode.Scrolling : ToLegacyMode(request.Kind);
                using Bitmap? image = global::SnipStudio.CaptureService.CaptureWithWarnings(
                    mode, out pickerWarning, true, out chosen);
                token.ThrowIfCancellationRequested();
                if (image != null)
                    return await EncodeAsync(image, request, 1, pickerWarning, false, token);
            }
            else if (startScrolling)
                chosen = global::SnipStudio.CaptureService.SelectScrollingRegion(request.HideTaskbars, request.KeepPrimaryTaskbarVisible);
            else
            {
                using Bitmap? image = global::SnipStudio.CaptureService.CaptureWithWarnings(
                    ToLegacyMode(request.Kind), out string selectionWarning, request.AllowScreenshotModeChange);
                token.ThrowIfCancellationRequested();
                return image is null ? null : await EncodeAsync(image, request, 1, selectionWarning, false, token);
            }
            token.ThrowIfCancellationRequested();
            if (chosen is not { } region) return null;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var controller = new CaptureSessionHud(region, linked);
            using var outline = request.ShowScrollStripOutline ? new CaptureStripOutline() : null;
            controller.Show();
            using var taskbars = request.HideTaskbars
                ? global::SnipStudio.TaskbarVisibilityScope.Hide(request.KeepPrimaryTaskbarVisible) : null;
            var service = CreateScrollingService(region, controller, outline, taskbars, linked.Token);
            if (previewAppearance.HasValue) service.FindVisibleBottom = VisibleTextExtent.FindBottom;
            using var result = await service.CaptureAsync(region, update =>
            {
                controller.UpdateProgress(update.FrameCount, update.Height, update.Status);
                progress?.Report(new CaptureProgress(update.FrameCount, update.Height, update.Status));
            }, () => controller.FinishRequested || (finishRequested?.Invoke() ?? false), linked.Token);
            if (result.EndReason == global::SnipStudio.ScrollingCaptureEndReason.EscapePressed)
                throw new OperationCanceledException("Scrolling capture canceled with Escape.", token);
            controller.FinishAndClose();
            linked.Token.ThrowIfCancellationRequested();
            string? restoreWarning = taskbars?.RestoreAfterCapture();
            string detail = result.VisibleExtension == null ? result.Detail :
                (result.EndReason == global::SnipStudio.ScrollingCaptureEndReason.ScrollingStalled
                    ? "Scrolling stopped. The end of the page wasn't confirmed."
                    : result.Detail) + " Review the extra text below the box and choose whether to include it.";
            string warning = string.IsNullOrEmpty(restoreWarning) ? detail : detail + " " + restoreWarning;
            if (!string.IsNullOrEmpty(pickerWarning)) warning = pickerWarning + " " + warning;
            Bitmap selected = result.Image;
            if (previewAppearance is { } appearance)
            {
                windows.Dispose();
                linked.Token.ThrowIfCancellationRequested();
                using var preview = new ScrollingCaptureReview(result.Image, result.JoinRows, result.FrameCount,
                    warning, result.StoppedEarly, appearance, region, result.VisibleExtension);
                DialogResult answer = request.OwnerWindow == 0
                    ? preview.ShowDialog()
                    : preview.ShowDialog(new CaptureWindowOwner(request.OwnerWindow));
                linked.Token.ThrowIfCancellationRequested();
                if (answer != DialogResult.OK) return null;
                selected = preview.SelectedImage;
                if (result.VisibleExtension != null)
                    warning = warning.Replace(detail, selected == result.Image
                        ? "Kept the capture without extra text below the last view. The end of the page wasn't confirmed."
                        : "Included the visible text below the selection. The end of the page wasn't confirmed.");
            }
            var encoded = await EncodeAsync(selected, request, result.FrameCount, warning, result.StoppedEarly, linked.Token);
            return encoded with { IsScrolling = true };
        }, cancellationToken);
    }

    internal static global::SnipStudio.ScrollingCaptureService CreateScrollingService(Rectangle region,
        CaptureSessionHud controller, CaptureStripOutline? outline, global::SnipStudio.TaskbarVisibilityScope? taskbars,
        CancellationToken token)
    {
        bool outlineWasShown = false;
        return new global::SnipStudio.ScrollingCaptureService(bounds =>
        {
            token.ThrowIfCancellationRequested();
            // Older Windows builds may not support capture exclusion.
            // Always hide an intersecting HUD for the actual pixel read.
            Rectangle occupied = controller.Bounds;
            occupied.Inflate(16, 16);
            bool hideHud = controller.Visible && occupied.IntersectsWith(bounds);
            if (hideHud) controller.Hide();
            try
            {
                if (hideHud || outlineWasShown)
                {
                    FlushCompositionBounded();
                    outlineWasShown = false;
                }
                taskbars?.VerifyHidden();
                return global::SnipStudio.CaptureService.CaptureRegion(bounds);
            }
            finally { if (hideHud && !controller.IsDisposed) controller.Show(); }
        }, controller.Handle)
        {
            ShowStripAsync = outline is null ? null : (strip, cancellation) =>
            {
                strip.Offset(region.Location);
                outlineWasShown = true;
                return outline.FlashAsync(strip, cancellation);
            }
        };
    }

    private static async Task<CapturedImage> EncodeAsync(Bitmap image, CaptureRequest request, int frameCount, string? warning,
        bool stoppedEarly, CancellationToken token)
    {
        // The capture thread owns the bitmap until this awaited encoder ends.
        int width = image.Width, height = image.Height;
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (request.ScreenshotBorderArgb is uint borderArgb)
            {
                using var graphics = Graphics.FromImage(image);
                using var pen = new Pen(Color.FromArgb(unchecked((int)borderArgb)), request.ScreenshotBorderWidth)
                {
                    Alignment = PenAlignment.Inset
                };
                graphics.DrawRectangle(pen, 0, 0, width - 1, height - 1);
            }
            using var bytes = new MemoryStream();
            image.Save(bytes, ImageFormat.Png);
            token.ThrowIfCancellationRequested();
            return new CapturedImage(bytes.ToArray(), width, height, frameCount,
                string.IsNullOrWhiteSpace(warning) ? null : warning, stoppedEarly);
        }, CancellationToken.None);
    }

    private static Task<T> RunOnCaptureThreadAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!captureGate.Wait(0)) throw new InvalidOperationException("Another capture is already in progress. Finish or cancel it first.");
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            T result = default!;
            Exception? error = null;
            try
            {
                using var dispatcher = new Control();
                _ = dispatcher.Handle;
                using var context = new ApplicationContext();
                using var synchronization = new WindowsFormsSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(synchronization);
                using var registration = token.Register(() =>
                {
                    try
                    {
                        if (!dispatcher.IsDisposed && dispatcher.IsHandleCreated)
                            dispatcher.BeginInvoke((Action)CloseSelectionOverlays);
                    }
                    catch (InvalidOperationException) { /* The private dispatcher already exited. */ }
                });
                dispatcher.BeginInvoke((Action)(async () =>
                {
                    try { token.ThrowIfCancellationRequested(); result = await action(token); }
                    catch (Exception exception) { error = exception; }
                    finally { context.ExitThread(); }
                }));
                Application.Run(context);
            }
            catch (Exception exception) { error ??= exception; }
            finally
            {
                captureGate.Release();
                if (error is OperationCanceledException cancellation)
                    completion.TrySetCanceled(cancellation.CancellationToken.IsCancellationRequested ? cancellation.CancellationToken : new CancellationToken(true));
                else if (error is not null) completion.TrySetException(error);
                else completion.TrySetResult(result);
            }
        }) { IsBackground = true, Name = "Snip Studio capture STA" };
        try { thread.SetApartmentState(ApartmentState.STA); thread.Start(); }
        catch { captureGate.Release(); throw; }
        return completion.Task;
    }

    private static void CloseSelectionOverlays()
    {
        // Application.OpenForms can contain windows on other application threads.
        // Close only these capture overlay types on this exact private STA.
        var forms = new List<Form>();
        foreach (Form form in Application.OpenForms) forms.Add(form);
        foreach (Form? form in forms)
            if (form is not null && !form.IsDisposed && !form.InvokeRequired &&
                (form is global::SnipStudio.CaptureOverlay || form is CaptureDelayHud || form is CaptureSessionHud ||
                    form is ScrollingCaptureReview))
                form.Close();
    }

    private static async Task<bool> WaitForDelayAsync(int seconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (seconds == 0) return true;
        using var hud = new CaptureDelayHud(seconds);
        hud.Show();
        var clock = Stopwatch.StartNew();
        bool finished = await RunCaptureCountdownAsync(seconds, () => clock.Elapsed.TotalSeconds,
            () => hud.IsDisposed || hud.CancelRequested, (remaining, cancellationToken) =>
            {
                hud.SetSeconds(remaining);
                return Task.Delay(70, cancellationToken);
            }, token);
        token.ThrowIfCancellationRequested();
        if (!finished || hud.IsDisposed || hud.CancelRequested) return false;
        hud.FinishAndClose();
        // The capture path settles the compositor after this method returns.
        return true;
    }

    internal static async Task<bool> RunCaptureCountdownAsync(int seconds, Func<double> elapsedSeconds,
        Func<bool> canceledByUser, Func<int, CancellationToken, Task> updateAndWait, CancellationToken token)
    {
        while (true)
        {
            // A cancel handled during the final wait takes priority over the elapsed deadline.
            token.ThrowIfCancellationRequested();
            if (canceledByUser()) return false;
            double remaining = seconds - elapsedSeconds();
            if (remaining <= 0) return true;
            await updateAndWait((int)Math.Ceiling(remaining), token);
        }
    }

    private static void Validate(CaptureRequest request, bool recording)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Kind)) throw new ArgumentOutOfRangeException(nameof(request), "Choose a supported capture mode.");
        if (request.DelaySeconds is < 0 or > 10) throw new ArgumentOutOfRangeException(nameof(request), "Capture delay must be between zero and ten seconds.");
        if (request.ScreenshotBorderArgb is not null && request.ScreenshotBorderWidth is (< 1 or > 20))
            throw new ArgumentOutOfRangeException(nameof(request), "Screenshot border width must be between one and twenty pixels.");
        if (recording && request.Kind is not CaptureKind.Rectangle and not CaptureKind.Window)
            throw new ArgumentException("Choose Rectangle or Window for a recording region.", nameof(request));
        HiddenCaptureOwner.ValidateWindow(request.OwnerWindow);
        ArgumentNullException.ThrowIfNull(request.AdditionalWindowsToHide);
        foreach (nint window in request.AdditionalWindowsToHide) HiddenCaptureOwner.ValidateWindow(window);
    }

    private static void ValidateDesktopSize()
    {
        Rectangle bounds = SystemInformation.VirtualScreen;
        if (bounds.Width < 1 || bounds.Height < 1) throw new InvalidOperationException("No desktop is available to capture.");
        if (bounds.Width > 32768 || bounds.Height > 32768 || (long)bounds.Width * bounds.Height > 64L * 1024 * 1024)
            throw new InvalidOperationException("The connected desktop exceeds the 64-megapixel capture limit. Reduce the display layout or resolution before capturing.");
    }

    private static global::SnipStudio.CaptureMode ToLegacyMode(CaptureKind kind) => kind switch
    {
        CaptureKind.Rectangle => global::SnipStudio.CaptureMode.Rectangle,
        CaptureKind.Freeform => global::SnipStudio.CaptureMode.Freeform,
        CaptureKind.Window => global::SnipStudio.CaptureMode.Window,
        CaptureKind.Monitor => global::SnipStudio.CaptureMode.FullScreen,
        CaptureKind.AllMonitors => global::SnipStudio.CaptureMode.AllMonitors,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    // A visible editor can be hidden without an animation. Shell menus and
    // the countdown HUD have their own transitions that we cannot suppress.
    internal static bool NeedsTransitionWait(CaptureRequest request, bool hidVisibleOwner, bool transitionsSuppressed) =>
        !request.FromEditorNew || request.DelaySeconds != 0 || request.KeepOwnerVisible || request.OwnerWindow == 0 ||
        !hidVisibleOwner || !transitionsSuppressed;

    internal static Task SettleCompositorAsync(CancellationToken token, bool waitForTransition) =>
        WaitForFreshFrameAsync(token, waitForTransition, QueueFlush, Task.Delay);

    internal static async Task WaitForFreshFrameAsync(CancellationToken token, bool waitForTransition,
        Func<(Task<int> Frame, bool Fresh)> queue, Func<int, CancellationToken, Task> delay)
    {
        const int animationGraceMs = 220;
        token.ThrowIfCancellationRequested();
        if (waitForTransition) await delay(animationGraceMs, token);
        var started = Stopwatch.GetTimestamp();
        int result;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var (frame, fresh) = queue();
            var remaining = TimeSpan.FromSeconds(2) - Stopwatch.GetElapsedTime(started);
            try
            {
                if (remaining <= TimeSpan.Zero) throw new TimeoutException();
                result = await frame.WaitAsync(remaining, token);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException("The Windows compositor did not settle within two seconds. Your previous image is kept.");
            }
            // A canceled capture may still have a native flush in flight.
            // Drain it before requesting a frame that follows this window hide.
            if (fresh) break;
        }
        if (result != 0 && !waitForTransition) await delay(animationGraceMs, token);
        token.ThrowIfCancellationRequested();
    }

    private static (Task<int> Frame, bool Fresh) QueueFlush()
    {
        lock (flushGate)
        {
            if (compositorFlush is { IsCompleted: false }) return (compositorFlush, false);
            compositorFlush = Task.Run(FlushComposition);
            return (compositorFlush, true);
        }
    }

    private static int FlushComposition()
    {
        try { return DwmFlush(); }
        // A positive status allows the legacy synchronous path to continue,
        // while requesting the full grace period for an immediate screenshot.
        catch (DllNotFoundException) { return 1; }
        catch (EntryPointNotFoundException) { return 1; }
    }

    private static void FlushCompositionBounded()
    {
        Task<int> pending;
        lock (flushGate)
        {
            if (compositorFlush is null || compositorFlush.IsCompleted)
                compositorFlush = Task.Run(FlushComposition);
            pending = compositorFlush;
        }
        if (!pending.Wait(TimeSpan.FromSeconds(2)))
            throw new TimeoutException("The Windows compositor did not settle before reading the selected region.");
        int result = pending.GetAwaiter().GetResult();
        if (result < 0)
            throw new InvalidOperationException("The Windows compositor could not finish preparing the next scrolling view.",
                Marshal.GetExceptionForHR(result));
    }

    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    private sealed class CaptureOptionScope : IDisposable
    {
        private readonly bool hdr = global::SnipStudio.CaptureService.UseHdrColorCorrection;
        private readonly bool hide = global::SnipStudio.CaptureService.HideTaskbarsDuringCapture;
        private readonly bool primary = global::SnipStudio.CaptureService.KeepPrimaryTaskbarVisible;
        private readonly CancellationToken previousCancellation = global::SnipStudio.HdrCaptureService.CaptureCancellation.Value;
        internal CaptureOptionScope(CaptureRequest request, CancellationToken token)
        {
            global::SnipStudio.HdrCaptureService.CaptureCancellation.Value = token;
            global::SnipStudio.CaptureService.UseHdrColorCorrection = request.UseHdrColorCorrection;
            global::SnipStudio.CaptureService.HideTaskbarsDuringCapture = request.HideTaskbars;
            global::SnipStudio.CaptureService.KeepPrimaryTaskbarVisible = request.KeepPrimaryTaskbarVisible;
        }
        public void Dispose()
        {
            global::SnipStudio.HdrCaptureService.CaptureCancellation.Value = previousCancellation;
            global::SnipStudio.CaptureService.UseHdrColorCorrection = hdr;
            global::SnipStudio.CaptureService.HideTaskbarsDuringCapture = hide;
            global::SnipStudio.CaptureService.KeepPrimaryTaskbarVisible = primary;
        }
    }

    private sealed record CaptureWindowOwner(nint Handle) : IWin32Window;

    private sealed class HiddenCaptureWindows : IDisposable
    {
        private readonly List<HiddenCaptureOwner> windows = new();

        internal bool WaitForTransition { get; private set; } = true;

        internal static async Task<HiddenCaptureWindows> HideAsync(CaptureRequest request, CancellationToken token)
        {
            var scope = new HiddenCaptureWindows();
            try
            {
                token.ThrowIfCancellationRequested();
                bool hidOwner = false;
                if (!request.KeepOwnerVisible && request.OwnerWindow != 0)
                {
                    var owner = HiddenCaptureOwner.BeginHide(request.OwnerWindow);
                    scope.windows.Add(owner);
                    hidOwner = owner.WasVisible;
                }
                // Queue the hides together. Waiting once per editor otherwise
                // costs a timer tick for every open snip, even on the same STA.
                var seen = new HashSet<nint> { 0, request.OwnerWindow };
                foreach (nint window in request.AdditionalWindowsToHide)
                {
                    token.ThrowIfCancellationRequested();
                    if (seen.Add(window)) scope.windows.Add(HiddenCaptureOwner.BeginHide(window));
                }
                var timer = Stopwatch.StartNew();
                while (scope.windows.Exists(window => window.StillVisible))
                {
                    token.ThrowIfCancellationRequested();
                    if (timer.ElapsedMilliseconds >= 750)
                        throw new InvalidOperationException("Snip Studio did not finish hiding. Your previous image is kept; try capture again.");
                    await Task.Delay(10, token);
                }
                token.ThrowIfCancellationRequested();
                scope.WaitForTransition = NeedsTransitionWait(request, hidOwner,
                    scope.windows.TrueForAll(window => window.TransitionSuppressed));
                return scope;
            }
            catch { scope.Dispose(); throw; }
        }

        public void Dispose()
        {
            for (int index = windows.Count - 1; index >= 0; index--) windows[index].Dispose();
            windows.Clear();
        }
    }

    internal sealed class HiddenCaptureOwner : IDisposable
    {
        private readonly nint window;
        private readonly uint thread;
        private readonly uint process;
        private readonly bool wasVisible;
        private readonly bool changedTransitions;
        private readonly int transitions;
        private const int TransitionsForceDisabled = 3;

        private HiddenCaptureOwner(nint handle)
        {
            window = handle;
            if (handle == 0) return;
            thread = GetWindowThreadProcessId(handle, out process);
            wasVisible = IsWindowVisible(handle);
            // This flag is documented for setting. Some compositors reject
            // the read even when writes work. On our own validated editor and
            // OCR windows the normal policy is transitions enabled.
            transitions = ReadTransitionSetting(handle) ?? 0;
            changedTransitions = SetTransitionSetting(handle, 1);
            if (wasVisible) _ = ShowWindowAsync(window, 0);
        }

        internal static int? ReadTransitionSetting(nint handle)
        {
            try
            {
                return DwmGetWindowAttribute(handle, TransitionsForceDisabled, out int value, sizeof(int)) == 0
                    ? value : null;
            }
            catch (DllNotFoundException) { return null; }
            catch (EntryPointNotFoundException) { return null; }
        }

        private static bool SetTransitionSetting(nint handle, int value)
        {
            try { return DwmSetWindowAttribute(handle, TransitionsForceDisabled, ref value, sizeof(int)) == 0; }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }

        internal bool SuppressionApplied => changedTransitions;

        internal static void ValidateWindow(nint handle)
        {
            if (handle == 0) return;
            if (!IsWindow(handle) || GetWindowThreadProcessId(handle, out uint process) == 0 || process != Environment.ProcessId)
                throw new ArgumentException("The capture owner must be an existing Snip Studio window.", nameof(handle));
        }
        internal bool WasVisible => wasVisible;
        internal bool StillVisible => IsSameWindow && IsWindowVisible(window);
        internal bool TransitionSuppressed => !wasVisible || changedTransitions;

        internal static HiddenCaptureOwner BeginHide(nint handle)
        {
            ValidateWindow(handle);
            return new HiddenCaptureOwner(handle);
        }

        private bool IsSameWindow => window != 0 && IsWindow(window) && GetWindowThreadProcessId(window, out uint actual) == thread && actual == process;
        public void Dispose()
        {
            if (!IsSameWindow) return;
            if (changedTransitions) _ = SetTransitionSetting(window, transitions);
            if (wasVisible) _ = ShowWindowAsync(window, 8); // SW_SHOWNA preserves the current placement without taking focus.
        }
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(nint window);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint window);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindowAsync(nint window, int command);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    }
}
