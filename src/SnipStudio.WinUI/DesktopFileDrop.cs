using SnipStudio.WinUI.Backend;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace SnipStudio.WinUI;

internal static class DesktopFileDrop
{
    internal static readonly string[] EditorExtensions =
        [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", EditorSession.EditableProjectExtension];
    internal static readonly string[] VideoExtensions = [".mp4", ".mov", ".wmv", ".avi", ".m4v", ".webm", ".mkv"];

    internal static bool IsVideo(string path) =>
        VideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    internal static bool Accepts(DataPackageView data, DataPackageOperation allowed) =>
        (allowed & DataPackageOperation.Copy) != 0 && data.Contains(StandardDataFormats.StorageItems);

    internal static async Task<(string? Path, string? Error)> ResolveAsync(DataPackageView data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        IReadOnlyList<IStorageItem> items;
        try
        {
            items = await data.GetStorageItemsAsync().AsTask(budget.Token).WaitAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new TimeoutException("The dropped file did not respond. Try opening it from File Explorer again.");
        }
        token.ThrowIfCancellationRequested();
        if (items.Count != 1 || items[0] is not StorageFile file)
            return (null, "Drop one file at a time. Folders cannot be opened.");
        string path = file.Path;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return (null, "Save the file to disk first, then drop it here.");
        if (!EditorExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) && !IsVideo(path))
            return (null, "Drop a supported image, editable snip, or video file.");
        return (path, null);
    }
}
