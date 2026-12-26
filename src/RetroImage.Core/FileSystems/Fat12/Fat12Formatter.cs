using RetroImage.Core.Geometry;
using RetroImage.Core.Images;

namespace RetroImage.Core.FileSystems.Fat12;

public sealed record FormatOptions
{
    public string? VolumeLabel { get; init; }
    public string OemName { get; init; } = "RETROIMG";
    public uint? VolumeId { get; init; }

    /// <summary>Write boot code that prints "Non-system disk" instead of leaving the code area empty.</summary>
    public bool WriteBootCode { get; init; } = true;

    /// <summary>Quick format only rewrites boot sector, FATs and root directory; full format zeros the whole disk.</summary>
    public bool Quick { get; init; }
}

/// <summary>Creates empty FAT12 file systems (the equivalent of DOS FORMAT).</summary>
public static class Fat12Formatter
{
    public static DiskImage CreateBlank(FloppyFormat format, FormatOptions? options = null)
    {
        var image = DiskImage.CreateBlank(format.Geometry);
        Format(image, format, options ?? new FormatOptions());
        image.IsDirty = false;
        return image;
    }

    /// <summary>Formats <paramref name="image"/> in place, resizing it to the format's size if needed.</summary>
    public static Fat12FileSystem Format(DiskImage image, FloppyFormat format, FormatOptions? options = null)
    {
        options ??= new FormatOptions();
        if (image.Length != format.SizeBytes) image.Resize(format.SizeBytes);
        image.Geometry = format.Geometry;
        image.BytesPerSector = format.Geometry.BytesPerSector;

        var bpb = BootSector.ForFormat(format, options.VolumeLabel, options.OemName, options.VolumeId);
        if (bpb.Validate(image.Length) is { Count: > 0 } errors)
            throw new ArgumentException("Format parameters are inconsistent: " + string.Join(" ", errors));

        int metadataBytes = bpb.FirstDataSector * bpb.BytesPerSector;
        if (options.Quick) image.Bytes(0, metadataBytes).Clear();
        else image.Data.AsSpan().Clear();

        var boot = image.Bytes(0, BootSector.Size);
        if (options.WriteBootCode) BootCode.WriteNonBootableStub(boot);
        bpb.WriteTo(boot);

        var fat = new Fat12Table(image, bpb);
        fat.WriteReservedEntries(bpb.MediaDescriptor);
        image.IsDirty = true;

        var fs = Fat12FileSystem.Mount(image);
        if (!string.IsNullOrWhiteSpace(options.VolumeLabel)) fs.VolumeLabel = options.VolumeLabel;
        return fs;
    }
}
