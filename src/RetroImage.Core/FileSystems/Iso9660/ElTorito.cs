using System.Buffers.Binary;
using System.Text;
using RetroImage.Core.Optical;

namespace RetroImage.Core.FileSystems.Iso9660;

public enum BootMediaType : byte
{
    NoEmulation = 0,
    Floppy12M = 1,
    Floppy144M = 2,
    Floppy288M = 3,
    HardDisk = 4,
}

public enum BootPlatform : byte
{
    X86 = 0,
    PowerPC = 1,
    Mac = 2,
    Efi = 0xEF,
}

public sealed record BootEntry(
    bool Bootable,
    BootPlatform Platform,
    BootMediaType Media,
    ushort LoadSegment,
    byte SystemType,
    ushort SectorCount,
    uint LoadRba)
{
    /// <summary>Size of the emulated disk in bytes (for no-emulation: the declared load size).</summary>
    public long ImageSize(ISectorSource source) => Media switch
    {
        BootMediaType.Floppy12M => 1_228_800,
        BootMediaType.Floppy144M => 1_474_560,
        BootMediaType.Floppy288M => 2_949_120,
        BootMediaType.HardDisk => HardDiskSize(source),
        _ => SectorCount * 512L,
    };

    private long HardDiskSize(ISectorSource source)
    {
        // The emulated hard disk is as large as its single partition (MBR at the image start).
        var mbr = source.ReadBytes(LoadRba * 2048L, 512);
        long end = 0;
        for (int i = 0; i < 4; i++)
        {
            var p = mbr.AsSpan(446 + i * 16, 16);
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(p[8..]);
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(p[12..]);
            end = Math.Max(end, ((long)start + count) * 512);
        }
        return end > 0 ? end : SectorCount * 512L;
    }

    public string MediaText => Media switch
    {
        BootMediaType.NoEmulation => "no emulation",
        BootMediaType.Floppy12M => "1.2 MB floppy emulation",
        BootMediaType.Floppy144M => "1.44 MB floppy emulation",
        BootMediaType.Floppy288M => "2.88 MB floppy emulation",
        BootMediaType.HardDisk => "hard disk emulation",
        _ => $"unknown media type {(byte)Media}",
    };

    public string PlatformText => Platform switch
    {
        BootPlatform.X86 => "x86 BIOS",
        BootPlatform.PowerPC => "PowerPC",
        BootPlatform.Mac => "Mac",
        BootPlatform.Efi => "UEFI",
        _ => $"platform {(byte)Platform:X2}h",
    };
}

/// <summary>An El Torito boot catalog.</summary>
public sealed class BootCatalog
{
    public required long CatalogSector { get; init; }
    public string IdString { get; init; } = "";
    public BootPlatform ValidationPlatform { get; init; }
    public bool ValidationChecksumOk { get; init; }
    public bool ValidationKeyOk { get; init; }
    public List<BootEntry> Entries { get; } = [];

    public const string Identifier = "EL TORITO SPECIFICATION";

    /// <summary>Returns the catalog sector named by a boot record volume descriptor, or null if it is not El Torito.</summary>
    public static long? CatalogSectorFrom(ReadOnlySpan<byte> bootRecord)
    {
        string id = Encoding.ASCII.GetString(bootRecord.Slice(7, 32)).TrimEnd('\0', ' ');
        if (id != Identifier) return null;
        return BinaryPrimitives.ReadUInt32LittleEndian(bootRecord[71..]);
    }

    public static BootCatalog Parse(ISectorSource source, long catalogSector)
    {
        var s = source.ReadSector(catalogSector);
        var v = s.AsSpan(0, 32);
        int sum = 0;
        for (int i = 0; i < 32; i += 2) sum += BinaryPrimitives.ReadUInt16LittleEndian(v[i..]);

        var catalog = new BootCatalog
        {
            CatalogSector = catalogSector,
            ValidationPlatform = (BootPlatform)v[1],
            IdString = Encoding.ASCII.GetString(v.Slice(4, 24)).TrimEnd('\0', ' '),
            ValidationChecksumOk = v[0] == 1 && (sum & 0xFFFF) == 0,
            ValidationKeyOk = v[30] == 0x55 && v[31] == 0xAA,
        };

        catalog.Entries.Add(ParseEntry(s.AsSpan(32, 32), catalog.ValidationPlatform));

        // Section headers (0x90 = more follow, 0x91 = last) each followed by their entries.
        int pos = 64;
        while (pos + 32 <= s.Length && s[pos] is 0x90 or 0x91)
        {
            bool last = s[pos] == 0x91;
            var platform = (BootPlatform)s[pos + 1];
            int count = BinaryPrimitives.ReadUInt16LittleEndian(s.AsSpan(pos + 2));
            pos += 32;
            for (int i = 0; i < count && pos + 32 <= s.Length; i++, pos += 32)
            {
                if (s[pos] == 0x44) { i--; continue; } // section entry extension
                catalog.Entries.Add(ParseEntry(s.AsSpan(pos, 32), platform));
            }
            if (last) break;
        }
        return catalog;
    }

    private static BootEntry ParseEntry(ReadOnlySpan<byte> e, BootPlatform platform) => new(
        Bootable: e[0] == 0x88,
        Platform: platform,
        Media: (BootMediaType)(e[1] & 0x0F),
        LoadSegment: BinaryPrimitives.ReadUInt16LittleEndian(e[2..]),
        SystemType: e[4],
        SectorCount: BinaryPrimitives.ReadUInt16LittleEndian(e[6..]),
        LoadRba: BinaryPrimitives.ReadUInt32LittleEndian(e[8..]));

    /// <summary>Builds a one-entry catalog sector (x86 BIOS, default entry bootable).</summary>
    public static byte[] Build(BootMediaType media, uint loadRba, ushort sectorCount, ushort loadSegment = 0, byte systemType = 0)
    {
        var s = new byte[2048];
        s[0] = 1;
        s[1] = (byte)BootPlatform.X86;
        Encoding.ASCII.GetBytes("RETROIMAGE").CopyTo(s, 4);
        s[30] = 0x55;
        s[31] = 0xAA;
        int sum = 0;
        for (int i = 0; i < 32; i += 2) sum += BinaryPrimitives.ReadUInt16LittleEndian(s.AsSpan(i));
        BinaryPrimitives.WriteUInt16LittleEndian(s.AsSpan(28), (ushort)(-sum & 0xFFFF));

        s[32] = 0x88;
        s[33] = (byte)media;
        BinaryPrimitives.WriteUInt16LittleEndian(s.AsSpan(34), loadSegment);
        s[36] = systemType;
        BinaryPrimitives.WriteUInt16LittleEndian(s.AsSpan(38), sectorCount);
        BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(40), loadRba);
        return s;
    }

    /// <summary>Picks the floppy emulation type for an image size, or no-emulation.</summary>
    public static BootMediaType MediaForSize(long bytes) => bytes switch
    {
        1_228_800 => BootMediaType.Floppy12M,
        1_474_560 => BootMediaType.Floppy144M,
        2_949_120 => BootMediaType.Floppy288M,
        _ => BootMediaType.NoEmulation,
    };
}
