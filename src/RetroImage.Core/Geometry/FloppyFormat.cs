namespace RetroImage.Core.Geometry;

/// <summary>A floppy format: geometry plus the FAT12 parameters DOS uses for it.</summary>
public sealed record FloppyFormat(
    string Id,
    string Name,
    DiskGeometry Geometry,
    byte MediaDescriptor,
    int SectorsPerCluster,
    int RootEntries,
    int SectorsPerFat,
    int ReservedSectors = 1,
    int NumberOfFats = 2)
{
    public long SizeBytes => Geometry.TotalBytes;

    public override string ToString() => Name;
}

public static class StandardFormats
{
    public static readonly FloppyFormat F160K = new("160K", "160 KB 5.25\" SS/DD", new(40, 1, 8), 0xFE, 1, 64, 1);
    public static readonly FloppyFormat F180K = new("180K", "180 KB 5.25\" SS/DD", new(40, 1, 9), 0xFC, 1, 64, 2);
    public static readonly FloppyFormat F320K = new("320K", "320 KB 5.25\" DS/DD", new(40, 2, 8), 0xFF, 2, 112, 1);
    public static readonly FloppyFormat F360K = new("360K", "360 KB 5.25\" DS/DD", new(40, 2, 9), 0xFD, 2, 112, 2);
    public static readonly FloppyFormat F720K = new("720K", "720 KB 3.5\" DS/DD", new(80, 2, 9), 0xF9, 2, 112, 3);
    public static readonly FloppyFormat F1200K = new("1200K", "1.2 MB 5.25\" DS/HD", new(80, 2, 15), 0xF9, 1, 224, 7);
    public static readonly FloppyFormat F1440K = new("1440K", "1.44 MB 3.5\" DS/HD", new(80, 2, 18), 0xF0, 1, 224, 9);
    public static readonly FloppyFormat F1680K = new("1680K", "1.68 MB 3.5\" DMF", new(80, 2, 21), 0xF0, 4, 16, 3);
    public static readonly FloppyFormat F2880K = new("2880K", "2.88 MB 3.5\" DS/ED", new(80, 2, 36), 0xF0, 2, 240, 9);

    /// <summary>All standard formats, smallest first.</summary>
    public static IReadOnlyList<FloppyFormat> All { get; } =
        [F160K, F180K, F320K, F360K, F720K, F1200K, F1440K, F1680K, F2880K];

    public static FloppyFormat? FromSize(long bytes) => All.FirstOrDefault(f => f.SizeBytes == bytes);

    public static FloppyFormat? FromId(string id) =>
        All.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Builds FAT12 parameters for a non-standard geometry, the way FORMAT would:
    /// smallest cluster size that keeps the cluster count within FAT12 limits.
    /// </summary>
    public static FloppyFormat Custom(DiskGeometry geometry, int rootEntries = 224, byte media = 0xF0)
    {
        if (geometry.BytesPerSector is not (128 or 256 or 512 or 1024 or 2048 or 4096))
            throw new ArgumentException("Bytes per sector must be a power of two between 128 and 4096.");
        if (rootEntries <= 0 || rootEntries % (geometry.BytesPerSector / 32) != 0)
            throw new ArgumentException("Root entries must fill whole sectors.");

        int total = geometry.TotalSectors;
        int rootSectors = rootEntries * 32 / geometry.BytesPerSector;
        for (int spc = 1; spc <= 128; spc *= 2)
        {
            int spf = 1;
            for (int iter = 0; iter < 16; iter++)
            {
                int clusters = (total - 1 - rootSectors - 2 * spf) / spc;
                int needed = ((clusters + 2) * 3 / 2 + geometry.BytesPerSector - 1) / geometry.BytesPerSector;
                if (needed <= spf) break;
                spf = needed;
            }
            int finalClusters = (total - 1 - rootSectors - 2 * spf) / spc;
            if (finalClusters < 1)
                throw new ArgumentException("Geometry too small for a FAT12 file system.");
            if (finalClusters < 4085)
                return new FloppyFormat("custom", $"Custom {geometry.TotalBytes / 1024} KB", geometry, media, spc, rootEntries, spf);
        }
        throw new ArgumentException("Geometry too large for FAT12.");
    }
}
