using RetroImage.Core.Optical.Chd;

namespace RetroImage.Core.Optical;

public enum CdTrackKind
{
    Audio,
    Mode1,

    /// <summary>CD-ROM XA (Mode 2); file data is in Form 1 sectors.</summary>
    Mode2,
}

/// <summary>One track of a CD image, readable as raw 2352-byte frames and (for data tracks) 2048-byte user data.</summary>
public abstract class CdTrack
{
    public required int Number { get; init; }
    public required CdTrackKind Kind { get; init; }
    public required long Frames { get; init; }

    /// <summary>Pregap frames before index 1 that are not stored in the image.</summary>
    public long Pregap { get; init; }

    /// <summary>Human-readable source ("game.bin @ frame 0").</summary>
    public string Location { get; init; } = "";

    /// <summary>How the source stores the track (e.g. "MODE1/2352"), for display.</summary>
    public string StoredAs { get; init; } = "";

    public bool IsData => Kind != CdTrackKind.Audio;

    public string CueMode => Kind switch
    {
        CdTrackKind.Audio => "AUDIO",
        CdTrackKind.Mode1 => "MODE1/2352",
        _ => "MODE2/2352",
    };

    /// <summary>Reads a raw frame; <paramref name="absoluteLba"/> is used when the header must be synthesized.</summary>
    public abstract void ReadRaw(long frame, long absoluteLba, Span<byte> destination);

    /// <summary>Reads the 2048 bytes of user data of a data frame.</summary>
    public abstract void ReadUser(long frame, Span<byte> destination);

    /// <summary>Byte offset of the user data inside a raw frame for this track's mode.</summary>
    protected int RawUserOffset => Kind == CdTrackKind.Mode2 ? 24 : 16;
}

/// <summary>A track stored in a file as consecutive frames of 2048, 2336, 2352 or 2448 bytes.</summary>
public sealed class FileCdTrack : CdTrack
{
    private readonly ChunkedData _data;
    private readonly long _start;
    private readonly int _frameSize;

    public FileCdTrack(ChunkedData data, long start, int frameSize)
    {
        _data = data;
        _start = start;
        _frameSize = frameSize;
    }

    public static CdTrackKind Detect(ChunkedData data, long start, int frameSize, bool audioHint)
    {
        if (frameSize == 2048) return CdTrackKind.Mode1;
        if (frameSize == 2336) return CdTrackKind.Mode2;
        if (audioHint || start + 16 > data.Length || !RawTrackSectorSource.HasSync(data, start)) return CdTrackKind.Audio;
        return data.Read(start + 15, 1)[0] == 2 ? CdTrackKind.Mode2 : CdTrackKind.Mode1;
    }

    public override void ReadRaw(long frame, long absoluteLba, Span<byte> destination)
    {
        var d = destination[..CdSector.RawSize];
        long pos = _start + frame * _frameSize;
        switch (_frameSize)
        {
            case 2352 or 2448:
                _data.Read(pos, d);
                break;
            case 2336:
                d.Clear();
                CdSector.WriteHeader(d, absoluteLba, 2);
                _data.Read(pos, d[16..]);
                break;
            default: // 2048 cooked
                var user = _data.Read(pos, 2048);
                if (Kind == CdTrackKind.Mode2) CdSector.BuildMode2Form1(d, absoluteLba, user);
                else CdSector.BuildMode1(d, absoluteLba, user);
                break;
        }
    }

    public override void ReadUser(long frame, Span<byte> destination)
    {
        long pos = _start + frame * _frameSize;
        int offset = _frameSize switch { 2048 => 0, 2336 => 8, _ => RawUserOffset };
        _data.Read(pos + offset, destination[..2048]);
    }
}

/// <summary>A track inside a CHD. CHD stores audio big-endian; it is returned little-endian like a .bin.</summary>
public sealed class ChdCdTrack : CdTrack
{
    private readonly ChdFile _chd;
    private readonly long _firstFrame;
    private readonly string _type;

    public ChdCdTrack(ChdFile chd, ChdTrack track)
    {
        _chd = chd;
        _type = track.Type.ToUpperInvariant();
        bool pregapStored = track.PregapType.StartsWith('V');
        _firstFrame = track.PhysicalFrame + (pregapStored ? track.Pregap : 0);
    }

    public static CdTrackKind KindOf(string type) => type.ToUpperInvariant() switch
    {
        "AUDIO" => CdTrackKind.Audio,
        "MODE1" or "MODE1_RAW" => CdTrackKind.Mode1,
        _ => CdTrackKind.Mode2,
    };

    private ReadOnlySpan<byte> Frame(long frame)
    {
        long byteOffset = (_firstFrame + frame) * ChdFile.CdFrameSize;
        var hunk = _chd.ReadHunk(byteOffset / _chd.HunkBytes);
        return hunk.AsSpan((int)(byteOffset % _chd.HunkBytes), ChdFile.CdSectorSize);
    }

    public override void ReadRaw(long frame, long absoluteLba, Span<byte> destination)
    {
        var d = destination[..CdSector.RawSize];
        var f = Frame(frame);
        switch (_type)
        {
            case "AUDIO":
                for (int i = 0; i < CdSector.RawSize; i += 2) { d[i] = f[i + 1]; d[i + 1] = f[i]; }
                break;
            case "MODE1":
                CdSector.BuildMode1(d, absoluteLba, f[..2048]);
                break;
            case "MODE2_FORM1":
                CdSector.BuildMode2Form1(d, absoluteLba, f[..2048]);
                break;
            case "MODE2" or "MODE2_FORM_MIX":
                d.Clear();
                CdSector.WriteHeader(d, absoluteLba, 2);
                f[..2336].CopyTo(d[16..]);
                break;
            default: // *_RAW
                f.CopyTo(d);
                break;
        }
    }

    public override void ReadUser(long frame, Span<byte> destination) =>
        Frame(frame).Slice(ChdSectorSource.DataOffset(_type), 2048).CopyTo(destination);
}

/// <summary>
/// The disc as 2048-byte sectors for the ISO 9660 reader, numbered from the first data
/// track. Sectors in later data tracks are reachable at their real disc positions (some
/// copy protections place files there); gaps and audio sectors read as zeros.
/// </summary>
public sealed class DiscSectorSource(OpticalImage image) : ISectorSource
{
    public int SectorSize => 2048;
    public long SectorCount => image.DiscSectorsFromDataTrack;

    public void ReadSector(long lba, Span<byte> destination)
    {
        if (lba >= 0 && lba < image.DataTrack.Frames)
        {
            image.DataTrack.ReadUser(lba, destination);
            return;
        }
        if (image.TrackAtDataLba(lba, out long frame) is { IsData: true } track) track.ReadUser(frame, destination);
        else destination[..2048].Clear();
    }
}

/// <summary>Exposes a single data track as 2048-byte sectors.</summary>
public sealed class TrackSectorSource(CdTrack track) : ISectorSource
{
    public CdTrack Track { get; } = track;
    public int SectorSize => 2048;
    public long SectorCount => Track.Frames;

    public void ReadSector(long lba, Span<byte> destination)
    {
        if (lba < 0 || lba >= Track.Frames)
        {
            destination[..2048].Clear();
            return;
        }
        Track.ReadUser(lba, destination);
    }
}
