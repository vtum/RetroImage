namespace RetroImage.Core.FileSystems.Fat12;

/// <summary>Conversions for the packed DOS date/time format (2-second resolution, years 1980–2107).</summary>
public static class DosDateTime
{
    public static readonly DateTime MinValue = new(1980, 1, 1);
    public static readonly DateTime MaxValue = new(2107, 12, 31, 23, 59, 58);

    public static (ushort Date, ushort Time) Encode(DateTime value)
    {
        if (value < MinValue) value = MinValue;
        if (value > MaxValue) value = MaxValue;
        ushort date = (ushort)(((value.Year - 1980) << 9) | (value.Month << 5) | value.Day);
        ushort time = (ushort)((value.Hour << 11) | (value.Minute << 5) | (value.Second / 2));
        return (date, time);
    }

    /// <summary>Decodes a DOS date/time; returns null when the fields are not a valid date.</summary>
    public static DateTime? Decode(ushort date, ushort time)
    {
        if (date == 0) return null;
        int year = 1980 + (date >> 9), month = (date >> 5) & 0x0F, day = date & 0x1F;
        int hour = time >> 11, minute = (time >> 5) & 0x3F, second = (time & 0x1F) * 2;
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
        if (hour > 23 || minute > 59 || second > 59) return null;
        return new DateTime(year, month, day, hour, minute, second);
    }

    public static bool IsValid(ushort date, ushort time) => date == 0 ? time == 0 : Decode(date, time) is not null;
}
