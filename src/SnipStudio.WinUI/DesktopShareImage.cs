using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;

namespace SnipStudio.WinUI;

internal sealed class DesktopShareImage : IDisposable
{
    private readonly StorageFile file;
    private string? path;

    private DesktopShareImage(StorageFile file, string path)
    {
        this.file = file;
        this.path = path;
    }

    internal static async Task<DesktopShareImage> CreateAsync(byte[] png)
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("SnipStudio-Share-");
        string path = Path.Combine(folder.FullName, "Snip Studio screenshot.png");
        try
        {
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                await output.WriteAsync(png);
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            return new DesktopShareImage(file, path);
        }
        catch
        {
            DeleteWhenAvailable(path);
            throw;
        }
    }

    internal void AddTo(DataPackage data)
    {
        ObjectDisposedException.ThrowIf(path is null, this);
        data.Properties.Title = file.Name;
        data.Properties.Description = "Screenshot from Snip Studio";
        data.RequestedOperation = DataPackageOperation.Copy;
        // Outlook can receive a named attachment. Keep the bitmap available
        // for share targets that consume images and for the shell's preview.
        data.SetStorageItems(new IStorageItem[] { file }, readOnly: true);
        RandomAccessStreamReference bitmap = RandomAccessStreamReference.CreateFromFile(file);
        data.SetBitmap(bitmap);
        data.Properties.Thumbnail = bitmap;
    }

    public void Dispose()
    {
        string? ownedPath = Interlocked.Exchange(ref path, null);
        if (ownedPath is not null) DeleteWhenAvailable(ownedPath);
    }

    private static void DeleteWhenAvailable(string path)
    {
        if (!TryDelete(path)) _ = RetryCleanupAsync(path);
    }

    private static async Task RetryCleanupAsync(string path)
    {
        // A target may briefly retain a read handle after reporting completion.
        for (int attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (TryDelete(path)) return;
        }
        System.Diagnostics.Trace.TraceWarning("A temporary Snip Studio share copy could not be cleaned up.");
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            Directory.Delete(Path.GetDirectoryName(path)!);
            return true;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
