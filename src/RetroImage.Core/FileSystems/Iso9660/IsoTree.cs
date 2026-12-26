namespace RetroImage.Core.FileSystems.Iso9660;

/// <summary>Where a file's bytes come from when an ISO is (re)built.</summary>
public abstract class IsoFileData
{
    public abstract long Length { get; }
    public abstract void CopyTo(Stream destination);

    /// <summary>Copies the data with asynchronous writes; returns the number of bytes written.</summary>
    public abstract Task<long> CopyToAsync(Stream destination, CancellationToken cancellationToken = default);
    public virtual byte[] ReadAll()
    {
        var ms = new MemoryStream();
        CopyTo(ms);
        return ms.ToArray();
    }
}

public sealed class BytesFileData(byte[] bytes) : IsoFileData
{
    public byte[] Bytes { get; } = bytes;
    public override long Length => Bytes.Length;
    public override void CopyTo(Stream destination) => destination.Write(Bytes);

    public override async Task<long> CopyToAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        await destination.WriteAsync(Bytes, cancellationToken);
        return Bytes.Length;
    }
    public override byte[] ReadAll() => Bytes;
}

/// <summary>A file inside an existing ISO (copied sector by sector when rebuilding).</summary>
public sealed class VolumeFileData(IsoVolume volume, IsoEntry entry) : IsoFileData
{
    public IsoEntry Entry { get; } = entry;
    public override long Length => Entry.Size;
    public override void CopyTo(Stream destination) => volume.CopyFile(Entry, destination);

    public override async Task<long> CopyToAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        // Read ~1 MB of sectors at a time from the source image, then write them.
        var source = volume.Source;
        var block = new byte[512 * 2048];
        long total = 0;
        foreach (var extent in Entry.Extents)
        {
            long lba = extent.Lba, remaining = extent.Length;
            while (remaining > 0)
            {
                int sectors = (int)Math.Min(512, (remaining + 2047) / 2048);
                for (int i = 0; i < sectors; i++)
                {
                    var span = block.AsSpan(i * 2048, 2048);
                    if (lba + i < source.SectorCount) source.ReadSector(lba + i, span);
                    else span.Clear();
                }
                int n = (int)Math.Min(remaining, sectors * 2048L);
                await destination.WriteAsync(block.AsMemory(0, n), cancellationToken);
                total += n;
                remaining -= n;
                lba += sectors;
            }
        }
        return total;
    }
}

/// <summary>
/// An editable file/directory tree. ISO images are not edited in place; the tree is
/// modified and a new image is written from it.
/// </summary>
public sealed class IsoTreeNode
{
    public IsoTreeNode(string name, bool isDirectory, IsoTreeNode? parent = null)
    {
        Name = name;
        IsDirectory = isDirectory;
        Parent = parent;
    }

    public string Name { get; set; }
    public bool IsDirectory { get; }
    public IsoTreeNode? Parent { get; private set; }
    public List<IsoTreeNode> Children { get; } = [];
    public IsoFileData? Content { get; set; }
    public DateTimeOffset Modified { get; set; } = DateTimeOffset.Now;
    public bool Hidden { get; set; }

    /// <summary>Original ISO 9660 name ("SETUP.EXE;1") kept when rebuilding, so DOS paths stay valid.</summary>
    public string? PreferredIsoName { get; set; }

    public long Size => Content?.Length ?? 0;

    public string Path => Parent is null ? "/" : (Parent.Parent is null ? "" : Parent.Path) + "/" + Name;

    public static IsoTreeNode CreateRoot() => new("", true);

    public IEnumerable<IsoTreeNode> Descendants()
    {
        foreach (var child in Children)
        {
            yield return child;
            if (child.IsDirectory)
                foreach (var d in child.Descendants()) yield return d;
        }
    }

