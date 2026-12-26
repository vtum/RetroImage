using System.Buffers.Binary;
using System.Text;
using RetroImage.Core.Geometry;

namespace RetroImage.Core.FileSystems.Fat12;

/// <summary>
/// The FAT boot sector: jump instruction, BIOS Parameter Block (DOS 3.31) and
/// the extended BPB (DOS 4.0+). Fields are plain properties so a damaged BPB
/// can still be inspected and repaired.
/// </summary>
public sealed class BootSector
{
    public const int Size = 512;

    public byte[] Jump { get; set; } = [0xEB, 0x3C, 0x90];
    public string OemName { get; set; } = "RETROIMG";
    public int BytesPerSector { get; set; } = 512;
    public int SectorsPerCluster { get; set; } = 1;
    public int ReservedSectors { get; set; } = 1;
    public int NumberOfFats { get; set; } = 2;
    public int RootEntries { get; set; } = 224;
    public int TotalSectors16 { get; set; }
    public byte MediaDescriptor { get; set; } = 0xF0;
    public int SectorsPerFat { get; set; } = 9;
    public int SectorsPerTrack { get; set; } = 18;
    public int Heads { get; set; } = 2;
    public uint HiddenSectors { get; set; }
    public uint TotalSectors32 { get; set; }

    // Extended BPB (present when ExtendedBootSignature is 0x29 or 0x28).
    public byte DriveNumber { get; set; }
    public byte ExtendedBootSignature { get; set; } = 0x29;
    public uint VolumeId { get; set; }
    public string VolumeLabel { get; set; } = "NO NAME";
    public string FileSystemType { get; set; } = "FAT12";

    public bool HasBootSignature { get; set; } = true;

    public bool HasExtendedBpb => ExtendedBootSignature is 0x29 or 0x28;

    public long TotalSectors => TotalSectors16 != 0 ? TotalSectors16 : TotalSectors32;

    // Derived layout.
    public int FirstFatSector => ReservedSectors;
    public int RootDirSectors => (RootEntries * 32 + BytesPerSector - 1) / BytesPerSector;
    public int FirstRootDirSector => ReservedSectors + NumberOfFats * SectorsPerFat;
    public int FirstDataSector => FirstRootDirSector + RootDirSectors;
    public int ClusterSize => BytesPerSector * SectorsPerCluster;
    public int ClusterCount => SectorsPerCluster == 0 ? 0 : (int)Math.Max(0, (TotalSectors - FirstDataSector) / SectorsPerCluster);

    public static BootSector Parse(ReadOnlySpan<byte> s)
    {
        if (s.Length < Size) throw new InvalidDataException("Boot sector is shorter than 512 bytes.");
        var bs = new BootSector
        {
            Jump = s[..3].ToArray(),
            OemName = Ascii(s.Slice(3, 8)),
            BytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(s[11..]),
            SectorsPerCluster = s[13],
            ReservedSectors = BinaryPrimitives.ReadUInt16LittleEndian(s[14..]),
            NumberOfFats = s[16],
            RootEntries = BinaryPrimitives.ReadUInt16LittleEndian(s[17..]),
            TotalSectors16 = BinaryPrimitives.ReadUInt16LittleEndian(s[19..]),
            MediaDescriptor = s[21],
            SectorsPerFat = BinaryPrimitives.ReadUInt16LittleEndian(s[22..]),
            SectorsPerTrack = BinaryPrimitives.ReadUInt16LittleEndian(s[24..]),
            Heads = BinaryPrimitives.ReadUInt16LittleEndian(s[26..]),
            HiddenSectors = BinaryPrimitives.ReadUInt32LittleEndian(s[28..]),
            TotalSectors32 = BinaryPrimitives.ReadUInt32LittleEndian(s[32..]),
            DriveNumber = s[36],
            ExtendedBootSignature = s[38],
            HasBootSignature = s[510] == 0x55 && s[511] == 0xAA,
        };
        if (bs.HasExtendedBpb)
        {
            bs.VolumeId = BinaryPrimitives.ReadUInt32LittleEndian(s[39..]);
            bs.VolumeLabel = Ascii(s.Slice(43, 11));
            bs.FileSystemType = Ascii(s.Slice(54, 8));
        }
        else
        {
            bs.VolumeLabel = "";
            bs.FileSystemType = "";
        }
        return bs;
    }

