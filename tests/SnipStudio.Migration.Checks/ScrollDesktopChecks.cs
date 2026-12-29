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
    private static int CheckScrollDesktop(bool edge = false)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        int exit = 1;
        async void Start(object? sender, EventArgs args)
        {
            Application.Idle -= Start;
            try
            {
                bool withOutline = await CheckScrollDesktopAsync(true, edge);
                bool withoutOutline = await CheckScrollDesktopAsync(false, edge);
                if (withOutline && withoutOutline) exit = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { Application.ExitThread(); }
        }
        Application.Idle += Start;
        Application.Run();
        return exit;
    }

    private static async Task<bool> CheckScrollDesktopAsync(bool show, bool edge)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = cancellation.Token;
        using var expected = CreateScrollDesktopPage();
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, edge ? "--scroll-edge-fixture" : "--scroll-desktop-fixture")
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
            if (!same && expected.Size == result.Image.Size)
            {
                int count = 0, corners = 0, firstY = expected.Height, lastY = -1;
                var joins = new HashSet<int>(result.JoinRows.Append(expected.Height));
                for (int yPos = 0; yPos < expected.Height; yPos++)
                for (int xPos = 0; xPos < expected.Width; xPos++)
                {
                    if (((expected.GetPixel(xPos, yPos).ToArgb() ^ result.Image.GetPixel(xPos, yPos).ToArgb()) & 0xffffff) == 0) continue;
                    count++;
                    firstY = Math.Min(firstY, yPos);
                    lastY = yPos;
                    if ((xPos < 12 || xPos >= expected.Width - 12) && joins.Any(row => row > yPos && row - yPos <= 12)) corners++;
                }
                Console.WriteLine($"Different pixels={count}, lower corners={corners}, rows={firstY}..{lastY}, joins={string.Join(",", joins)}");
            }
            if (edge && focused && expected.Size == result.Image.Size)
            {
                // No later frame can expose the final rounded window corners.
                // Check those pixels against the actual displayed window and
                // every other pixel against the original unwindowed bitmap.
                using (var g = Graphics.FromImage(expected))
                {
                    foreach (int left in new[] { 0, expected.Width - 12 })
                        g.CopyFromScreen(region.Left + left, region.Bottom - 12, left, expected.Height - 12, new Size(12, 12));
                }
                same = ScrollingCaptureService.FramesIdentical(expected, result.Image);
                Console.WriteLine($"All interior joins plus displayed terminal corners match={same}");
            }
            return focused && same && result.FrameCount > 1 && result.EndReason == ScrollingCaptureEndReason.UserStopped &&
                flashes == (show ? result.FrameCount - 1 : 0);
        }
        finally
        {
            if (!child.HasExited) child.CloseMainWindow();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
