using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;
using SnipStudio.WinUI;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckDesktopShellContracts()
    {
        CheckPrintPageGeometry();
        CheckTaskbarTaskLinks();
        const string executable = "SnipStudio.exe";
        const string videoCommand = "--record";
        Check(DesktopJumpList.TryGetRecordingDelay([executable, videoCommand], out int immediateVideo) && immediateVideo == 0,
            "The exact taskbar video command opens immediate recording selection");
        Check(DesktopJumpList.TryGetRecordingDelay([executable, "--RECORD", "3"], out int delayedVideo) && delayedVideo == 3,
            "The three-second recording command retains its delay and accepts case variants");
        foreach (string[] recordingRequest in new string[][] { [executable, videoCommand], [executable, videoCommand, "3"] })
            Check(!DesktopJumpList.TryGetCaptureDelay(recordingRequest, out _) &&
                !DesktopJumpList.IsCloseAllWithoutSavingRequest(recordingRequest),
                "Recording commands never trigger screenshot capture or close-all");
        foreach (string[] arguments in new string[][]
        {
            [executable],
            [executable, "record.mp4"],
            [executable, "C:\\Videos\\--record"],
            [executable, "--record=1"],
            [executable, videoCommand, "extra"],
            [executable, videoCommand, "0"],
            [executable, videoCommand, "03"],
            [executable, videoCommand, "5"],
            [executable, videoCommand, "10"],
            [executable, videoCommand, "3", "extra"],
            [executable, "image.png", videoCommand],
            [executable, "--capture", "0"],
            [executable, "--close-all-without-saving"]
        })
            Check(!DesktopJumpList.TryGetRecordingDelay(arguments, out _),
                $"The recording shortcut rejects unrelated or malformed arguments ({string.Join(" ", arguments.Skip(1))})");
        foreach (int seconds in new[] { 0, 3, 5, 10 })
            Check(DesktopJumpList.TryGetCaptureDelay(["SnipStudio.exe", "--capture", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)], out int delay) &&
                delay == seconds, "Taskbar command preserves its one-shot capture delay");
        Check(DesktopJumpList.TryGetCaptureDelay(["SnipStudio.exe", "--capture"], out int immediate) && immediate == 0,
            "Explicit capture with no specified delay starts immediately");
        Check(!DesktopJumpList.TryGetCaptureDelay(["SnipStudio.exe", "image.png"], out _), "Recent-file launches do not start capture");
        Check(!DesktopJumpList.TryGetCaptureDelay(["SnipStudio.exe", "--capture", "7"], out _), "An unrecognized taskbar delay does not start capture");
        Check(!DesktopJumpList.TryGetCaptureDelay(["SnipStudio.exe", "--capture", "5", "extra"], out _), "Extra taskbar arguments do not start capture");
        Check(DesktopJumpList.IsCloseAllWithoutSavingRequest(["SnipStudio.exe", "--close-all-without-saving"]),
            "The exact taskbar close command requests a group discard");
        Check(!DesktopJumpList.IsCloseAllWithoutSavingRequest(["SnipStudio.exe", "--close-all-without-saving", "force"]) &&
            !DesktopJumpList.IsCloseAllWithoutSavingRequest(["SnipStudio.exe", "image.png", "--close-all-without-saving"]),
            "Close-all takes no force mode and never treats a recent-file launch as a discard request");
        Check(DesktopJumpList.IsTaskbarRefreshRequest([executable, "--refresh-taskbar"]) &&
            DesktopJumpList.IsTaskbarRefreshRequest([executable, "--REFRESH-TASKBAR"]),
            "Setup can request the headless taskbar refresh using the exact shortcut switch");
        Check(!DesktopJumpList.IsTaskbarRefreshRequest([executable]) &&
            !DesktopJumpList.IsTaskbarRefreshRequest([executable, "--refresh-taskbar", "image.png"]) &&
            !DesktopJumpList.IsTaskbarRefreshRequest([executable, "image.png", "--refresh-taskbar"]) &&
            !DesktopJumpList.IsTaskbarRefreshRequest([executable, "--refresh-taskbar=1"]),
            "Ordinary launches and malformed arguments cannot enter the taskbar refresh mode");
        CheckTaskbarRefreshOutcomes();
        CheckTaskbarShortcutRefresh();

        const string releasePage = "https://github.com/jaydawg473/Snip-Studio/releases";
        const string tag = "v0.7.0";
        const string file = "SnipStudio-0.7.0-Setup.exe";
        const string releaseUrl = releasePage + "/tag/" + tag;
        const string setupUrl = releasePage + "/download/" + tag + "/" + file;
        Check(DesktopUpdateService.LatestReleaseEndpoint == "https://api.github.com/repos/jaydawg473/Snip-Studio/releases/latest",
            "The in-app update check uses the original Snip Studio stable API");
        var accepted = DesktopUpdateService.ParseLatestRelease("0.6.24", Latest());
        Check(accepted.NewerPublishedVersion && accepted.PublishedTag == tag && accepted.ReleaseUri.AbsoluteUri == releaseUrl && accepted.Installer is null &&
            accepted.SetupDownloadUri?.AbsoluteUri == setupUrl && accepted.PublishedUtc == new DateTimeOffset(2026, 11, 24, 17, 30, 0, TimeSpan.Zero),
            "A stable release upgrades the original version through the exact official tag and Setup asset");
        foreach (string current in new[] { "0.7.0", "0.7.1" })
        {
            var currentInfo = DesktopUpdateService.ParseLatestRelease(current, Latest());
            Check(!currentInfo.NewerPublishedVersion && currentInfo.SetupDownloadUri is null && currentInfo.ReleaseUri.AbsoluteUri == releaseUrl,
                "An equal or older stable release keeps the review link without offering Setup");
        }
        const string patchTag = "v0.7.1";
        const string patchSetup = "SnipStudio-0.7.1-Setup.exe";
        string patchPage = releasePage + "/tag/" + patchTag;
        string patchDownload = releasePage + "/download/" + patchTag + "/" + patchSetup;
        var patch = DesktopUpdateService.ParseLatestRelease("0.7.0", Latest(releaseTag: patchTag, address: patchPage,
            assets: [Asset(patchSetup, patchDownload)]));
        Check(patch.NewerPublishedVersion && patch.PublishedTag == patchTag && patch.SetupDownloadUri?.AbsoluteUri == patchDownload,
            "Snip Studio 0.7.0 recognizes the exact Windows 0.7.1 Setup asset");
        const string digest = "12539c2929f5485f1999fb33f3f54015754d6457c6dfb0680a3ed026d8332b14";
        var installable = DesktopUpdateService.ParseLatestRelease("0.7.0", Latest(releaseTag: patchTag, address: patchPage,
            assets: [Asset(patchSetup, patchDownload, size: 250006560, digest: "sha256:" + digest)]));
        Check(installable.Installer is { Length: 250006560 } package && package.FileName == patchSetup &&
            package.Uri.AbsoluteUri == patchDownload && package.Sha256 == digest.ToUpperInvariant(),
            "The built-in update binds the official installer to its published size and SHA256");
        foreach ((long size, string invalidDigest) in new[] { (0L, "sha256:" + digest), (1073741825L, "sha256:" + digest),
            (250006560L, "sha512:" + digest), (250006560L, "sha256:" + digest[..63] + "z") })
        {
            var fallback = DesktopUpdateService.ParseLatestRelease("0.7.0", Latest(releaseTag: patchTag, address: patchPage,
                assets: [Asset(patchSetup, patchDownload, size: size, digest: invalidDigest)]));
            Check(fallback is { NewerPublishedVersion: true, Installer: null } && fallback.ReleaseUri.AbsoluteUri == patchPage,
                "Unverified package metadata preserves release notes without offering an in-app download");
        }
        const string predecessorTag = "v0.6.21";
        const string predecessorSetup = "SnipStudio-0.6.21-Setup.exe";
        const string predecessorReleaseUrl = releasePage + "/tag/" + predecessorTag;
        var predecessor = DesktopUpdateService.ParseLatestRelease("0.7.0",
            Latest(releaseTag: predecessorTag, address: predecessorReleaseUrl, assets:
                [Asset(predecessorSetup, releasePage + "/download/" + predecessorTag + "/" + predecessorSetup)]));
        Check(predecessor.PublishedTag == predecessorTag && predecessor.ReleaseUri.AbsoluteUri == predecessorReleaseUrl &&
            !predecessor.NewerPublishedVersion && predecessor.SetupDownloadUri is null,
            "The last original installer is never offered to the newer stable build");
        Check(Unavailable(Latest(draft: true)) && Unavailable(Latest(prerelease: true)),
            "Drafts and prereleases cannot appear on the stable channel");
        Check(Unavailable(Latest(releaseTag: "v0.7.0-preview.38")) && Unavailable(Latest(releaseTag: "v0.07.0")) &&
            Unavailable(Latest(releaseTag: "0.7.0")),
            "Stable tags require the exact three-part form even if the release is advertised as stable");
        Check(Unavailable(Latest(address: releaseUrl.Replace("Snip-Studio", "Snip-Studio-WinUI3", StringComparison.Ordinal))) &&
            Unavailable(Latest(address: releaseUrl + "?extra=1")), "A fork or modified release page is rejected");
        Check(Unavailable(Latest(assets: [Asset(state: "new")])), "An asset still being uploaded stays unavailable");
        Check(Unavailable(Latest(assets: [Asset(), Asset()])), "Duplicate matching Setup assets are rejected");
        Check(Unavailable(Latest(assets: [Asset(name: "SnipStudio-WinUI3-0.7.0-Setup.exe")])),
            "Preview installer names cannot pass the original asset check");
        foreach (string address in new[]
        {
            setupUrl + "?extra=1",
            setupUrl.Replace("Snip-Studio", "Snip-Studio-WinUI3", StringComparison.Ordinal),
            setupUrl.Replace("https://github.com/", "https://example.invalid/", StringComparison.Ordinal),
            setupUrl.Replace(tag, "v0.7.1", StringComparison.Ordinal)
        })
            Check(Unavailable(Latest(assets: [Asset(address: address)])), "A noncanonical installer URL is rejected");
        Check(Unavailable(JsonSerializer.SerializeToElement(new[] { Latest() })) &&
            Unavailable(JsonSerializer.SerializeToElement(new { draft = false })), "Malformed latest release metadata stays unavailable");

        static bool Unavailable(JsonElement metadata)
        {
            var result = DesktopUpdateService.ParseLatestRelease("0.6.24", metadata);
            return !result.NewerPublishedVersion && result.PublishedTag is null && result.SetupDownloadUri is null &&
                result.ReleaseUri.AbsoluteUri == releasePage;
        }

        static JsonElement Latest(string releaseTag = tag, string address = releaseUrl, bool draft = false,
            bool prerelease = false, object[]? assets = null) =>
            JsonSerializer.SerializeToElement(new
            {
                tag_name = releaseTag,
                html_url = address,
                published_at = "2026-11-24T12:30:00-05:00",
                draft,
                prerelease,
                assets = assets ?? [Asset()]
            });

        static object Asset(string name = file, string address = setupUrl, string state = "uploaded",
            long? size = null, string? digest = null) => new { name, state, browser_download_url = address, size, digest };
    }

    private static void CheckTaskbarTaskLinks()
    {
        string executable = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        (string Arguments, string Title)?[] expected =
        [
            ("--capture 0", "Take a new screenshot"),
            ("--capture 3", "New screenshot in 3 seconds"),
            null,
            ("--record", "Record video"),
            ("--record 3", "Record video in 3 seconds"),
            null,
            ("--close-all-without-saving", "Close all without saving")
        ];
        var titleKey = new TaskbarFixturePropertyKey(new("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), 2);
        var separatorKey = new TaskbarFixturePropertyKey(new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 6);
        var tasks = DesktopJumpList.CreateTaskLinks(executable);
        try
        {
            Marshal.ThrowExceptionForHR(tasks.GetCount(out uint count));
            Check(count == expected.Length, "The native task collection contains five commands and two separators");
            Guid linkInterface = typeof(DesktopJumpList.IShellLinkW).GUID;
            for (int index = 0; index < expected.Length; index++)
            {
                Marshal.ThrowExceptionForHR(tasks.GetAt((uint)index, ref linkInterface, out object item));
                try
                {
                    var link = (DesktopJumpList.IShellLinkW)item;
                    var store = (ITaskbarFixturePropertyStore)item;
                    var target = new StringBuilder(260);
                    var arguments = new StringBuilder(260);
                    Marshal.ThrowExceptionForHR(link.GetPath(target, target.Capacity, 0, 4)); // SLGP_RAWPATH
                    Marshal.ThrowExceptionForHR(link.GetArguments(arguments, arguments.Capacity));
                    string? title = ReadStringProperty(store, titleKey);
                    string? appId = ReadStringProperty(store, TaskbarFixtureAppIdKey);
                    Marshal.ThrowExceptionForHR(store.GetValue(ref separatorKey, out TaskbarFixturePropertyValue value));
                    try
                    {
                        if (expected[index] is { } command)
                        {
                            Check(value.Kind == 0 && string.Equals(target.ToString(), executable, StringComparison.OrdinalIgnoreCase) &&
                                arguments.ToString() == command.Arguments && title == command.Title && appId == "AutomationForge.SnipStudio",
                                $"Native task {index + 1} preserves its command, target, title and AppUserModelID");
                        }
                        else
                        {
                            Check(value.Kind == 11 && value.Boolean == -1 && target.Length == 0 && arguments.Length == 0 &&
                                title is null && appId is null,
                                $"Native task {index + 1} is a blank, non-launchable Shell link marked with the separator property");
                        }
                    }
                    finally { ClearTaskbarFixtureProperty(ref value); }
                }
                finally { Marshal.FinalReleaseComObject(item); }
            }
        }
        finally { Marshal.FinalReleaseComObject(tasks); }

        static string? ReadStringProperty(ITaskbarFixturePropertyStore store, TaskbarFixturePropertyKey key)
        {
            Marshal.ThrowExceptionForHR(store.GetValue(ref key, out TaskbarFixturePropertyValue value));
            try
            {
                return value.Kind switch
                {
                    0 => null,
                    31 => Marshal.PtrToStringUni(value.Pointer),
                    _ => throw new InvalidOperationException("Expected a native Unicode Shell link property.")
                };
            }
            finally { ClearTaskbarFixtureProperty(ref value); }
        }
    }

    private static void CheckTaskbarRefreshOutcomes()
    {
        foreach ((DesktopJumpList.RefreshStatus status, int expectedCode) in new[]
        {
            (DesktopJumpList.RefreshStatus.Refreshed, 0),
            (DesktopJumpList.RefreshStatus.RecentUnavailable, 0),
            (DesktopJumpList.RefreshStatus.ShortcutsIncomplete, 2),
            (DesktopJumpList.RefreshStatus.MenuUnavailable, 1),
            (DesktopJumpList.RefreshStatus.IdentityUnavailable, 1),
            (DesktopJumpList.RefreshStatus.WorkerUnavailable, 1),
            (DesktopJumpList.RefreshStatus.ExecutableUnverified, 1),
            (DesktopJumpList.RefreshStatus.TimedOut, 3)
        })
        {
            var outcome = new DesktopJumpList.RefreshResult(status);
            Check(outcome.ExitCode == expectedCode && !string.IsNullOrWhiteSpace(outcome.Message),
                $"Taskbar outcome {status} has exit code {expectedCode} and fixed user feedback");
        }

        var pending = new TaskCompletionSource<DesktopJumpList.RefreshResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedOut = DesktopJumpList.WaitForRefreshAsync(pending.Task, TimeSpan.Zero).GetAwaiter().GetResult();
        Check(timedOut.Status == DesktopJumpList.RefreshStatus.TimedOut && timedOut.ExitCode == 3 && !pending.Task.IsCompleted,
            "A refresh that exceeds its deadline reports a timeout without canceling the shared Windows operation");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Task<DesktopJumpList.RefreshResult> canceled = DesktopJumpList.WaitForRefreshAsync(pending.Task, Timeout.InfiniteTimeSpan, cancellation.Token);
        try { canceled.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        Check(canceled.IsCanceled && !pending.Task.IsCompleted,
            "Canceling an in-app wait leaves the shared Windows refresh available to other callers");

        var completed = new DesktopJumpList.RefreshResult(DesktopJumpList.RefreshStatus.ShortcutsIncomplete, unchecked((int)0x80070005));
        pending.SetResult(completed);
        var result = DesktopJumpList.WaitForRefreshAsync(pending.Task, TimeSpan.Zero).GetAwaiter().GetResult();
        Check(result == completed && result.Message.Contains("could not refresh every", StringComparison.Ordinal),
            "A completed refresh preserves its partial outcome and diagnostic code even with a zero wait budget");
    }

    private static void CheckTaskbarShortcutRefresh()
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("The check runner has no executable path.");
        string otherExecutable = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        const string foreignId = "AutomationForge.OtherTaskbarFixture";
        DirectoryInfo temporaryFolder = Directory.CreateTempSubdirectory("snip-taskbar-checks-");
        string launcher = Path.Combine(temporaryFolder.FullName, "legacy.lnk");
        string foreign = Path.Combine(temporaryFolder.FullName, "foreign-id.lnk");
        string withArguments = Path.Combine(temporaryFolder.FullName, "capture-action.lnk");
        string otherTarget = Path.Combine(temporaryFolder.FullName, "other-target.lnk");
        try
        {
            WriteFixture(launcher, executable, "", null);
            Check(ReadFixture(launcher).AppId is null, "The legacy taskbar fixture begins without an application ID");
            Check(DesktopJumpList.RefreshShortcut(launcher, executable), "Refresh accepts a legacy shortcut for the current launcher");
            var updated = ReadFixture(launcher);
            Check(updated.AppId == DesktopJumpList.ApplicationId &&
                string.Equals(updated.Target, executable, StringComparison.OrdinalIgnoreCase) && updated.Arguments.Length == 0,
                "The saved shortcut adopts Snip Studio's identity and retains its target and launch arguments");
            byte[] afterMigration = File.ReadAllBytes(launcher);
            Check(DesktopJumpList.RefreshShortcut(launcher, executable) && File.ReadAllBytes(launcher).SequenceEqual(afterMigration),
                "An already-tagged shortcut stays byte-for-byte intact on another refresh");

            WriteFixture(foreign, executable, "", foreignId);
            WriteFixture(withArguments, executable, "--capture 3", null);
            WriteFixture(otherTarget, otherExecutable, "", null);
            foreach (string protectedShortcut in new[] { foreign, withArguments, otherTarget })
            {
                byte[] original = File.ReadAllBytes(protectedShortcut);
                Check(DesktopJumpList.RefreshShortcut(protectedShortcut, executable) &&
                    File.ReadAllBytes(protectedShortcut).SequenceEqual(original),
                    $"Refresh preserves the shortcut fixture {Path.GetFileName(protectedShortcut)}");
            }
            Check(ReadFixture(foreign).AppId == foreignId && ReadFixture(withArguments).Arguments == "--capture 3" &&
                string.Equals(ReadFixture(otherTarget).Target, otherExecutable, StringComparison.OrdinalIgnoreCase),
                "Independent shell-link reads confirm the foreign identity, capture argument and unrelated target");
            string missing = Path.Combine(temporaryFolder.FullName, "not-pinned.lnk");
            Check(DesktopJumpList.RefreshShortcut(missing, executable) && !File.Exists(missing),
                "Refreshing a missing shortcut never creates a pin");
        }
        finally
        {
            foreach (string path in new[] { launcher, foreign, withArguments, otherTarget })
                File.Delete(path);
            temporaryFolder.Delete();
        }

        static object CreateShellLink() =>
            Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"), throwOnError: true)!)!;

        static void WriteFixture(string path, string target, string arguments, string? appId)
        {
            object shortcut = CreateShellLink();
            try
            {
                var link = (DesktopJumpList.IShellLinkW)shortcut;
                Marshal.ThrowExceptionForHR(link.SetPath(target));
                Marshal.ThrowExceptionForHR(link.SetArguments(arguments));
                if (appId is not null)
                {
                    var store = (ITaskbarFixturePropertyStore)shortcut;
                    TaskbarFixturePropertyKey key = TaskbarFixtureAppIdKey;
                    var value = new TaskbarFixturePropertyValue { Kind = 31, Pointer = Marshal.StringToCoTaskMemUni(appId) };
                    try
                    {
                        Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref value));
                        Marshal.ThrowExceptionForHR(store.Commit());
                    }
                    finally { ClearTaskbarFixtureProperty(ref value); }
                }
                ((IPersistFile)shortcut).Save(path, true);
            }
            finally { Marshal.FinalReleaseComObject(shortcut); }
        }

        static (string Target, string Arguments, string? AppId) ReadFixture(string path)
        {
            object shortcut = CreateShellLink();
            try
            {
                ((IPersistFile)shortcut).Load(path, 0); // STGM_READ
                var link = (DesktopJumpList.IShellLinkW)shortcut;
                var target = new StringBuilder(32768);
                var arguments = new StringBuilder(1024);
                Marshal.ThrowExceptionForHR(link.GetPath(target, target.Capacity, 0, 4));
                Marshal.ThrowExceptionForHR(link.GetArguments(arguments, arguments.Capacity));
                TaskbarFixturePropertyKey key = TaskbarFixtureAppIdKey;
                Marshal.ThrowExceptionForHR(((ITaskbarFixturePropertyStore)shortcut).GetValue(ref key, out TaskbarFixturePropertyValue value));
                try
                {
                    string? appId = value.Kind switch
                    {
                        0 => null,
                        31 => Marshal.PtrToStringUni(value.Pointer),
                        _ => throw new InvalidDataException($"The fixture App ID has unexpected property type {value.Kind}.")
                    };
                    return (Environment.ExpandEnvironmentVariables(target.ToString()), arguments.ToString(), appId);
                }
                finally { ClearTaskbarFixtureProperty(ref value); }
            }
            finally { Marshal.FinalReleaseComObject(shortcut); }
        }
    }

    private static readonly TaskbarFixturePropertyKey TaskbarFixtureAppIdKey =
        new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);

    [StructLayout(LayoutKind.Sequential)]
    private struct TaskbarFixturePropertyKey(Guid format, uint id)
    {
        public Guid Format = format;
        public uint Id = id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct TaskbarFixturePropertyValue
    {
        [FieldOffset(0)] public ushort Kind;
        [FieldOffset(8)] public short Boolean;
        [FieldOffset(8)] public nint Pointer;
    }

    [DllImport("ole32.dll", EntryPoint = "PropVariantClear", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ClearTaskbarFixtureProperty(ref TaskbarFixturePropertyValue value);

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarFixturePropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out TaskbarFixturePropertyKey key);
        [PreserveSig] int GetValue(ref TaskbarFixturePropertyKey key, out TaskbarFixturePropertyValue value);
        [PreserveSig] int SetValue(ref TaskbarFixturePropertyKey key, ref TaskbarFixturePropertyValue value);
        [PreserveSig] int Commit();
    }
}
