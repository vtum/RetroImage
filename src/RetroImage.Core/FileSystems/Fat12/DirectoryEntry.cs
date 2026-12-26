using System.Buffers.Binary;

namespace RetroImage.Core.FileSystems.Fat12;

/// <summary>A raw 32-byte FAT short directory entry.</summary>
public sealed class DirectoryEntry
{
    public const int Size = 32;
    public const byte DeletedMarker = 0xE5;
    public const byte EndMarker = 0x00;

    /// <summary>The 11 raw name bytes (8 name + 3 extension, space padded, CP437).</summary>
    public byte[] RawName { get; set; } = new byte[11];
    public FatAttributes Attributes { get; set; }
    public byte NtCaseFlags { get; set; }
    public byte CreateTimeTenths { get; set; }
    public ushort CreateTime { get; set; }
    public ushort CreateDate { get; set; }
    public ushort AccessDate { get; set; }
    public ushort HighCluster { get; set; }
    public ushort WriteTime { get; set; }
    public ushort WriteDate { get; set; }
    public ushort FirstCluster { get; set; }
    public uint FileSize { get; set; }

    public bool IsEnd => RawName[0] == EndMarker;
    public bool IsDeleted => RawName[0] == DeletedMarker;
    public bool IsLongName => (Attributes & FatAttributes.LongName) == FatAttributes.LongName;
    public bool IsVolumeLabel => !IsLongName && Attributes.HasFlag(FatAttributes.VolumeLabel);
    public bool IsDirectory => !IsLongName && Attributes.HasFlag(FatAttributes.Directory);
    public bool IsDotEntry => RawName[0] == '.' ;

    /// <summary>Display form, e.g. "README.TXT". 0x05 in the first byte stands for 0xE5.</summary>
    public string ShortName
    {
        get
        {
            var raw = (byte[])RawName.Clone();
            if (raw[0] == 0x05) raw[0] = 0xE5;
            string name = CodePage437.GetString(raw.AsSpan(0, 8)).TrimEnd();
            string ext = CodePage437.GetString(raw.AsSpan(8, 3)).TrimEnd();
            return ext.Length > 0 ? $"{name}.{ext}" : name;
        }
    }

    /// <summary>Volume label text (all 11 bytes, no dot).</summary>
    public string LabelText => CodePage437.GetString(RawName).TrimEnd();

    public DateTime? Modified
    {
        get => DosDateTime.Decode(WriteDate, WriteTime);
        set
        {
            if (value is null) { WriteDate = 0; WriteTime = 0; return; }
            (WriteDate, WriteTime) = DosDateTime.Encode(value.Value);
        }
    }

    public DateTime? Created
    {
        get => DosDateTime.Decode(CreateDate, CreateTime);
        set
        {
            if (value is null) { CreateDate = 0; CreateTime = 0; CreateTimeTenths = 0; return; }
            (CreateDate, CreateTime) = DosDateTime.Encode(value.Value);
            CreateTimeTenths = (byte)(value.Value.Second % 2 * 100 + value.Value.Millisecond / 10);
        }
    }

    public static DirectoryEntry Parse(ReadOnlySpan<byte> s) => new()
    {
        RawName = s[..11].ToArray(),
        Attributes = (FatAttributes)s[11],
        NtCaseFlags = s[12],
        CreateTimeTenths = s[13],
        CreateTime = BinaryPrimitives.ReadUInt16LittleEndian(s[14..]),
        CreateDate = BinaryPrimitives.ReadUInt16LittleEndian(s[16..]),
        AccessDate = BinaryPrimitives.ReadUInt16LittleEndian(s[18..]),
        HighCluster = BinaryPrimitives.ReadUInt16LittleEndian(s[20..]),
        WriteTime = BinaryPrimitives.ReadUInt16LittleEndian(s[22..]),
        WriteDate = BinaryPrimitives.ReadUInt16LittleEndian(s[24..]),
        FirstCluster = BinaryPrimitives.ReadUInt16LittleEndian(s[26..]),
        FileSize = BinaryPrimitives.ReadUInt32LittleEndian(s[28..]),
    };

    public void WriteTo(Span<byte> s)
    {
        RawName.CopyTo(s);
        s[11] = (byte)Attributes;
        s[12] = NtCaseFlags;
        s[13] = CreateTimeTenths;
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..], CreateTime);
        BinaryPrimitives.WriteUInt16LittleEndian(s[16..], CreateDate);
        BinaryPrimitives.WriteUInt16LittleEndian(s[18..], AccessDate);
        BinaryPrimitives.WriteUInt16LittleEndian(s[20..], HighCluster);
        BinaryPrimitives.WriteUInt16LittleEndian(s[22..], WriteTime);
        BinaryPrimitives.WriteUInt16LittleEndian(s[24..], WriteDate);
        BinaryPrimitives.WriteUInt16LittleEndian(s[26..], FirstCluster);
        BinaryPrimitives.WriteUInt32LittleEndian(s[28..], FileSize);
    }

    /// <summary>Raw 8.3 bytes for "NAME.EXT" (already validated/uppercased by the caller).</summary>
    public static byte[] EncodeShortName(string shortName)
    {
        var raw = new byte[11];
        Array.Fill(raw, (byte)' ');
        if (shortName is "." or "..")
        {
            for (int i = 0; i < shortName.Length; i++) raw[i] = (byte)'.';
            return raw;
        }
        int dot = shortName.LastIndexOf('.');
        string name = dot < 0 ? shortName : shortName[..dot];
        string ext = dot < 0 ? "" : shortName[(dot + 1)..];
        for (int i = 0; i < Math.Min(8, name.Length); i++) raw[i] = CodePage437.TryGetByte(name[i], out var b) ? b : (byte)'_';
        for (int i = 0; i < Math.Min(3, ext.Length); i++) raw[8 + i] = CodePage437.TryGetByte(ext[i], out var b) ? b : (byte)'_';
        if (raw[0] == 0xE5) raw[0] = 0x05;
        return raw;
    }

    public static byte[] EncodeLabel(string label)
    {
        var raw = new byte[11];
        Array.Fill(raw, (byte)' ');
        for (int i = 0; i < Math.Min(11, label.Length); i++)
            raw[i] = CodePage437.TryGetByte(char.ToUpperInvariant(label[i]), out var b) ? b : (byte)'_';
        return raw;
    }

    /// <summary>VFAT checksum of the 11-byte short name, stored in each LFN entry.</summary>
    public static byte Checksum(ReadOnlySpan<byte> rawName)
    {
        byte sum = 0;
        for (int i = 0; i < 11; i++) sum = (byte)(((sum & 1) << 7) + (sum >> 1) + rawName[i]);
        return sum;
    }
}
