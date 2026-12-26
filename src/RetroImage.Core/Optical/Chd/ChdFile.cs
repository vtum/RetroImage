using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace RetroImage.Core.Optical.Chd;

public sealed record ChdTrack(int Number, string Type, string SubType, int Frames, int Pregap, string PregapType, int Postgap, long PhysicalFrame);

/// <summary>
/// Reader for MAME CHD version 5 images (as written by chdman). Hunks are
/// decompressed on demand. Supported codecs: none, cdlz (LZMA), cdzl (zlib),
/// cdfl (FLAC), zlib, lzma, huff and flac. Not supported: zstd and parent CHDs.
/// </summary>
public sealed class ChdFile
{
    public const int CdFrameSize = 2448;      // 2352 sector + 96 subcode
    public const int CdSectorSize = 2352;
    public const int CdSubcodeSize = 96;

    private const int CompressionNone = 4, CompressionSelf = 5, CompressionParent = 6;

    private readonly ChunkedData _data;
    private readonly uint[] _codecs = new uint[4];
    private readonly (byte Type, uint Length, long Offset, ushort Crc)[] _map;
    private readonly Dictionary<long, byte[]> _cache = [];
    private readonly Queue<long> _cacheOrder = new();

    public int Version { get; }
    public long LogicalBytes { get; }
    public int HunkBytes { get; }
    public int UnitBytes { get; }
    public long HunkCount { get; }
    public bool HasParent { get; }
    public List<ChdTrack> Tracks { get; } = [];
    public List<(string Tag, byte[] Data)> Metadata { get; } = [];
    public IReadOnlyList<string> CodecNames => _codecs.Where(c => c != 0).Select(FourCc).ToList();

    public static bool IsChd(ChunkedData data) =>
        data.Length >= 16 && Encoding.ASCII.GetString(data.Read(0, 8)) == "MComprHD";

    public ChdFile(ChunkedData data)
    {
        _data = data;
        var h = data.Read(0, 124);
        if (Encoding.ASCII.GetString(h, 0, 8) != "MComprHD") throw new InvalidDataException("Not a CHD file.");
        Version = (int)BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(12));
        if (Version != 5)
            throw new NotSupportedException($"CHD version {Version} is not supported (only version 5, written by chdman 0.145 and later). Convert it with 'chdman copy'.");

