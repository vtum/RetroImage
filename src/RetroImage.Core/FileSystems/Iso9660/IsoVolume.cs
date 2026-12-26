using System.Buffers.Binary;
using System.Text;
using RetroImage.Core.Optical;

namespace RetroImage.Core.FileSystems.Iso9660;

public enum IsoNameSpace
{
    Iso9660,
    Joliet,
    RockRidge,
}

public sealed record IsoExtent(long Lba, long Length);

/// <summary>A file or directory in an ISO 9660 volume.</summary>
public sealed class IsoEntry
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public bool IsDirectory { get; init; }
    public long Size => Extents.Sum(e => e.Length);
    public DateTimeOffset? Recorded { get; init; }
    public bool Hidden { get; init; }
    public bool IsSymlink { get; init; }
    public string? SymlinkTarget { get; init; }

    /// <summary>The ISO 9660 identifier ("README.TXT;1"), as DOS/MSCDEX sees it.</summary>
    public string IsoName { get; init; } = "";
    public List<IsoExtent> Extents { get; init; } = [];
    public IsoDirectoryRecord Record { get; init; } = null!;

    /// <summary>Sector holding the directory record (for the sector map).</summary>
    public long RecordSector { get; init; }

    public long FirstLba => Extents.Count > 0 ? Extents[0].Lba : 0;

    public override string ToString() => Path;
}

/// <summary>Read-only access to an ISO 9660 volume, with Joliet and Rock Ridge name support.</summary>
public sealed class IsoVolume
{
    private readonly Dictionary<string, List<IsoEntry>> _dirCache = new(StringComparer.OrdinalIgnoreCase);
    private int _suspSkip;

    private IsoVolume(ISectorSource source, List<VolumeDescriptor> descriptors, VolumeDescriptor primary)
    {
        Source = source;
        Descriptors = descriptors;
        Primary = primary;
    }

    public ISectorSource Source { get; }
    public List<VolumeDescriptor> Descriptors { get; }
    public VolumeDescriptor Primary { get; }
    public VolumeDescriptor? Joliet { get; private set; }
    public bool HasRockRidge { get; private set; }
    public BootCatalog? Boot { get; private set; }
    public List<long> BootRecordSectors { get; } = [];
    public bool HasTerminator { get; private set; }

    /// <summary>Which directory tree and names are being presented.</summary>
    public IsoNameSpace NameSpace { get; private set; }

    /// <summary>Non-fatal problems found while reading (bad records, unreadable continuation areas, ...).</summary>
    public List<string> Warnings { get; } = [];

    public VolumeDescriptor ActiveDescriptor => NameSpace == IsoNameSpace.Joliet ? Joliet! : Primary;

    public static bool TryOpen(ISectorSource source, out IsoVolume? volume, out string? error, IsoNameSpace? preferred = null)
    {
        try
        {
            volume = Open(source, preferred);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException)
        {
            volume = null;
            error = ex.Message;
            return false;
        }
    }

    public static IsoVolume Open(ISectorSource source, IsoNameSpace? preferred = null)
    {
        var descriptors = new List<VolumeDescriptor>();
        VolumeDescriptor? primary = null;
        var bootRecords = new List<long>();
        bool terminator = false;
        var buffer = new byte[2048];

        for (long sector = 16; sector < Math.Min(source.SectorCount, 16 + 64); sector++)
        {
            source.ReadSector(sector, buffer);
            if (Encoding.ASCII.GetString(buffer, 1, 5) != "CD001")
            {
                if (sector == 16) throw new InvalidDataException("No ISO 9660 volume descriptor at sector 16 (missing 'CD001').");
                break;
            }
            var type = (VolumeDescriptorType)buffer[0];
            if (type == VolumeDescriptorType.Terminator) { terminator = true; break; }
            if (type == VolumeDescriptorType.BootRecord) { bootRecords.Add(sector); continue; }
            if (type is VolumeDescriptorType.Primary or VolumeDescriptorType.Supplementary)
            {
                var vd = VolumeDescriptor.Parse(buffer, sector);
                descriptors.Add(vd);
                if (type == VolumeDescriptorType.Primary) primary ??= vd;
            }
        }
        if (primary is null) throw new InvalidDataException("The image has no primary volume descriptor.");
        if (primary.LogicalBlockSize != 2048)
            throw new InvalidDataException($"Logical block size {primary.LogicalBlockSize} is not supported (only 2048).");

        var volume = new IsoVolume(source, descriptors, primary) { HasTerminator = terminator };
        volume.BootRecordSectors.AddRange(bootRecords);
        volume.Joliet = descriptors.FirstOrDefault(d => d.IsJoliet);
        volume.DetectRockRidge();
        volume.ReadBootCatalog();

        volume.NameSpace = preferred switch
        {
            IsoNameSpace.RockRidge when volume.HasRockRidge => IsoNameSpace.RockRidge,
            IsoNameSpace.Joliet when volume.Joliet is not null => IsoNameSpace.Joliet,
            IsoNameSpace.Iso9660 => IsoNameSpace.Iso9660,
            _ => volume.HasRockRidge ? IsoNameSpace.RockRidge : volume.Joliet is not null ? IsoNameSpace.Joliet : IsoNameSpace.Iso9660,
        };
        return volume;
    }