    public IsoTreeNode? Find(string path)
    {
        var node = this;
        foreach (var part in path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            node = node.Children.FirstOrDefault(c => string.Equals(c.Name, part, StringComparison.OrdinalIgnoreCase));
            if (node is null) return null;
        }
        return node;
    }

    public IsoTreeNode GetDirectory(string path)
    {
        var node = Find(path) ?? throw new DirectoryNotFoundException($"Directory not found: {path}");
        if (!node.IsDirectory) throw new IOException($"Not a directory: {path}");
        return node;
    }

    public IsoTreeNode AddChild(IsoTreeNode child)
    {
        if (!IsDirectory) throw new IOException($"{Name} is not a directory.");
        if (Children.Any(c => string.Equals(c.Name, child.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"An entry named {child.Name} already exists in {Path}.");
        child.Parent = this;
        Children.Add(child);
        return child;
    }

    public IsoTreeNode CreateDirectories(string path)
    {
        var node = this;
        foreach (var part in path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            var next = node.Children.FirstOrDefault(c => string.Equals(c.Name, part, StringComparison.OrdinalIgnoreCase));
            if (next is null) next = node.AddChild(new IsoTreeNode(part, true));
            else if (!next.IsDirectory) throw new IOException($"{next.Path} exists and is not a directory.");
            node = next;
        }
        return node;
    }

    /// <summary>Adds or replaces a file at <paramref name="path"/>, creating parent directories.</summary>
    public IsoTreeNode SetFile(string path, IsoFileData content, DateTimeOffset? modified = null)
    {
        int slash = path.TrimEnd('/').LastIndexOf('/');
        var dir = slash > 0 ? CreateDirectories(path[..slash]) : this;
        string name = path[(slash + 1)..].Trim('/');
        var existing = dir.Children.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is { IsDirectory: true }) throw new IOException($"A directory named {name} already exists.");
        if (existing is not null)
        {
            existing.Content = content;
            existing.Modified = modified ?? DateTimeOffset.Now;
            return existing;
        }
        return dir.AddChild(new IsoTreeNode(name, false) { Content = content, Modified = modified ?? DateTimeOffset.Now });
    }

    public void Remove()
    {
        Parent?.Children.Remove(this);
        Parent = null;
    }

    public void MoveTo(IsoTreeNode newParent)
    {
        for (var p = newParent; p is not null; p = p.Parent)
            if (p == this) throw new IOException("Cannot move a directory into itself.");
        if (newParent.Children.Any(c => c != this && string.Equals(c.Name, Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"An entry named {Name} already exists in {newParent.Path}.");
        Remove();
        newParent.AddChild(this);
    }

    /// <summary>Builds an editable tree from an existing volume (file data stays in the source image).</summary>
    public static IsoTreeNode FromVolume(IsoVolume volume)
    {
        var root = CreateRoot();
        var catalogSector = volume.Boot?.CatalogSector;
        Fill(volume, root, "/", catalogSector, depth: 0);
        return root;
    }

    private static void Fill(IsoVolume volume, IsoTreeNode node, string path, long? catalogSector, int depth)
    {
        if (depth > 64) return;
        foreach (var e in volume.List(path))
        {
            // The boot catalog is regenerated on save; a visible copy would be stale.
            if (!e.IsDirectory && catalogSector is long cs && e.FirstLba == cs) continue;
            var child = new IsoTreeNode(e.Name, e.IsDirectory)
            {
                Modified = e.Recorded ?? DateTimeOffset.Now,
                Hidden = e.Hidden,
                PreferredIsoName = string.IsNullOrEmpty(e.IsoName) ? null : e.IsoName,
                Content = e.IsDirectory ? null : new VolumeFileData(volume, e),
            };
            if (node.Children.Any(c => string.Equals(c.Name, child.Name, StringComparison.OrdinalIgnoreCase))) continue;
            node.AddChild(child);
            if (e.IsDirectory) Fill(volume, child, e.Path, catalogSector, depth + 1);
        }
    }
}
