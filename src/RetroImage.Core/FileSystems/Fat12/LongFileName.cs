using System.Buffers.Binary;
using System.Text;

namespace RetroImage.Core.FileSystems.Fat12;

/// <summary>VFAT long file name entries (13 UTF-16 characters per 32-byte entry).</summary>
public static class LongFileName
{
    public const int CharsPerEntry = 13;
    public const int MaxLength = 255;
    private static readonly int[] CharOffsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];

    public static int EntriesNeeded(string name) => (name.Length + CharsPerEntry - 1) / CharsPerEntry;

    /// <summary>
    /// Builds the LFN entries for <paramref name="name"/>, in on-disk order
    /// (highest ordinal first, immediately preceding the short entry).
    /// </summary>
    public static List<byte[]> Encode(string name, byte checksum)
    {
        if (name.Length is 0 or > MaxLength) throw new ArgumentException("Long name must be 1–255 characters.");
        int count = EntriesNeeded(name);
        var entries = new List<byte[]>(count);
        for (int ord = count; ord >= 1; ord--)
        {
            var e = new byte[DirectoryEntry.Size];
            e[0] = (byte)(ord | (ord == count ? 0x40 : 0));
            e[11] = (byte)FatAttributes.LongName;
            e[13] = checksum;
            int start = (ord - 1) * CharsPerEntry;
            for (int i = 0; i < CharsPerEntry; i++)
            {
                int idx = start + i;
                ushort ch = idx < name.Length ? name[idx] : idx == name.Length ? (ushort)0x0000 : (ushort)0xFFFF;
                BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(CharOffsets[i]), ch);
            }
            entries.Add(e);
        }
        return entries;
    }

    public static int Ordinal(ReadOnlySpan<byte> entry) => entry[0] & 0x1F;
    public static bool IsLast(ReadOnlySpan<byte> entry) => (entry[0] & 0x40) != 0;
    public static byte ChecksumOf(ReadOnlySpan<byte> entry) => entry[13];

    public static string Chars(ReadOnlySpan<byte> entry)
    {
        var sb = new StringBuilder(CharsPerEntry);
        foreach (int off in CharOffsets)
        {
            ushort ch = BinaryPrimitives.ReadUInt16LittleEndian(entry[off..]);
            if (ch is 0x0000 or 0xFFFF) break;
            sb.Append((char)ch);
        }
        return sb.ToString();
    }
}

/// <summary>Creates unique, valid 8.3 names (with ~N tails) for arbitrary file names.</summary>
public static class ShortNameGenerator
{
    private const string InvalidChars = "\"*+,/:;<=>?[\\]|";

    /// <summary>True when <paramref name="name"/> is already a valid, upper-case 8.3 name.</summary>
    public static bool IsValidShortName(string name)
    {
        if (name is "." or "..") return true;
        if (name.Length == 0 || name.Length > 12) return false;
        int dot = name.IndexOf('.');
        if (dot != name.LastIndexOf('.')) return false;
        string baseName = dot < 0 ? name : name[..dot];
        string ext = dot < 0 ? "" : name[(dot + 1)..];
        if (baseName.Length is 0 or > 8 || ext.Length > 3) return false;
        if (dot >= 0 && ext.Length == 0) return false;
        return (baseName + ext).All(IsValidShortChar);
    }

    public static bool IsValidShortChar(char c) =>
        c > 0x20 && c != 0x7F && !InvalidChars.Contains(c) && c != '.' &&
        !char.IsLower(c) && CodePage437.TryGetByte(c, out _);

    /// <summary>True when the name can be stored at all (as long name).</summary>
    public static bool IsValidLongName(string name) =>
        name.Length is > 0 and <= LongFileName.MaxLength &&
        name.Trim().Length > 0 && name is not ("." or "..") &&
        name.All(c => c >= 0x20 && !"\"*/:<>?\\|".Contains(c));

    /// <summary>
    /// Returns the short name to use for <paramref name="longName"/> given the short
    /// names already present in the directory (compared case-insensitively).
    /// </summary>
    public static string Generate(string longName, ISet<string> existingShortNames)
    {
        string upper = longName.ToUpperInvariant();
        if (IsValidShortName(upper) && !existingShortNames.Contains(upper)) return upper;

        string trimmed = longName.Trim().TrimStart('.');
        int dot = trimmed.LastIndexOf('.');
        string basePart = dot > 0 ? trimmed[..dot] : trimmed;
        string extPart = dot > 0 ? trimmed[(dot + 1)..] : "";

        string baseClean = Clean(basePart);
        string extClean = Clean(extPart);
        if (extClean.Length > 3) extClean = extClean[..3];
        if (baseClean.Length == 0) baseClean = "FILE";

        // A lossless conversion that only needed upper-casing keeps its name when free.
        string direct = extClean.Length > 0 ? $"{baseClean}.{extClean}" : baseClean;
        if (baseClean.Length <= 8 && IsValidShortName(direct) && !existingShortNames.Contains(direct) &&
            string.Equals(direct, upper, StringComparison.Ordinal))
            return direct;

        for (int n = 1; n < 1_000_000; n++)
        {
            string tail = "~" + n;
            string stem = baseClean.Length + tail.Length > 8 ? baseClean[..(8 - tail.Length)] : baseClean;
            string candidate = stem + tail + (extClean.Length > 0 ? "." + extClean : "");
            if (!existingShortNames.Contains(candidate)) return candidate;
        }
        throw new IOException("Unable to generate a unique short name.");
    }

    private static string Clean(string part)
    {
        var chars = new List<char>();
        foreach (char raw in part.ToUpperInvariant())
        {
            if (raw is ' ' or '.') continue;
            chars.Add(IsValidShortChar(raw) ? raw : '_');
        }
        return new string(chars.ToArray());
    }
}
