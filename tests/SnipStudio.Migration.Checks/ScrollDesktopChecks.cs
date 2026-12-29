using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    // Interactive only. Bind to a freshly launched copy of this test executable.
    // No image data is persisted and no global input or clipboard is used.
    private static int CheckScrollDesktop()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        int exit = 1;
        async void Start(object? sender, EventArgs args)
        {
            Application.Idle -= Start;
            try
            {
                await CheckScrollDesktopAsync(true);
                await CheckScrollDesktopAsync(false);
                exit = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { Application.ExitThread(); }
        }
        Application.Idle += Start;
        Application.Run();
        return exit;
    }

    private static async Task CheckScrollDesktopAsync(bool show)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = cancellation.Token;
        using var expected = CreateScrollDesktopPage();
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--scroll-desktop-fixture")
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not open the synthetic test page.");
        try
        {
            var fields = (await child.StandardOutput.ReadLineAsync(token))?.Split(' ');
            if (fields is not ["READY", var hwnd, var x, var y])
                throw new InvalidOperationException("No test window.");
            nint target = nint.Parse(hwnd);
            var region = new Rectangle(int.Parse(x), int.Parse(y), expected.Width, 794);
            await Task.Delay(350, token);
            child.Refresh();
            if (child.HasExited || child.MainWindowHandle != target || target == 0 ||
                !Screen.FromRectangle(region).Bounds.Contains(region))
                throw new InvalidOperationException("Unexpected fixture bounds or window identity.");
            using var hud = new CaptureSessionHud(region, cancellation);
            using var outline = show ? new CaptureStripOutline() : null;
            bool activated = false, finish = false;
            int flashes = 0;
            hud.Activated += (_, _) => activated = true;
            if (outline != null) outline.Activated += (_, _) => activated = true;
            hud.Show();
            if (GetForegroundWindow() != target || !IsNativeTopMost(hud.Handle) || activated)
                throw new InvalidOperationException($"Test page was not in front. HUD activation={activated}, topmost={IsNativeTopMost(hud.Handle)}");
            var service = CaptureCoordinator.CreateScrollingService(region, hud, outline, null, token);
            if (service.ShowStripAsync is { } flash)
            {
                service.ShowStripAsync = async (strip, cancel) =>
                {
                    var pending = flash(strip, cancel);
                    strip.Offset(region.Location);
                    bool visible = outline!.IsShowing && outline.Bounds == strip && IsNativeTopMost(outline.Handle)
                        && GetForegroundWindow() == target;
                    await pending;
                    if (!visible || outline.IsShowing || GetForegroundWindow() != target)
                        throw new InvalidOperationException("Strip geometry, visibility or focus changed.");
                    flashes++;
                };
            }
            var clock = Stopwatch.StartNew();
            using var result = await service.CaptureAsync(region, p =>
            {
                hud.UpdateProgress(p.FrameCount, p.Height, p.Status);
                finish = p.Height >= expected.Height;
            }, () => finish || hud.FinishRequested, token);
            clock.Stop();
            bool same = ScrollingCaptureService.FramesIdentical(expected, result.Image);
            bool focused = !activated && GetForegroundWindow() == target;
            Console.WriteLine($"Outline={show}, size={result.Image.Size}, views={result.FrameCount}, flashes={flashes}, " +
                $"RGB match={same}, focus={focused}, end={result.EndReason}, elapsed={clock.ElapsedMilliseconds}ms");
            hud.FinishAndClose();
            if (!focused || !same || result.FrameCount < 2 || result.EndReason != ScrollingCaptureEndReason.UserStopped ||
                flashes != (show ? result.FrameCount - 1 : 0))
                throw new InvalidOperationException("Scrolling desktop mismatch: " + result.Detail);
        }
        finally
        {
            if (!child.HasExited) child.CloseMainWindow();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
