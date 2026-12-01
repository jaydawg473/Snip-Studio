using System.Reflection;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using SnipStudio.WinUI.Backend;
using Windows.Storage;
using Windows.System;

namespace SnipStudio.WinUI;

/// <summary>Native WinUI dialogs. No settings or OS integration changes occur on Cancel.</summary>
public static class DesktopDialogs
{
    internal static string ApplicationVersion { get; } =
        typeof(DesktopDialogs).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0]
        ?? typeof(DesktopDialogs).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    internal static async Task<ContentDialogResult> ShowBoundedAsync(ContentDialog dialog, double maximumBodyHeight)
    {
        XamlRoot root = dialog.XamlRoot ?? throw new ArgumentException("The dialog needs an owner.", nameof(dialog));
        if (dialog.Content is not FrameworkElement body)
            throw new ArgumentException("The dialog needs scrollable content.", nameof(dialog));

        // The template applies this padding to both the body and the command row.
        // Reserve extra space for a wrapped title and the buttons outside the scroller.
        dialog.Resources["ContentDialogPadding"] = new Thickness(24, 14, 24, 14);
        const double chromeHeight = 160;
        void FitBody() => body.MaxHeight = Math.Clamp(root.Size.Height - chromeHeight, 1, maximumBodyHeight);
        void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => FitBody();

        FitBody();
        root.Changed += OnRootChanged;
        try { return await dialog.ShowAsync(); }
        finally { root.Changed -= OnRootChanged; }
    }

    public static Task<string?> ShowRecentAsync(WindowId owner, Func<IReadOnlyList<string>> readAppPaths, string theme, CancellationToken token) =>
        RecentSnipsWindow.ShowAsync(owner, readAppPaths, theme, token);

    public static async Task ShowAboutAsync(XamlRoot root)
    {
        string version = ApplicationVersion;
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = $"""
                Snip Studio {version}
                Automation Forge LLC

                Capture screenshots, annotate images, extract text, and record your screen. Local capture and OCR keep your images and text on this PC.

                Ctrl+O — Open
                Ctrl+V — Paste image
                Ctrl+S — Save
                Ctrl+Shift+S — Save as
                Ctrl+Z / Ctrl+Y — Undo / Redo
                Ctrl+F — Fit
                Ctrl+0 — 100%
                Ctrl+wheel — Zoom around the pointer
                Escape — Cancel the current gesture

                Settings controls global shortcuts, Windows startup, and notification-area behavior. Choose Save editable snip to keep annotations in a .snipstudio project. Standard image exports flatten annotations.

                Check recognized identifiers, quantities, duplicate rows, and selected text against the source image.

                Check for updates downloads and verifies the signed installer for a newer stable release. Open the download folder when you are ready to run Setup.

                Third-party licenses and attribution are included in the release’s licenses folder.
                """
        };
        await ShowBoundedAsync(new ContentDialog
        {
            XamlRoot = root,
            Title = "About Snip Studio",
            CloseButtonText = "Close",
            Content = new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        }, 520);
    }

    /// <summary>Reviews release metadata and downloads the signed installer only when selected.</summary>
    public static async Task ShowUpdatesAsync(XamlRoot root, Action<string> setStatus, CancellationToken cancellationToken)
    {
        DesktopUpdateInfo info = await DesktopUpdateService.CheckAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        DesktopUpdateInstaller? installer = info.Installer;
        Uri? browserInstaller = installer is null ? info.SetupDownloadUri : null;
        string primary = installer is not null ? "Download installer"
            : browserInstaller is not null ? "Download from GitHub" : string.Empty;
        var body = new TextBlock { TextWrapping = TextWrapping.Wrap };
        body.Inlines.Add(new Run
        {
            Text = info.NewerPublishedVersion
                ? $"Available version {info.PublishedTag?.TrimStart('v')} · Installed {info.CurrentVersion}"
                : info.Message
        });
        body.Inlines.Add(new LineBreak());
        if (info.NewerPublishedVersion)
            body.Inlines.Add(new Run { Text = installer is null ? "Opens in your browser.  " : "Downloads a verified installer.  " });
        var releaseNotes = new Hyperlink { NavigateUri = info.ReleaseUri };
        releaseNotes.Inlines.Add(new Run { Text = "Release notes" });
        body.Inlines.Add(releaseNotes);
        setStatus(info.NewerPublishedVersion ? "Snip Studio update available." : info.Message);
        ContentDialogResult result = await ShowBoundedAsync(new ContentDialog
        {
            XamlRoot = root,
            Title = info.NewerPublishedVersion ? "Snip Studio update available" : "Snip Studio updates",
            PrimaryButtonText = primary,
            CloseButtonText = "Close",
            DefaultButton = primary.Length == 0 ? ContentDialogButton.Close : ContentDialogButton.Primary,
            Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        }, 520);
        if (result != ContentDialogResult.Primary) return;
        cancellationToken.ThrowIfCancellationRequested();
        if (installer is null)
        {
            if (browserInstaller is not null && !await Launcher.LaunchUriAsync(browserInstaller))
                throw new InvalidOperationException("Windows could not open the installer download in your browser.");
            return;
        }

        setStatus("Downloading the Snip Studio installer…");
        var progress = new Progress<int>(percent => setStatus($"Downloading the Snip Studio installer… {percent}%"));
        string path;
        string title;
        string message;
        try
        {
            path = await DesktopUpdateService.DownloadInstallerAsync(installer, progress, cancellationToken);
            title = "Installer verified and saved";
            message = Path.GetFileName(path);
            setStatus("Snip Studio installer saved and verified.");
        }
        catch (UpdateInstallerConflictException conflict)
        {
            path = conflict.InstallerPath;
            title = "Existing file blocks the download";
            message = $"Move {Path.GetFileName(path)} out of the Updates folder, then check for updates again.";
            setStatus("The update needs your attention. Review the existing file in the Updates folder.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        string folderPath = Path.GetDirectoryName(path)!;
        result = await ShowBoundedAsync(new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            PrimaryButtonText = "Open folder",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer
            {
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            }
        }, 520);
        if (result != ContentDialogResult.Primary) return;
        cancellationToken.ThrowIfCancellationRequested();
        var folder = await StorageFolder.GetFolderFromPathAsync(folderPath);
        if (!await Launcher.LaunchFolderAsync(folder))
            throw new InvalidOperationException("Windows could not open the Updates folder at " + folderPath);
    }
}
