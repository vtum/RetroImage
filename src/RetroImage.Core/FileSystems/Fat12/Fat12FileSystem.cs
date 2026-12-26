using RetroImage.Core.Geometry;
using RetroImage.Core.Images;

namespace RetroImage.Core.FileSystems.Fat12;

/// <summary>
/// Read/write FAT12 file system on top of an in-memory <see cref="DiskImage"/>.
/// Every operation modifies the image bytes directly; saving the image persists it.
/// </summary>
public sealed class Fat12FileSystem
{
    private Fat12FileSystem(DiskImage image, BootSector bpb, bool bpbInferred)
    {
        Image = image;
        Bpb = bpb;
        BpbInferred = bpbInferred;
        Fat = new Fat12Table(image, bpb);
    }

    public DiskImage Image { get; }
    public BootSector Bpb { get; }
    public Fat12Table Fat { get; }

    /// <summary>True when the boot sector had no usable BPB and the layout was inferred (DOS 1.x disks).</summary>
    public bool BpbInferred { get; }

    /// <summary>When true (default), names that are not plain upper-case 8.3 get VFAT long name entries.</summary>
    public bool UseLongNames { get; set; } = true;

    public int ClusterSize => Bpb.ClusterSize;
    public long TotalBytes => (long)Fat.ClusterCount * ClusterSize;
    public long FreeBytes => (long)Fat.CountFree() * ClusterSize;

    // ---------------------------------------------------------------- mounting

    public static Fat12FileSystem Mount(DiskImage image)
    {
        if (TryMount(image, out var fs, out var errors)) return fs!;
        throw new InvalidFileSystemException(errors);
    }

    public static bool TryMount(DiskImage image, out Fat12FileSystem? fs, out List<string> errors)
    {
        fs = null;
        errors = [];
        if (image.Length < BootSector.Size)
        {
            errors.Add("Image is smaller than one sector.");
            return false;
        }
        var bpb = BootSector.Parse(image.Bytes(0, BootSector.Size));
        errors = bpb.Validate(image.Length);
        if (errors.Count == 0)
        {
            fs = new Fat12FileSystem(image, bpb, false);
            return true;
        }

        var inferred = InferBpb(image);
        if (inferred is not null)
        {
            fs = new Fat12FileSystem(image, inferred, true);
            return true;
        }
        return false;
    }

    /// <summary>
    /// DOS 1.x disks have no BPB; the format is identified by the media byte in
    /// FAT[0] combined with the image size.
    /// </summary>
    public static BootSector? InferBpb(DiskImage image)
    {
        var format = StandardFormats.FromSize(image.Length);
        if (format is null || image.Length < 2 * 512) return null;
        var fat = image.Bytes(512, 3);
        if (fat[0] != format.MediaDescriptor || fat[1] != 0xFF || fat[2] != 0xFF) return null;
        var bpb = BootSector.ForFormat(format, volumeId: 0);
        bpb.ExtendedBootSignature = 0;
        bpb.VolumeLabel = "";
        bpb.FileSystemType = "";
        return bpb;
    }

    // ---------------------------------------------------------------- layout helpers

    public long ClusterOffset(int cluster) =>
        ((long)Bpb.FirstDataSector + (long)(cluster - Fat12Table.FirstDataCluster) * Bpb.SectorsPerCluster) * Bpb.BytesPerSector;

    public long ClusterToLba(int cluster) =>
        Bpb.FirstDataSector + (long)(cluster - Fat12Table.FirstDataCluster) * Bpb.SectorsPerCluster;

    /// <summary>Returns the data cluster holding sector <paramref name="lba"/>, or null for metadata sectors.</summary>
    public int? LbaToCluster(long lba) =>
        lba < Bpb.FirstDataSector ? null : (int)((lba - Bpb.FirstDataSector) / Bpb.SectorsPerCluster) + Fat12Table.FirstDataCluster;

    // ---------------------------------------------------------------- directory reading

    internal DirectoryRegion RootRegion => DirectoryRegion.Root(this);

    internal DirectoryEntry ReadSlot(long offset) => DirectoryEntry.Parse(Image.Bytes(offset, DirectoryEntry.Size));

