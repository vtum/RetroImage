using System.Text;
using RetroImage.Core.Optical.Chd;

namespace RetroImage.Core.Optical;

public sealed record TrackInfo(int Number, string Type, long Frames, string Location);

/// <summary>
/// A CD image: all its tracks (for conversion) and the first data track as
/// 2048-byte sectors (where the ISO 9660 file system lives).
/// </summary>
public sealed class OpticalImage
{
    private OpticalImage(List<CdTrack> tracks, string sourceFormat)
    {
        CdTracks = tracks;
        SourceFormat = sourceFormat;
        DataTrack = tracks.FirstOrDefault(t => t.IsData)
            ?? throw new InvalidDataException("The image has no data track (audio CD?). Only data tracks can be browsed.");
        Data = new DiscSectorSource(this);
    }

    /// <summary>Absolute disc LBA where a track's index 1 begins (pregaps that are not stored still count).</summary>
    public long AbsoluteStart(CdTrack track)
    {
        long lba = 0;
        for (int i = 0; i < CdTracks.Count; i++)
        {
            if (i > 0) lba += CdTracks[i].Pregap;
            if (CdTracks[i] == track) return lba;
            lba += CdTracks[i].Frames;
        }
        throw new ArgumentException("The track is not part of this image.");
    }

    /// <summary>
    /// The track holding a sector, addressed the way the ISO 9660 file system addresses it
    /// (relative to the data track's start), or null for gaps and the area after the disc.
    /// </summary>
    public CdTrack? TrackAtDataLba(long lba, out long frameInTrack)
    {
        long absolute = AbsoluteStart(DataTrack) + lba;
        foreach (var t in CdTracks)
        {
            long start = AbsoluteStart(t);
            if (absolute >= start && absolute < start + t.Frames)
            {
                frameInTrack = absolute - start;
                return t;
            }
        }
        frameInTrack = 0;
        return null;
    }

    /// <summary>Number of sectors from the data track's start to the end of the last track.</summary>
    public long DiscSectorsFromDataTrack =>
        CdTracks.Max(t => AbsoluteStart(t) + t.Frames) - AbsoluteStart(DataTrack);

    public IReadOnlyList<CdTrack> CdTracks { get; }
    public CdTrack DataTrack { get; }
    public ISectorSource Data { get; }

    /// <summary>"ISO", "BIN/CUE", "BIN", "CHD", "MDS/MDF", "NRG", "CCD/IMG".</summary>
    public string SourceFormat { get; }
    public List<string> LoadWarnings { get; } = [];

    /// <summary>The CHD the image was read from (for integrity checks), if any.</summary>
    public ChdFile? Chd { get; private init; }

    public bool HasAudio => CdTracks.Any(t => !t.IsData);

    public List<TrackInfo> Tracks => CdTracks
        .Select(t => new TrackInfo(t.Number, t.StoredAs.Length > 0 ? t.StoredAs : t.CueMode, t.Frames, t.Location))
        .ToList();

    public const int PvdOffset = 16 * 2048;

    /// <summary>True when the bytes look like a 2048-byte-sector ISO 9660 image.</summary>
    public static bool LooksLikeIso(ChunkedData data) =>
        data.Length >= PvdOffset + 6 && Encoding.ASCII.GetString(data.Read(PvdOffset + 1, 5)) == "CD001";

    /// <summary>True when the file starts with a raw CD sync pattern (BIN/IMG without a cue sheet).</summary>
    public static bool LooksLikeRawCd(ChunkedData data) =>
        data.Length >= 2352 * 17 && RawTrackSectorSource.HasSync(data, 0) && data.Length % 2352 == 0;

    /// <summary>Builds an image from tracks read by a format parser.</summary>
    public static OpticalImage FromTracks(List<CdTrack> tracks, string format, IEnumerable<string>? warnings = null)
    {
        var image = new OpticalImage(tracks, format);
        if (warnings is not null) image.LoadWarnings.AddRange(warnings);
        if (image.DataTrack != tracks[0])
            image.LoadWarnings.Add($"The first data track is track {image.DataTrack.Number}; earlier tracks are audio (mixed-mode / CD-Extra disc).");
        return image;
    }

    public static OpticalImage FromIso(ChunkedData data)
    {
        var track = new FileCdTrack(data, 0, 2048)
        {
            Number = 1, Kind = CdTrackKind.Mode1, Frames = (data.Length + 2047) / 2048,
            Location = "whole file", StoredAs = "MODE1/2048",
        };
        var image = new OpticalImage([track], "ISO");
        if (data.Length % 2048 != 0)
            image.LoadWarnings.Add($"File size {data.Length:N0} is not a multiple of 2048 bytes; the last sector is incomplete.");
        return image;
    }

    /// <summary>A .bin/.img without a cue sheet: assumed to be a single raw data track.</summary>
    public static OpticalImage FromRawBin(ChunkedData data, string format = "BIN")
    {
        var kind = FileCdTrack.Detect(data, 0, 2352, audioHint: false);
        var track = new FileCdTrack(data, 0, 2352)
        {
            Number = 1, Kind = kind, Frames = data.Length / 2352,
            Location = "whole file", StoredAs = kind == CdTrackKind.Mode2 ? "MODE2/2352" : "MODE1/2352",
        };
        var image = new OpticalImage([track], format);
        image.LoadWarnings.Add("No track list: the file is read as one data track. Audio tracks, if any, are not separated.");
        return image;
    }

