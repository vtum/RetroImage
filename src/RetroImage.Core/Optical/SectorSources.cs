namespace RetroImage.Core.Optical;

/// <summary>Read access to the 2048-byte user data sectors of a CD data track.</summary>
public interface ISectorSource
{
    /// <summary>Always 2048 for CD-ROM data tracks.</summary>
    int SectorSize { get; }

    long SectorCount { get; }

    void ReadSector(long lba, Span<byte> destination);
}

public static class SectorSourceExtensions
{
    public static byte[] ReadSector(this ISectorSource source, long lba)
    {
        var buffer = new byte[source.SectorSize];
        source.ReadSector(lba, buffer);
        return buffer;
    }

    /// <summary>Reads <paramref name="count"/> bytes starting at a byte offset within the track.</summary>
    public static byte[] ReadBytes(this ISectorSource source, long offset, int count)
    {
        var result = new byte[count];
        var sector = new byte[source.SectorSize];
        int done = 0;
        while (done < count)
        {
            long lba = (offset + done) / source.SectorSize;
            int inSector = (int)((offset + done) % source.SectorSize);
            int n = Math.Min(count - done, source.SectorSize - inSector);
            if (lba < source.SectorCount) source.ReadSector(lba, sector);
            else Array.Clear(sector);
            sector.AsSpan(inSector, n).CopyTo(result.AsSpan(done));
            done += n;
        }
        return result;
    }

    /// <summary>Streams <paramref name="length"/> bytes starting at sector <paramref name="lba"/>.</summary>
    public static void CopyTo(this ISectorSource source, long lba, long length, Stream destination)
    {
        var sector = new byte[source.SectorSize];
        while (length > 0)
        {
            if (lba < source.SectorCount) source.ReadSector(lba, sector);
            else Array.Clear(sector);
            int n = (int)Math.Min(length, source.SectorSize);
            destination.Write(sector, 0, n);
            length -= n;
            lba++;
        }
    }
}

/// <summary>A plain .iso: consecutive 2048-byte sectors.</summary>
public sealed class IsoSectorSource(ChunkedData data) : ISectorSource
{
    public int SectorSize => 2048;
    public long SectorCount => (Data.Length + 2047) / 2048;
    public ChunkedData Data { get; } = data;

    public void ReadSector(long lba, Span<byte> destination) => Data.Read(lba * 2048, destination[..2048]);
}

/// <summary>
/// A data track stored as raw frames (2352 bytes with sync/header/ECC, or 2336
/// bytes Mode 2 without sync/header). Only the 2048-byte user data is exposed.
/// </summary>
public sealed class RawTrackSectorSource : ISectorSource
{
    private readonly ChunkedData _data;
    private readonly long _start;

    public RawTrackSectorSource(ChunkedData data, long startOffset, int frameSize, int dataOffset, long frameCount)
    {
        _data = data;
        _start = startOffset;
        FrameSize = frameSize;
        DataOffset = dataOffset;
        SectorCount = frameCount;
    }

    public int SectorSize => 2048;
    public long SectorCount { get; }
    public int FrameSize { get; }
    public int DataOffset { get; }

    public void ReadSector(long lba, Span<byte> destination) =>
        _data.Read(_start + lba * FrameSize + DataOffset, destination[..2048]);

    public static readonly byte[] SyncPattern = [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];

    public static bool HasSync(ChunkedData data, long offset) =>
        data.Read(offset, 12).AsSpan().SequenceEqual(SyncPattern);

    /// <summary>
    /// Works out where the user data sits in a raw frame by looking at the first
    /// frame: Mode 1 → offset 16, Mode 2 (XA Form 1) → 24; 2336-byte frames → 8.
    /// </summary>
    public static int DetectDataOffset(ChunkedData data, long frameOffset, int frameSize)
    {
        if (frameSize == 2336) return 8;
        if (frameSize == 2048) return 0;
        byte mode = data.Read(frameOffset + 15, 1)[0];
        return mode == 2 ? 24 : 16;
    }
}
