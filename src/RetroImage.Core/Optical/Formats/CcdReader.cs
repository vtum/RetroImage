using System.Globalization;

namespace RetroImage.Core.Optical.Formats;

/// <summary>
/// CloneCD images: a .ccd text descriptor (TOC entries) with an .img of raw
/// 2352-byte sectors starting at LBA 0, and an optional .sub (ignored).
/// </summary>
public static class CcdReader
{
    public static bool IsCcd(string text) => text.Contains("[CloneCD]", StringComparison.OrdinalIgnoreCase);

    public static OpticalImage Read(string ccd, ChunkedData img)
    {
        // Parse "[Section]" / "Key=Value" lines.
        var sections = new List<(string Name, Dictionary<string, string> Values)>();
        foreach (var raw in ccd.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
                sections.Add((line[1..^1], new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
            else if (line.Contains('=') && sections.Count > 0)
            {
                int eq = line.IndexOf('=');
                sections[^1].Values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
        }

        static long Number(string? s)
        {
            if (string.IsNullOrEmpty(s)) return -1;
            return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? long.Parse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : long.Parse(s, CultureInfo.InvariantCulture);
        }

        var entries = sections.Where(s => s.Name.StartsWith("Entry", StringComparison.OrdinalIgnoreCase))
            .Select(s => (Point: Number(s.Values.GetValueOrDefault("Point")), Control: Number(s.Values.GetValueOrDefault("Control")), Plba: Number(s.Values.GetValueOrDefault("PLBA"))))
            .ToList();
        var trackStarts = entries.Where(e => e.Point is >= 1 and <= 99).OrderBy(e => e.Plba).ToList();
        if (trackStarts.Count == 0) throw new InvalidDataException("The .ccd file has no track entries.");
        long leadOut = entries.FirstOrDefault(e => e.Point == 0xA2).Plba;
        long totalFrames = img.Length / 2352;
        if (leadOut <= 0 || leadOut > totalFrames) leadOut = totalFrames;

        var tracks = new List<CdTrack>();
        var warnings = new List<string>();
        for (int i = 0; i < trackStarts.Count; i++)
        {
            var e = trackStarts[i];
            long end = i + 1 < trackStarts.Count ? trackStarts[i + 1].Plba : leadOut;
            bool data = (e.Control & 0x04) != 0;
            long start = e.Plba * 2352;
            var kind = data ? FileCdTrack.Detect(img, start, 2352, audioHint: false) : CdTrackKind.Audio;
            if (data && kind == CdTrackKind.Audio)
            {
                warnings.Add($"Track {e.Point}: marked as data but has no sync pattern.");
                kind = CdTrackKind.Mode1;
            }
            tracks.Add(new FileCdTrack(img, start, 2352)
            {
                Number = (int)e.Point, Kind = kind, Frames = Math.Max(0, end - e.Plba),
                Location = $"IMG sector {e.Plba}", StoredAs = (kind == CdTrackKind.Audio ? "AUDIO" : kind == CdTrackKind.Mode1 ? "MODE1" : "MODE2") + "/2352",
            });
        }
        if (img.Length % 2352 != 0) warnings.Add("The .img is not a whole number of 2352-byte sectors; it may be truncated.");
        return OpticalImage.FromTracks(tracks, "CCD/IMG", warnings);
    }
}
