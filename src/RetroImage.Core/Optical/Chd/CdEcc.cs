namespace RetroImage.Core.Optical.Chd;

/// <summary>
/// Regenerates the Reed–Solomon P/Q parity of a Mode 1 CD sector (ECMA-130),
/// which CHD strips from sectors whose ECC could be rebuilt.
/// </summary>
internal static class CdEcc
{
    private static readonly byte[] F = new byte[256];
    private static readonly byte[] B = new byte[256];

    static CdEcc()
    {
        for (int i = 0; i < 256; i++)
        {
            int j = (i << 1) ^ ((i & 0x80) != 0 ? 0x11D : 0);
            F[i] = (byte)j;
            B[i ^ j] = (byte)i;
        }
    }

    /// <summary>Fills bytes 0x81C–0x92F of a 2352-byte Mode 1 sector.</summary>
    public static void Generate(Span<byte> sector)
    {
        if (sector[15] != 1) return; // MAME only regenerates Mode 1 sectors
        var src = sector[0x0C..];
        ComputeBlock(src, 86, 24, 2, 86, sector[0x81C..]);
        ComputeBlock(src, 52, 43, 86, 88, sector[0x8C8..]);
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
                a = F[a];
            }
            a = B[F[a] ^ b];
            dest[major] = a;
            dest[major + majorCount] = (byte)(a ^ b);
        }
    }
}
