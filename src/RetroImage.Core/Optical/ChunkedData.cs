namespace RetroImage.Core.Optical;

/// <summary>
/// Read-only byte storage split into 16 MB chunks, so CD images larger than
/// the 2 GB array limit (and without one huge allocation) can be held in memory.
/// </summary>
public sealed class ChunkedData
{
    public const int ChunkSize = 1 << 24;

    private readonly List<byte[]> _chunks;

    private ChunkedData(List<byte[]> chunks, long length)
    {
        _chunks = chunks;
        Length = length;
    }

    public long Length { get; }

    public static ChunkedData FromBytes(byte[] data)
    {
        var chunks = new List<byte[]>();
        for (long pos = 0; pos < data.Length; pos += ChunkSize)
            chunks.Add(data.AsSpan((int)pos, (int)Math.Min(ChunkSize, data.Length - pos)).ToArray());
        return new ChunkedData(chunks, data.Length);
    }

    public static async Task<ChunkedData> LoadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var chunks = new List<byte[]>();
        long total = 0;
        while (true)
        {
            var chunk = new byte[ChunkSize];
            int filled = 0;
            while (filled < ChunkSize)
            {
                int n = await stream.ReadAsync(chunk.AsMemory(filled), cancellationToken);
                if (n == 0) break;
                filled += n;
            }
            if (filled == 0) break;
            if (filled < ChunkSize) Array.Resize(ref chunk, filled);
            chunks.Add(chunk);
            total += filled;
            if (filled < ChunkSize) break;
        }
        return new ChunkedData(chunks, total);
    }

    /// <summary>Copies bytes at <paramref name="offset"/>; reads past the end yield zeros.</summary>
    public void Read(long offset, Span<byte> destination)
    {
        destination.Clear();
        while (destination.Length > 0 && offset < Length)
        {
            int chunkIndex = (int)(offset / ChunkSize);
            int inChunk = (int)(offset % ChunkSize);
            var chunk = _chunks[chunkIndex];
            int n = Math.Min(destination.Length, chunk.Length - inChunk);
            chunk.AsSpan(inChunk, n).CopyTo(destination);
            destination = destination[n..];
            offset += n;
        }
    }

    public byte[] Read(long offset, int count)
    {
        var result = new byte[count];
        Read(offset, result);
        return result;
    }
}
