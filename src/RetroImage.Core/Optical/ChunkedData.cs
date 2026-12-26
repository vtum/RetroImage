using Microsoft.Win32.SafeHandles;

namespace RetroImage.Core.Optical;

/// <summary>
/// Read-only random-access bytes: either held in memory in 16 MB chunks (browser,
/// small files) or read directly from a file on disk (desktop), so even DVD-size
/// images do not have to fit in memory.
/// </summary>
public sealed class ChunkedData
{
    public const int ChunkSize = 1 << 24;
    private const int CacheBlock = 1 << 20;

    private readonly List<byte[]> _chunks;
    private readonly SafeFileHandle? _file;
    private byte[]? _cache;
    private long _cacheStart = -1;
    private int _cacheLength;

    private ChunkedData(List<byte[]> chunks, long length)
    {
        _chunks = chunks;
        Length = length;
    }

    private ChunkedData(SafeFileHandle file, string path)
    {
        _chunks = [];
        _file = file;
        FilePath = path;
        Length = RandomAccess.GetLength(file);
    }

    public long Length { get; }

    /// <summary>The file the data is read from, when it is not held in memory.</summary>
    public string? FilePath { get; }

    /// <summary>
    /// Reads directly from a file. The file stays open (shared for reading, writing and
    /// deleting) while the data is in use.
    /// </summary>
    public static ChunkedData FromFile(string path)
    {
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new ChunkedData(handle, Path.GetFullPath(path));
    }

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
        if (_file is not null)
        {
            ReadFile(offset, destination);
            return;
        }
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

    private void ReadFile(long offset, Span<byte> destination)
    {
        destination.Clear();
        // Large reads go straight to the file; small ones (sectors) through a 1 MB block cache.
        if (destination.Length >= CacheBlock)
        {
            if (offset < Length) RandomAccess.Read(_file!, destination[..(int)Math.Min(destination.Length, Length - offset)], offset);
            return;
        }
        while (destination.Length > 0 && offset < Length)
        {
            if (_cache is null || offset < _cacheStart || offset >= _cacheStart + _cacheLength)
            {
                _cache ??= new byte[CacheBlock];
                _cacheStart = offset / CacheBlock * CacheBlock;
                _cacheLength = RandomAccess.Read(_file!, _cache, _cacheStart);
                if (_cacheLength <= 0) return;
            }
            int inBlock = (int)(offset - _cacheStart);
            int n = Math.Min(destination.Length, _cacheLength - inBlock);
            if (n <= 0) return;
            _cache.AsSpan(inBlock, n).CopyTo(destination);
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
        if (_file is null)
        {
            foreach (var chunk in _chunks) await destination.WriteAsync(chunk, cancellationToken);
            return;
        }
        var block = new byte[CacheBlock];
        for (long pos = 0; pos < Length; pos += block.Length)
        {
            int n = (int)Math.Min(block.Length, Length - pos);
            Read(pos, block.AsSpan(0, n));
            await destination.WriteAsync(block.AsMemory(0, n), cancellationToken);
        }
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