    private void DetectRockRidge()
    {
        // Rock Ridge is announced by an SUSP "SP" entry in the root directory's "." record.
        try
        {
            var root = Primary.RootRecord;
            var first = Source.ReadBytes(root.Extent * 2048, 255);
            if (first[0] < 34) return;
            var self = IsoDirectoryRecord.Parse(first.AsSpan(0, first[0]), false);
            var su = self.SystemUse;
            if (su.Length >= 7 && su[0] == 'S' && su[1] == 'P' && su[4] == 0xBE && su[5] == 0xEF)
            {
                _suspSkip = su[6];
                // Require an RR-specific entry somewhere in the root to call it Rock Ridge.
                HasRockRidge = true;
            }
        }
        catch (InvalidDataException)
        {
            HasRockRidge = false;
        }
    }

    private void ReadBootCatalog()
    {
        foreach (long sector in BootRecordSectors)
        {
            var catalogSector = BootCatalog.CatalogSectorFrom(Source.ReadSector(sector));
            if (catalogSector is null) continue;
            if (catalogSector >= Source.SectorCount)
            {
                Warnings.Add($"El Torito boot catalog sector {catalogSector} is beyond the end of the image.");
                continue;
            }
            Boot = BootCatalog.Parse(Source, catalogSector.Value);
            break;
        }
    }

    // ------------------------------------------------------------------ directories

    public IReadOnlyList<IsoEntry> List(string path = "/")
    {
        string norm = NormalizePath(path);
        if (_dirCache.TryGetValue(norm, out var cached)) return cached;

        IsoDirectoryRecord dirRecord;
        if (norm == "/") dirRecord = ActiveDescriptor.RootRecord;
        else
        {
            var entry = Find(norm) ?? throw new DirectoryNotFoundException($"Directory not found: {path}");
            if (!entry.IsDirectory) throw new IOException($"Not a directory: {path}");
            dirRecord = entry.Record;
        }
        var list = ReadDirectory(dirRecord.Extent, dirRecord.DataLength, norm, NameSpace);
        _dirCache[norm] = list;
        return list;
    }

