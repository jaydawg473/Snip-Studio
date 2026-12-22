using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace SnipStudio.WinUI;

// Separate from the group-close protocol. The launcher sends only a delay,
// never an image, file name, or command line. The editor owns save/cancel.
internal static partial class TaskbarEditorCloseRequest
{
    internal static readonly uint ScreenshotMessage = RegisterWindowMessageW("AutomationForge.SnipStudio.Screenshot.v1");
    internal const nuint ScreenshotAccepted = 0x5354;
    private static string ScreenshotPipe(uint pid) => "AutomationForge.SnipStudio.Screenshot." + pid;

    internal static async Task<bool> TryForwardScreenshotAsync(int seconds)
    {
        if (ScreenshotMessage == 0 || seconds is not (0 or 3 or 5 or 10) ||
            Environment.ProcessPath is not string executable) return false;
        using var identity = WindowsIdentity.GetCurrent();
        using var current = Process.GetCurrentProcess();
        if (identity.User is not SecurityIdentifier owner) return false;
        bool delivered = false;
        try
        {
            using var pipe = new NamedPipeServerStream(ScreenshotPipe((uint)current.Id), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            uint recipient = 0;
            var candidates = new Dictionary<uint, bool>();
            long start = Environment.TickCount64;
            EnumWindows((hwnd, _) =>
            {
                if (Environment.TickCount64 - start > 1200) return false;
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == current.Id) return true;
                if (!candidates.TryGetValue(pid, out bool eligible))
                    candidates[pid] = eligible = MatchesRunningEditor(pid, current.SessionId, owner, executable);
                if (!eligible) return true;
                if (SendMessageTimeoutW(hwnd, ScreenshotMessage, (nuint)current.Id, 0, SendBlockedAbortIfHung,
                    200, out nuint response) == 0 || response != ScreenshotAccepted) return true;
                recipient = pid;
                return false;
            }, 0);
            if (recipient == 0) return false;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) || peer != recipient ||
                !MatchesRunningEditor(peer, current.SessionId, owner, executable)) return false;
            AllowSetForegroundWindow(peer);
            await pipe.WriteAsync(new byte[] { (byte)seconds }, deadline.Token).ConfigureAwait(false);
            // A lost reply after dispatch must not trigger a second capture.
            delivered = true;
            var reply = new byte[1];
            if (await pipe.ReadAsync(reply, deadline.Token).ConfigureAwait(false) == 1 && reply[0] == 0)
                delivered = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // When no editor answers, keep the normal standalone capture path.
        }
        return delivered;
    }

    internal static async Task ReceiveScreenshotAsync(uint sender, Func<int, bool> startCapture)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var current = Process.GetCurrentProcess();
        if (identity.User is not SecurityIdentifier owner || Environment.ProcessPath is not string executable ||
            !MatchesRunningEditor(sender, current.SessionId, owner, executable)) return;
        try
        {
            using var pipe = new NamedPipeClientStream(".", ScreenshotPipe(sender), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await pipe.ConnectAsync(deadline.Token);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) || peer != sender) return;
            var data = new byte[1];
            if (await pipe.ReadAsync(data, deadline.Token) != 1) return;
            // Resume on the editor dispatcher so the state check and start are atomic.
            bool started = data[0] is (0 or 3 or 5 or 10) && startCapture(data[0]);
            await pipe.WriteAsync(new byte[] { started ? (byte)1 : (byte)0 }, deadline.Token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
}