    internal void WriteSlot(long offset, DirectoryEntry entry)
    {
        entry.WriteTo(Image.Bytes(offset, DirectoryEntry.Size));
        Image.IsDirty = true;
    }

    /// <summary>Lists a directory (no "." / ".." / volume label entries).</summary>
    public IReadOnlyList<FatEntry> List(string path = "/")
    {
        var dir = ResolveDirectory(path);
        return ReadEntries(dir, NormalizePath(path), includeSpecial: false);
    }

    /// <summary>Recursively lists every file and directory below <paramref name="path"/>.</summary>
    public IEnumerable<FatEntry> EnumerateAll(string path = "/")
    {
        var visited = new HashSet<int>();
        var stack = new Stack<string>();
        stack.Push(NormalizePath(path));
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            foreach (var e in List(current))
            {
                yield return e;
                if (e.IsDirectory && e.FirstCluster != 0 && visited.Add(e.FirstCluster)) stack.Push(e.Path);
            }
        }
    }

    internal List<FatEntry> ReadEntries(DirectoryRegion dir, string dirPath, bool includeSpecial)
    {
        var result = new List<FatEntry>();
        var lfnParts = new SortedDictionary<int, string>();
        var lfnSlots = new List<int>();
        int expectedCount = 0;
        byte lfnChecksum = 0;

        var offsets = dir.SlotOffsets();
        for (int i = 0; i < offsets.Count; i++)
        {
            var span = Image.Bytes(offsets[i], DirectoryEntry.Size);
            if (span[0] == DirectoryEntry.EndMarker) break;
            if (span[0] == DirectoryEntry.DeletedMarker)
            {
                lfnParts.Clear(); lfnSlots.Clear();
                continue;
            }
            var entry = DirectoryEntry.Parse(span);
            if (entry.IsLongName)
            {
                if (LongFileName.IsLast(span))
                {
                    lfnParts.Clear(); lfnSlots.Clear();
                    expectedCount = LongFileName.Ordinal(span);
                    lfnChecksum = LongFileName.ChecksumOf(span);
                }
                lfnParts[LongFileName.Ordinal(span)] = LongFileName.Chars(span);
                lfnSlots.Add(i);
                continue;
            }

            string? longName = null;
            if (lfnParts.Count > 0 && lfnParts.Count == expectedCount &&
                lfnParts.Keys.SequenceEqual(Enumerable.Range(1, expectedCount)) &&
                lfnChecksum == DirectoryEntry.Checksum(entry.RawName))
            {
                longName = string.Concat(lfnParts.Values);
            }
            int[] slots = longName is null ? [] : lfnSlots.ToArray();
            lfnParts.Clear(); lfnSlots.Clear();

            if (entry.IsVolumeLabel || (!includeSpecial && entry.IsDotEntry)) continue;

            string shortName = entry.ShortName;
            string name = longName ?? ApplyNtCase(shortName, entry.NtCaseFlags);
            result.Add(new FatEntry
            {
                Name = name,
                ShortName = shortName,
                LongName = longName,
                Path = dirPath.TrimEnd('/') + "/" + name,
                Attributes = entry.Attributes,
                Size = entry.FileSize,
                Modified = entry.Modified,
                Created = entry.Created,
                FirstCluster = entry.FirstCluster,
                Parent = dir,
                SlotIndex = i,
                LfnSlots = slots,
                Raw = entry,
            });
        }
        return result;
    }

    /// <summary>Windows NT stores all-lowercase base/extension as flags instead of LFN entries.</summary>
    private static string ApplyNtCase(string shortName, byte flags)
    {
        if ((flags & 0x18) == 0 || shortName is "." or "..") return shortName;
        int dot = shortName.IndexOf('.');
        string b = dot < 0 ? shortName : shortName[..dot];
        string e = dot < 0 ? "" : shortName[(dot + 1)..];
        if ((flags & 0x08) != 0) b = b.ToLowerInvariant();
        if ((flags & 0x10) != 0) e = e.ToLowerInvariant();
        return e.Length > 0 ? $"{b}.{e}" : b;
    }

    // ---------------------------------------------------------------- path resolution

    public static string NormalizePath(string path)
    {
        var parts = SplitPath(path);
        return "/" + string.Join('/', parts);
    }

    private static string[] SplitPath(string path) =>
        path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);

    public FatEntry? Find(string path)
    {
        var parts = SplitPath(path);
        if (parts.Length == 0) return null;
        var dir = RootRegion;
        string current = "";
        FatEntry? found = null;
        for (int i = 0; i < parts.Length; i++)
        {
            found = ReadEntries(dir, current.Length == 0 ? "/" : current, false)
                .FirstOrDefault(e => NameMatches(e, parts[i]));
            if (found is null) return null;
            current = found.Path;
            if (i < parts.Length - 1)
            {
                if (!found.IsDirectory) return null;
                dir = found.FirstCluster == 0 ? RootRegion : DirectoryRegion.ForCluster(this, found.FirstCluster);
            }
        }
        return found;
    }

    private FatEntry FindIn(string directory, string shortName) =>
        Find(directory.TrimEnd('/') + "/" + shortName) ?? throw new IOException($"Entry {shortName} vanished after writing.");

    public bool Exists(string path) => SplitPath(path).Length == 0 || Find(path) is not null;

    private static bool NameMatches(FatEntry e, string name) =>
        string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(e.ShortName, name, StringComparison.OrdinalIgnoreCase);

    internal DirectoryRegion ResolveDirectory(string path)
    {
        if (SplitPath(path).Length == 0) return RootRegion;
        var entry = Find(path) ?? throw new FileNotFoundException($"Directory not found: {path}");
        if (!entry.IsDirectory) throw new IOException($"Not a directory: {path}");
        return entry.FirstCluster == 0 ? RootRegion : DirectoryRegion.ForCluster(this, entry.FirstCluster);
    }

    private static (string Parent, string Name) SplitParent(string path)
    {
        var parts = SplitPath(path);
        if (parts.Length == 0) throw new ArgumentException("Path refers to the root directory.");
        return ("/" + string.Join('/', parts[..^1]), parts[^1]);
    }

    // ---------------------------------------------------------------- file data

    public byte[] ReadFile(string path)
    {
        var entry = Find(path) ?? throw new FileNotFoundException($"File not found: {path}");
        if (entry.IsDirectory) throw new IOException($"{path} is a directory.");
        return ReadChain(entry.FirstCluster, entry.Size);
    }

    internal byte[] ReadChain(int firstCluster, long size)
    {
        var chain = Fat.GetChain(firstCluster);
        long available = Math.Min(size, (long)chain.Count * ClusterSize);
        var data = new byte[available];
        long pos = 0;
        foreach (int c in chain)
        {
            if (pos >= available) break;
            int n = (int)Math.Min(ClusterSize, available - pos);
            Image.Bytes(ClusterOffset(c), n).CopyTo(data.AsSpan((int)pos));
            pos += n;
        }
        return data;
    }

    /// <summary>Writes data into freshly allocated clusters. Returns the first cluster (0 for empty data).</summary>
    internal int WriteNewChain(ReadOnlySpan<byte> data)
    {
        int needed = (int)((data.Length + ClusterSize - 1) / ClusterSize);
        var chain = Fat.Allocate(needed);
        for (int i = 0; i < chain.Count; i++)
        {
            var dest = Image.Bytes(ClusterOffset(chain[i]), ClusterSize);
            dest.Clear();
            int start = i * ClusterSize;
            data.Slice(start, Math.Min(ClusterSize, data.Length - start)).CopyTo(dest);
        }
        Image.IsDirty = true;
        return chain.Count == 0 ? 0 : chain[0];
    }

    public int ClustersNeeded(long bytes) => (int)((bytes + ClusterSize - 1) / ClusterSize);

    /// <summary>Creates or overwrites a file. Missing parent directories are not created.</summary>
    public FatEntry WriteFile(string path, ReadOnlySpan<byte> data, DateTime? modified = null,
        FatAttributes attributes = FatAttributes.Archive)
    {
        var (parentPath, name) = SplitParent(path);
        var parent = ResolveDirectory(parentPath);
        var existing = ReadEntries(parent, parentPath, false).FirstOrDefault(e => NameMatches(e, name));
        DateTime stamp = modified ?? DateTime.Now;

        if (existing is not null)
        {
            if (existing.IsDirectory) throw new IOException($"A directory named {name} already exists.");
            int reusable = Fat.GetChain(existing.FirstCluster).Count;
            if (ClustersNeeded(data.Length) > Fat.CountFree() + reusable)
                throw new DiskFullException($"Not enough free space for {name} ({data.Length:N0} bytes).");
            Fat.FreeChain(existing.FirstCluster);
            var raw = existing.Raw;
            raw.FirstCluster = (ushort)WriteNewChain(data);
            raw.FileSize = (uint)data.Length;
            raw.Modified = stamp;
            raw.Attributes = attributes & ~(FatAttributes.Directory | FatAttributes.VolumeLabel);
            WriteSlot(parent.SlotOffsets()[existing.SlotIndex], raw);
            return Find(path)!;
        }

        if (ClustersNeeded(data.Length) > Fat.CountFree())
            throw new DiskFullException($"Not enough free space for {name} ({data.Length:N0} bytes).");

        int first = WriteNewChain(data);
        var entry = new DirectoryEntry
        {
            Attributes = attributes & ~(FatAttributes.Directory | FatAttributes.VolumeLabel),
            FirstCluster = (ushort)first,
            FileSize = (uint)data.Length,
            Modified = stamp,
            Created = stamp,
        };
        entry.AccessDate = entry.WriteDate;
        string stored;
        try
        {
            stored = AddEntry(parent, name, entry);
        }
        catch
        {
            Fat.FreeChain(first);
            throw;
        }
        return FindIn(parentPath, stored);
    }

    public FatEntry CreateDirectory(string path, DateTime? created = null)
    {
        var (parentPath, name) = SplitParent(path);
        var parent = ResolveDirectory(parentPath);
        if (ReadEntries(parent, parentPath, false).Any(e => NameMatches(e, name)))
            throw new IOException($"An entry named {name} already exists in {parentPath}.");

        DateTime stamp = created ?? DateTime.Now;
        int cluster = Fat.Allocate(1)[0];
        Image.Bytes(ClusterOffset(cluster), ClusterSize).Clear();

        var dot = new DirectoryEntry { RawName = DirectoryEntry.EncodeShortName("."), Attributes = FatAttributes.Directory, FirstCluster = (ushort)cluster, Modified = stamp, Created = stamp };
        var dotdot = new DirectoryEntry { RawName = DirectoryEntry.EncodeShortName(".."), Attributes = FatAttributes.Directory, FirstCluster = (ushort)parent.FirstCluster, Modified = stamp, Created = stamp };
        WriteSlot(ClusterOffset(cluster), dot);
        WriteSlot(ClusterOffset(cluster) + DirectoryEntry.Size, dotdot);

        var entry = new DirectoryEntry { Attributes = FatAttributes.Directory, FirstCluster = (ushort)cluster, Modified = stamp, Created = stamp };
        entry.AccessDate = entry.WriteDate;
        string stored;
        try
        {
            stored = AddEntry(parent, name, entry);
        }
        catch
        {
            Fat.FreeChain(cluster);
            throw;
        }
        return FindIn(parentPath, stored);
    }

    /// <summary>Creates every missing directory along <paramref name="path"/>.</summary>
    public void CreateDirectories(string path)
    {
        string current = "";
        foreach (var part in SplitPath(path))
        {
            current += "/" + part;
            var e = Find(current);
            if (e is null) CreateDirectory(current);
            else if (!e.IsDirectory) throw new IOException($"{current} exists and is not a directory.");
        }
    }

    /// <summary>Adds the short entry (plus LFN entries when needed) to a directory.</summary>
    private string AddEntry(DirectoryRegion dir, string longName, DirectoryEntry entry)
    {
        if (!ShortNameGenerator.IsValidLongName(longName))
            throw new ArgumentException($"'{longName}' is not a valid file name.");

        var siblings = ReadEntries(dir, "/", includeSpecial: true);
        var shortNames = new HashSet<string>(siblings.Select(s => s.ShortName), StringComparer.OrdinalIgnoreCase);

        string shortName;
        bool needLfn;
        if (UseLongNames)
        {
            shortName = ShortNameGenerator.Generate(longName, shortNames);
            needLfn = !string.Equals(shortName, longName, StringComparison.Ordinal);
        }
        else
        {
            shortName = ShortNameGenerator.Generate(longName, shortNames);
            needLfn = false;
        }
        entry.RawName = DirectoryEntry.EncodeShortName(shortName);

        var lfn = needLfn ? LongFileName.Encode(longName, DirectoryEntry.Checksum(entry.RawName)) : [];
        int slotsNeeded = lfn.Count + 1;
        int start = FindFreeSlots(dir, slotsNeeded);
        var offsets = dir.SlotOffsets();

        for (int i = 0; i < lfn.Count; i++)
            lfn[i].CopyTo(Image.Bytes(offsets[start + i], DirectoryEntry.Size));
        WriteSlot(offsets[start + lfn.Count], entry);
        Image.IsDirty = true;
        return shortName;
    }

    /// <summary>Finds <paramref name="count"/> consecutive free slots, growing subdirectories if needed.</summary>
    private int FindFreeSlots(DirectoryRegion dir, int count)
    {
        while (true)
        {
            var offsets = dir.SlotOffsets();
            int run = 0;
            bool pastEnd = false;
            for (int i = 0; i < offsets.Count; i++)
            {
                byte first = Image.Bytes(offsets[i], 1)[0];
                if (first == DirectoryEntry.EndMarker) pastEnd = true;
                bool free = pastEnd || first == DirectoryEntry.DeletedMarker;
                run = free ? run + 1 : 0;
                if (run == count)
                {
                    int start = i - count + 1;
                    // Keep the end-of-directory marker intact after entries written past it.
                    if (pastEnd && i + 1 < offsets.Count) Image.Bytes(offsets[i + 1], 1)[0] = DirectoryEntry.EndMarker;
                    return start;
                }
            }
            if (!dir.TryGrow())
                throw new DirectoryFullException("The root directory is full.");
        }
    }

    // ---------------------------------------------------------------- modification

    public void Delete(string path, bool recursive = false)
    {
        var entry = Find(path) ?? throw new FileNotFoundException($"Not found: {path}");
        if (entry.IsDirectory)
        {
            var children = List(entry.Path);
            if (children.Count > 0 && !recursive) throw new IOException($"Directory {path} is not empty.");
            foreach (var child in children) Delete(child.Path, true);
        }
        Fat.FreeChain(entry.FirstCluster);
        RemoveEntrySlots(entry);
    }

    private void RemoveEntrySlots(FatEntry entry)
    {
        var offsets = entry.Parent.SlotOffsets();
        foreach (int slot in entry.LfnSlots.Append(entry.SlotIndex))
            Image.Bytes(offsets[slot], 1)[0] = DirectoryEntry.DeletedMarker;
        Image.IsDirty = true;
    }

    public FatEntry Rename(string path, string newName)
    {
        var entry = Find(path) ?? throw new FileNotFoundException($"Not found: {path}");
        var (parentPath, _) = SplitParent(path);
        if (string.Equals(entry.Name, newName, StringComparison.Ordinal)) return entry;
        var conflict = ReadEntries(entry.Parent, parentPath, false)
            .FirstOrDefault(e => NameMatches(e, newName) && e.SlotIndex != entry.SlotIndex);
        if (conflict is not null) throw new IOException($"An entry named {newName} already exists.");

        var offsets = entry.Parent.SlotOffsets();
        var backup = entry.LfnSlots.Append(entry.SlotIndex)
            .Select(s => (Offset: offsets[s], Bytes: Image.Bytes(offsets[s], DirectoryEntry.Size).ToArray()))
            .ToList();

        RemoveEntrySlots(entry);
        var raw = DirectoryEntry.Parse(backup[^1].Bytes);
        raw.NtCaseFlags = 0;
        string stored;
        try
        {
            stored = AddEntry(entry.Parent, newName, raw);
        }
        catch
        {
            // Restore the original slots on failure (they were only marked deleted).
            foreach (var (offset, bytes) in backup) bytes.CopyTo(Image.Bytes(offset, DirectoryEntry.Size));
            throw;
        }
        return FindIn(parentPath, stored);
    }

    /// <summary>Moves a file or directory to another directory (keeps its clusters).</summary>
    public FatEntry Move(string path, string destinationDirectory)
    {
        var entry = Find(path) ?? throw new FileNotFoundException($"Not found: {path}");
        var target = ResolveDirectory(destinationDirectory);
        string targetPath = NormalizePath(destinationDirectory);
        if (entry.IsDirectory && (targetPath + "/").StartsWith(entry.Path + "/", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Cannot move a directory into itself.");
        if (ReadEntries(target, targetPath, false).Any(e => NameMatches(e, entry.Name)))
            throw new IOException($"An entry named {entry.Name} already exists in {targetPath}.");

        var raw = entry.Raw;
        string stored = AddEntry(target, entry.Name, raw);
        RemoveEntrySlots(entry);
        if (entry.IsDirectory)
        {
            // Update the ".." entry of the moved directory.
            long dotdotOffset = ClusterOffset(entry.FirstCluster) + DirectoryEntry.Size;
            var dotdot = ReadSlot(dotdotOffset);
            if (dotdot.ShortName == "..")
            {
                dotdot.FirstCluster = (ushort)target.FirstCluster;
                WriteSlot(dotdotOffset, dotdot);
            }
        }
        return FindIn(targetPath, stored);
    }

    public void SetAttributes(string path, FatAttributes attributes)
    {
        var entry = Find(path) ?? throw new FileNotFoundException($"Not found: {path}");
        var raw = entry.Raw;
        const FatAttributes editable = FatAttributes.ReadOnly | FatAttributes.Hidden | FatAttributes.System | FatAttributes.Archive;
        raw.Attributes = (raw.Attributes & ~editable) | (attributes & editable);
        WriteSlot(entry.Parent.SlotOffsets()[entry.SlotIndex], raw);
    }

    public void SetModified(string path, DateTime modified)
    {
        var entry = Find(path) ?? throw new FileNotFoundException($"Not found: {path}");
        var raw = entry.Raw;
        raw.Modified = modified;
        WriteSlot(entry.Parent.SlotOffsets()[entry.SlotIndex], raw);
    }

    // ---------------------------------------------------------------- volume label

    public string VolumeLabel
    {
        get
        {
            var offsets = RootRegion.SlotOffsets();
            foreach (var off in offsets)
            {
                var e = ReadSlot(off);
                if (e.IsEnd) break;
                if (!e.IsDeleted && e.IsVolumeLabel) return e.LabelText;
            }
            return Bpb.HasExtendedBpb && Bpb.VolumeLabel != "NO NAME" ? Bpb.VolumeLabel : "";
        }
        set
        {
            string label = (value ?? "").Trim().ToUpperInvariant();
            if (label.Length > 11) throw new ArgumentException("Volume label is limited to 11 characters.");
            if (label.Any(c => !(ShortNameGenerator.IsValidShortChar(c) || c == ' ')))
                throw new ArgumentException("Volume label contains invalid characters.");

            var root = RootRegion;
            var offsets = root.SlotOffsets();
            long? existing = null;
            foreach (var off in offsets)
            {
                var e = ReadSlot(off);
                if (e.IsEnd) break;
                if (!e.IsDeleted && e.IsVolumeLabel) { existing = off; break; }
            }

            if (label.Length == 0)
            {
                if (existing is long o) Image.Bytes(o, 1)[0] = DirectoryEntry.DeletedMarker;
            }
            else
            {
                var entry = new DirectoryEntry { RawName = DirectoryEntry.EncodeLabel(label), Attributes = FatAttributes.VolumeLabel, Modified = DateTime.Now };
                if (existing is long o) WriteSlot(o, entry);
                else WriteSlot(offsets[FindFreeSlots(root, 1)], entry);
            }

            if (Bpb.HasExtendedBpb && !BpbInferred)
            {
                Bpb.VolumeLabel = label.Length == 0 ? "NO NAME" : label;
                Bpb.WriteTo(Image.Bytes(0, BootSector.Size));
            }
            Image.IsDirty = true;
        }
    }
}

public sealed class InvalidFileSystemException(IReadOnlyList<string> problems)
    : IOException("Not a valid FAT12 file system: " + string.Join(" ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

public sealed class DirectoryFullException(string message) : IOException(message);
