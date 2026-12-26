using System.Buffers.Binary;

namespace RetroImage.Core.Optical;

/// <summary>
/// Builds raw 2352-byte CD sectors (ECMA-130): sync pattern, MSF header,
/// EDC and Reed–Solomon P/Q ECC, from 2048 bytes of user data.
/// </summary>
public static class CdSector
{
    public const int RawSize = 2352;
    public const int UserSize = 2048;

    private static readonly uint[] EdcTable = BuildEdcTable();
    private static readonly byte[] EccF = new byte[256];
    private static readonly byte[] EccB = new byte[256];

    static CdSector()
    {
        for (int i = 0; i < 256; i++)
        {
            int j = (i << 1) ^ ((i & 0x80) != 0 ? 0x11D : 0);
            EccF[i] = (byte)j;
            EccB[i ^ j] = (byte)i;
        }
    }

    private static uint[] BuildEdcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint edc = i;
            for (int k = 0; k < 8; k++) edc = (edc >> 1) ^ ((edc & 1) != 0 ? 0xD8018001u : 0);
            table[i] = edc;
        }
        return table;
    }

    public static uint Edc(ReadOnlySpan<byte> data)
    {
        uint edc = 0;
        foreach (byte b in data) edc = (edc >> 8) ^ EdcTable[(edc ^ b) & 0xFF];
        return edc;
    }

    private static byte Bcd(int v) => (byte)(((v / 10) << 4) | (v % 10));

    /// <summary>Writes the sync pattern and MSF header for an absolute LBA (LBA 0 = 00:02:00).</summary>
    public static void WriteHeader(Span<byte> sector, long lba, byte mode)
    {
        RawTrackSectorSource.SyncPattern.CopyTo(sector);
        long a = lba + 150;
        sector[12] = Bcd((int)(a / 75 / 60));
        sector[13] = Bcd((int)(a / 75 % 60));
        sector[14] = Bcd((int)(a % 75));
        sector[15] = mode;
    }

    /// <summary>A complete Mode 1 sector.</summary>
    public static void BuildMode1(Span<byte> sector, long lba, ReadOnlySpan<byte> user)
    {
        sector[..RawSize].Clear();
        WriteHeader(sector, lba, 1);
        user[..UserSize].CopyTo(sector[16..]);
        BinaryPrimitives.WriteUInt32LittleEndian(sector[0x810..], Edc(sector[..0x810]));
        GenerateEcc(sector, zeroHeader: false);
    }

    /// <summary>A complete Mode 2 Form 1 sector (data subheader, EDC, ECC).</summary>
    public static void BuildMode2Form1(Span<byte> sector, long lba, ReadOnlySpan<byte> user)
    {
        sector[..RawSize].Clear();
        WriteHeader(sector, lba, 2);
        byte[] subheader = [0x00, 0x00, 0x08, 0x00, 0x00, 0x00, 0x08, 0x00];
        subheader.CopyTo(sector[16..]);
        user[..UserSize].CopyTo(sector[24..]);
        BinaryPrimitives.WriteUInt32LittleEndian(sector[0x818..], Edc(sector[16..0x818]));
        GenerateEcc(sector, zeroHeader: true);
    }

    /// <summary>
    /// P/Q parity over bytes 12–0x81B. Mode 2 Form 1 computes it with the header
    /// treated as zero.
    /// </summary>
    public static void GenerateEcc(Span<byte> sector, bool zeroHeader)
    {
        Span<byte> header = stackalloc byte[4];
        sector.Slice(12, 4).CopyTo(header);
        if (zeroHeader) sector.Slice(12, 4).Clear();
        var src = sector[0x0C..];
        ComputeBlock(src, 86, 24, 2, 86, sector[0x81C..]);
        ComputeBlock(src, 52, 43, 86, 88, sector[0x8C8..]);
        if (zeroHeader) header.CopyTo(sector[12..]);
    }

    private static void ComputeBlock(Span<byte> src, int majorCount, int minorCount, int majorMult, int minorInc, Span<byte> dest)
    {
        int size = majorCount * minorCount;
        for (int major = 0; major < majorCount; major++)
        {
            int index = (major >> 1) * majorMult + (major & 1);
            byte a = 0, b = 0;
            for (int minor = 0; minor < minorCount; minor++)
            {
                byte t = src[index];
                index += minorInc;
                if (index >= size) index -= size;
                a ^= t;
                b ^= t;
                a = EccF[a];
            }
            a = EccB[EccF[a] ^ b];
            dest[major] = a;
            dest[major + majorCount] = (byte)(a ^ b);
        }
    }

    /// <summary>True when a raw sector's EDC matches (Mode 1 or Mode 2 Form 1).</summary>
    public static bool EdcValid(ReadOnlySpan<byte> sector)
    {
        if (!sector[..12].SequenceEqual(RawTrackSectorSource.SyncPattern)) return false;
        return sector[15] switch
        {
            1 => BinaryPrimitives.ReadUInt32LittleEndian(sector[0x810..]) == Edc(sector[..0x810]),
            2 when (sector[18] & 0x20) == 0 => BinaryPrimitives.ReadUInt32LittleEndian(sector[0x818..]) == Edc(sector[16..0x818]),
            _ => true,
        };
    }
}
