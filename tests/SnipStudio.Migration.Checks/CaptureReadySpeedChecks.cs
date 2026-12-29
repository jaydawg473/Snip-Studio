using System.Diagnostics;
using System.Text.Json;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckCaptureReadyAsync()
    {
        var normal = new CaptureRequest { OwnerWindow = 42 };
        Check(!CaptureCoordinator.NeedsTransitionWait(normal, true, true),
            "Immediate New with a hidden owner and disabled transitions goes straight to the compositor");
        Check(CaptureCoordinator.NeedsTransitionWait(normal, false, true) &&
            CaptureCoordinator.NeedsTransitionWait(normal, true, false) &&
            CaptureCoordinator.NeedsTransitionWait(new CaptureRequest(), true, true) &&
            CaptureCoordinator.NeedsTransitionWait(new CaptureRequest { OwnerWindow = 42, DelaySeconds = 3 }, true, true) &&
            CaptureCoordinator.NeedsTransitionWait(new CaptureRequest { OwnerWindow = 42, KeepOwnerVisible = true }, true, true),
            "An unsuppressed transition, shell launch, timer or visible owner keeps the animation grace period");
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
        return 0;
    }
}
