using RetroImage.Core.Geometry;

namespace RetroImage.Core.Images;

/// <summary>
/// An in-memory, sector-addressable disk image. Floppies are at most a few MB,
/// so the whole image is kept in a byte array; container formats (IMD, ...) are
/// flattened into this representation on load.
/// </summary>
public sealed class DiskImage
{
    private byte[] _data;

    public DiskImage(byte[] data, DiskGeometry? geometry = null, int bytesPerSector = 512)
    {
        _data = data;
        Geometry = geometry;
        BytesPerSector = geometry?.BytesPerSector ?? bytesPerSector;
    }

    public static DiskImage CreateBlank(DiskGeometry geometry) => new(new byte[geometry.TotalBytes], geometry);

    public DiskGeometry? Geometry { get; set; }

    public int BytesPerSector { get; set; }

    /// <summary>The container format the image was loaded from (e.g. "Raw", "IMD").</summary>
    public string SourceFormat { get; init; } = "Raw";

    /// <summary>Problems found while decoding the container (missing sectors, CRC errors, ...).</summary>
    public List<string> LoadWarnings { get; } = [];

    /// <summary>Set whenever bytes are modified; cleared by the caller after saving.</summary>
    public bool IsDirty { get; set; }

    public long Length => _data.Length;

    public long SectorCount => _data.Length / BytesPerSector;

    /// <summary>Direct access to the backing buffer. Callers that write must set <see cref="IsDirty"/>.</summary>
    public byte[] Data => _data;

    public Span<byte> Sector(long lba) => Bytes(lba * BytesPerSector, BytesPerSector);

    public Span<byte> Bytes(long offset, int count)
    {
        if (offset < 0 || offset + count > _data.Length)
            throw new ArgumentOutOfRangeException(nameof(offset), $"Range {offset}+{count} is outside the {_data.Length}-byte image.");
        return _data.AsSpan((int)offset, count);
    }

    public byte[] ReadSector(long lba) => Sector(lba).ToArray();

    public void WriteSector(long lba, ReadOnlySpan<byte> data)
    {
        if (data.Length != BytesPerSector) throw new ArgumentException("Data must be exactly one sector.");
        data.CopyTo(Sector(lba));
        IsDirty = true;
    }

    /// <summary>Grows or shrinks the image (pads with zeros).</summary>
    public void Resize(long newLength)
    {
        Array.Resize(ref _data, checked((int)newLength));
        IsDirty = true;
    }

    public DiskImage Clone() => new((byte[])_data.Clone(), Geometry, BytesPerSector) { SourceFormat = SourceFormat };

    /// <summary>Raw sector dump (.img/.ima) of the image.</summary>
    public byte[] ToRawBytes() => (byte[])_data.Clone();
}
