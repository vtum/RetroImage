using System.Buffers.Binary;
using System.Text;

namespace RetroImage.Core.FileSystems.Iso9660;

public enum VolumeDescriptorType : byte
{
    BootRecord = 0,
    Primary = 1,
    Supplementary = 2,
    Partition = 3,
    Terminator = 255,
}

[Flags]
public enum IsoFileFlags : byte
{
    None = 0,
    Hidden = 0x01,
    Directory = 0x02,
    Associated = 0x04,
    Record = 0x08,
    Protection = 0x10,
    MultiExtent = 0x80,
}

/// <summary>A parsed primary or supplementary (Joliet) volume descriptor.</summary>
public sealed class VolumeDescriptor
{
    public required VolumeDescriptorType Type { get; init; }
    public required long Sector { get; init; }
    public byte[] Raw { get; init; } = [];

    /// <summary>True for a supplementary descriptor whose escape sequence marks it as Joliet (UCS-2).</summary>
    public bool IsJoliet { get; init; }
    public int JolietLevel { get; init; }

    public string SystemId { get; init; } = "";
    public string VolumeId { get; init; } = "";
    public long VolumeSpaceSize { get; init; }
    public int VolumeSetSize { get; init; }
    public int VolumeSequenceNumber { get; init; }
    public int LogicalBlockSize { get; init; }
    public long PathTableSize { get; init; }
    public long PathTableL { get; init; }
    public long PathTableM { get; init; }
    public IsoDirectoryRecord RootRecord { get; init; } = null!;
    public string VolumeSetId { get; init; } = "";
    public string PublisherId { get; init; } = "";
    public string PreparerId { get; init; } = "";
    public string ApplicationId { get; init; } = "";
    public string CopyrightFileId { get; init; } = "";
    public string AbstractFileId { get; init; } = "";
    public string BibliographicFileId { get; init; } = "";
    public DateTimeOffset? Created { get; init; }
    public DateTimeOffset? Modified { get; init; }
    public DateTimeOffset? Expires { get; init; }
    public DateTimeOffset? Effective { get; init; }
    public int FileStructureVersion { get; init; }

    public static VolumeDescriptor Parse(ReadOnlySpan<byte> span, long sector)
    {
        byte[] s = span[..2048].ToArray();
        var type = (VolumeDescriptorType)s[0];
        int jolietLevel = 0;
        if (type == VolumeDescriptorType.Supplementary && s[88] == 0x25 && s[89] == 0x2F)
            jolietLevel = s[90] switch { 0x40 => 1, 0x43 => 2, 0x45 => 3, _ => 0 };
        bool joliet = jolietLevel > 0;

        string Text(int offset, int length) => joliet ? Ucs2(s.AsSpan(offset, length)) : Ascii(s.AsSpan(offset, length));

        return new VolumeDescriptor
        {
            Type = type,
            Sector = sector,
            Raw = s,
            IsJoliet = joliet,
            JolietLevel = jolietLevel,
            SystemId = Text(8, 32),
            VolumeId = Text(40, 32),
            VolumeSpaceSize = BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(80)),
            VolumeSetSize = BinaryPrimitives.ReadUInt16LittleEndian(s.AsSpan(120)),
            VolumeSequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(s.AsSpan(124)),
            LogicalBlockSize = BinaryPrimitives.ReadUInt16LittleEndian(s.AsSpan(128)),
            PathTableSize = BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(132)),
            PathTableL = BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(140)),
            PathTableM = BinaryPrimitives.ReadUInt32BigEndian(s.AsSpan(148)),
            RootRecord = IsoDirectoryRecord.Parse(s.AsSpan(156, 34), joliet),
            VolumeSetId = Text(190, 128),
            PublisherId = Text(318, 128),
            PreparerId = Text(446, 128),
            ApplicationId = Text(574, 128),
            CopyrightFileId = Text(702, 37),
            AbstractFileId = Text(739, 37),
            BibliographicFileId = Text(776, 37),
            Created = IsoDate.DecodeVolume(s.AsSpan(813, 17)),
            Modified = IsoDate.DecodeVolume(s.AsSpan(830, 17)),
            Expires = IsoDate.DecodeVolume(s.AsSpan(847, 17)),
            Effective = IsoDate.DecodeVolume(s.AsSpan(864, 17)),
            FileStructureVersion = s[881],
        };
    }

    public static string Ascii(ReadOnlySpan<byte> b) => Encoding.Latin1.GetString(b).TrimEnd(' ', '\0');

    public static string Ucs2(ReadOnlySpan<byte> b) =>
        Encoding.BigEndianUnicode.GetString(b[..(b.Length & ~1)]).TrimEnd(' ', '\0');
}

/// <summary>A raw ISO 9660 directory record.</summary>
public sealed class IsoDirectoryRecord
{
    public int Length { get; init; }
    public int ExtendedAttributeLength { get; init; }
    public long Extent { get; init; }
    public long DataLength { get; init; }
    public DateTimeOffset? Recorded { get; init; }
    public IsoFileFlags Flags { get; init; }
    public int FileUnitSize { get; init; }
    public int InterleaveGap { get; init; }
    public int VolumeSequenceNumber { get; init; }

    /// <summary>Identifier bytes as decoded (ISO: Latin-1, Joliet: UCS-2). "\0" = self, "\u0001" = parent.</summary>
    public string Identifier { get; init; } = "";
    public byte[] RawIdentifier { get; init; } = [];
    public byte[] SystemUse { get; init; } = [];

    /// <summary>False when the both-endian fields disagree (a sign of corruption).</summary>
    public bool BothEndianConsistent { get; init; } = true;

    public bool IsDirectory => Flags.HasFlag(IsoFileFlags.Directory);
    public bool IsSelf => RawIdentifier is [0];
    public bool IsParent => RawIdentifier is [1];

    public static IsoDirectoryRecord Parse(ReadOnlySpan<byte> s, bool joliet)
    {
        int length = s[0];
        int nameLength = s[32];
        if (33 + nameLength > Math.Max(length, 34) || 33 + nameLength > s.Length)
            throw new InvalidDataException("Directory record identifier runs past the end of the record.");
        var rawName = s.Slice(33, nameLength).ToArray();
        string name = rawName is [0] or [1] ? ((char)rawName[0]).ToString()
            : joliet ? Encoding.BigEndianUnicode.GetString(rawName, 0, rawName.Length & ~1)
            : Encoding.Latin1.GetString(rawName);
        int suStart = 33 + nameLength + ((nameLength & 1) == 0 ? 1 : 0);
        var systemUse = length > suStart && length <= s.Length ? s[suStart..length].ToArray() : [];

        uint extLe = BinaryPrimitives.ReadUInt32LittleEndian(s[2..]);
        uint extBe = BinaryPrimitives.ReadUInt32BigEndian(s[6..]);
        uint lenLe = BinaryPrimitives.ReadUInt32LittleEndian(s[10..]);
        uint lenBe = BinaryPrimitives.ReadUInt32BigEndian(s[14..]);

        return new IsoDirectoryRecord
        {
            Length = length,
            ExtendedAttributeLength = s[1],
            Extent = extLe,
            DataLength = lenLe,
            Recorded = IsoDate.DecodeRecord(s.Slice(18, 7)),
            Flags = (IsoFileFlags)s[25],
            FileUnitSize = s[26],
            InterleaveGap = s[27],
            VolumeSequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(s[28..]),
            Identifier = name,
            RawIdentifier = rawName,
            SystemUse = systemUse,
            BothEndianConsistent = extLe == extBe && lenLe == lenBe,
        };
    }
}
