namespace RetroImage.Core.Optical.Chd;

/// <summary>Exposes the 2048-byte user data of a CHD data track.</summary>
public sealed class ChdSectorSource : ISectorSource
{
    private readonly ChdFile _chd;
    private readonly long _firstFrame;
    private readonly int _dataOffset;

    public ChdSectorSource(ChdFile chd, ChdTrack track)
    {
        _chd = chd;
        Track = track;
        bool pregapStored = track.PregapType.StartsWith('V');
        _firstFrame = track.PhysicalFrame + (pregapStored ? track.Pregap : 0);
        SectorCount = Math.Max(0, track.Frames - (pregapStored ? track.Pregap : 0));
        _dataOffset = DataOffset(track.Type);
    }

    public ChdTrack Track { get; }
    public int SectorSize => 2048;
    public long SectorCount { get; }

    /// <summary>Where the 2048 bytes of user data sit inside a CHD frame for each track type.</summary>
    public static int DataOffset(string type) => type.ToUpperInvariant() switch
    {
        "MODE1" or "MODE2_FORM1" or "MODE2_FORM2" => 0,
        "MODE1_RAW" => 16,
        "MODE2" or "MODE2_FORM_MIX" => 8,
        "MODE2_RAW" => 24,
        _ => throw new NotSupportedException($"Track type {type} has no data sectors."),
    };

    public static bool IsDataTrack(string type) => !type.Equals("AUDIO", StringComparison.OrdinalIgnoreCase);

    public void ReadSector(long lba, Span<byte> destination)
    {
        if (lba < 0 || lba >= SectorCount)
        {
            destination[..2048].Clear();
            return;
        }
        long byteOffset = (_firstFrame + lba) * ChdFile.CdFrameSize;
        long hunk = byteOffset / _chd.HunkBytes;
        int inHunk = (int)(byteOffset % _chd.HunkBytes);
        var data = _chd.ReadHunk(hunk);
        data.AsSpan(inHunk + _dataOffset, 2048).CopyTo(destination);
    }
}
