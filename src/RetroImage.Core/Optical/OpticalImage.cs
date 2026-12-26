using System.Text;
using RetroImage.Core.Optical.Chd;

namespace RetroImage.Core.Optical;

public sealed record TrackInfo(int Number, string Type, long Frames, string Location);

/// <summary>
/// A CD image reduced to its first data track (the one holding the ISO 9660
/// file system), plus information about all tracks for display.
/// </summary>
public sealed class OpticalImage
{
    private OpticalImage(ISectorSource data, string sourceFormat)
    {
        Data = data;
        SourceFormat = sourceFormat;
    }

    public ISectorSource Data { get; }

    /// <summary>"ISO", "BIN/CUE", "BIN" or "CHD".</summary>
    public string SourceFormat { get; }
    public List<string> LoadWarnings { get; } = [];
    public List<TrackInfo> Tracks { get; } = [];

    /// <summary>Plain ISO size in bytes, used for "volume larger than file" checks.</summary>
    public long ContainerBytes { get; private init; }

    public const int PvdOffset = 16 * 2048;

    /// <summary>True when the bytes look like a 2048-byte-sector ISO 9660 image.</summary>
    public static bool LooksLikeIso(ChunkedData data) =>
        data.Length >= PvdOffset + 6 && Encoding.ASCII.GetString(data.Read(PvdOffset + 1, 5)) == "CD001";

    /// <summary>True when the file starts with a raw CD sync pattern (BIN without cue).</summary>
    public static bool LooksLikeRawCd(ChunkedData data) =>
        data.Length >= 2352 * 17 && RawTrackSectorSource.HasSync(data, 0) && data.Length % 2352 == 0;

    public static OpticalImage FromIso(ChunkedData data)
    {
        var image = new OpticalImage(new IsoSectorSource(data), "ISO") { ContainerBytes = data.Length };
        if (data.Length % 2048 != 0)
            image.LoadWarnings.Add($"File size {data.Length:N0} is not a multiple of 2048 bytes; the last sector is incomplete.");
        image.Tracks.Add(new TrackInfo(1, "MODE1/2048", (data.Length + 2047) / 2048, "whole file"));
        return image;
    }

    /// <summary>A .bin without a cue sheet: assumed to be a single raw data track.</summary>
    public static OpticalImage FromRawBin(ChunkedData data)
    {
        int offset = RawTrackSectorSource.DetectDataOffset(data, 0, 2352);
        long frames = data.Length / 2352;
        var image = new OpticalImage(new RawTrackSectorSource(data, 0, 2352, offset, frames), "BIN") { ContainerBytes = frames * 2048 };
        image.LoadWarnings.Add("No cue sheet: the .bin is read as one data track. Audio tracks, if any, are ignored.");
        image.Tracks.Add(new TrackInfo(1, offset == 24 ? "MODE2/2352" : "MODE1/2352", frames, "whole file"));
        return image;
    }

