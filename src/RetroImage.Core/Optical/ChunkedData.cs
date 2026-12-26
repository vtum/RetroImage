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

    public async Task CopyToAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        foreach (var chunk in _chunks) await destination.WriteAsync(chunk, cancellationToken);
    }

    /// <summary>Copies everything into one array (only for data below 2 GB).</summary>
    public byte[] ToArray()
    {
        if (Length > Array.MaxLength) throw new IOException("The data is too large for a single array.");
        var result = new byte[Length];
        Read(0, result);
        return result;
    }

    /// <summary>A write-only stream that collects its output as <see cref="ChunkedData"/>.</summary>
    public sealed class Writer : Stream
    {
        private readonly List<byte[]> _chunks = [];
        private byte[] _current = new byte[ChunkSize];
        private int _used;
        private long _total;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _total;
        public override long Position { get => _total; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (buffer.Length > 0)
            {
                int n = Math.Min(buffer.Length, ChunkSize - _used);
                buffer[..n].CopyTo(_current.AsSpan(_used));
                _used += n;
                _total += n;
                buffer = buffer[n..];
                if (_used == ChunkSize)
                {
                    _chunks.Add(_current);
                    _current = new byte[ChunkSize];
                    _used = 0;
                }
            }
        }

        public ChunkedData ToChunkedData()
        {
            var chunks = new List<byte[]>(_chunks);
            if (_used > 0) chunks.Add(_current.AsSpan(0, _used).ToArray());
            return new ChunkedData(chunks, _total);
        }
    }
}
