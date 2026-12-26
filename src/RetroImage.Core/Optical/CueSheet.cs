using System.Globalization;

namespace RetroImage.Core.Optical;

public sealed record CueIndex(int Number, long Frame);

public sealed class CueTrack
{
    public int Number { get; init; }

    /// <summary>MODE1/2048, MODE1/2352, MODE2/2336, MODE2/2352, AUDIO, ...</summary>
    public required string Mode { get; init; }
    public required string FileName { get; init; }
    public List<CueIndex> Indexes { get; } = [];

    /// <summary>Pregap given by a PREGAP command (not stored in the file), in frames.</summary>
    public long PregapFrames { get; set; }

    public bool IsData => !Mode.Equals("AUDIO", StringComparison.OrdinalIgnoreCase) &&
                          !Mode.StartsWith("CDG", StringComparison.OrdinalIgnoreCase);

    public int FrameSize => Mode.ToUpperInvariant() switch
    {
        "MODE1/2048" => 2048,
        "MODE2/2336" or "CDI/2336" => 2336,
        _ => 2352,
    };

    /// <summary>Start of the track data (INDEX 01, or INDEX 00 when 01 is missing), in frames within its file.</summary>
    public long StartFrame => (Indexes.FirstOrDefault(i => i.Number == 1) ?? Indexes.FirstOrDefault())?.Frame ?? 0;
}

/// <summary>Parser for .cue sheets (the parts needed to locate data tracks).</summary>
public sealed class CueSheet
{
    public List<CueTrack> Tracks { get; } = [];
    public List<string> Warnings { get; } = [];

    public IEnumerable<string> FileNames => Tracks.Select(t => t.FileName).Distinct(StringComparer.OrdinalIgnoreCase);

    public static CueSheet Parse(string text)
    {
        var cue = new CueSheet();
        string? currentFile = null;
        CueTrack? track = null;
        int lineNo = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            lineNo++;
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            var tokens = Tokenize(line);
            switch (tokens[0].ToUpperInvariant())
            {
                case "FILE" when tokens.Count >= 2:
                    currentFile = tokens[1];
                    if (tokens.Count >= 3 && !tokens[2].Equals("BINARY", StringComparison.OrdinalIgnoreCase))
                        cue.Warnings.Add($"Line {lineNo}: file type {tokens[2]} is not BINARY; it is read as raw data.");
                    break;
                case "TRACK" when tokens.Count >= 3:
                    if (currentFile is null)
                    {
                        cue.Warnings.Add($"Line {lineNo}: TRACK before any FILE line.");
                        continue;
                    }
                    track = new CueTrack
                    {
                        Number = int.TryParse(tokens[1], out var n) ? n : cue.Tracks.Count + 1,
                        Mode = tokens[2],
                        FileName = currentFile,
                    };
                    cue.Tracks.Add(track);
                    break;
                case "PREGAP" when tokens.Count >= 2 && track is not null:
                    if (TryParseMsf(tokens[1], out var gap)) track.PregapFrames = gap;
                    break;
                case "INDEX" when tokens.Count >= 3 && track is not null:
                    if (int.TryParse(tokens[1], out var idx) && TryParseMsf(tokens[2], out var frame))
                        track.Indexes.Add(new CueIndex(idx, frame));
                    else
                        cue.Warnings.Add($"Line {lineNo}: cannot parse '{line}'.");
                    break;
            }
        }
        if (cue.Tracks.Count == 0) cue.Warnings.Add("The cue sheet defines no tracks.");
        return cue;
    }

    /// <summary>"mm:ss:ff" with 75 frames per second.</summary>
    public static bool TryParseMsf(string text, out long frame)
    {
        frame = 0;
        var parts = text.Split(':');
        if (parts.Length != 3) return false;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var m) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var s) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var f)) return false;
        frame = (m * 60L + s) * 75 + f;
        return true;
    }

    private static List<string> Tokenize(string line)
    {
        var tokens = new List<string>();
        int i = 0;
        while (i < line.Length)
        {
            if (char.IsWhiteSpace(line[i])) { i++; continue; }
            if (line[i] == '"')
            {
                int end = line.IndexOf('"', i + 1);
                if (end < 0) end = line.Length;
                tokens.Add(line[(i + 1)..end]);
                i = end + 1;
            }
            else
            {
                int end = i;
                while (end < line.Length && !char.IsWhiteSpace(line[end])) end++;
                tokens.Add(line[i..end]);
                i = end;
            }
        }
        return tokens;
    }
}
