using SnipStudio.WinUI;
using SnipStudio.WinUI.Backend;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

internal static partial class Program
{
    private static async Task CheckFileDropAsync(string output)
    {
        static DataPackageView Drop(params IStorageItem[] items)
        {
            var package = new DataPackage();
            package.SetStorageItems(items, true);
            return package.GetView();
        }
        string png = Path.Combine(output, "drop test.PNG");
        using (var image = new System.Drawing.Bitmap(47, 31))
            image.Save(png, System.Drawing.Imaging.ImageFormat.Png);
        var file = await StorageFile.GetFileFromPathAsync(png);
        var single = Drop(file);
        var text = new DataPackage();
        text.SetText(png);
        Check(DesktopFileDrop.Accepts(single, DataPackageOperation.Copy | DataPackageOperation.Move) &&
            !DesktopFileDrop.Accepts(single, DataPackageOperation.Move) &&
            !DesktopFileDrop.Accepts(text.GetView(), DataPackageOperation.Copy),
            "Only copy-capable storage drops are accepted, not paths supplied as text");
        var result = await DesktopFileDrop.ResolveAsync(single, CancellationToken.None);
        Check(result.Path == png && result.Error == null, "A real Windows storage drop resolves the exact image path");
        using var editor = new EditorSession();
        await editor.OpenWithSaveTargetAsync(result.Path!, CancellationToken.None);
        Check(editor.ImageWidth == 47 && editor.ImageHeight == 31, "Dropped PNG opens at its original dimensions");
        var folder = await StorageFolder.GetFolderFromPathAsync(output);
        foreach (var invalid in new[] { Drop(folder), Drop(file, folder) })
            Check(await DesktopFileDrop.ResolveAsync(invalid, CancellationToken.None) is (null, not null),
                "Folders and multiple items are rejected");
        foreach (string suffix in new[] { ".Mp4", EditorSession.EditableProjectExtension, ".txt" })
        {
            string path = Path.Combine(output, "drop route" + suffix);
            File.WriteAllBytes(path, []);
            var view = Drop(await StorageFile.GetFileFromPathAsync(path));
            var route = await DesktopFileDrop.ResolveAsync(view, CancellationToken.None);
            Check(suffix == ".txt" ? route is (null, not null) :
                route.Path == path && DesktopFileDrop.IsVideo(path) == (suffix == ".Mp4"),
                "File picker and drop route agree for " + suffix);
        }
        await ExpectAsync<OperationCanceledException>(
            () => DesktopFileDrop.ResolveAsync(single, new CancellationToken(true)),
            "A canceled drop never opens the file");
    }
}