        for (int i = 0; i < 4; i++) _codecs[i] = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(16 + i * 4));
        LogicalBytes = (long)BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(32));
        long mapOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(40));
        long metaOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(48));
        HunkBytes = (int)BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(56));
        UnitBytes = (int)BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(60));
        HasParent = h.AsSpan(104, 20).IndexOfAnyExcept((byte)0) >= 0;
        if (HunkBytes <= 0 || HunkBytes > 16 * 1024 * 1024 || UnitBytes <= 0)
            throw new InvalidDataException("CHD header has an invalid hunk size.");
        HunkCount = (LogicalBytes + HunkBytes - 1) / HunkBytes;

        foreach (var codec in _codecs.Where(c => c != 0))
            if (!SupportedCodec(codec))
                throw new NotSupportedException($"This CHD uses the '{FourCc(codec)}' codec, which is not supported yet" +
                                                (FourCc(codec).EndsWith("zs") || FourCc(codec) == "zstd" ? " (zstd). Recompress it with 'chdman copy -c cdlz,cdzl,cdfl'." : "."));

        _map = _codecs[0] == 0 ? ReadUncompressedMap(mapOffset) : ReadCompressedMap(mapOffset);
        ReadMetadata(metaOffset);
    }

    private static string FourCc(uint v) => Encoding.ASCII.GetString([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);

    private static bool SupportedCodec(uint codec) => FourCc(codec) is "cdlz" or "cdzl" or "cdfl" or "zlib" or "lzma" or "huff" or "flac";

    // ------------------------------------------------------------------ map

    private (byte, uint, long, ushort)[] ReadUncompressedMap(long mapOffset)
    {
        var raw = _data.Read(mapOffset, checked((int)(HunkCount * 4)));
        var map = new (byte, uint, long, ushort)[HunkCount];
        for (long i = 0; i < HunkCount; i++)
        {
            long block = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan((int)(i * 4)));
            map[i] = block == 0 ? ((byte)255, 0u, 0L, (ushort)0) : ((byte)CompressionNone, (uint)HunkBytes, block * HunkBytes, (ushort)0);
        }
        return map;
    }

    private (byte, uint, long, ushort)[] ReadCompressedMap(long mapOffset)
    {
        var header = _data.Read(mapOffset, 16);
        int mapBytes = (int)BinaryPrimitives.ReadUInt32BigEndian(header);
        long firstOffset = ((long)BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4)) << 32) | BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(6));
        ushort mapCrc = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(10));
        int lengthBits = header[12], selfBits = header[13], parentBits = header[14];
        var compressed = _data.Read(mapOffset + 16, mapBytes);

        var reader = new BitReader(compressed, 0, compressed.Length);
        var decoder = new HuffmanDecoder(16, 8);
        decoder.ImportTreeRle(reader);

        var types = new byte[HunkCount];
        byte lastComp = 0;
        int repCount = 0;
        for (long i = 0; i < HunkCount; i++)
        {
            if (repCount > 0)
            {
                types[i] = lastComp;
                repCount--;
                continue;
            }
            int val = decoder.Decode(reader);
            if (val == 7) // RLE small
            {
                types[i] = lastComp;
                repCount = 2 + decoder.Decode(reader);
            }
            else if (val == 8) // RLE large
            {
                types[i] = lastComp;
                repCount = 2 + 16 + (decoder.Decode(reader) << 4);
                repCount += decoder.Decode(reader);
            }
            else
            {
                types[i] = lastComp = (byte)val;
            }
        }

        var map = new (byte, uint, long, ushort)[HunkCount];
        var rawMap = new byte[HunkCount * 12];
        long curOffset = firstOffset;
        long lastSelf = 0, lastParent = 0;
        for (long i = 0; i < HunkCount; i++)
        {
            byte type = types[i];
            long offset = curOffset;
            uint length = 0;
            ushort crc = 0;
            switch (type)
            {
                case 0 or 1 or 2 or 3:
                    length = reader.Read(lengthBits);
                    curOffset += length;
                    crc = (ushort)reader.Read(16);
                    break;
                case CompressionNone:
                    length = (uint)HunkBytes;
                    curOffset += length;
                    crc = (ushort)reader.Read(16);
                    break;
                case CompressionSelf:
                    lastSelf = offset = ReadWide(reader, selfBits);
                    break;
                case CompressionParent:
                    offset = ReadWide(reader, parentBits);
                    lastParent = offset;
                    break;
                case 10: // SELF_1
                    lastSelf++;
                    goto case 9;
                case 9: // SELF_0
                    type = CompressionSelf;
                    offset = lastSelf;
                    break;
                case 11: // PARENT_SELF
                    type = CompressionParent;
                    lastParent = offset = i * HunkBytes / UnitBytes;
                    break;
                case 13: // PARENT_1
                    lastParent += HunkBytes / UnitBytes;
                    goto case 12;
                case 12: // PARENT_0
                    type = CompressionParent;
                    offset = lastParent;
                    break;
                default:
                    throw new InvalidDataException($"Unknown CHD map entry type {type} for hunk {i}.");
            }
            map[i] = (type, length, offset, crc);

            var e = rawMap.AsSpan((int)(i * 12), 12);
            e[0] = type;
            e[1] = (byte)(length >> 16); e[2] = (byte)(length >> 8); e[3] = (byte)length;
            for (int b = 0; b < 6; b++) e[4 + b] = (byte)(offset >> (40 - 8 * b));
            e[10] = (byte)(crc >> 8); e[11] = (byte)crc;
        }
        if (Crc16(rawMap) != mapCrc) throw new InvalidDataException("The CHD hunk map is corrupt (CRC mismatch).");
        return map;
    }

    private static long ReadWide(BitReader r, int bits) =>
        bits <= 32 ? r.Read(bits) : ((long)r.Read(bits - 32) << 32) | r.Read(32);

    // ------------------------------------------------------------------ metadata

    private void ReadMetadata(long offset)
    {
        var seen = new HashSet<long>();
        while (offset != 0 && seen.Add(offset) && offset + 16 <= _data.Length)
        {
            var h = _data.Read(offset, 16);
            string tag = Encoding.ASCII.GetString(h, 0, 4);
            int length = (h[5] << 16) | (h[6] << 8) | h[7];
            long next = (long)BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(8));
            var data = _data.Read(offset + 16, length);
            Metadata.Add((tag, data));
            offset = next;
        }

        long physFrame = 0;
        foreach (var (tag, data) in Metadata.Where(m => m.Tag is "CHT2" or "CHTR" or "CHGD"))
        {
            var fields = ParseFields(Encoding.ASCII.GetString(data).TrimEnd('\0'));
            int frames = Field(fields, "FRAMES");
            var track = new ChdTrack(
                Field(fields, "TRACK"),
                fields.GetValueOrDefault("TYPE", "MODE1_RAW"),
                fields.GetValueOrDefault("SUBTYPE", "NONE"),
                frames,
                Field(fields, "PREGAP"),
                fields.GetValueOrDefault("PGTYPE", "MODE1"),
                Field(fields, "POSTGAP"),
                physFrame);
            Tracks.Add(track);
            physFrame += (frames + 3) / 4 * 4; // tracks are padded to multiples of 4 frames
        }
        if (Tracks.Count == 0 && Metadata.All(m => m.Tag != "GDDD"))
            throw new InvalidDataException("This CHD has no CD track metadata (it may be a hard disk or LaserDisc image).");
    }

    private static Dictionary<string, string> ParseFields(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = part.IndexOf(':');
            if (colon > 0) result[part[..colon]] = part[(colon + 1)..];
        }
        return result;
    }

    private static int Field(Dictionary<string, string> f, string name) =>
        f.TryGetValue(name, out var v) && int.TryParse(v, out int n) ? n : 0;

    // ------------------------------------------------------------------ hunks

    public byte[] ReadHunk(long hunk)
    {
        if (_cache.TryGetValue(hunk, out var cached)) return cached;
        var result = DecodeHunk(hunk, depth: 0);
        _cache[hunk] = result;
        _cacheOrder.Enqueue(hunk);
        if (_cacheOrder.Count > 16) _cache.Remove(_cacheOrder.Dequeue());
        return result;
    }

    private byte[] DecodeHunk(long hunk, int depth)
    {
        if (hunk < 0 || hunk >= HunkCount) throw new ArgumentOutOfRangeException(nameof(hunk));
        var (type, length, offset, _) = _map[hunk];
        var output = new byte[HunkBytes];
        switch (type)
        {
            case 255:
                return output; // uncompressed CHD, hunk never written
            case CompressionNone:
                _data.Read(offset, output);
                return output;
            case CompressionSelf:
                if (depth > 8 || offset == hunk) throw new InvalidDataException($"CHD hunk {hunk} refers to itself.");
                return (byte[])DecodeHunk(offset, depth + 1).Clone();
            case CompressionParent:
                throw new NotSupportedException("This CHD depends on a parent CHD, which is not supported.");
            default:
                var compressed = _data.Read(offset, (int)length);
                Decompress(_codecs[type], compressed, output);
                return output;
        }
    }

    /// <summary>Decompresses and verifies every hunk's CRC. Returns the problems found.</summary>
    public List<string> Verify(int maxProblems = 20)
    {
        var problems = new List<string>();
        for (long i = 0; i < HunkCount && problems.Count < maxProblems; i++)
        {
            var (type, _, _, crc) = _map[i];
            try
            {
                var data = DecodeHunk(i, 0);
                if (type is <= 4 && Crc16(data) != crc)
                    problems.Add($"Hunk {i}: data CRC mismatch (corrupt compressed data).");
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IndexOutOfRangeException or ArgumentOutOfRangeException)
            {
                problems.Add($"Hunk {i}: {ex.Message}");
            }
        }
        return problems;
    }

    private void Decompress(uint codec, byte[] src, byte[] dest)
    {
        switch (FourCc(codec))
        {
            case "zlib": Inflate(src, 0, src.Length, dest, 0, dest.Length); break;
            case "lzma": new LzmaDecoder().Decode(src, 0, src.Length, dest, dest.Length); break;
            case "huff": DecodeHuff(src, dest); break;
            case "flac": DecodeRawFlac(src, dest); break;
            case "cdzl": DecodeCd(src, dest, (s, o, l, d, n) => Inflate(s, o, l, d, 0, n)); break;
            case "cdlz": DecodeCd(src, dest, (s, o, l, d, n) => new LzmaDecoder().Decode(s, o, l, d, n)); break;
            case "cdfl": DecodeCdFlac(src, dest); break;
            default: throw new NotSupportedException($"CHD codec '{FourCc(codec)}' is not supported.");
        }
    }

    private delegate void BaseDecoder(byte[] src, int offset, int length, byte[] dest, int destLength);

    /// <summary>
    /// CD codecs store sector data and subcode separately:
    /// [ECC bitmap][base length][base data][subcode data]. Frames flagged in the
    /// bitmap had their sync pattern and ECC removed; both are rebuilt here so the
    /// hunk matches the CRC recorded in the map.
    /// </summary>
    private static void DecodeCd(byte[] src, byte[] dest, BaseDecoder decodeBase)
    {
        int frames = dest.Length / CdFrameSize;
        int compLenBytes = dest.Length < 65536 ? 2 : 3;
        int eccBytes = (frames + 7) / 8;
        int headerBytes = eccBytes + compLenBytes;
        int baseLength = (src[eccBytes] << 8) | src[eccBytes + 1];
        if (compLenBytes > 2) baseLength = (baseLength << 8) | src[eccBytes + 2];
        if (headerBytes + baseLength > src.Length) throw new InvalidDataException("CHD CD hunk is truncated.");

        var sectors = new byte[frames * CdSectorSize];
        decodeBase(src, headerBytes, baseLength, sectors, sectors.Length);
        var subcode = new byte[frames * CdSubcodeSize];
        int subStart = headerBytes + baseLength;
        if (subStart < src.Length) Inflate(src, subStart, src.Length - subStart, subcode, 0, subcode.Length);

        Assemble(sectors, subcode, dest, frames, src);
    }

    private static void DecodeCdFlac(byte[] src, byte[] dest)
    {
        int frames = dest.Length / CdFrameSize;
        var sectors = new byte[frames * CdSectorSize];
        int end = FlacDecoder.Decode(src, 0, src.Length, sectors, sectors.Length);
        var subcode = new byte[frames * CdSubcodeSize];
        if (end < src.Length) Inflate(src, end, src.Length - end, subcode, 0, subcode.Length);
        Assemble(sectors, subcode, dest, frames, eccMap: null);
    }

    private static void Assemble(byte[] sectors, byte[] subcode, byte[] dest, int frames, byte[]? eccMap)
    {
        for (int f = 0; f < frames; f++)
        {
            int o = f * CdFrameSize;
            Buffer.BlockCopy(sectors, f * CdSectorSize, dest, o, CdSectorSize);
            Buffer.BlockCopy(subcode, f * CdSubcodeSize, dest, o + CdSectorSize, CdSubcodeSize);
            if (eccMap is not null && (eccMap[f / 8] & (1 << (f % 8))) != 0)
            {
                RawTrackSectorSource.SyncPattern.CopyTo(dest, o);
                CdEcc.Generate(dest.AsSpan(o, CdSectorSize));
            }
        }
    }

    private static void DecodeRawFlac(byte[] src, byte[] dest)
    {
        // Generic CHD FLAC: first byte says whether samples are little ('L') or big ('B') endian.
        FlacDecoder.Decode(src, 1, src.Length - 1, dest, dest.Length);
        if (src[0] == 'L')
            for (int i = 0; i + 1 < dest.Length; i += 2) (dest[i], dest[i + 1]) = (dest[i + 1], dest[i]);
    }

    private static void DecodeHuff(byte[] src, byte[] dest)
    {
        var reader = new BitReader(src, 0, src.Length);
        var decoder = new HuffmanDecoder(256, 16);
        decoder.ImportTreeHuffman(reader);
        for (int i = 0; i < dest.Length; i++) dest[i] = (byte)decoder.Decode(reader);
    }

    private static void Inflate(byte[] src, int offset, int length, byte[] dest, int destOffset, int destLength)
    {
        using var input = new MemoryStream(src, offset, length);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        int total = 0;
        while (total < destLength)
        {
            int n = deflate.Read(dest, destOffset + total, destLength - total);
            if (n == 0) break;
            total += n;
        }
        if (total < destLength) throw new InvalidDataException("CHD zlib data ended early.");
    }

    /// <summary>CRC-16/CCITT-FALSE, as used by CHD for hunks and the map.</summary>
    public static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc ^= (ushort)(b << 8);
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        }
        return crc;
    }
}
