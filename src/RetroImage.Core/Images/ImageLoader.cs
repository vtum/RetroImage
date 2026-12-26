using RetroImage.Core.Geometry;

namespace RetroImage.Core.Images;

/// <summary>Detects the container format of a disk image file and loads it.</summary>
public static class ImageLoader
{
    /// <summary>File extensions the loader understands (for open dialogs).</summary>
    public static IReadOnlyList<string> SupportedExtensions { get; } =
        ["img", "ima", "vfd", "flp", "dsk", "bin", "imd"];

    /// <summary>File extensions the image can be saved as.</summary>
    public static IReadOnlyList<string> SaveExtensions { get; } = ["img", "ima", "vfd", "flp", "dsk"];

    public static DiskImage Load(byte[] data, string? fileName = null)
    {
        if (data.Length == 0) throw new InvalidDataException("The file is empty.");

        if (ImdReader.IsImd(data)) return ImdReader.Read(data);

        var image = new DiskImage(data) { SourceFormat = "Raw" };
        var format = StandardFormats.FromSize(data.Length);
        if (format is not null)
        {
            image.Geometry = format.Geometry;
        }
        else
        {
            image.LoadWarnings.Add($"Image size {data.Length:N0} bytes does not match a standard floppy format.");
            if (data.Length % 512 != 0)
                image.LoadWarnings.Add("Image size is not a multiple of 512 bytes; the last sector is incomplete.");
        }
        return image;
    }
}
