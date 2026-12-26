namespace RetroImage.Core.FileSystems.Fat12;

/// <summary>A file or directory as presented to callers (long name resolved).</summary>
public sealed class FatEntry
{
    /// <summary>Display name: the long name when present, else the 8.3 name.</summary>
    public required string Name { get; init; }
    public required string ShortName { get; init; }
    public string? LongName { get; init; }

    /// <summary>Full path using '/' separators, e.g. "/GAMES/DOOM.EXE".</summary>
    public required string Path { get; init; }
    public bool IsDirectory => Attributes.HasFlag(FatAttributes.Directory);
    public FatAttributes Attributes { get; init; }
    public long Size { get; init; }
    public DateTime? Modified { get; init; }
    public DateTime? Created { get; init; }
    public int FirstCluster { get; init; }

    // Location of the on-disk entries, used for in-place updates.
    internal DirectoryRegion Parent { get; init; } = null!;
    internal int SlotIndex { get; init; }
    internal int[] LfnSlots { get; init; } = [];
    internal DirectoryEntry Raw { get; init; } = null!;

    public override string ToString() => Path;
}
