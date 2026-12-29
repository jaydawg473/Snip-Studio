using System.Diagnostics;
using System.Text.Json;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckCaptureReadyAsync()
    {
        var normal = new CaptureRequest { FromEditorNew = true, OwnerWindow = 42 };
        Check(!CaptureCoordinator.NeedsTransitionWait(normal, true, true),
            "Immediate New with a hidden owner and disabled transitions goes straight to the compositor");
        Check(CaptureCoordinator.NeedsTransitionWait(normal, false, true) &&
            CaptureCoordinator.NeedsTransitionWait(normal, true, false) &&
            CaptureCoordinator.NeedsTransitionWait(new CaptureRequest { FromEditorNew = true }, true, true) &&
            CaptureCoordinator.NeedsTransitionWait(new CaptureRequest { OwnerWindow = 42 }, true, true) &&
            CaptureCoordinator.NeedsTransitionWait(new CaptureRequest { FromEditorNew = true, OwnerWindow = 42, DelaySeconds = 3 }, true, true) &&
            CaptureCoordinator.NeedsTransitionWait(new CaptureRequest { FromEditorNew = true, OwnerWindow = 42, KeepOwnerVisible = true }, true, true),
            "An unsuppressed transition, shell launch, timer or visible owner keeps the animation grace period");
        var events = new List<int>();
        Task Delay(int ms, CancellationToken token) { events.Add(ms); return Task.CompletedTask; }
        int requests = 0;
        (Task<int>, bool) Frame() { events.Add(0); return (Task.FromResult(0), ++requests > 1); }
        await CaptureCoordinator.WaitForFreshFrameAsync(default, false, Frame, Delay);
        Check(events.SequenceEqual(new[] { 0, 0 }), "A flush left by a canceled snip is drained before requesting the current frame");
        events.Clear();
        await CaptureCoordinator.WaitForFreshFrameAsync(default, true, Frame, Delay);
        Check(events.SequenceEqual(new[] { 220, 0 }), "A menu or unsuppressed transition settles before requesting the frame");
        events.Clear();
        await CaptureCoordinator.WaitForFreshFrameAsync(default, false, () => (Task.FromResult(1), true), Delay);
        Check(events.SequenceEqual(new[] { 220 }), "An unavailable compositor restores the full grace period");
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await ExpectAsync<OperationCanceledException>(
            () => CaptureCoordinator.SettleCompositorAsync(stopped.Token, false),
            "Fast capture honors cancellation before synchronizing");
        using var during = new CancellationTokenSource();
        Task delayed = CaptureCoordinator.SettleCompositorAsync(during.Token, true);
        during.Cancel();
        await ExpectAsync<OperationCanceledException>(() => delayed, "Fallback settling can be canceled");
    }

    // The live compositor may be timed without hiding a window, reading
    // desktop pixels or moving the pointer. This is one stage, not click-to-drag.
    private static int RunCaptureReadySpeedChecks(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var measurements = new List<object>();
        foreach (bool animations in new[] { false, true })
        {
            var elapsed = new List<double>();
            for (int i = 0; i < 10; ++i)
            {
                var sw = Stopwatch.StartNew();
                CaptureCoordinator.SettleCompositorAsync(CancellationToken.None, animations).GetAwaiter().GetResult();
                elapsed.Add(sw.Elapsed.TotalMilliseconds);
            }
            measurements.Add(new { animations, coldMs = elapsed.First(), warmMs = elapsed.Skip(1),
                medianMs = elapsed.Skip(1).Order().ElementAt(4) });
        }
        File.WriteAllText(Path.Combine(outputDirectory, "capture-ready.json"),
            JsonSerializer.Serialize(measurements, new JsonSerializerOptions { WriteIndented = true }));
        // Exercise actual DWM permissions on a process-owned HWND. Never
        // show the form, capture the desktop, or change the active window.
        using var owner = new System.Windows.Forms.Form { ShowInTaskbar = false };
        nint hwnd = owner.Handle;
        int? before = CaptureCoordinator.HiddenCaptureOwner.ReadTransitionSetting(hwnd);
        bool applied;
        int? during;
        using (var hidden = CaptureCoordinator.HiddenCaptureOwner.BeginHide(hwnd))
        {
            applied = hidden.SuppressionApplied;
            during = CaptureCoordinator.HiddenCaptureOwner.ReadTransitionSetting(hwnd);
        }
        int? after = CaptureCoordinator.HiddenCaptureOwner.ReadTransitionSetting(hwnd);
        File.WriteAllText(Path.Combine(outputDirectory, "window-transition.json"),
            JsonSerializer.Serialize(new { before, applied, during, after, owner.Visible }));
        Check(applied && (during is null || during != 0) && before == after && !owner.Visible,
            "DWM accepts suppression on our hidden test window and restores its previous setting when readable");
        return 0;
    }
}
