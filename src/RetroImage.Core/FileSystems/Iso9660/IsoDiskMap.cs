namespace RetroImage.Core.FileSystems.Iso9660;

/// <summary>Maps CD sectors to what they hold (descriptors, path tables, directories, files, boot data).</summary>
public sealed class IsoDiskMap
{
    private readonly List<(long Start, long End, string Label)> _ranges = [];
    private readonly HashSet<long> _fileStarts = [];

    public IsoDiskMap(IsoVolume volume)
    {
        Add(0, 16, "System area (unused by ISO 9660)");
        foreach (var vd in volume.Descriptors)
            Add(vd.Sector, vd.Sector + 1, vd.Type == VolumeDescriptorType.Primary ? "Primary volume descriptor" : vd.IsJoliet ? "Joliet volume descriptor" : "Supplementary volume descriptor");
        foreach (var br in volume.BootRecordSectors) Add(br, br + 1, "El Torito boot record");
        long last = volume.Descriptors.Select(d => d.Sector).Concat(volume.BootRecordSectors).DefaultIfEmpty(16).Max();
        if (volume.HasTerminator) Add(last + 1, last + 2, "Volume descriptor set terminator");

        foreach (var vd in volume.Descriptors)
        {
            string which = vd.IsJoliet ? "Joliet" : "ISO 9660";
            long len = (vd.PathTableSize + 2047) / 2048;
            Add(vd.PathTableL, vd.PathTableL + len, $"{which} path table (little-endian)");
            Add(vd.PathTableM, vd.PathTableM + len, $"{which} path table (big-endian)");
            AddTree(volume, vd.RootRecord, vd.IsJoliet, which);
        }

        if (volume.Boot is { } boot)
        {
            Add(boot.CatalogSector, boot.CatalogSector + 1, "El Torito boot catalog");
            int n = 0;
            foreach (var e in boot.Entries)
            {
                n++;
                long size = e.ImageSize(volume.Source);
                Add(e.LoadRba, e.LoadRba + Math.Max(1, (size + 2047) / 2048), $"Boot image {n} ({e.MediaText})");
            }
        }
        _ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
    }

    private void Add(long start, long end, string label)
    {
        if (end > start) _ranges.Add((start, end, label));
    }

    private void AddTree(IsoVolume volume, IsoDirectoryRecord root, bool joliet, string which)
    {
        var queue = new Queue<(IsoDirectoryRecord, string)>();
        var seen = new HashSet<long>();
        queue.Enqueue((root, "/"));
        while (queue.Count > 0 && seen.Count < 50_000)
        {
            var (dir, path) = queue.Dequeue();
            if (!seen.Add(dir.Extent)) continue;
            Add(dir.Extent, dir.Extent + Math.Max(1, (dir.DataLength + 2047) / 2048), $"{which} directory {path}");
            List<(IsoDirectoryRecord Record, long Sector, int Offset)> records;
            try
            {
                records = volume.ReadRecords(dir.Extent, dir.DataLength, joliet);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            foreach (var (r, _, _) in records)
            {
                if (r.IsSelf || r.IsParent) continue;
                string child = path.TrimEnd('/') + "/" + (joliet ? r.Identifier : IsoVolume.StripVersion(r.Identifier));
                if (r.IsDirectory) queue.Enqueue((r, child));
                // File data is shared by both trees; label it once, with the first name seen.
                else if (r.DataLength > 0 && _fileStarts.Add(r.Extent))
                    Add(r.Extent, r.Extent + (r.DataLength + 2047) / 2048, $"File {child}");
            }
        }
    }

    public string Describe(long lba)
    {
        // Ranges are few enough (one per file/directory) for a binary search on the start.
        int lo = 0, hi = _ranges.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_ranges[mid].Start <= lba) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        for (int i = found; i >= 0 && i > found - 64; i--)
            if (_ranges[i].Start <= lba && lba < _ranges[i].End)
                return _ranges[i].Label + (_ranges[i].End - _ranges[i].Start > 1 ? $" (sector {lba - _ranges[i].Start + 1} of {_ranges[i].End - _ranges[i].Start})" : "");
        return "Unused / padding";
    }

    /// <summary>Starting sectors of the main structures, for quick navigation.</summary>
    public static IReadOnlyList<(string Label, long Lba)> Bookmarks(IsoVolume volume)
    {
        var list = new List<(string, long)> { ("Descriptors", 16), ("Path table", volume.Primary.PathTableL), ("Root dir", volume.Primary.RootRecord.Extent) };
        if (volume.Joliet is { } j) list.Add(("Joliet root", j.RootRecord.Extent));
        if (volume.Boot is { } b)
        {
            list.Add(("Boot catalog", b.CatalogSector));
            if (b.Entries.Count > 0) list.Add(("Boot image", b.Entries[0].LoadRba));
        }
        return list;
    }
}
