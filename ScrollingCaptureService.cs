using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SnipStudio
{
    public enum ScrollingCaptureEndReason
    {
        NoFurtherMovement,
        UserStopped,
        EscapePressed,
        TargetChanged,
        ContentDidNotSettle,
        NoReliableOverlap,
        LimitReached,
        CaptureFailed,
        ScrollingStalled
    }

    public sealed class ScrollingCaptureProgress
    {
        public int FrameCount { get; private set; }
        public int Height { get; private set; }
        public string Status { get; private set; }

        internal ScrollingCaptureProgress(int frameCount, int height, string status)
        {
            FrameCount = frameCount;
            Height = height;
            Status = status;
        }
    }

    // The caller owns this result and its Image. Cancel throws and disposes all
    // frames; Finish returns the accepted portion for the caller's preview.
    public sealed class ScrollingCaptureResult : IDisposable
    {
        public Bitmap Image { get; private set; }
        public int FrameCount { get; private set; }
        public int Height { get { return Image == null ? 0 : Image.Height; } }
        public ScrollingCaptureEndReason EndReason { get; private set; }
        public string Detail { get; private set; }
        internal int[] JoinRows { get; private set; }
        // Optional alternative for explicit review. Image remains the exact
        // selection and is the only result available to non-interactive callers.
        internal Bitmap VisibleExtension { get; set; }
        public bool StoppedEarly { get { return EndReason != ScrollingCaptureEndReason.NoFurtherMovement && EndReason != ScrollingCaptureEndReason.UserStopped; } }

        internal ScrollingCaptureResult(Bitmap image, int frameCount, ScrollingCaptureEndReason reason, string detail,
            int[] joinRows)
        {
            Image = image;
            FrameCount = frameCount;
            EndReason = reason;
            Detail = detail;
            JoinRows = joinRows;
        }

        public void Dispose()
        {
            if (VisibleExtension != null) VisibleExtension.Dispose();
            VisibleExtension = null;
            Bitmap image = Image;
            Image = null;
            if (image != null) image.Dispose();
        }
    }

    // The same session loop is used by native capture and deterministic checks.
    // Each ReadFrame result is newly owned by the session. Tests supply only
    // in-memory frames, a virtual clock and completed delays; no input is sent.
    internal sealed class ScrollingCaptureDriver
    {
        internal Func<Rectangle, CancellationToken, Task> ShowStripAsync;
        internal Func<Bitmap> ReadFrame;
        internal Func<Bitmap> ReadFullView;
        internal Func<Bitmap> ReadReferencePane;
        internal int SelectionTop;
        internal Func<Bitmap> ReadVisiblePane;
        internal Func<int, bool> ScrollWheel;
        internal Func<ScrollingCaptureInterruption> CheckInterruption;
        internal Func<int, CancellationToken, Task> DelayAsync;
        internal Func<long> ElapsedMilliseconds;
    }

    internal sealed class ScrollingCaptureInterruption
    {
        internal readonly ScrollingCaptureEndReason Reason;
        internal readonly string Detail;
        internal ScrollingCaptureInterruption(ScrollingCaptureEndReason reason, string detail) { Reason = reason; Detail = detail; }
    }

    public sealed class ScrollingCaptureService
    {
        internal const int StripFeedbackMilliseconds = 400;
        internal Func<Bitmap, int, int> FindVisibleBottom { get; set; }
        internal Func<Rectangle, CancellationToken, Task> ShowStripAsync { get; set; }
        internal const int MinimumWidth = 80;
        internal const int MinimumHeight = 100;
        public const int MaximumDurationSeconds = 180;
        public const int MaximumScrollActions = 300;
        private const int MaximumWheelDelta = 5 * 120;
        private const int RecoveryDelayMilliseconds = 180;
        private const int SettleSampleMilliseconds = 120;
        private const int FastSampleMilliseconds = 60;
        private const int MinimumUnchangedMilliseconds = 1200;
        private const int MaximumSettleMilliseconds = 4000;
        private const int MaximumRecoveryAttempts = 2;
        private readonly Func<Rectangle, Bitmap> captureFrame;
        private readonly IntPtr knownCaptureController;

        public ScrollingCaptureService() : this(CaptureService.CaptureRegion) { }

        // The delegate makes capture ownership explicit: it returns a new bitmap
        // owned by this service. Native input is used only inside CaptureAsync.
        internal ScrollingCaptureService(Func<Rectangle, Bitmap> captureFrame) : this(captureFrame, IntPtr.Zero) { }

        // The caller must hide this exact controller and settle the compositor
        // inside captureFrame, then show it without activation after reading.
        internal ScrollingCaptureService(Func<Rectangle, Bitmap> captureFrame, IntPtr knownCaptureController)
        {
            if (captureFrame == null) throw new ArgumentNullException("captureFrame");
            this.captureFrame = captureFrame;
            this.knownCaptureController = knownCaptureController;
        }

        public async Task<ScrollingCaptureResult> CaptureAsync(Rectangle physicalRegion,
            Action<ScrollingCaptureProgress> report, Func<bool> stopRequested,
            CancellationToken cancellationToken)
        {
            ValidateRegion(physicalRegion);
            cancellationToken.ThrowIfCancellationRequested();
            if (!Application.MessageLoop)
                throw new InvalidOperationException("Start scrolling capture on the application window's UI thread.");
            TargetWindow target = TargetWindow.Bind(physicalRegion, knownCaptureController);
            string initialProblem = target.GetProblem(false);
            // A dismissing tooltip or overlay can briefly remain in the z-order.
            // Revalidate the same target before activation. Never retarget or send input while covered.
            for (int attempt = 0; initialProblem == Covered && attempt < 3; attempt++)
            {
                await Task.Delay(150, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (ScrollNative.IsKeyDown(0x1B)) throw new OperationCanceledException(cancellationToken);
                if (stopRequested != null && stopRequested()) throw new OperationCanceledException(cancellationToken);
                initialProblem = target.GetProblem(false);
            }
            if (initialProblem != null) throw new InvalidOperationException(initialProblem + " Start scrolling capture again.");

            // The user's explicit selection authorizes this single activation.
            // Never reactivate later: a foreground change ends the capture.
            if (!target.IsForeground)
            {
                if (!ScrollNative.SetForegroundWindow(target.Root))
                    throw new InvalidOperationException("The selected window could not be activated. Activate that window and start scrolling capture again.");
                await Task.Delay(150, cancellationToken);
            }
            initialProblem = target.GetProblem();
            if (initialProblem != null)
                throw new InvalidOperationException(initialProblem + " Activate the selected window and start again.");

            Stopwatch duration = Stopwatch.StartNew();
            ScrollingCaptureDriver driver = new ScrollingCaptureDriver { ShowStripAsync = ShowStripAsync };
            driver.ReadFrame = delegate { return ReadFrame(target); };
            if (FindVisibleBottom != null)
            {
                // Pin a single taller viewport before sending the first wheel
                // request. Never move the wheel target or widen the selection.
                TargetWindow full = target.VisiblePane();
                if (full != null)
                {
                    int bottom = ValidatedBottom(physicalRegion.Bottom, full.Region.Bottom, delegate(int edge)
                    {
                        full.Region = Rectangle.FromLTRB(physicalRegion.Left, physicalRegion.Top, physicalRegion.Right, edge);
                        return full.GetProblem() == null;
                    });
                    if (bottom > physicalRegion.Bottom)
                    {
                        full.Region = Rectangle.FromLTRB(physicalRegion.Left, physicalRegion.Top, physicalRegion.Right, bottom);
                        driver.ReadFullView = delegate { return ReadFrame(full); };
                    }
                }
                // Keep a temporary vertical reference in the same validated
                // scrolling pane. It is never used as the output bitmap.
                driver.ReadReferencePane = delegate
                {
                    TargetWindow pane = target.VisiblePane(true);
                    if (pane == null || pane.GetProblem() != null) pane = target.VisiblePane();
                    if (pane == null || pane.GetProblem() != null) return null;
                    driver.SelectionTop = physicalRegion.Top - pane.Region.Top;
                    return ReadFrame(pane);
                };
                driver.ReadVisiblePane = delegate
                {
                    TargetWindow pane = target.VisiblePane();
                    if (pane == null || pane.GetProblem() != null) return null;
                    return ReadFrame(pane);
                };
            }
            driver.ScrollWheel = delegate(int delta) { return target.ScrollWheel(delta); };
            driver.CheckInterruption = delegate
            {
                ScrollingCaptureEndReason reason;
                string problem = GetStopReason(stopRequested, target, out reason);
                return problem == null ? null : new ScrollingCaptureInterruption(reason, problem);
            };
            driver.DelayAsync = delegate(int milliseconds, CancellationToken token) { return Task.Delay(Math.Max(1, milliseconds), token); };
            driver.ElapsedMilliseconds = delegate { return duration.ElapsedMilliseconds; };
            return await CaptureSessionAsync(physicalRegion, driver, report, cancellationToken);
        }

        internal async Task<ScrollingCaptureResult> CaptureSessionAsync(Rectangle region,
            ScrollingCaptureDriver driver, Action<ScrollingCaptureProgress> report, CancellationToken cancellationToken)
        {
            if (driver == null || driver.ReadFrame == null || driver.ScrollWheel == null || driver.CheckInterruption == null ||
                driver.DelayAsync == null || driver.ElapsedMilliseconds == null) throw new ArgumentException("A complete scrolling capture driver is required.", "driver");
            cancellationToken.ThrowIfCancellationRequested();
            // Keep the box and its visible continuation from the SAME screen
            // read. A late redraw, failed jump or end-of-page stall must not
            // throw away rows that were already visible when we started.
            Bitmap full = TryReadFullView(driver, region);
            if (full == null)
            {
                // The optional full-view read may have failed during cancel.
                // Do not issue a second read or publish a recoverable partial
                // if cancellation won while reading the selection or its tail.
                cancellationToken.ThrowIfCancellationRequested();
                ScrollingCaptureResult selection;
                try
                {
                    selection = await CaptureFramesAsync(region, driver, report, cancellationToken, ReadDriverFrame(driver, region));
                }
                catch (Exception error) when (cancellationToken.IsCancellationRequested && IsFrameReadFailure(error))
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                if (!cancellationToken.IsCancellationRequested) return selection;
                selection.Dispose();
                throw new OperationCanceledException(cancellationToken);
            }
            int extraRows = full.Height - region.Height;
            var expanded = new ScrollingCaptureDriver
            {
                ReadFrame = driver.ReadFullView, ScrollWheel = driver.ScrollWheel,
                CheckInterruption = driver.CheckInterruption, DelayAsync = driver.DelayAsync,
                ElapsedMilliseconds = driver.ElapsedMilliseconds, ShowStripAsync = driver.ShowStripAsync
            };
            using (var result = await CaptureFramesAsync(new Rectangle(region.Location, full.Size),
                expanded, report, cancellationToken, full))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int selectedHeight = result.Height - extraRows;
                Bitmap original = result.Image.Clone(new Rectangle(0, 0, region.Width, selectedHeight), PixelFormat.Format32bppRgb);
                var reviewed = new ScrollingCaptureResult(original, result.FrameCount, result.EndReason, result.Detail, result.JoinRows);
                try
                {
                    // Only the continuation is optional. Preserve the accepted
                    // crop even when extent detection or its allocation fails.
                    try
                    {
                        int bottom = FindVisibleBottom(result.Image, selectedHeight);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (bottom > selectedHeight && bottom <= result.Height)
                            reviewed.VisibleExtension = result.Image.Clone(new Rectangle(0, 0, region.Width, bottom), PixelFormat.Format32bppRgb);
                    }
                    catch (Exception error) when (IsFrameReadFailure(error)) { }
                    cancellationToken.ThrowIfCancellationRequested();
                    return reviewed;
                }
                catch { reviewed.Dispose(); throw; }
            }
        }

        private static bool IsFrameReadFailure(Exception error)
        {
            return error is InvalidOperationException || error is ArgumentException ||
                error is ExternalException || error is TimeoutException || error is OutOfMemoryException;
        }

        private Bitmap TryReadFullView(ScrollingCaptureDriver driver, Rectangle region)
        {
            if (FindVisibleBottom == null || driver.ReadFullView == null) return null;
            try
            {
                Bitmap pane = driver.ReadFullView();
                if (pane == null) return null;
                if (pane.Width == region.Width && pane.Height > region.Height && pane.Height <= 4096 &&
                    (long)pane.Width * pane.Height <= 16000000) return pane;
                pane.Dispose();
            }
            catch (Exception error) when (IsFrameReadFailure(error))
            {
                // The ordinary selection is independently validated on read.
            }
            return null;
        }

        private async Task<ScrollingCaptureResult> CaptureFramesAsync(Rectangle region,
            ScrollingCaptureDriver driver, Action<ScrollingCaptureProgress> report, CancellationToken cancellationToken,
            Bitmap acceptedFrame)
        {
            try
            {
                using (ScrollingStitchSession session = new ScrollingStitchSession(acceptedFrame))
                {
                    var reference = ReadReference(driver, acceptedFrame, cancellationToken);
                    Report(report, session, "Captured the first view. Scrolling down...");
                    int wheelDelta = -120, scrollActions = 0, unchangedCount = 0, unchangedWheel = 0;
                    int wheelCeiling = MaximumWheelDelta;
                    double pixelsPerUnit = 0;
                    while (scrollActions < MaximumScrollActions)
                    {
                        // Native delays yield the UI; virtual completed delays keep
                        // deterministic checks on their owning runspace/thread.
                        await driver.DelayAsync(0, cancellationToken);
                        int recoveryAttempts = 0;
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            ScrollingCaptureInterruption interruption = CheckDriver(driver, scrollActions);
                            if (interruption != null) return Complete(session, interruption.Reason, interruption.Detail, report);
                            // Only the native driver's still-pinned target receives
                            // this bounded delta. No global input/cursor fallback.
                            scrollActions++;
                            if (!driver.ScrollWheel(wheelDelta))
                            {
                                interruption = CheckDriver(driver, scrollActions);
                                return Complete(session, interruption == null ? ScrollingCaptureEndReason.CaptureFailed : interruption.Reason,
                                    interruption == null ? "The selected application did not respond to the scroll request. Review the captured portion." : interruption.Detail, report);
                            }
                            Report(report, session, "Waiting for the scrolling view to settle...");
                            using (SettledFrame settled = await WaitForSettledFrameAsync(driver, region, acceptedFrame, false, cancellationToken))
                            {
                                if (settled.Image == null) return Complete(session, settled.Reason, settled.Detail, report);
                                session.PredictedOffset = (int)Math.Round(pixelsPerUnit * Math.Abs(wheelDelta));
                                var currentReference = ReadReference(driver, settled.Image, cancellationToken);
                                ScrollingAppendResult appended = AppendWithReference(session, acceptedFrame, settled.Image, reference, currentReference);
                                if (appended.Status == ScrollingAppendStatus.NoReliableOverlap)
                                {
                                    // Some pages temporarily paint a placeholder while loading.
                                    // Recheck the same position once before reversing the wheel.
                                    Report(report, session, "Waiting for the page to finish drawing...");
                                    cancellationToken.ThrowIfCancellationRequested();
                                    await driver.DelayAsync(300, cancellationToken);
                                    using (SettledFrame refreshed = await WaitForSettledFrameAsync(driver, region, acceptedFrame, false, cancellationToken))
                                    {
                                        if (refreshed.Image == null) return Complete(session, refreshed.Reason, refreshed.Detail, report);
                                        if (reference != null || !FramesIdentical(settled.Image, refreshed.Image))
                                        {
                                            settled.Image.Dispose();
                                            settled.Image = refreshed.Image;
                                            refreshed.Image = null;
                                            currentReference = ReadReference(driver, settled.Image, cancellationToken);
                                            appended = AppendWithReference(session, acceptedFrame, settled.Image, reference, currentReference);
                                        }
                                    }
                                }
                                if (appended.Status == ScrollingAppendStatus.Accepted)
                                {
                                    acceptedFrame.Dispose();
                                    acceptedFrame = settled.Image;
                                    reference = currentReference;
                                    settled.Image = null;
                                    unchangedCount = unchangedWheel = 0;
                                    // Don't repeat a jump that already required backing up on this page.
                                    if (recoveryAttempts > 0) wheelCeiling = Math.Min(wheelCeiling, Math.Abs(wheelDelta));
                                    // Some controls save fractional notches for the next command.
                                    // Don't amplify an apparent short step and then spend that
                                    // remainder on top of an already larger jump.
                                    int magnitude = Math.Abs(wheelDelta);
                                    if (magnitude > 120 && magnitude % 120 != 0 &&
                                        appended.Offset + 1 < session.PredictedOffset)
                                        wheelCeiling = Math.Min(wheelCeiling, magnitude / 120 * 120);
                                    pixelsPerUnit = (double)appended.Offset / magnitude;
                                    int nextDelta = ChooseWheelDelta(Math.Abs(wheelDelta), appended.Offset,
                                        session.ScrollableHeight, appended.Confidence, region.Height);
                                    wheelDelta = -Math.Min(wheelCeiling, nextDelta);
                                    Report(report, session, "Captured more content. Scrolling down...");
                                    if (driver.ShowStripAsync != null)
                                        await driver.ShowStripAsync(session.LatestStrip, cancellationToken);
                                    break;
                                }
                                if (appended.Status == ScrollingAppendStatus.Unchanged)
                                {
                                    unchangedCount++;
                                    unchangedWheel += Math.Abs(wheelDelta);
                                    if (unchangedCount >= 4 && unchangedWheel >= 480)
                                        return CompleteStall(session, driver, acceptedFrame, reference, report, cancellationToken);
                                    // Partial wheel deltas can legitimately be
                                    // accumulated by the destination until 120.
                                    // Respect a smaller step learned during overlap recovery.
                                    wheelDelta = -Math.Min(wheelCeiling, Math.Max(120, Math.Abs(wheelDelta)));
                                    Report(report, session, "No movement yet. Waiting and retrying before deciding capture has stalled...");
                                    break;
                                }
                                if (appended.Status == ScrollingAppendStatus.Limit)
                                    return Complete(session, ScrollingCaptureEndReason.LimitReached, appended.Message + " Review the captured portion.", report);
                            }

                            if (recoveryAttempts >= MaximumRecoveryAttempts || Math.Abs(wheelDelta) <= 30)
                                return Complete(session, ScrollingCaptureEndReason.NoReliableOverlap,
                                    "Capture stopped because the next view could not be aligned reliably after smaller-step retries. Content may have changed or the selected area may include fixed sidebars. The accepted portion is preserved for review.", report);
                            cancellationToken.ThrowIfCancellationRequested();
                            interruption = CheckDriver(driver, scrollActions);
                            if (interruption != null) return Complete(session, interruption.Reason, interruption.Detail, report);
                            Report(report, session, "Checking the previous view before retrying a smaller scroll step...");
                            cancellationToken.ThrowIfCancellationRequested();
                            interruption = CheckDriver(driver, scrollActions);
                            if (interruption != null) return Complete(session, interruption.Reason, interruption.Detail, report);
                            scrollActions++;
                            if (!driver.ScrollWheel(-wheelDelta))
                            {
                                interruption = CheckDriver(driver, scrollActions);
                                return Complete(session, interruption == null ? ScrollingCaptureEndReason.NoReliableOverlap : interruption.Reason,
                                    interruption == null ? "The previous view could not be restored for a smaller-step retry. The accepted portion is preserved for review." : interruption.Detail, report);
                            }
                            using (SettledFrame recovered = await WaitForSettledFrameAsync(driver, region, acceptedFrame, true, cancellationToken))
                            {
                                if (recovered.Image == null) return Complete(session, recovered.Reason, recovered.Detail, report);
                                // This must not call Append: a plausible forward
                                // overlap could mutate accepted history. Require
                                // every source RGB pixel to match the owned base.
                                if (!FramesIdentical(acceptedFrame, recovered.Image) ||
                                    (reference != null && !reference.Restored(ReadReference(driver, recovered.Image, cancellationToken))))
                                    return Complete(session, ScrollingCaptureEndReason.NoReliableOverlap,
                                        "The page changed or scrolled back to a different position. Try selecting just the moving text, leaving out fixed controls. You can keep the portion shown here.", report);
                            }
                            recoveryAttempts++;
                            // Try a substantial fraction first. Reserve the final
                            // attempt for controls that accelerate above a notch.
                            int retry = Math.Max(30, Math.Abs(wheelDelta) / 2);
                            wheelDelta = recoveryAttempts == MaximumRecoveryAttempts ? -Math.Min(120, retry) : -retry;
                        }
                    }
                    return Complete(session, ScrollingCaptureEndReason.LimitReached,
                        "The 300-scroll safety limit was reached. Review the captured portion.", report);
                }
            }
            finally { if (acceptedFrame != null) acceptedFrame.Dispose(); }
        }

        private static ScrollingStitchSession.Reference ReadReference(ScrollingCaptureDriver driver,
            Bitmap selection, CancellationToken token)
        {
            if (driver.ReadReferencePane == null) return null;
            token.ThrowIfCancellationRequested();
            try
            {
                using (Bitmap pane = driver.ReadReferencePane())
                {
                    token.ThrowIfCancellationRequested();
                    int top = driver.SelectionTop;
                    if (pane == null || pane.Width != selection.Width || pane.Height <= selection.Height ||
                        pane.Height > 4096 || top < 0 || top > pane.Height - selection.Height ||
                        !RowsIdentical(selection, 0, pane, top, selection.Height)) return null;
                    return new ScrollingStitchSession.Reference(pane, top);
                }
            }
            catch (Exception error) when (IsFrameReadFailure(error))
            {
                // A covered or unavailable margin cannot invalidate the selection.
                return null;
            }
        }

        private static ScrollingAppendResult AppendWithReference(ScrollingStitchSession session,
            Bitmap previous, Bitmap next, ScrollingStitchSession.Reference before, ScrollingStitchSession.Reference after)
        {
            var result = session.Append(next);
            if (result.Status != ScrollingAppendStatus.NoReliableOverlap && result.Status != ScrollingAppendStatus.Unchanged)
                return result;
            int offset = ScrollingStitchSession.Reference.Displacement(before, after, session.PredictedOffset);
            if (offset == 0)
            {
                // A short line in a large viewport can fall below the motion
                // threshold. Require a unique, full-resolution translation in
                // that case. A truly unchanged frame cannot supply one.
                if (result.Status == ScrollingAppendStatus.Unchanged && FramesIdentical(previous, next))
                    return result;
                return session.AppendTextOverlap(previous, next, result);
            }
            // A blank selection can look identical while text beyond it moves.
            // Demand an unbroken, pixel-exact overlap inside the user's box too.
            if (offset > ScrollingStitchSession.MaximumOffset(next.Height, next.Height))
                return new ScrollingAppendResult(ScrollingAppendStatus.NoReliableOverlap, 0, 0, 0,
                    "The reference moved but the selected views could not be joined safely.");
            if (!RowsIdentical(previous, offset, next, 0, next.Height - offset))
                return session.AppendTextOverlap(previous, next, new ScrollingAppendResult(
                    ScrollingAppendStatus.NoReliableOverlap, 0, offset, 0, "The selected area changed during scrolling."), offset);
            return session.Append(next, offset);
        }

        private ScrollingCaptureResult CompleteStall(ScrollingStitchSession session, ScrollingCaptureDriver driver, Bitmap acceptedFrame,
            ScrollingStitchSession.Reference reference, Action<ScrollingCaptureProgress> report, CancellationToken token)
        {
            const string noMovement = "No scrolling was detected. The bottom is not confirmed. Draw the box down to the last visible line or try a different area.";
            const string stalled = "Scrolling stopped because no new content appeared. The bottom is not confirmed. Review the captured portion.";
            ScrollingCaptureResult result = Complete(session, ScrollingCaptureEndReason.ScrollingStalled,
                session.FrameCount == 1 ? noMovement : stalled, report);
            if (driver.ReadVisiblePane == null || FindVisibleBottom == null) return result;
            try
            {
                token.ThrowIfCancellationRequested();
                if (driver.CheckInterruption() != null) return result;
                using (Bitmap pane = driver.ReadVisiblePane())
                {
                    token.ThrowIfCancellationRequested();
                    int height = acceptedFrame.Height;
                    if (pane == null || pane.Width != acceptedFrame.Width || pane.Height <= height ||
                        !RowsIdentical(acceptedFrame, 0, pane, 0, height) ||
                        (reference != null && !reference.MatchesVisibleTail(pane))) return result;
                    int bottom = FindVisibleBottom(pane, height);
                    token.ThrowIfCancellationRequested();
                    if (bottom <= height || bottom > pane.Height || driver.CheckInterruption() != null) return result;
                    int extended = result.Height + (bottom - height);
                    if (extended > ScrollingStitchSession.MaximumHeight ||
                        (long)extended * pane.Width > ScrollingStitchSession.MaximumPixels) return result;
                    Bitmap alternative = new Bitmap(pane.Width, extended, PixelFormat.Format32bppRgb);
                    try
                    {
                        using (Graphics g = Graphics.FromImage(alternative))
                        {
                            g.DrawImageUnscaled(result.Image, 0, 0);
                            g.SetClip(new Rectangle(0, result.Height, pane.Width, bottom - height));
                            g.DrawImageUnscaled(pane, 0, result.Height - height);
                        }
                        token.ThrowIfCancellationRequested();
                        result.VisibleExtension = alternative;
                        alternative = null;
                    }
                    finally { if (alternative != null) alternative.Dispose(); }
                }
                return result;
            }
            catch (OperationCanceledException) { result.Dispose(); throw; }
            catch (Exception error)
            {
                // Failure to read the extra area cannot invalidate the original.
                if (IsFrameReadFailure(error)) return result;
                result.Dispose();
                throw;
            }
        }

        private static ScrollingCaptureInterruption CheckDriver(ScrollingCaptureDriver driver, int scrollActions)
        {
            ScrollingCaptureInterruption interruption = driver.CheckInterruption();
            if (interruption != null) return interruption;
            if (driver.ElapsedMilliseconds() >= MaximumDurationSeconds * 1000L)
                return new ScrollingCaptureInterruption(ScrollingCaptureEndReason.LimitReached, "The three-minute capture limit was reached. Review the captured portion.");
            if (scrollActions >= MaximumScrollActions)
                return new ScrollingCaptureInterruption(ScrollingCaptureEndReason.LimitReached, "The 300-scroll safety limit was reached. Review the captured portion.");
            return null;
        }

        private static Bitmap ReadDriverFrame(ScrollingCaptureDriver driver, Rectangle region)
        {
            Bitmap frame = driver.ReadFrame();
            if (frame == null || frame.Size != region.Size)
            {
                if (frame != null) frame.Dispose();
                throw new InvalidOperationException("The selected view could not be read at its original size.");
            }
            return frame;
        }

        private async Task<SettledFrame> WaitForSettledFrameAsync(ScrollingCaptureDriver driver, Rectangle region,
            Bitmap reference, bool restoringReference, CancellationToken cancellationToken)
        {
            Bitmap previous = null;
            long started = driver.ElapsedMilliseconds();
            int stableSamples = 0;
            bool localizedStreak = false;
            bool fastSampling = !restoringReference;
            try
            {
                // Probe after one normal interval. Only an immediate response
                // with two strictly stable comparisons can finish in 240 ms.
                await driver.DelayAsync(restoringReference ? RecoveryDelayMilliseconds : SettleSampleMilliseconds, cancellationToken);
                while (driver.ElapsedMilliseconds() - started < MaximumSettleMilliseconds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ScrollingCaptureInterruption interruption = CheckDriver(driver, 0);
                    if (interruption != null) return new SettledFrame(interruption.Reason, interruption.Detail);

                    Bitmap current;
                    try { current = ReadDriverFrame(driver, region); }
                    catch (TargetChangedException ex)
                    {
                        return new SettledFrame(ScrollingCaptureEndReason.TargetChanged,
                            ex.Message + " The accepted portion is preserved for review.");
                    }
                    catch (Exception ex) when (ex is InvalidOperationException || ex is TimeoutException)
                    {
                        return new SettledFrame(ScrollingCaptureEndReason.CaptureFailed,
                            "Capture stopped: " + ex.Message + " The accepted portion is preserved for review.");
                    }
                    catch (Exception ex) when (IsFrameReadFailure(ex))
                    {
                        // GDI+ can fail after several valid views. Keep the
                        // accepted prefix, just as for a failed Win32 read.
                        cancellationToken.ThrowIfCancellationRequested();
                        return new SettledFrame(ScrollingCaptureEndReason.CaptureFailed,
                            "Windows could not read the selected view. The accepted portion is preserved for review.");
                    }
                    bool equivalent, strictlyEquivalent;
                    try
                    {
                        strictlyEquivalent = previous != null && FramesEquivalent(previous, current);
                        equivalent = strictlyEquivalent || (previous != null && TilesStableEnough(previous, current));
                    }
                    catch { current.Dispose(); throw; }
                    // A moving or locally animated view switches back to the
                    // normal cadence for the remainder of this wheel request.
                    if (previous != null && !strictlyEquivalent) fastSampling = false;
                    if (previous != null) previous.Dispose();
                    previous = current;
                    stableSamples = equivalent ? stableSamples + 1 : 0;
                    localizedStreak = equivalent && (localizedStreak || !strictlyEquivalent);
                    // Minor animation is not evidence that scrolling responded.
                    // Recovery still requires the separate exact pixel check.
                    bool responseObserved = restoringReference ? FramesIdentical(reference, current) : !FramesStableEnough(reference, current);
                    if (!responseObserved) fastSampling = false;
                    long elapsed = driver.ElapsedMilliseconds() - started;
                    if (stableSamples >= 2 && (!localizedStreak || elapsed >= 900) &&
                        (responseObserved || elapsed >= MinimumUnchangedMilliseconds))
                    {
                        Bitmap accepted = previous;
                        previous = null;
                        return new SettledFrame(accepted);
                    }
                    await driver.DelayAsync(fastSampling ? FastSampleMilliseconds : SettleSampleMilliseconds, cancellationToken);
                }
                return new SettledFrame(ScrollingCaptureEndReason.ContentDidNotSettle,
                    "The selected view kept changing, so capture stopped. The accepted portion is preserved for review.");
            }
            finally { if (previous != null) previous.Dispose(); }
        }

        private Bitmap ReadFrame(TargetWindow target)
        {
            string problem = target.GetProblem();
            if (problem != null) throw new TargetChangedException(problem);
            Bitmap frame = captureFrame(target.Region);
            try
            {
                if (frame == null || frame.Width != target.Region.Width || frame.Height != target.Region.Height)
                    throw new InvalidOperationException("The selected view could not be read at its original size.");
                if (IsBlackFrame(frame))
                    throw new InvalidOperationException("The selected view is entirely black or cannot be captured.");
                // Do not accept a frame if the target changed while pixels were
                // read. This remains best effort against external HWND races.
                problem = target.GetProblem();
                if (problem != null) throw new TargetChangedException(problem);
                return frame;
            }
            catch { if (frame != null) frame.Dispose(); throw; }
        }

        private static string GetStopReason(Func<bool> stopRequested, TargetWindow target,
            out ScrollingCaptureEndReason reason)
        {
            reason = ScrollingCaptureEndReason.UserStopped;
            if (stopRequested != null && stopRequested()) return "Capture finished at your request. Review the captured portion.";
            if (ScrollNative.IsKeyDown(0x1B))
            {
                reason = ScrollingCaptureEndReason.EscapePressed;
                return "Capture stopped with Esc. Review the captured portion.";
            }
            if (ScrollNative.IsKeyDown(0x10) || ScrollNative.IsKeyDown(0x11) || ScrollNative.IsKeyDown(0x12))
            {
                reason = ScrollingCaptureEndReason.TargetChanged;
                return "Capture stopped because a modifier key is held. The accepted portion is preserved for review.";
            }
            if ((ScrollNative.IsKeyDown(0x01) || ScrollNative.IsKeyDown(0x02) || ScrollNative.IsKeyDown(0x04)) && !target.PointerIsOnController())
            {
                reason = ScrollingCaptureEndReason.TargetChanged;
                return "Capture stopped because the mouse is being used. The accepted portion is preserved for review.";
            }
            string problem = target.GetProblem();
            if (problem != null)
            {
                reason = ScrollingCaptureEndReason.TargetChanged;
                return problem + " The accepted portion is preserved for review.";
            }
            return null;
        }

        private static ScrollingCaptureResult Complete(ScrollingStitchSession session,
            ScrollingCaptureEndReason reason, string detail, Action<ScrollingCaptureProgress> report)
        {
            Bitmap image = session.BuildImage();
            try
            {
                Report(report, session, detail);
                return new ScrollingCaptureResult(image, session.FrameCount, reason, detail, session.GetJoinRows());
            }
            catch { image.Dispose(); throw; }
        }

        private static void Report(Action<ScrollingCaptureProgress> report, ScrollingStitchSession session, string status)
        {
            if (report != null) report(new ScrollingCaptureProgress(session.FrameCount, session.Height, status));
        }

        internal static int ChooseWheelNotches(int currentNotches, int actualOffset, int viewportHeight)
        {
            int delta = ChooseWheelDelta(Math.Max(1, Math.Min(2, currentNotches)) * 120, actualOffset, viewportHeight);
            return Math.Max(1, delta / 120);
        }

        internal static int ChooseWheelDelta(int currentDelta, int actualOffset, int scrollableHeight)
        {
            return ChooseWheelDelta(currentDelta, actualOffset, scrollableHeight, 1.0);
        }

        internal static int ChooseWheelDelta(int currentDelta, int actualOffset, int scrollableHeight, double confidence, int frameHeight = 0)
        {
            if (actualOffset <= 0 || scrollableHeight < 1) return 120;
            // Leave a quarter of the moving area to confirm the join. A wheel
            // command is not a distance, so use this window's measured response.
            double fraction = confidence >= 0.90 ? 0.75 : 0.25;
            int safeOffset = ScrollingStitchSession.MaximumOffset(frameHeight > 0 ? frameHeight : scrollableHeight, scrollableHeight);
            double target = Math.Min(scrollableHeight * fraction, Math.Max(1, Math.Min(safeOffset, scrollableHeight - 32)));
            double requested = Math.Floor(target * Math.Max(30, currentDelta) / actualOffset);
            return (int)Math.Max(30, Math.Min(MaximumWheelDelta, requested));
        }

        // Recovery requires every source RGB pixel, not the sparse settling or
        // overlap sample, to match. Alpha is not meaningful in desktop captures.
        internal static bool FramesIdentical(Bitmap first, Bitmap second)
        {
            if (first == null || second == null || first.Size != second.Size) return false;
            if (Object.ReferenceEquals(first, second)) return true;
            return RowsIdentical(first, 0, second, 0, first.Height);
        }

        private static bool RowsIdentical(Bitmap first, int startFirst, Bitmap second, int startSecond, int height)
        {
            BitmapData left = null, right = null;
            try
            {
                left = first.LockBits(new Rectangle(0, startFirst, first.Width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                right = second.LockBits(new Rectangle(0, startSecond, first.Width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                int[] a = new int[first.Width], b = new int[first.Width];
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(IntPtr.Add(left.Scan0, y * left.Stride), a, 0, a.Length);
                    Marshal.Copy(IntPtr.Add(right.Scan0, y * right.Stride), b, 0, b.Length);
#if NET8_0_OR_GREATER
                    if (a.AsSpan().SequenceEqual(b)) continue;
#endif
                    for (int x = 0; x < a.Length; x++)
                        if (((a[x] ^ b[x]) & 0x00ffffff) != 0) return false;
                }
                return true;
            }
            finally
            {
                if (right != null) second.UnlockBits(right);
                if (left != null) first.UnlockBits(left);
            }
        }

        // A caret, spinner or small changing badge must not restart settling
        // forever. Require 82 of 96 independent tiles to remain stable. This
        // only admits a frame for the stitcher's separate strict join check;
        // it never relaxes overlap validation or a recovery comparison.
        internal static bool FramesStableEnough(Bitmap first, Bitmap second)
        {
            return FramesEquivalent(first, second) || TilesStableEnough(first, second);
        }

        private static bool TilesStableEnough(Bitmap first, Bitmap second)
        {
            if (first == null || second == null || first.Size != second.Size) return false;
            BitmapData left = null, right = null;
            try
            {
                Rectangle bounds = new Rectangle(Point.Empty, first.Size);
                left = first.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                right = second.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                int unstable = 0;
                for (int tileY = 0; tileY < 8; tileY++)
                    for (int tileX = 0; tileX < 12; tileX++)
                    {
                        long difference = 0;
                        int changed = 0;
                        for (int y = 0; y < 4; y++)
                            for (int x = 0; x < 4; x++)
                            {
                                int row = Math.Min(first.Height - 1, ((tileY * 8 + y * 2 + 1) * first.Height) / 64);
                                int column = Math.Min(first.Width - 1, ((tileX * 8 + x * 2 + 1) * first.Width) / 96);
                                int a = Marshal.ReadInt32(IntPtr.Add(left.Scan0, row * left.Stride + column * 4));
                                int b = Marshal.ReadInt32(IntPtr.Add(right.Scan0, row * right.Stride + column * 4));
                                int delta = Math.Abs((a & 255) - (b & 255)) + Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255)) + Math.Abs(((a >> 16) & 255) - ((b >> 16) & 255));
                                difference += delta;
                                if (delta > 30) changed++;
                            }
                        if ((difference > 16 * 3 || changed > 0) && ++unstable > 14) return false;
                    }
                return true;
            }
            finally
            {
                if (right != null) second.UnlockBits(right);
                if (left != null) first.UnlockBits(left);
            }
        }

        private static void ValidateRegion(Rectangle region)
        {
            if (region.Width < MinimumWidth || region.Height < MinimumHeight)
                throw new ArgumentException("Select a scrolling content area at least 80 pixels wide and 100 pixels high.", "physicalRegion");
            if (region.Width > ScrollingStitchSession.MaximumWidth || region.Height > ScrollingStitchSession.MaximumHeight ||
                (long)region.Width * region.Height > ScrollingStitchSession.MaximumPixels)
                throw new ArgumentException("The selected area exceeds the scrolling image size limit.", "physicalRegion");
            Rectangle desktop = SystemInformation.VirtualScreen;
            if (!desktop.Contains(region))
                throw new ArgumentException("Keep the scrolling selection inside the available desktop.", "physicalRegion");
            long centerX = (long)region.Left + region.Width / 2;
            long centerY = (long)region.Top + region.Height / 2;
            if (centerX < short.MinValue || centerX > short.MaxValue || centerY < short.MinValue || centerY > short.MaxValue)
                throw new ArgumentException("The selected area is outside the screen coordinate range supported by automatic scrolling.", "physicalRegion");
        }

        // Sampling is only for settling. The stitcher independently validates
        // overlap using the original pixels, without resizing the output.
        internal static bool FramesEquivalent(Bitmap first, Bitmap second)
        {
            if (first == null || second == null || first.Size != second.Size) return false;
            if (Object.ReferenceEquals(first, second)) return true;
            BitmapData left = null, right = null;
            try
            {
                Rectangle bounds = new Rectangle(Point.Empty, first.Size);
                left = first.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                right = second.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                const int samples = 64 * 48;
                int difference = 0, changed = 0;
                for (int y = 0; y < 48; y++)
                {
                    int row = Math.Min(first.Height - 1, ((2 * y + 1) * first.Height) / 96);
                    for (int x = 0; x < 64; x++)
                    {
                        int column = Math.Min(first.Width - 1, ((2 * x + 1) * first.Width) / 128);
                        int a = Marshal.ReadInt32(IntPtr.Add(left.Scan0, row * left.Stride + column * 4));
                        int b = Marshal.ReadInt32(IntPtr.Add(right.Scan0, row * right.Stride + column * 4));
                        int delta = Math.Abs((a & 255) - (b & 255)) + Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255)) + Math.Abs(((a >> 16) & 255) - ((b >> 16) & 255));
                        difference += delta;
                        if (delta > 30) changed++;
                        if (difference > samples * 3 || changed > samples / 200) return false;
                    }
                }
                return true;
            }
            finally
            {
                if (right != null) second.UnlockBits(right);
                if (left != null) first.UnlockBits(left);
            }
        }

        internal static bool IsBlackFrame(Bitmap frame)
        {
            BitmapData data = null;
            try
            {
                data = frame.LockBits(new Rectangle(Point.Empty, frame.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                byte[] row = new byte[frame.Width * 4];
                for (int y = 0; y < frame.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                    for (int x = 0; x < row.Length; x += 4)
                        if (row[x] != 0 || row[x + 1] != 0 || row[x + 2] != 0) return false;
                }
                return true;
            }
            finally { if (data != null) frame.UnlockBits(data); }
        }

        private sealed class SettledFrame : IDisposable
        {
            internal Bitmap Image;
            internal ScrollingCaptureEndReason Reason;
            internal string Detail;
            internal SettledFrame(Bitmap image) { Image = image; }
            internal SettledFrame(ScrollingCaptureEndReason reason, string detail) { Reason = reason; Detail = detail; }
            public void Dispose() { if (Image != null) Image.Dispose(); Image = null; }
        }

        private sealed class TargetChangedException : InvalidOperationException
        {
            internal TargetChangedException(string message) : base(message) { }
        }

        private const string Covered = "Another window overlaps the selection. Close floating panels or select just the scrolling text.";

        internal static bool CoversRegion(Rectangle region, Rectangle bounds, Rectangle? visible)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return false;
            Rectangle frame = visible.HasValue && visible.Value.Width > 0 && visible.Value.Height > 0 &&
                bounds.Contains(visible.Value) ? visible.Value : bounds;
            return frame.IntersectsWith(region);
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLayeredWindowAttributes(IntPtr window, out uint key, out byte alpha, out uint flags);

        internal static bool IsFullyInvisible(IntPtr window)
        {
            const uint useAlpha = 2;
            byte alpha;
            uint key, flags;
            return GetLayeredWindowAttributes(window, out key, out alpha, out flags) && (flags & useAlpha) != 0 && alpha == 0;
        }

        // A child control or covering window near the bottom can invalidate the
        // last rows without blocking the entire visible part of the document.
        // Test whole prefixes, including the identity and obstruction guards.
        internal static int ValidatedBottom(int selectedBottom, int paneBottom, Func<int, bool> visible)
        {
            if (paneBottom <= selectedBottom) return selectedBottom;
            if (visible(paneBottom)) return paneBottom;
            int low = selectedBottom, high = paneBottom;
            while (high - low > 1)
            {
                int middle = low + (high - low) / 2;
                if (visible(middle)) low = middle;
                else high = middle;
            }
            return low;
        }

        internal static Rectangle VisiblePaneBounds(Rectangle region, Rectangle client, Rectangle pane, Rectangle monitor, bool reference = false)
        {
            Rectangle visible = Rectangle.Intersect(Rectangle.Intersect(client, pane), monitor);
            if (!visible.Contains(region) || (visible.Bottom <= region.Bottom && (!reference || visible.Top >= region.Top)) ||
                region.Width < MinimumWidth || region.Height < MinimumHeight) return Rectangle.Empty;
            Rectangle candidate = Rectangle.FromLTRB(region.Left, reference ? visible.Top : region.Top, region.Right, visible.Bottom);
            if (candidate.Height > ScrollingStitchSession.MaximumHeight ||
                (long)candidate.Width * candidate.Height > 16000000L) return Rectangle.Empty;
            return candidate;
        }

        private sealed class TargetWindow
        {
            internal Rectangle Region;
            internal IntPtr Root;
            private IntPtr recipient;
            private uint rootProcess, rootThread, recipientProcess, recipientThread;
            private Rectangle rootBounds, recipientBounds, clientBounds;
            private ScrollNative.NativePoint center;
            private IntPtr knownController;
            private uint controllerThread, controllerProcess;

            internal bool IsForeground { get { return ScrollNative.GetForegroundWindow() == Root; } }

            internal static TargetWindow Bind(Rectangle region, IntPtr knownController)
            {
                TargetWindow target = new TargetWindow();
                target.Region = region;
                if (knownController != IntPtr.Zero)
                {
                    target.knownController = knownController;
                    target.controllerThread = ScrollNative.GetWindowThreadProcessId(knownController, out target.controllerProcess);
                    if (target.controllerThread == 0 || target.controllerProcess != (uint)Process.GetCurrentProcess().Id ||
                        ScrollNative.GetAncestor(knownController, 2) != knownController)
                        throw new ArgumentException("The capture controller must be an existing window owned by this application.", "knownController");
                }
                target.center = new ScrollNative.NativePoint(region.Left + region.Width / 2, region.Top + region.Height / 2);
                target.recipient = target.WindowAtPoint(target.center);
                target.Root = ScrollNative.GetAncestor(target.recipient, 2);
                target.rootThread = ScrollNative.GetWindowThreadProcessId(target.Root, out target.rootProcess);
                target.recipientThread = ScrollNative.GetWindowThreadProcessId(target.recipient, out target.recipientProcess);
                if (target.Root == IntPtr.Zero || target.recipient == IntPtr.Zero || target.rootThread == 0 ||
                    target.rootProcess == (uint)Process.GetCurrentProcess().Id || target.IsDesktopOrTaskbar())
                    throw new InvalidOperationException("Select scrolling content inside another application window.");
                if (!ScrollNative.TryGetBounds(target.Root, out target.rootBounds) ||
                    !ScrollNative.TryGetBounds(target.recipient, out target.recipientBounds) ||
                    !ScrollNative.TryGetClientBounds(target.Root, out target.clientBounds) || !target.clientBounds.Contains(region))
                    throw new InvalidOperationException("Select only the scrolling content inside one application window.");
                return target;
            }

            internal TargetWindow VisiblePane(bool reference = false)
            {
                Rectangle client;
                if (!ScrollNative.TryGetClientBounds(recipient, out client)) return null;
                Rectangle bounds = VisiblePaneBounds(Region, clientBounds, client, Screen.FromRectangle(Region).Bounds, reference);
                if (bounds.IsEmpty) return null;
                // Preserve the originally pinned identities, geometry and wheel
                // target. Never bind another window to obtain a longer image.
                TargetWindow pane = (TargetWindow)MemberwiseClone();
                pane.Region = bounds;
                pane.extensionStart = reference ? bounds.Top : Region.Bottom;
                return pane;
            }

            private int? extensionStart;

            internal string GetProblem(bool requireForeground = true)
            {
                if (!MatchesIdentity(Root, rootThread, rootProcess) || !MatchesIdentity(recipient, recipientThread, recipientProcess))
                    return "The selected window is no longer available.";
                if (!ScrollNative.IsWindowVisible(Root) || ScrollNative.IsIconic(Root) || ScrollNative.IsCloaked(Root))
                    return "The selected window is no longer visible.";
                if (requireForeground && !IsForeground) return "The active window changed.";
                Rectangle currentRoot, currentRecipient, currentClient;
                if (!ScrollNative.TryGetBounds(Root, out currentRoot) || currentRoot != rootBounds ||
                    !ScrollNative.TryGetBounds(recipient, out currentRecipient) || currentRecipient != recipientBounds ||
                    !ScrollNative.TryGetClientBounds(Root, out currentClient) || currentClient != clientBounds)
                    return "The selected window moved or changed size.";
                IntPtr centerWindow = WindowAtPoint(center);
                if (centerWindow != recipient)
                    return "The selected scrolling area changed or is covered by another window.";
                if (extensionStart.HasValue)
                {
                    Rectangle pane;
                    if (!ScrollNative.TryGetClientBounds(recipient, out pane) || !pane.Contains(Region)) return Covered;
                    for (int y = extensionStart.Value; y < Region.Bottom; y += 16)
                        if (WindowAtPoint(new ScrollNative.NativePoint(center.X, y)) != recipient) return Covered;
                    if (WindowAtPoint(new ScrollNative.NativePoint(center.X, Region.Bottom - 1)) != recipient) return Covered;
                }
                // Corner and center checks supplement the top-level overlap scan.
                for (int y = 0; y < 3; y++)
                    for (int x = 0; x < 3; x++)
                    {
                        ScrollNative.NativePoint point = new ScrollNative.NativePoint(
                            x == 0 ? Region.Left + 2 : x == 1 ? center.X : Region.Right - 3,
                            y == 0 ? Region.Top + 2 : y == 1 ? center.Y : Region.Bottom - 3);
                        if (ScrollNative.GetAncestor(WindowAtPoint(point), 2) != Root)
                            return "The selected area is covered by another window.";
                    }
                IntPtr above = ScrollNative.GetWindow(Root, 3); // GW_HWNDPREV
                for (int count = 0; above != IntPtr.Zero && count < 512; count++)
                {
                    Rectangle bounds;
                    if (!IsKnownController(above) && ScrollNative.IsWindowVisible(above) && !ScrollNative.IsIconic(above) && !ScrollNative.IsCloaked(above) &&
                        ScrollNative.TryGetBounds(above, out bounds) && bounds.IntersectsWith(Region) &&
                        CoversRegion(Region, bounds, ScrollNative.VisibleFrame(above)) && !IsFullyInvisible(above))
                        return Covered;
                    above = ScrollNative.GetWindow(above, 3);
                }
                if (above != IntPtr.Zero) return "The selected area could not be verified as visible.";
                return null;
            }

            private bool IsKnownController(IntPtr window)
            {
                return knownController != IntPtr.Zero && ScrollNative.GetAncestor(window, 2) == knownController &&
                    MatchesIdentity(knownController, controllerThread, controllerProcess);
            }

            internal bool PointerIsOnController()
            {
                ScrollNative.NativePoint point;
                return knownController != IntPtr.Zero && ScrollNative.GetCursorPos(out point) &&
                    IsKnownController(ScrollNative.WindowFromPoint(point));
            }

            private IntPtr WindowAtPoint(ScrollNative.NativePoint point)
            {
                IntPtr actual = ScrollNative.WindowFromPoint(point);
                if (!IsKnownController(actual))
                    return DescendantAtPoint(ScrollNative.GetAncestor(actual, 2), point);
                // Only the exact pinned same-process controller may be skipped.
                // No general own-process or layered-window exemptions are used.
                IntPtr candidate = ScrollNative.GetWindow(knownController, 2); // GW_HWNDNEXT
                for (int count = 0; candidate != IntPtr.Zero && count < 512; count++)
                {
                    Rectangle bounds;
                    if (!IsKnownController(candidate) && ScrollNative.IsWindowVisible(candidate) && !ScrollNative.IsIconic(candidate) &&
                        !ScrollNative.IsCloaked(candidate) && ScrollNative.TryGetBounds(candidate, out bounds) && bounds.Contains(point.X, point.Y) &&
                        CoversRegion(new Rectangle(point.X, point.Y, 1, 1), bounds, ScrollNative.VisibleFrame(candidate)) &&
                        !IsFullyInvisible(candidate))
                        return DescendantAtPoint(candidate, point);
                    candidate = ScrollNative.GetWindow(candidate, 2);
                }
                return IntPtr.Zero;
            }

            private static IntPtr DescendantAtPoint(IntPtr candidate, ScrollNative.NativePoint point)
            {
                // Use the same child resolution with and without the HUD.
                // WindowFromPoint specially skips static labels; a canonical
                // child walk avoids weakening identity checks for that case.
                for (int depth = 0; candidate != IntPtr.Zero && depth < 32; depth++)
                {
                    ScrollNative.NativePoint local = point;
                    if (!ScrollNative.ScreenToClient(candidate, ref local)) return IntPtr.Zero;
                    IntPtr child = ScrollNative.ChildWindowFromPointEx(candidate, local, 7);
                    if (child == IntPtr.Zero || child == candidate) return candidate;
                    candidate = child;
                }
                return IntPtr.Zero;
            }

            internal bool ScrollWheel(int delta)
            {
                // Recheck immediately before each bounded dispatch, including
                // recovery, without retargeting or moving the pointer.
                if (GetProblem() != null) return false;
                if (delta == 0 || delta < -MaximumWheelDelta || delta > MaximumWheelDelta) throw new ArgumentOutOfRangeException("delta");
                int wheel = unchecked((int)((uint)(ushort)(short)delta << 16));
                int coordinates = unchecked((int)((uint)(ushort)center.X | ((uint)(ushort)center.Y << 16)));
                UIntPtr ignored;
                return ScrollNative.SendMessageTimeout(recipient, 0x020A, new IntPtr(wheel), new IntPtr(coordinates),
                    0x0001 | 0x0002 | 0x0020, 250, out ignored) != IntPtr.Zero;
            }

            private bool IsDesktopOrTaskbar()
            {
                if (Root == ScrollNative.GetShellWindow()) return true;
                StringBuilder name = new StringBuilder(128);
                ScrollNative.GetClassName(Root, name, name.Capacity);
                string value = name.ToString();
                return value == "Progman" || value == "WorkerW" || value == "Shell_TrayWnd" || value == "Shell_SecondaryTrayWnd";
            }

            private static bool MatchesIdentity(IntPtr window, uint expectedThread, uint expectedProcess)
            {
                uint process;
                return ScrollNative.IsWindow(window) && ScrollNative.GetWindowThreadProcessId(window, out process) == expectedThread && process == expectedProcess;
            }
        }

        private static class ScrollNative
        {
            [StructLayout(LayoutKind.Sequential)]
            internal struct NativePoint
            {
                internal int X, Y;
                internal NativePoint(int x, int y) { X = x; Y = y; }
            }
            [StructLayout(LayoutKind.Sequential)]
            private struct NativeRect
            {
                internal int Left, Top, Right, Bottom;
                internal Rectangle ToRectangle() { return Rectangle.FromLTRB(Left, Top, Right, Bottom); }
            }
            [DllImport("user32.dll")] internal static extern IntPtr WindowFromPoint(NativePoint point);
            [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr window, uint flags);
            [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
            [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetForegroundWindow(IntPtr window);
            [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
            [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindow(IntPtr window);
            [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindowVisible(IntPtr window);
            [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsIconic(IntPtr window);
            [DllImport("user32.dll")] internal static extern IntPtr GetWindow(IntPtr window, uint command);
            [DllImport("user32.dll")] internal static extern IntPtr GetShellWindow();
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
            [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
            [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetCursorPos(out NativePoint point);
            [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);
            [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(IntPtr window, out NativeRect rectangle);
            [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
            [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ScreenToClient(IntPtr window, ref NativePoint point);
            [DllImport("user32.dll")] internal static extern IntPtr ChildWindowFromPointEx(IntPtr window, NativePoint point, uint flags);
            [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            internal static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr result);
            [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
            private static extern int GetDwmInt(IntPtr window, int attribute, out int value, int size);

            internal static bool IsKeyDown(int key) { return (GetAsyncKeyState(key) & 0x8000) != 0; }
            internal static bool TryGetBounds(IntPtr window, out Rectangle bounds)
            {
                NativeRect native;
                bool success = GetWindowRect(window, out native);
                bounds = success ? native.ToRectangle() : Rectangle.Empty;
                return success;
            }
            internal static Rectangle? VisibleFrame(IntPtr window)
            {
                // GetWindowRect includes invisible resize borders. Use the same
                // physical frame as window capture and fall back if DWM is unavailable.
                try
                {
                    CaptureNativeMethods.NativeRect frame;
                    if (CaptureNativeMethods.GetDwmRect(window, CaptureNativeMethods.DwmExtendedFrameBounds,
                        out frame, Marshal.SizeOf(typeof(CaptureNativeMethods.NativeRect))) == 0)
                        return frame.ToRectangle();
                }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
                return null;
            }
            internal static bool TryGetClientBounds(IntPtr window, out Rectangle bounds)
            {
                NativeRect native;
                NativePoint origin = new NativePoint(0, 0);
                bool success = GetClientRect(window, out native) && ClientToScreen(window, ref origin);
                bounds = success ? new Rectangle(origin.X + native.Left, origin.Y + native.Top, native.Right - native.Left, native.Bottom - native.Top) : Rectangle.Empty;
                return success;
            }
            internal static bool IsCloaked(IntPtr window)
            {
                try
                {
                    int cloaked;
                    return GetDwmInt(window, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0;
                }
                catch (DllNotFoundException) { return false; }
                catch (EntryPointNotFoundException) { return false; }
            }
        }
    }
}