    /// <summary>
    /// Opens the first data track described by a cue sheet. <paramref name="files"/>
    /// maps the FILE names in the sheet (case-insensitive) to their contents.
    /// </summary>
    public static OpticalImage FromCue(CueSheet cue, IReadOnlyDictionary<string, ChunkedData> files)
    {
        var dataTrack = cue.Tracks.FirstOrDefault(t => t.IsData)
            ?? throw new InvalidDataException("The cue sheet has no data track (audio CD?). Only data tracks can be browsed.");
        var data = Lookup(files, dataTrack.FileName)
            ?? throw new FileNotFoundException($"The track file '{dataTrack.FileName}' referenced by the cue sheet was not provided.");

        int frameSize = dataTrack.FrameSize;
        long start = dataTrack.StartFrame * frameSize;
        var next = cue.Tracks.SkipWhile(t => t != dataTrack).Skip(1)
            .FirstOrDefault(t => string.Equals(t.FileName, dataTrack.FileName, StringComparison.OrdinalIgnoreCase));
        long endByte = next is null
            ? data.Length
            : ((next.Indexes.FirstOrDefault(i => i.Number == 0) ?? next.Indexes.FirstOrDefault())?.Frame ?? 0) * next.FrameSize;
        long frames = Math.Max(0, (endByte - start) / frameSize);

        int dataOffset = RawTrackSectorSource.DetectDataOffset(data, start, frameSize);
        var image = new OpticalImage(new RawTrackSectorSource(data, start, frameSize, dataOffset, frames), "BIN/CUE")
        {
            ContainerBytes = frames * 2048,
        };
        image.LoadWarnings.AddRange(cue.Warnings);
        if (frameSize == 2352 && frames > 0 && !RawTrackSectorSource.HasSync(data, start))
            image.LoadWarnings.Add($"Track {dataTrack.Number} has no sync pattern at its start; the cue sheet mode or offsets may be wrong.");
        if (data.Length % frameSize != 0 && cue.FileNames.Count() == 1)
            image.LoadWarnings.Add($"'{dataTrack.FileName}' is not a whole number of {frameSize}-byte frames; it may be truncated.");
        if (dataTrack != cue.Tracks[0])
            image.LoadWarnings.Add($"The first data track is track {dataTrack.Number}; earlier tracks are audio (mixed-mode / CD-Extra disc).");

        foreach (var t in cue.Tracks)
        {
            var tData = Lookup(files, t.FileName);
            string location = tData is null ? $"{t.FileName} (missing)" : $"{t.FileName} @ frame {t.StartFrame}";
            long tFrames = t == dataTrack ? frames : 0;
            image.Tracks.Add(new TrackInfo(t.Number, t.Mode.ToUpperInvariant(), tFrames, location));
        }
        foreach (var name in cue.FileNames.Where(n => Lookup(files, n) is null))
            image.LoadWarnings.Add($"Track file '{name}' is missing.");
        return image;
    }

    /// <summary>The CHD the image was read from (for integrity checks), if any.</summary>
    public ChdFile? Chd { get; private init; }

    /// <summary>Opens the first data track of a CD CHD.</summary>
    public static OpticalImage FromChd(ChunkedData data)
    {
        var chd = new ChdFile(data);
        var dataTrack = chd.Tracks.FirstOrDefault(t => ChdSectorSource.IsDataTrack(t.Type))
            ?? throw new InvalidDataException("The CHD has no data track (audio CD?). Only data tracks can be browsed.");
        var source = new ChdSectorSource(chd, dataTrack);
        var image = new OpticalImage(source, "CHD") { ContainerBytes = source.SectorCount * 2048, Chd = chd };
        foreach (var t in chd.Tracks)
            image.Tracks.Add(new TrackInfo(t.Number, t.Type + (t.SubType is "NONE" or "" ? "" : $" ({t.SubType} subcode)"), t.Frames,
                $"frame {t.PhysicalFrame}" + (t.Pregap > 0 ? $", pregap {t.Pregap}" : "")));
        if (dataTrack != chd.Tracks[0])
            image.LoadWarnings.Add($"The first data track is track {dataTrack.Number}; earlier tracks are audio (mixed-mode / CD-Extra disc).");
        if (chd.HasParent)
            image.LoadWarnings.Add("This CHD names a parent CHD; hunks stored in the parent cannot be read.");
        return image;
    }

    /// <summary>Wraps an existing sector source.</summary>
    public static OpticalImage FromSource(ISectorSource source, string format, IEnumerable<TrackInfo> tracks, IEnumerable<string> warnings)
    {
        var image = new OpticalImage(source, format) { ContainerBytes = source.SectorCount * 2048 };
        image.Tracks.AddRange(tracks);
        image.LoadWarnings.AddRange(warnings);
        return image;
    }

    private static ChunkedData? Lookup(IReadOnlyDictionary<string, ChunkedData> files, string name)
    {
        foreach (var (key, value) in files)
            if (string.Equals(Path.GetFileName(key), Path.GetFileName(name.Replace('\\', '/')), StringComparison.OrdinalIgnoreCase))
                return value;
        return null;
    }
}