    /// <summary>Writes the BPB fields into an existing boot sector, preserving boot code.</summary>
    public void WriteTo(Span<byte> s)
    {
        Jump.AsSpan(0, 3).CopyTo(s);
        WriteAscii(s.Slice(3, 8), OemName);
        BinaryPrimitives.WriteUInt16LittleEndian(s[11..], (ushort)BytesPerSector);
        s[13] = (byte)SectorsPerCluster;
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..], (ushort)ReservedSectors);
        s[16] = (byte)NumberOfFats;
        BinaryPrimitives.WriteUInt16LittleEndian(s[17..], (ushort)RootEntries);
        BinaryPrimitives.WriteUInt16LittleEndian(s[19..], (ushort)TotalSectors16);
        s[21] = MediaDescriptor;
        BinaryPrimitives.WriteUInt16LittleEndian(s[22..], (ushort)SectorsPerFat);
        BinaryPrimitives.WriteUInt16LittleEndian(s[24..], (ushort)SectorsPerTrack);
        BinaryPrimitives.WriteUInt16LittleEndian(s[26..], (ushort)Heads);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..], HiddenSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(s[32..], TotalSectors32);
        if (HasExtendedBpb)
        {
            s[36] = DriveNumber;
            s[37] = 0;
            s[38] = ExtendedBootSignature;
            BinaryPrimitives.WriteUInt32LittleEndian(s[39..], VolumeId);
            WriteAscii(s.Slice(43, 11), VolumeLabel);
            WriteAscii(s.Slice(54, 8), FileSystemType);
        }
        if (HasBootSignature)
        {
            s[510] = 0x55;
            s[511] = 0xAA;
        }
    }

    /// <summary>Creates a BPB for the given format.</summary>
    public static BootSector ForFormat(FloppyFormat f, string? label = null, string? oemName = null, uint? volumeId = null)
    {
        var g = f.Geometry;
        bool large = g.TotalSectors > 0xFFFF;
        return new BootSector
        {
            OemName = oemName ?? "RETROIMG",
            BytesPerSector = g.BytesPerSector,
            SectorsPerCluster = f.SectorsPerCluster,
            ReservedSectors = f.ReservedSectors,
            NumberOfFats = f.NumberOfFats,
            RootEntries = f.RootEntries,
            TotalSectors16 = large ? 0 : g.TotalSectors,
            TotalSectors32 = large ? (uint)g.TotalSectors : 0,
            MediaDescriptor = f.MediaDescriptor,
            SectorsPerFat = f.SectorsPerFat,
            SectorsPerTrack = g.SectorsPerTrack,
            Heads = g.Heads,
            DriveNumber = 0x00,
            ExtendedBootSignature = 0x29,
            VolumeId = volumeId ?? NewVolumeId(DateTime.Now),
            VolumeLabel = string.IsNullOrWhiteSpace(label) ? "NO NAME" : label.ToUpperInvariant(),
            FileSystemType = "FAT12",
        };
    }

    /// <summary>Volume serial computed the way DOS does from the current date/time.</summary>
    public static uint NewVolumeId(DateTime now)
    {
        ushort lo = (ushort)(((now.Month << 8) | now.Day) + ((now.Second << 8) | (now.Millisecond / 10)));
        ushort hi = (ushort)(((now.Hour << 8) | now.Minute) + now.Year);
        return ((uint)hi << 16) | lo;
    }

    /// <summary>
    /// Returns a list of problems that make the BPB unusable for mounting.
    /// An empty list means the layout values are consistent.
    /// </summary>
    public List<string> Validate(long imageLength)
    {
        var errors = new List<string>();
        if (BytesPerSector is not (128 or 256 or 512 or 1024 or 2048 or 4096))
            errors.Add($"Bytes per sector ({BytesPerSector}) is not a valid power of two.");
        if (SectorsPerCluster == 0 || (SectorsPerCluster & (SectorsPerCluster - 1)) != 0)
            errors.Add($"Sectors per cluster ({SectorsPerCluster}) is not a power of two.");
        if (ReservedSectors < 1) errors.Add("Reserved sector count is 0 (boot sector must be reserved).");
        if (NumberOfFats is < 1 or > 4) errors.Add($"Number of FATs ({NumberOfFats}) is invalid.");
        if (RootEntries == 0) errors.Add("Root directory entry count is 0.");
        if (SectorsPerFat == 0) errors.Add("Sectors per FAT is 0.");
        if (TotalSectors == 0) errors.Add("Total sector count is 0.");
        if (errors.Count > 0) return errors;

        if (FirstDataSector >= TotalSectors)
            errors.Add("File system metadata is larger than the volume.");
        if (ClusterCount >= 4085)
            errors.Add($"Cluster count ({ClusterCount}) is too large for FAT12.");
        int fatBytesNeeded = (ClusterCount + 2) * 3 / 2;
        if (SectorsPerFat * BytesPerSector < fatBytesNeeded)
            errors.Add($"FAT is too small: {SectorsPerFat} sector(s) cannot map {ClusterCount} clusters.");
        if ((long)FirstDataSector * BytesPerSector > imageLength)
            errors.Add("Image is too small to contain the FAT and root directory.");
        return errors;
    }

    /// <summary>Hands out a geometry matching the BPB (used for CHS display).</summary>
    public DiskGeometry? ToGeometry()
    {
        if (SectorsPerTrack <= 0 || Heads <= 0 || TotalSectors <= 0) return null;
        long cylinders = TotalSectors / (SectorsPerTrack * Heads);
        if (cylinders <= 0 || cylinders * SectorsPerTrack * Heads != TotalSectors) return null;
        return new DiskGeometry((int)cylinders, Heads, SectorsPerTrack, BytesPerSector);
    }

    private static string Ascii(ReadOnlySpan<byte> b) =>
        new string(Encoding.Latin1.GetString(b).Select(c => c < 0x20 ? ' ' : c).ToArray()).TrimEnd();

    private static void WriteAscii(Span<byte> dest, string value)
    {
        dest.Fill((byte)' ');
        var bytes = Encoding.Latin1.GetBytes(value);
        bytes.AsSpan(0, Math.Min(bytes.Length, dest.Length)).CopyTo(dest);
    }
}
