namespace RetroImage.Core.Geometry;

/// <summary>Physical layout of a floppy: cylinders × heads × sectors per track.</summary>
public sealed record DiskGeometry(int Cylinders, int Heads, int SectorsPerTrack, int BytesPerSector = 512)
{
    public int TotalSectors => Cylinders * Heads * SectorsPerTrack;

    public long TotalBytes => (long)TotalSectors * BytesPerSector;

    public (int Cylinder, int Head, int Sector) LbaToChs(long lba)
    {
        int track = (int)(lba / SectorsPerTrack);
        return (track / Heads, track % Heads, (int)(lba % SectorsPerTrack) + 1);
    }

    public long ChsToLba(int cylinder, int head, int sector) =>
        ((long)cylinder * Heads + head) * SectorsPerTrack + (sector - 1);

    public override string ToString() =>
        $"{Cylinders} cyl × {Heads} head{(Heads == 1 ? "" : "s")} × {SectorsPerTrack} sec × {BytesPerSector} B";
}