    /// <summary>
    /// Opens all tracks of a cue sheet. <paramref name="files"/> maps the FILE names
    /// in the sheet (case-insensitive, path ignored) to their contents.
    /// </summary>
    public static OpticalImage FromCue(CueSheet cue, IReadOnlyDictionary<string, ChunkedData> files)
    {
        var tracks = new List<CdTrack>();
        var warnings = new List<string>(cue.Warnings);
        var byFile = cue.Tracks.GroupBy(t => t.FileName, StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var t in cue.Tracks)
        {
            var data = Lookup(files, t.FileName);
            if (data is null)
            {
                warnings.Add($"Track {t.Number}: file '{t.FileName}' is missing; the track is skipped.");
                continue;
            }
            int frameSize = t.FrameSize;
            long start = t.StartFrame * frameSize;
            var sameFile = byFile.First(g => string.Equals(g.Key, t.FileName, StringComparison.OrdinalIgnoreCase)).ToList();
            int idx = sameFile.IndexOf(t);
            long end = data.Length;
            if (idx + 1 < sameFile.Count)
            {
                var next = sameFile[idx + 1];
                end = ((next.Indexes.FirstOrDefault(i => i.Number == 0) ?? next.Indexes.FirstOrDefault())?.Frame ?? 0) * next.FrameSize;
            }
            long frames = Math.Max(0, (end - start) / frameSize);

            // Frames between INDEX 00 and INDEX 01 are stored pregap; they are not part of the track data here.
            long pregap = t.Indexes.FirstOrDefault(i => i.Number == 0) is { } i0 ? t.StartFrame - i0.Frame : t.PregapFrames;
            var kind = t.IsData ? FileCdTrack.Detect(data, start, frameSize, audioHint: false) : CdTrackKind.Audio;
            if (t.IsData && kind == CdTrackKind.Audio)
            {
                kind = t.Mode.StartsWith("MODE2", StringComparison.OrdinalIgnoreCase) ? CdTrackKind.Mode2 : CdTrackKind.Mode1;
                if (frameSize == 2352) warnings.Add($"Track {t.Number} has no sync pattern at its start; the cue sheet mode or offsets may be wrong.");
            }
            tracks.Add(new FileCdTrack(data, start, frameSize)
            {
                Number = t.Number, Kind = kind, Frames = frames, Pregap = pregap,
                Location = $"{t.FileName} @ frame {t.StartFrame}", StoredAs = t.Mode.ToUpperInvariant(),
            });
            if (frameSize != 2048 && (data.Length - start) % frameSize != 0 && idx == sameFile.Count - 1)
                warnings.Add($"'{t.FileName}' is not a whole number of {frameSize}-byte frames; it may be truncated.");
        }
        if (tracks.Count == 0) throw new InvalidDataException("None of the tracks in the cue sheet could be read.");
        return FromTracks(tracks, "BIN/CUE", warnings);
    }

    /// <summary>Opens all tracks of a CD CHD.</summary>
    public static OpticalImage FromChd(ChunkedData data)
    {
        var chd = new ChdFile(data);
        var tracks = new List<CdTrack>();
        foreach (var t in chd.Tracks)
        {
            bool pregapStored = t.PregapType.StartsWith('V');
            tracks.Add(new ChdCdTrack(chd, t)
            {
                Number = t.Number,
                Kind = ChdCdTrack.KindOf(t.Type),
                Frames = Math.Max(0, t.Frames - (pregapStored ? t.Pregap : 0)),
                Pregap = t.Pregap,
                Location = $"frame {t.PhysicalFrame}" + (t.Pregap > 0 ? $", pregap {t.Pregap}" : ""),
                StoredAs = t.Type + (t.SubType is "NONE" or "" ? "" : $" ({t.SubType} subcode)"),
            });
        }
        var warnings = new List<string>();
        if (chd.HasParent) warnings.Add("This CHD names a parent CHD; hunks stored in the parent cannot be read.");
        var image = new OpticalImage(tracks, "CHD") { Chd = chd };
        image.LoadWarnings.AddRange(warnings);
        if (image.DataTrack != tracks[0])
            image.LoadWarnings.Add($"The first data track is track {image.DataTrack.Number}; earlier tracks are audio (mixed-mode / CD-Extra disc).");
        return image;
    }

    /// <summary>A copy of this image whose data track is replaced by a (rebuilt) ISO; audio tracks are kept.</summary>
    public OpticalImage WithDataTrack(ChunkedData iso)
    {
        var tracks = CdTracks.Select(t => t != DataTrack ? t : new FileCdTrack(iso, 0, 2048)
        {
            Number = t.Number, Kind = t.Kind, Frames = (iso.Length + 2047) / 2048, Pregap = t.Pregap,
            Location = "rebuilt", StoredAs = "MODE1/2048",
        }).ToList();
        return new OpticalImage(tracks, SourceFormat);
    }

    public static ChunkedData? Lookup(IReadOnlyDictionary<string, ChunkedData> files, string name)
    {
        string wanted = Path.GetFileName(name.Replace('\\', '/'));
        foreach (var (key, value) in files)
            if (string.Equals(Path.GetFileName(key.Replace('\\', '/')), wanted, StringComparison.OrdinalIgnoreCase))
                return value;
        return null;
    }
}