    public IEnumerable<IsoEntry> EnumerateAll(string path = "/")
    {
        var visited = new HashSet<long>();
        var stack = new Stack<string>();
        stack.Push(NormalizePath(path));
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            IReadOnlyList<IsoEntry> entries;
            try
            {
                entries = List(current);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Warnings.Add($"{current}: {ex.Message}");
                continue;
            }
            foreach (var e in entries)
            {
                yield return e;
                if (e.IsDirectory && visited.Add(e.FirstLba) && visited.Count < 100_000) stack.Push(e.Path);
            }
        }
    }

    public IsoEntry? Find(string path)
    {
        var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        string current = "/";
        IsoEntry? found = null;
        foreach (var part in parts)
        {
            found = List(current).FirstOrDefault(e => NameMatches(e, part));
            if (found is null) return null;
            current = found.Path;
        }
        return found;
    }

    private static bool NameMatches(IsoEntry e, string name) =>
        string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(StripVersion(e.IsoName), name, StringComparison.OrdinalIgnoreCase);

    public static string NormalizePath(string path) =>
        "/" + string.Join('/', path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Raw records of a directory extent (including "." and ".."), with their sector numbers.</summary>
    public List<(IsoDirectoryRecord Record, long Sector, int Offset)> ReadRecords(long extent, long length, bool joliet)
    {
        var result = new List<(IsoDirectoryRecord, long, int)>();
        long sectors = (length + 2047) / 2048;
        var buffer = new byte[2048];
        for (long i = 0; i < sectors; i++)
        {
            long sector = extent + i;
            if (sector >= Source.SectorCount)
                throw new InvalidDataException($"Directory extent {extent} runs past the end of the image.");
            Source.ReadSector(sector, buffer);
            int pos = 0;
            while (pos < 2048)
            {
                int len = buffer[pos];
                if (len == 0) break; // rest of this sector is padding
                if (len < 34 || pos + len > 2048)
                    throw new InvalidDataException($"Invalid directory record (length {len}) in sector {sector} at offset {pos}.");
                result.Add((IsoDirectoryRecord.Parse(buffer.AsSpan(pos, len), joliet), sector, pos));
                pos += len;
            }
        }
        return result;
    }

    private List<IsoEntry> ReadDirectory(long extent, long length, string dirPath, IsoNameSpace ns)
    {
        bool joliet = ns == IsoNameSpace.Joliet;
        var records = ReadRecords(extent, length, joliet);
        var result = new List<IsoEntry>();

        for (int i = 0; i < records.Count; i++)
        {
            var (rec, sector, _) = records[i];
            if (rec.IsSelf || rec.IsParent) continue;

            var extents = new List<IsoExtent> { new(rec.Extent, rec.DataLength) };
            // Multi-extent files: records with the MultiExtent flag continue in the following record.
            while (rec.Flags.HasFlag(IsoFileFlags.MultiExtent) && i + 1 < records.Count)
            {
                i++;
                extents.Add(new IsoExtent(records[i].Record.Extent, records[i].Record.DataLength));
                if (!records[i].Record.Flags.HasFlag(IsoFileFlags.MultiExtent)) break;
            }

            string name = StripVersion(rec.Identifier);
            string isoName = rec.Identifier;
            bool isDir = rec.IsDirectory;
            var recorded = rec.Recorded;
            bool symlink = false;
            string? target = null;

            if (ns == IsoNameSpace.RockRidge)
            {
                var rr = ParseRockRidge(rec.SystemUse);
                if (rr.Relocated) continue; // shown at its original place via a CL entry
                if (rr.Name is not null) name = rr.Name;
                if (rr.Modified is not null) recorded = rr.Modified;
                if (rr.ChildLink is long cl)
                {
                    // Deep directory relocation: the real directory lives at the CL location.
                    var self = ReadRecords(cl, 2048, false).FirstOrDefault();
                    if (self.Record is not null)
                    {
                        isDir = true;
                        extents = [new IsoExtent(cl, self.Record.DataLength)];
                        rec = new IsoDirectoryRecord
                        {
                            Length = rec.Length, Extent = cl, DataLength = self.Record.DataLength, Flags = IsoFileFlags.Directory,
                            Identifier = rec.Identifier, RawIdentifier = rec.RawIdentifier, Recorded = rec.Recorded, SystemUse = rec.SystemUse,
                        };
                    }
                }
                symlink = rr.SymlinkTarget is not null;
                target = rr.SymlinkTarget;
            }
            else if (joliet)
            {
                isoName = PrimaryNameFor(rec);
            }

            if (isDir) extents = [new IsoExtent(rec.Extent, rec.DataLength)];
            result.Add(new IsoEntry
            {
                Name = name,
                Path = dirPath.TrimEnd('/') + "/" + name,
                IsDirectory = isDir,
                Recorded = recorded,
                Hidden = rec.Flags.HasFlag(IsoFileFlags.Hidden),
                IsSymlink = symlink,
                SymlinkTarget = target,
                IsoName = isoName,
                Extents = extents,
                Record = rec,
                RecordSector = sector,
            });
        }
        return result;
    }

    /// <summary>Strips the ";1" version and a trailing dot ("README.;1" → "README").</summary>
    public static string StripVersion(string identifier)
    {
        int semi = identifier.IndexOf(';');
        string s = semi >= 0 ? identifier[..semi] : identifier;
        return s.EndsWith('.') ? s[..^1] : s;
    }

    private Dictionary<long, (string Name, long ParentExtent)>? _primaryFiles;
    private Dictionary<long, (string Name, long ParentExtent)>? _primaryDirs;

    /// <summary>
    /// Walks the primary (ISO 9660) tree once, recording each file's and directory's
    /// name and parent. Joliet and primary trees share file extents, which is how a
    /// Joliet entry finds its 8.3 name.
    /// </summary>
    private void BuildPrimaryIndex()
    {
        if (_primaryFiles is not null) return;
        _primaryFiles = [];
        _primaryDirs = [];
        var queue = new Queue<IsoDirectoryRecord>();
        queue.Enqueue(Primary.RootRecord);
        var seen = new HashSet<long>();
        while (queue.Count > 0 && seen.Count < 100_000)
        {
            var dir = queue.Dequeue();
            if (!seen.Add(dir.Extent)) continue;
            try
            {
                foreach (var (r, _, _) in ReadRecords(dir.Extent, dir.DataLength, false))
                {
                    if (r.IsSelf || r.IsParent) continue;
                    if (r.IsDirectory)
                    {
                        _primaryDirs.TryAdd(r.Extent, (r.Identifier, dir.Extent));
                        queue.Enqueue(r);
                    }
                    else if (r.DataLength > 0)
                    {
                        _primaryFiles.TryAdd(r.Extent, (r.Identifier, dir.Extent));
                    }
                }
            }
            catch (InvalidDataException)
            {
                // Damaged primary directory: some 8.3 names will be missing.
            }
        }
    }

    /// <summary>The ISO 9660 name for an entry of the Joliet tree, or "" when it cannot be matched.</summary>
    private string PrimaryNameFor(IsoDirectoryRecord jolietRecord)
    {
        BuildPrimaryIndex();
        if (!jolietRecord.IsDirectory)
            return _primaryFiles!.TryGetValue(jolietRecord.Extent, out var f) ? f.Name : "";

        // Find the first file anywhere below the directory, then climb the primary tree
        // the same number of levels from that file's directory.
        var queue = new Queue<(IsoDirectoryRecord Dir, int Depth)>();
        queue.Enqueue((jolietRecord, 0));
        int visited = 0;
        while (queue.Count > 0 && visited++ < 256)
        {
            var (dir, depth) = queue.Dequeue();
            List<(IsoDirectoryRecord Record, long Sector, int Offset)> records;
            try
            {
                records = ReadRecords(dir.Extent, dir.DataLength, true);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            foreach (var (r, _, _) in records)
            {
                if (r.IsSelf || r.IsParent) continue;
                if (r.IsDirectory) queue.Enqueue((r, depth + 1));
                else if (r.DataLength > 0 && _primaryFiles!.TryGetValue(r.Extent, out var file))
                {
                    long extent = file.ParentExtent;
                    for (int i = 0; i < depth; i++)
                    {
                        if (!_primaryDirs!.TryGetValue(extent, out var up)) return "";
                        extent = up.ParentExtent;
                    }
                    return _primaryDirs!.TryGetValue(extent, out var match) ? match.Name : "";
                }
            }
        }

        // No files below it (an empty folder): fall back to a primary directory with the same name.
        string upper = jolietRecord.Identifier.ToUpperInvariant();
        return _primaryDirs!.Values.Any(d => d.Name == upper) ? upper : "";
    }

    // ------------------------------------------------------------------ Rock Ridge

    private sealed class RockRidgeInfo
    {
        public string? Name;
        public DateTimeOffset? Modified;
        public long? ChildLink;
        public bool Relocated;
        public string? SymlinkTarget;
    }

    private RockRidgeInfo ParseRockRidge(byte[] systemUse)
    {
        var info = new RockRidgeInfo();
        var name = new StringBuilder();
        bool hasName = false;
        var link = new StringBuilder();
        bool hasLink = false;
        ParseSusp(systemUse.AsSpan(Math.Min(_suspSkip, systemUse.Length)), info, name, ref hasName, link, ref hasLink, depth: 0);
        if (hasName) info.Name = name.ToString();
        if (hasLink) info.SymlinkTarget = link.ToString();
        return info;
    }

    private void ParseSusp(ReadOnlySpan<byte> area, RockRidgeInfo info, StringBuilder name, ref bool hasName,
        StringBuilder link, ref bool hasLink, int depth)
    {
        int pos = 0;
        while (pos + 4 <= area.Length)
        {
            char a = (char)area[pos], b = (char)area[pos + 1];
            int len = area[pos + 2];
            if (len < 4 || pos + len > area.Length) break;
            var data = area.Slice(pos + 4, len - 4);
            switch ($"{a}{b}")
            {
                case "NM" when data.Length >= 1:
                    byte flags = data[0];
                    if ((flags & 0x06) == 0)
                    {
                        name.Append(Encoding.UTF8.GetString(data[1..]));
                        hasName = true;
                    }
                    break;
                case "TF" when data.Length >= 1:
                    info.Modified = ParseTimestamp(data) ?? info.Modified;
                    break;
                case "CL" when data.Length >= 8:
                    info.ChildLink = BinaryPrimitives.ReadUInt32LittleEndian(data);
                    break;
                case "RE":
                    info.Relocated = true;
                    break;
                case "SL" when data.Length >= 1:
                    hasLink = true;
                    int p = 1;
                    while (p + 2 <= data.Length)
                    {
                        byte cflags = data[p];
                        int clen = data[p + 1];
                        if (p + 2 + clen > data.Length) break;
                        if (link.Length > 0 && link[^1] != '/') link.Append('/');
                        if ((cflags & 0x02) != 0) link.Append('.');
                        else if ((cflags & 0x04) != 0) link.Append("..");
                        else if ((cflags & 0x08) != 0) link.Append('/');
                        else link.Append(Encoding.UTF8.GetString(data.Slice(p + 2, clen)));
                        p += 2 + clen;
                    }
                    break;
                case "CE" when data.Length >= 24 && depth < 8:
                    long block = BinaryPrimitives.ReadUInt32LittleEndian(data);
                    long offset = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
                    int ceLength = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data[16..]), 64 * 1024);
                    if (block < Source.SectorCount)
                    {
                        var ce = Source.ReadBytes(block * 2048 + offset, ceLength);
                        ParseSusp(ce, info, name, ref hasName, link, ref hasLink, depth + 1);
                    }
                    else
                    {
                        Warnings.Add($"Rock Ridge continuation area at sector {block} is beyond the end of the image.");
                    }
                    break;
                case "ST":
                    return;
            }
            pos += len;
        }
    }

    private static DateTimeOffset? ParseTimestamp(ReadOnlySpan<byte> data)
    {
        byte flags = data[0];
        bool longForm = (flags & 0x80) != 0;
        int size = longForm ? 17 : 7;
        int pos = 1;
        for (int bit = 0; bit < 7; bit++)
        {
            if ((flags & (1 << bit)) == 0) continue;
            if (pos + size > data.Length) return null;
            if (bit == 1) // modification
                return longForm ? IsoDate.DecodeVolume(data.Slice(pos, 17)) : IsoDate.DecodeRecord(data.Slice(pos, 7));
            pos += size;
        }
        return null;
    }

    // ------------------------------------------------------------------ file data

    public byte[] ReadFile(string path)
    {
        var entry = Find(path) ?? throw new FileNotFoundException($"File not found: {path}");
        if (entry.IsDirectory) throw new IOException($"{path} is a directory.");
        return ReadFile(entry);
    }

    public byte[] ReadFile(IsoEntry entry)
    {
        if (entry.Size > int.MaxValue) throw new IOException($"{entry.Name} is larger than 2 GB and cannot be read into memory.");
        var ms = new MemoryStream((int)entry.Size);
        CopyFile(entry, ms);
        return ms.ToArray();
    }

    public void CopyFile(IsoEntry entry, Stream destination)
    {
        foreach (var extent in entry.Extents)
            Source.CopyTo(extent.Lba, extent.Length, destination);
    }

    /// <summary>Boot image bytes of a catalog entry.</summary>
    public byte[] ReadBootImage(BootEntry entry)
    {
        long size = entry.ImageSize(Source);
        if (size > 64L * 1024 * 1024) throw new IOException("The boot image is implausibly large.");
        return Source.ReadBytes(entry.LoadRba * 2048L, (int)size);
    }
}
