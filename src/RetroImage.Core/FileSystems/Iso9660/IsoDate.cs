using System.Globalization;
using System.Text;

namespace RetroImage.Core.FileSystems.Iso9660;

/// <summary>The two ISO 9660 date formats: 7-byte directory record dates and 17-byte volume descriptor dates.</summary>
public static class IsoDate
{
    /// <summary>Decodes a 7-byte directory record date (years since 1900 … GMT offset in 15-minute units).</summary>
    public static DateTimeOffset? DecodeRecord(ReadOnlySpan<byte> b)
    {
        if (b[..6].IndexOfAnyExcept((byte)0) < 0) return null;
        try
        {
            var offset = TimeSpan.FromMinutes((sbyte)b[6] * 15);
            if (offset.Duration() > TimeSpan.FromHours(14)) offset = TimeSpan.Zero;
            return new DateTimeOffset(1900 + b[0], b[1], b[2], b[3], b[4], b[5], offset);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static void EncodeRecord(DateTimeOffset value, Span<byte> b)
    {
        int year = Math.Clamp(value.Year - 1900, 0, 255);
        b[0] = (byte)year;
        b[1] = (byte)value.Month;
        b[2] = (byte)value.Day;
        b[3] = (byte)value.Hour;
        b[4] = (byte)value.Minute;
        b[5] = (byte)value.Second;
        b[6] = (byte)(sbyte)(value.Offset.TotalMinutes / 15);
    }

    /// <summary>Decodes a 17-byte "YYYYMMDDHHMMSScc" + offset volume date; all zeros / '0's mean "not specified".</summary>
    public static DateTimeOffset? DecodeVolume(ReadOnlySpan<byte> b)
    {
        string digits = Encoding.ASCII.GetString(b[..16]);
        if (digits.Trim('0', '\0', ' ').Length == 0) return null;
        if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return null;
        try
        {
            int I(int start, int len) => int.Parse(digits.AsSpan(start, len), CultureInfo.InvariantCulture);
            var offset = TimeSpan.FromMinutes((sbyte)b[16] * 15);
            if (offset.Duration() > TimeSpan.FromHours(14)) offset = TimeSpan.Zero;
            return new DateTimeOffset(I(0, 4), I(4, 2), I(6, 2), I(8, 2), I(10, 2), I(12, 2), I(14, 2) * 10, offset);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static void EncodeVolume(DateTimeOffset? value, Span<byte> b)
    {
        if (value is null)
        {
            b[..16].Fill((byte)'0');
            b[16] = 0;
            return;
        }
        var v = value.Value;
        string s = v.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + (v.Millisecond / 10).ToString("00", CultureInfo.InvariantCulture);
        Encoding.ASCII.GetBytes(s, b);
        b[16] = (byte)(sbyte)(v.Offset.TotalMinutes / 15);
    }

    /// <summary>True when a 16-character volume date string is either unset or a valid date.</summary>
    public static bool IsValidVolume(ReadOnlySpan<byte> b)
    {
        string digits = Encoding.ASCII.GetString(b[..16]);
        if (digits.Trim('0', '\0', ' ').Length == 0) return true;
        return DecodeVolume(b) is not null;
    }
}
