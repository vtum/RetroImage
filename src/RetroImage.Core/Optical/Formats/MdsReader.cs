using System.Buffers.Binary;
using System.Text;

namespace RetroImage.Core.Optical.Formats;

/// <summary>
/// Alcohol 120% .mds descriptor (with its .mdf data file). Layout as documented
/// by libmirage's image-mds parser: header → session blocks → 80-byte track
/// blocks → extra blocks (pregap, length) → footer (data file name).
/// </summary>
public static class MdsReader
{
    public static bool IsMds(ReadOnlySpan<byte> data) =>
        data.Length >= 16 && Encoding.ASCII.GetString(data[..16]) == "MEDIA DESCRIPTOR";

    /// <summary>The data file named in the descriptor ("*.mdf" means "same name as the .mds").</summary>
    public static string DataFileName(byte[] mds, string mdsFileName)
    {
        var tracks = ParseTrackBlocks(mds);
        var first = tracks.FirstOrDefault();
        string name = "*.mdf";
        if (first.FooterOffset > 0 && first.FooterOffset + 16 <= mds.Length)
        {
            uint nameOffset = BinaryPrimitives.ReadUInt32LittleEndian(mds.AsSpan((int)first.FooterOffset));
            bool wide = BinaryPrimitives.ReadUInt32LittleEndian(mds.AsSpan((int)first.FooterOffset + 4)) != 0;
            if (nameOffset > 0 && nameOffset < mds.Length) name = ReadString(mds, (int)nameOffset, wide);
        }
        if (name.StartsWith("*.", StringComparison.Ordinal))
            name = Path.GetFileNameWithoutExtension(mdsFileName) + name[1..];
        return name;
    }

    private static string ReadString(byte[] data, int offset, bool wide)
    {
        var sb = new StringBuilder();
        if (wide)
        {
            for (int i = offset; i + 1 < data.Length; i += 2)
            {
                char c = (char)BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i));
                if (c == 0) break;
                sb.Append(c);
            }
        }
        else
        {
            for (int i = offset; i < data.Length && data[i] != 0; i++) sb.Append((char)data[i]);
        }
        return sb.ToString();
    }

    private readonly record struct TrackBlock(int Point, byte Mode, byte SubChannel, int SectorSize, long StartOffset, long Pregap, long Length, long FooterOffset);

    private static List<TrackBlock> ParseTrackBlocks(byte[] mds)
    {
        if (!IsMds(mds) || mds.Length < 0x58) throw new InvalidDataException("Not an Alcohol .mds file (missing 'MEDIA DESCRIPTOR').");
        int sessions = BinaryPrimitives.ReadUInt16LittleEndian(mds.AsSpan(0x14));
        uint sessionOffset = BinaryPrimitives.ReadUInt32LittleEndian(mds.AsSpan(0x50));
        var result = new List<TrackBlock>();
        for (int s = 0; s < sessions; s++)
        {
            int so = (int)sessionOffset + s * 24;
            if (so + 24 > mds.Length) throw new InvalidDataException("The .mds session table is truncated.");
            int allBlocks = mds[so + 10];
            uint tracksOffset = BinaryPrimitives.ReadUInt32LittleEndian(mds.AsSpan(so + 20));
            for (int b = 0; b < allBlocks; b++)
            {
                int to = (int)tracksOffset + b * 80;
                if (to + 80 > mds.Length) throw new InvalidDataException("The .mds track table is truncated.");
                var t = mds.AsSpan(to, 80);
                int point = t[4];
                if (point is <= 0 or >= 100) continue; // lead-in entries (A0–A2)
                uint extraOffset = BinaryPrimitives.ReadUInt32LittleEndian(t[12..]);
                long pregap = 0, length = 0;
                if (extraOffset > 0 && extraOffset + 8 <= mds.Length)
                {
                    pregap = BinaryPrimitives.ReadUInt32LittleEndian(mds.AsSpan((int)extraOffset));
                    length = BinaryPrimitives.ReadUInt32LittleEndian(mds.AsSpan((int)extraOffset + 4));
                }
                result.Add(new TrackBlock(point, t[0], t[1],
                    BinaryPrimitives.ReadUInt16LittleEndian(t[16..]),
                    (long)BinaryPrimitives.ReadUInt64LittleEndian(t[40..]),
                    pregap, length,
                    BinaryPrimitives.ReadUInt32LittleEndian(t[52..])));
            }
        }
        return result;
    }

    public static OpticalImage Read(byte[] mds, ChunkedData mdf)
    {
        var blocks = ParseTrackBlocks(mds);
        if (blocks.Count == 0) throw new InvalidDataException("The .mds file lists no tracks.");
        var tracks = new List<CdTrack>();
        var warnings = new List<string>();
        foreach (var b in blocks.OrderBy(b => b.Point))
        {
            // Low bits of the mode: 1 = audio, 2 = Mode 1, 4/5 = Mode 2 Form 1/2, others Mode 2.
            int modeBits = b.Mode & 0x07;
            int subchannel = b.SubChannel == 0x08 ? 96 : 0;
            int frameSize = b.SectorSize;
            int mainSize = frameSize - subchannel;
            long length = b.Length > 0 ? b.Length : (mdf.Length - b.StartOffset) / Math.Max(1, frameSize);

            CdTrackKind kind = modeBits switch
            {
                1 => CdTrackKind.Audio,
                2 => CdTrackKind.Mode1,
                _ => CdTrackKind.Mode2,
            };
            // For raw data sectors the header's mode byte is authoritative.
            if (kind != CdTrackKind.Audio && mainSize >= 2352 && FileCdTrack.Detect(mdf, b.StartOffset, 2352, audioHint: false) is var detected and not CdTrackKind.Audio)
                kind = detected;

            int storedFrame = mainSize switch { 2048 or 2336 or 2352 => mainSize, _ => throw new InvalidDataException($"Track {b.Point}: unsupported .mdf sector size {frameSize}.") };
            if (subchannel > 0 && storedFrame == 2352)
            {
                // 2448-byte frames: FileCdTrack reads the first 2352 bytes of each frame.
                storedFrame = 2448;
            }
            else if (subchannel > 0)
            {
                warnings.Add($"Track {b.Point}: subchannel data with {mainSize}-byte sectors is not supported; the track may read incorrectly.");
            }

            tracks.Add(new FileCdTrack(mdf, b.StartOffset, storedFrame)
            {
                Number = b.Point, Kind = kind, Frames = length, Pregap = b.Pregap,
                Location = $"MDF offset {b.StartOffset:N0}",
                StoredAs = $"{(kind == CdTrackKind.Audio ? "AUDIO" : kind == CdTrackKind.Mode1 ? "MODE1" : "MODE2")}/{frameSize}",
            });
            if (b.StartOffset + length * frameSize > mdf.Length)
                warnings.Add($"Track {b.Point} extends past the end of the .mdf file; it may be truncated.");
        }
        return OpticalImage.FromTracks(tracks, "MDS/MDF", warnings);
    }
}
