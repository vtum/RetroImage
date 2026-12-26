using System.Text;
using RetroImage.Core.Geometry;

namespace RetroImage.Core.Images;

/// <summary>
/// Reader for Dave Dunfield's ImageDisk (.IMD) format. Tracks are flattened into
/// a linear sector image (sectors ordered by their logical sector number).
/// </summary>
public static class ImdReader
{
    public static bool IsImd(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 'I' && data[1] == 'M' && data[2] == 'D' && data[3] == ' ';

    public static DiskImage Read(byte[] data)
    {
        if (!IsImd(data)) throw new InvalidDataException("Not an ImageDisk file (missing 'IMD ' signature).");

        int pos = Array.IndexOf(data, (byte)0x1A);
        if (pos < 0) throw new InvalidDataException("IMD header comment is not terminated (0x1A).");
        string header = Encoding.ASCII.GetString(data, 0, pos);
        pos++;

        var warnings = new List<string>();
        var tracks = new List<ImdTrack>();
        while (pos < data.Length)
        {
            if (pos + 5 > data.Length) { warnings.Add("Truncated track header at end of file."); break; }
            int mode = data[pos], cyl = data[pos + 1], headFlags = data[pos + 2], nsec = data[pos + 3], sizeCode = data[pos + 4];
            pos += 5;
            int head = headFlags & 0x0F;
            if (sizeCode > 6) throw new InvalidDataException($"Invalid sector size code {sizeCode} on cyl {cyl} head {head}.");
            int sectorSize = 128 << sizeCode;

            byte[] numbering = Take(data, ref pos, nsec);
            if ((headFlags & 0x80) != 0) Take(data, ref pos, nsec); // cylinder map (ignored)
            if ((headFlags & 0x40) != 0) Take(data, ref pos, nsec); // head map (ignored)

            var sectors = new List<(int Id, byte[]? Data)>();
            for (int i = 0; i < nsec; i++)
            {
                if (pos >= data.Length) throw new InvalidDataException($"Truncated sector data on cyl {cyl} head {head}.");
                int type = data[pos++];
                byte[]? content = null;
                switch (type)
                {
                    case 0:
                        warnings.Add($"Cyl {cyl} head {head} sector {numbering[i]}: data unavailable.");
                        break;
                    case 1 or 3 or 5 or 7:
                        content = Take(data, ref pos, sectorSize);
                        break;
                    case 2 or 4 or 6 or 8:
                        content = new byte[sectorSize];
                        Array.Fill(content, Take(data, ref pos, 1)[0]);
                        break;
                    default:
                        throw new InvalidDataException($"Unknown IMD sector type {type} on cyl {cyl} head {head}.");
                }
                if (type is 3 or 4 or 7 or 8) warnings.Add($"Cyl {cyl} head {head} sector {numbering[i]}: deleted-data mark.");
                if (type is 5 or 6 or 7 or 8) warnings.Add($"Cyl {cyl} head {head} sector {numbering[i]}: read error recorded.");
                sectors.Add((numbering[i], content));
            }
            tracks.Add(new ImdTrack(mode, cyl, head, sectorSize, sectors));
        }

        if (tracks.Count == 0) throw new InvalidDataException("IMD file contains no tracks.");

        int bps = tracks[0].SectorSize;
        if (tracks.Any(t => t.SectorSize != bps))
            warnings.Add("Tracks use mixed sector sizes; only the dominant size is kept.");
        int cylinders = tracks.Max(t => t.Cylinder) + 1;
        int heads = tracks.Max(t => t.Head) + 1;
        int spt = tracks.Max(t => t.Sectors.Count);
        int firstId = tracks.SelectMany(t => t.Sectors).Min(s => s.Id);

        var geometry = new DiskGeometry(cylinders, heads, spt, bps);
        var image = new byte[geometry.TotalBytes];
        foreach (var track in tracks.Where(t => t.SectorSize == bps))
        {
            foreach (var (id, content) in track.Sectors)
            {
                int index = id - firstId;
                if (index < 0 || index >= spt)
                {
                    warnings.Add($"Cyl {track.Cylinder} head {track.Head}: sector id {id} outside 1..{spt}, skipped.");
                    continue;
                }
                if (content is null) continue;
                long lba = geometry.ChsToLba(track.Cylinder, track.Head, index + 1);
                content.CopyTo(image, lba * bps);
            }
            if (track.Sectors.Count < spt)
                warnings.Add($"Cyl {track.Cylinder} head {track.Head}: only {track.Sectors.Count} of {spt} sectors present.");
        }

        int expectedTracks = cylinders * heads;
        if (tracks.Count < expectedTracks)
            warnings.Add($"{expectedTracks - tracks.Count} track(s) missing from the IMD file; filled with zeros.");

        var result = new DiskImage(image, geometry) { SourceFormat = "IMD" };
        result.LoadWarnings.Add($"IMD header: {header.Split('\r', '\n')[0]}");
        result.LoadWarnings.AddRange(warnings);
        return result;
    }

    private static byte[] Take(byte[] data, ref int pos, int count)
    {
        if (pos + count > data.Length) throw new InvalidDataException("IMD file is truncated.");
        var result = data.AsSpan(pos, count).ToArray();
        pos += count;
        return result;
    }

    private sealed record ImdTrack(int Mode, int Cylinder, int Head, int SectorSize, List<(int Id, byte[]? Data)> Sectors);
}
