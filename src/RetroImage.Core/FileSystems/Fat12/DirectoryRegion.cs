namespace RetroImage.Core.FileSystems.Fat12;

/// <summary>
/// The storage behind a directory: the fixed root directory area, or a cluster
/// chain for subdirectories. Exposes the directory as an array of 32-byte slots.
/// </summary>
internal sealed class DirectoryRegion
{
    private readonly Fat12FileSystem _fs;

    private DirectoryRegion(Fat12FileSystem fs, int firstCluster)
    {
        _fs = fs;
        FirstCluster = firstCluster;
    }

    public static DirectoryRegion Root(Fat12FileSystem fs) => new(fs, 0);

    public static DirectoryRegion ForCluster(Fat12FileSystem fs, int firstCluster) => new(fs, firstCluster);

    /// <summary>0 for the root directory.</summary>
    public int FirstCluster { get; }

    public bool IsRoot => FirstCluster == 0;

    /// <summary>Absolute byte offsets of each 32-byte slot.</summary>
    public List<long> SlotOffsets()
    {
        var bpb = _fs.Bpb;
        var offsets = new List<long>();
        if (IsRoot)
        {
            long start = (long)bpb.FirstRootDirSector * bpb.BytesPerSector;
            for (int i = 0; i < bpb.RootEntries; i++) offsets.Add(start + i * DirectoryEntry.Size);
        }
        else
        {
            int perCluster = bpb.ClusterSize / DirectoryEntry.Size;
            foreach (int c in _fs.Fat.GetChain(FirstCluster))
            {
                long start = _fs.ClusterOffset(c);
                for (int i = 0; i < perCluster; i++) offsets.Add(start + i * DirectoryEntry.Size);
            }
        }
        return offsets;
    }

    /// <summary>Adds one zeroed cluster to a subdirectory. Returns false for the root.</summary>
    public bool TryGrow()
    {
        if (IsRoot) return false;
        var chain = _fs.Fat.GetChain(FirstCluster);
        int next = _fs.Fat.Extend(chain[^1]);
        _fs.Image.Bytes(_fs.ClusterOffset(next), _fs.Bpb.ClusterSize).Clear();
        return true;
    }
}
