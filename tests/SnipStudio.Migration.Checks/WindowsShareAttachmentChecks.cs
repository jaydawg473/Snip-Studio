using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio.WinUI;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;

internal static partial class Program
{
    private static async Task CheckWindowsShareAttachmentAsync()
    {
        using var source = new Bitmap(3, 2);
        source.SetPixel(1, 1, Color.FromArgb(150, 23, 51, 97));
        using var png = new MemoryStream();
        source.Save(png, ImageFormat.Png);
        byte[] original = png.ToArray();

        using var lease = await DesktopShareImage.CreateAsync(original);
        using var other = await DesktopShareImage.CreateAsync(original);
        var package = new DataPackage();
        lease.AddTo(package);
        DataPackageView view = package.GetView();
        Check(view.Contains(StandardDataFormats.StorageItems), "Windows Share advertises a file attachment");
        Check(view.Contains(StandardDataFormats.Bitmap), "Windows Share advertises a bitmap for image targets");
        Check(package.RequestedOperation == DataPackageOperation.Copy && package.Properties.Thumbnail is not null,
            "Windows Share offers a copy with a shell preview");
        IReadOnlyList<IStorageItem> items = await view.GetStorageItemsAsync();
        Check(items.Count == 1 && items[0] is StorageFile, "Windows Share delivers exactly one file");
        var attachment = (StorageFile)items[0];
        Check(attachment.Name == "Snip Studio screenshot.png", "The attachment has a PNG filename");
        Check((await File.ReadAllBytesAsync(attachment.Path)).SequenceEqual(original), "The attachment preserves the exact generated PNG");

        RandomAccessStreamReference bitmap = await view.GetBitmapAsync();
        using (IRandomAccessStreamWithContentType content = await bitmap.OpenReadAsync())
        using (var reader = new DataReader(content.GetInputStreamAt(0)))
        {
            uint length = await reader.LoadAsync((uint)original.Length);
            byte[] bytes = new byte[length];
            reader.ReadBytes(bytes);
            Check(content.Size == (ulong)original.Length && bytes.SequenceEqual(original),
                "The named attachment and bitmap carry the same image bytes");
        }

        var otherPackage = new DataPackage();
        other.AddTo(otherPackage);
        IReadOnlyList<IStorageItem> otherItems = await otherPackage.GetView().GetStorageItemsAsync();
        string otherPath = otherItems[0].Path;
        Check(!string.Equals(otherPath, attachment.Path, StringComparison.OrdinalIgnoreCase),
            "Simultaneous shares do not overwrite each other");
        string firstPath = attachment.Path;
        lease.Dispose();
        Check(!File.Exists(firstPath) && File.Exists(otherPath), "Closing one share cleans up only its own temporary copy");
    }
}
