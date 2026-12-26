using Avalonia.Platform.Storage;
using RetroImage.Core.Images;
using RetroImage.Core.Operations;

namespace RetroImage.UI.Services;

/// <summary>Helpers around Avalonia's storage API (works on desktop and in the browser).</summary>
public static class StorageHelpers
{
    public static readonly FilePickerFileType DiskImages = new("Floppy disk images")
    {
        Patterns = ImageLoader.SupportedExtensions.Select(e => "*." + e).ToArray(),
    };

    public static readonly FilePickerFileType RawImage = new("Raw floppy image (*.img)") { Patterns = ["*.img"] };
    public static readonly FilePickerFileType ImaImage = new("Raw floppy image (*.ima)") { Patterns = ["*.ima"] };
    public static readonly FilePickerFileType VfdImage = new("Virtual floppy (*.vfd)") { Patterns = ["*.vfd"] };

    public static readonly FilePickerFileType AnyFile = new("All files") { Patterns = ["*"] };

    public static async Task<byte[]> ReadAllBytesAsync(IStorageFile file)
    {
        await using var stream = await file.OpenReadAsync();
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        return ms.ToArray();
    }

    public static async Task WriteAllBytesAsync(IStorageFile file, byte[] data)
    {
        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await stream.WriteAsync(data);
        await stream.FlushAsync();
    }

    public static async Task<DateTime?> GetModifiedAsync(IStorageItem item)
    {
        try
        {
            var props = await item.GetBasicPropertiesAsync();
            return props.DateModified?.LocalDateTime;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Reads files and folders (recursively) into source items relative to their parent.</summary>
    public static async Task<List<SourceItem>> CollectAsync(IEnumerable<IStorageItem> items)
    {
        var result = new List<SourceItem>();
        foreach (var item in items) await CollectAsync(item, "", result);
        return result;
    }

    private static async Task CollectAsync(IStorageItem item, string prefix, List<SourceItem> result)
    {
        string path = prefix + item.Name;
        switch (item)
        {
            case IStorageFile file:
                result.Add(SourceItem.File(path, await ReadAllBytesAsync(file), await GetModifiedAsync(file)));
                break;
            case IStorageFolder folder:
                result.Add(SourceItem.Directory(path, await GetModifiedAsync(folder)));
                await foreach (var child in folder.GetItemsAsync())
                    await CollectAsync(child, path + "/", result);
                break;
        }
    }
}
