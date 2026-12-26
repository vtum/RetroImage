using RetroImage.Core.Images;

namespace RetroImage.Core.FileSystems.Fat12;

/// <summary>
/// Access to the 12-bit packed File Allocation Table. Reads come from the first
/// FAT copy; writes go to every copy so they stay in sync.
/// </summary>
public sealed class Fat12Table
{
    public const int Free = 0x000;
    public const int Bad = 0xFF7;
    public const int EndOfChainMin = 0xFF8;
    public const int EndOfChain = 0xFFF;
    public const int FirstDataCluster = 2;

    private readonly DiskImage _image;
    private readonly BootSector _bpb;

    public Fat12Table(DiskImage image, BootSector bpb)
    {
        _image = image;
        _bpb = bpb;
    }

    /// <summary>Number of data clusters (valid cluster numbers are 2 .. ClusterCount+1).</summary>
    public int ClusterCount => _bpb.ClusterCount;

    public int MaxCluster => ClusterCount + 1;

    public bool IsValidCluster(int cluster) => cluster >= FirstDataCluster && cluster <= MaxCluster;

    public static bool IsEndOfChain(int value) => value >= EndOfChainMin;

    public int Get(int cluster) => Get(cluster, 0);

    /// <summary>Reads entry <paramref name="cluster"/> from FAT copy <paramref name="fatIndex"/>.</summary>
    public int Get(int cluster, int fatIndex)
    {
        long offset = FatOffset(fatIndex) + cluster * 3 / 2;
        var b = _image.Bytes(offset, 2);
        return (cluster & 1) == 0
            ? b[0] | ((b[1] & 0x0F) << 8)
            : (b[0] >> 4) | (b[1] << 4);
    }

    public void Set(int cluster, int value)
    {
        for (int i = 0; i < _bpb.NumberOfFats; i++) Set(cluster, value, i);
    }

    public void Set(int cluster, int value, int fatIndex)
    {
        value &= 0xFFF;
        long offset = FatOffset(fatIndex) + cluster * 3 / 2;
        var b = _image.Bytes(offset, 2);
        if ((cluster & 1) == 0)
        {
            b[0] = (byte)value;
            b[1] = (byte)((b[1] & 0xF0) | (value >> 8));
        }
        else
        {
            b[0] = (byte)((b[0] & 0x0F) | ((value & 0x0F) << 4));
            b[1] = (byte)(value >> 4);
        }
        _image.IsDirty = true;
    }

    public long FatOffset(int fatIndex) => (long)(_bpb.FirstFatSector + fatIndex * _bpb.SectorsPerFat) * _bpb.BytesPerSector;

    public int FatSizeBytes => _bpb.SectorsPerFat * _bpb.BytesPerSector;

    /// <summary>Follows a cluster chain. Stops at end-of-chain, invalid links or loops.</summary>
    public List<int> GetChain(int firstCluster)
    {
        var chain = new List<int>();
        var seen = new HashSet<int>();
        int c = firstCluster;
        while (IsValidCluster(c) && seen.Add(c))
        {
            chain.Add(c);
            c = Get(c);
        }
        return chain;
    }

    public int CountFree()
    {
        int free = 0;
        for (int c = FirstDataCluster; c <= MaxCluster; c++)
            if (Get(c) == Free) free++;
        return free;
    }

    /// <summary>Allocates and links <paramref name="count"/> free clusters. Returns them in chain order.</summary>
    public List<int> Allocate(int count)
    {
        var result = new List<int>(count);
        if (count == 0) return result;
        for (int c = FirstDataCluster; c <= MaxCluster && result.Count < count; c++)
            if (Get(c) == Free) result.Add(c);
        if (result.Count < count)
            throw new DiskFullException($"Not enough free space: need {count} cluster(s), {result.Count} available.");
        for (int i = 0; i < result.Count; i++)
            Set(result[i], i + 1 < result.Count ? result[i + 1] : EndOfChain);
        return result;
    }

    /// <summary>Extends a chain whose last cluster is <paramref name="lastCluster"/> by one cluster.</summary>
    public int Extend(int lastCluster)
    {
        int next = Allocate(1)[0];
        Set(lastCluster, next);
        return next;
    }

    public void FreeChain(int firstCluster)
    {
        foreach (var c in GetChain(firstCluster)) Set(c, Free);
    }

    /// <summary>Writes the two reserved entries (media descriptor and end-of-chain marker).</summary>
    public void WriteReservedEntries(byte media)
    {
        Set(0, 0xF00 | media);
        Set(1, EndOfChain);
    }
}

public sealed class DiskFullException(string message) : IOException(message);
