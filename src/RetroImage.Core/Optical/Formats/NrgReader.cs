using System.Buffers.Binary;
using System.Text;

namespace RetroImage.Core.Optical.Formats;

/// <summary>
/// Nero Burning ROM .nrg images. The track list is in chunks located through a
/// footer ("NER5" + 64-bit offset, or old "NERO" + 32-bit offset). Disc-at-once
/// images use DAOX/DAOI chunks, track-at-once images ETN2/ETNF.
/// </summary>
public static class NrgReader
{
    public static bool IsNrg(ChunkedData data)
    {
        if (data.Length < 12) return false;
        var tail = data.Read(data.Length - 12, 12);
        return Encoding.ASCII.GetString(tail, 0, 4) == "NER5" || Encoding.ASCII.GetString(tail, 4, 4) == "NERO";
    }

    public static OpticalImage Read(ChunkedData data)
    {
        var tail = data.Read(data.Length - 12, 12);
        bool v2 = Encoding.ASCII.GetString(tail, 0, 4) == "NER5";
        long chunkStart = v2
            ? (long)BinaryPrimitives.ReadUInt64BigEndian(tail.AsSpan(4))
            : BinaryPrimitives.ReadUInt32BigEndian(tail.AsSpan(8));
        if (chunkStart <= 0 || chunkStart >= data.Length) throw new InvalidDataException("The .nrg footer points outside the file.");

        var tracks = new List<CdTrack>();
        var warnings = new List<string>();
        long pos = chunkStart;
        int trackNumber = 1;
        for (int guard = 0; guard < 4096 && pos + 8 <= data.Length; guard++)
        {
            var head = data.Read(pos, 8);
            string id = Encoding.ASCII.GetString(head, 0, 4);
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4));
            if (id == "END!") break;
            if (size < 0 || pos + 8 + size > data.Length) throw new InvalidDataException($"The .nrg chunk '{id}' is truncated.");
            var body = data.Read(pos + 8, size);
            switch (id)
            {
                case "DAOX" or "DAOI":
                    bool wide = id == "DAOX";
                    int blockSize = wide ? 42 : 30;
                    for (int o = 22; o + blockSize <= body.Length; o += blockSize)
                    {
                        var b = body.AsSpan(o, blockSize);
                        int sectorSize = BinaryPrimitives.ReadUInt16BigEndian(b[12..]);
                        byte modeCode = b[14];
                        long index0 = wide ? (long)BinaryPrimitives.ReadUInt64BigEndian(b[18..]) : BinaryPrimitives.ReadUInt32BigEndian(b[18..]);
                        long index1 = wide ? (long)BinaryPrimitives.ReadUInt64BigEndian(b[26..]) : BinaryPrimitives.ReadUInt32BigEndian(b[22..]);
                        long end = wide ? (long)BinaryPrimitives.ReadUInt64BigEndian(b[34..]) : BinaryPrimitives.ReadUInt32BigEndian(b[26..]);
                        tracks.Add(MakeTrack(data, trackNumber++, index1, end, sectorSize, modeCode, (index1 - index0) / Math.Max(1, sectorSize), warnings));
                    }
                    break;
                case "ETN2" or "ETNF":
                    bool etn2 = id == "ETN2";
                    int entry = etn2 ? 32 : 20;
                    for (int o = 0; o + entry <= body.Length; o += entry)
                    {
                        var e = body.AsSpan(o, entry);
                        long offset = etn2 ? (long)BinaryPrimitives.ReadUInt64BigEndian(e) : BinaryPrimitives.ReadUInt32BigEndian(e);
                        long length = etn2 ? (long)BinaryPrimitives.ReadUInt64BigEndian(e[8..]) : BinaryPrimitives.ReadUInt32BigEndian(e[4..]);
                        byte modeCode = etn2 ? e[19] : e[11];
                        int sectorSize = SectorSizeFor(modeCode);
                        tracks.Add(MakeTrack(data, trackNumber++, offset, offset + length, sectorSize, modeCode, 0, warnings));
                    }
                    break;
            }
            pos += 8 + size;
        }
        if (tracks.Count == 0) throw new InvalidDataException("The .nrg file lists no tracks.");
        return OpticalImage.FromTracks(tracks, "NRG", warnings);
    }

    /// <summary>Sector size implied by a Nero mode code (used by track-at-once entries).</summary>
    private static int SectorSizeFor(byte mode) => mode switch
    {
        0x00 or 0x02 => 2048,
        0x03 => 2336,
        0x0F or 0x10 or 0x11 => 2448,
        _ => 2352,
    };

    private static CdTrack MakeTrack(ChunkedData data, int number, long start, long end, int sectorSize, byte modeCode, long pregap, List<string> warnings)
    {
        if (sectorSize is not (2048 or 2336 or 2352 or 2448))
        {
            warnings.Add($"Track {number}: unknown sector size {sectorSize}; assuming 2352.");
            sectorSize = 2352;
        }
        long frames = Math.Max(0, (end - start) / sectorSize);
        bool audio = modeCode is 0x07 or 0x10;
        var kind = sectorSize switch
        {
            2048 => modeCode == 0x02 ? CdTrackKind.Mode2 : CdTrackKind.Mode1,
            2336 => CdTrackKind.Mode2,
            _ => audio ? CdTrackKind.Audio : FileCdTrack.Detect(data, start, sectorSize, audioHint: false),
        };
        return new FileCdTrack(data, start, sectorSize)
        {
            Number = number, Kind = kind, Frames = frames, Pregap = Math.Max(0, pregap),
            Location = $"offset {start:N0}",
            StoredAs = $"{(kind == CdTrackKind.Audio ? "AUDIO" : kind == CdTrackKind.Mode1 ? "MODE1" : "MODE2")}/{sectorSize}",
        };
    }
}
