namespace RetroImage.Core.FileSystems.Fat12;

public enum SectorRegion
{
    BootSector,
    Reserved,
    Fat,
    RootDirectory,
    Data,
    BeyondVolume,
}

/// <summary>Maps sectors and clusters to what they belong to (for the hex viewer).</summary>
public sealed class DiskMap
{
    private readonly Fat12FileSystem _fs;
    private readonly Dictionary<int, string> _owners;

    public DiskMap(Fat12FileSystem fs)
    {
        _fs = fs;
        _owners = BuildOwnerMap(fs);
    }

    public IReadOnlyDictionary<int, string> ClusterOwners => _owners;

    public static Dictionary<int, string> BuildOwnerMap(Fat12FileSystem fs)
    {
        var owners = new Dictionary<int, string>();
        try
        {
            foreach (var e in fs.EnumerateAll())
                foreach (int c in fs.Fat.GetChain(e.FirstCluster))
                    owners.TryAdd(c, e.Path + (e.IsDirectory ? "/" : ""));
        }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException)
        {
            // A damaged directory tree still yields a partial map.
        }
        return owners;
    }

    public SectorRegion RegionOf(long lba)
    {
        var b = _fs.Bpb;
        if (lba == 0) return SectorRegion.BootSector;
        if (lba < b.FirstFatSector) return SectorRegion.Reserved;
        if (lba < b.FirstRootDirSector) return SectorRegion.Fat;
        if (lba < b.FirstDataSector) return SectorRegion.RootDirectory;
        if (lba < b.TotalSectors) return SectorRegion.Data;
        return SectorRegion.BeyondVolume;
    }

    public string Describe(long lba)
    {
        var b = _fs.Bpb;
        switch (RegionOf(lba))
        {
            case SectorRegion.BootSector: return "Boot sector";
            case SectorRegion.Reserved: return "Reserved sector";
            case SectorRegion.Fat:
                long rel = lba - b.FirstFatSector;
                return $"FAT #{rel / b.SectorsPerFat + 1}, sector {rel % b.SectorsPerFat + 1} of {b.SectorsPerFat}";
            case SectorRegion.RootDirectory:
                return $"Root directory, sector {lba - b.FirstRootDirSector + 1} of {b.RootDirSectors}";
            case SectorRegion.Data:
                int cluster = _fs.LbaToCluster(lba)!.Value;
                if (cluster > _fs.Fat.MaxCluster) return "Unused sectors at end of volume";
                string state = _owners.TryGetValue(cluster, out var owner) ? owner
                    : _fs.Fat.Get(cluster) switch
                    {
                        Fat12Table.Free => "free",
                        Fat12Table.Bad => "marked bad",
                        _ => "allocated, not used by any file (lost)",
                    };
                return $"Cluster {cluster} — {state}";
            default:
                return "Beyond the end of the volume";
        }
    }
}
