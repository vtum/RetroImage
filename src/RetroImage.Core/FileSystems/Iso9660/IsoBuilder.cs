using System.Buffers.Binary;
using System.Text;

namespace RetroImage.Core.FileSystems.Iso9660;

public sealed record IsoBootOptions
{
    /// <summary>The boot image: a floppy image (1.2/1.44/2.88 MB → floppy emulation) or a no-emulation loader.</summary>
    public required byte[] Image { get; init; }

    /// <summary>Null picks floppy emulation from the image size, otherwise no emulation.</summary>
    public BootMediaType? Media { get; init; }

    /// <summary>Load segment; 0 means the BIOS default (07C0h).</summary>
    public ushort LoadSegment { get; init; }

    /// <summary>512-byte sectors loaded for no-emulation boot; null = 4 (2 KB), as most loaders expect.</summary>
    public ushort? LoadSectors { get; init; }

    public BootMediaType EffectiveMedia => Media ?? BootCatalog.MediaForSize(Image.Length);
}

public sealed record IsoBuildOptions
{
    public string VolumeId { get; init; } = "CDROM";
    public string SystemId { get; init; } = "";
    public string VolumeSetId { get; init; } = "";
    public string PublisherId { get; init; } = "";
    public string PreparerId { get; init; } = "RETROIMAGE";
    public string ApplicationId { get; init; } = "RETROIMAGE";
    public IsoInterchangeLevel Level { get; init; } = IsoInterchangeLevel.Level1;
    public bool Joliet { get; init; } = true;
    public IsoBootOptions? Boot { get; init; }

    /// <summary>Creation/modification date of the volume; null = now.</summary>
    public DateTimeOffset? Date { get; init; }
}

public sealed class IsoBuildResult
{
    public long TotalSectors { get; init; }
    public long TotalBytes => TotalSectors * 2048;
    public List<string> Warnings { get; } = [];
}

/// <summary>Writes ISO 9660 images (with optional Joliet and El Torito) from an <see cref="IsoTreeNode"/> tree.</summary>
public static class IsoBuilder
{
    private const int SectorSize = 2048;
    private const string RootId = "\0";
    private const uint MaxFileSize = uint.MaxValue;

    private sealed class DirInfo
    {
        public required IsoTreeNode Node;
        public DirInfo? Parent;
        public int Number;
        public long Lba;
        public long Size;
        public required string Id;
        public List<(IsoTreeNode Node, string Id)> Entries = [];
    }

    private sealed class Layout
    {
        public List<DirInfo> PrimaryDirs = [];
        public List<DirInfo> JolietDirs = [];
        public Dictionary<IsoTreeNode, long> FileLba = [];
        public long PvdSector = 16, BootRecordSector = -1, JolietSector = -1, TerminatorSector;
        public long CatalogSector = -1, BootImageLba = -1;
        public long PathL, PathM, PathSize, JPathL, JPathM, JPathSize;
        public long DataStart, TotalSectors;
    }

    /// <summary>Calculates the size of the image without writing it.</summary>
    public static IsoBuildResult Measure(IsoTreeNode root, IsoBuildOptions options)
    {
        var warnings = new List<string>();
        var layout = Plan(root, options, warnings);
        var result = new IsoBuildResult { TotalSectors = layout.TotalSectors };
        result.Warnings.AddRange(warnings);
        return result;
    }

    public static IsoBuildResult Build(IsoTreeNode root, IsoBuildOptions options, Stream output)
    {
        var warnings = new List<string>();
        var layout = Plan(root, options, warnings);
        var date = options.Date ?? DateTimeOffset.Now;

        // Everything before the first data sector is metadata, built in memory.
        var meta = new byte[layout.DataStart * SectorSize];
        WriteVolumeDescriptor(meta, layout.PvdSector, options, layout, joliet: false, date);
        if (layout.JolietSector >= 0) WriteVolumeDescriptor(meta, layout.JolietSector, options, layout, joliet: true, date);
        if (layout.BootRecordSector >= 0) WriteBootRecord(meta, layout);
        WriteTerminator(meta, layout.TerminatorSector);

        if (options.Boot is { } boot)
        {
            var media = boot.EffectiveMedia;
            ushort count = media == BootMediaType.NoEmulation ? (boot.LoadSectors ?? 4) : (ushort)1;
            BootCatalog.Build(media, (uint)layout.BootImageLba, count, boot.LoadSegment)
                .CopyTo(meta, layout.CatalogSector * SectorSize);
        }

        WritePathTables(meta, layout.PrimaryDirs, layout.PathL, layout.PathM, joliet: false);
        if (layout.JolietSector >= 0) WritePathTables(meta, layout.JolietDirs, layout.JPathL, layout.JPathM, joliet: true);
        WriteDirectories(meta, layout.PrimaryDirs, layout, joliet: false);
        if (layout.JolietSector >= 0) WriteDirectories(meta, layout.JolietDirs, layout, joliet: true);

        output.Write(meta);
        long written = layout.DataStart;

        if (options.Boot is { } b)
        {
            Pad(output, ref written, layout.BootImageLba);
            output.Write(b.Image);
            written += Sectors(b.Image.Length);
            PadTail(output, b.Image.Length);
        }

        foreach (var (node, lba) in layout.FileLba.OrderBy(kv => kv.Value))
        {
            if (node.Size == 0) continue;
            Pad(output, ref written, lba);
            var counter = new CountingStream(output);
            node.Content!.CopyTo(counter);
            if (counter.Count != node.Size)
                throw new IOException($"{node.Path}: expected {node.Size:N0} bytes but the source produced {counter.Count:N0}.");
            written += Sectors(node.Size);
            PadTail(output, node.Size);
        }
        Pad(output, ref written, layout.TotalSectors);

        var result = new IsoBuildResult { TotalSectors = layout.TotalSectors };
        result.Warnings.AddRange(warnings);
        return result;
    }

    public static byte[] BuildToArray(IsoTreeNode root, IsoBuildOptions options, out IsoBuildResult result)
    {
        var ms = new MemoryStream();
        result = Build(root, options, ms);
        return ms.ToArray();
    }

    private static long Sectors(long bytes) => (bytes + SectorSize - 1) / SectorSize;

    private static void Pad(Stream output, ref long written, long targetSector)
    {
        if (targetSector < written) throw new InvalidOperationException("ISO layout error: data written out of order.");
        var zeros = new byte[SectorSize];
        while (written < targetSector)
        {
            output.Write(zeros);
            written++;
        }
    }

    private static void PadTail(Stream output, long length)
    {
        int rem = (int)(length % SectorSize);
        if (rem != 0) output.Write(new byte[SectorSize - rem]);
    }

    // ------------------------------------------------------------------ planning

    private static Layout Plan(IsoTreeNode root, IsoBuildOptions options, List<string> warnings)
    {
        foreach (var f in root.Descendants().Where(n => !n.IsDirectory))
            if (f.Size > MaxFileSize)
                throw new IOException($"{f.Path} is larger than 4 GB, which ISO 9660 cannot store in one extent.");

        var layout = new Layout();
        layout.PrimaryDirs = CollectDirectories(root, options, joliet: false, warnings);
        if (options.Joliet) layout.JolietDirs = CollectDirectories(root, options, joliet: true, warnings);

        long sector = 17;
        if (options.Boot is not null) layout.BootRecordSector = sector++;
        if (options.Joliet) layout.JolietSector = sector++;
        layout.TerminatorSector = sector++;
        if (options.Boot is not null) layout.CatalogSector = sector++;

        layout.PathSize = PathTableSize(layout.PrimaryDirs, joliet: false);
        layout.PathL = sector; sector += Sectors(layout.PathSize);
        layout.PathM = sector; sector += Sectors(layout.PathSize);
        if (options.Joliet)
        {
            layout.JPathSize = PathTableSize(layout.JolietDirs, joliet: true);
            layout.JPathL = sector; sector += Sectors(layout.JPathSize);
            layout.JPathM = sector; sector += Sectors(layout.JPathSize);
        }

        foreach (var d in layout.PrimaryDirs) { d.Size = DirectorySize(d, joliet: false); d.Lba = sector; sector += Sectors(d.Size); }
        foreach (var d in layout.JolietDirs) { d.Size = DirectorySize(d, joliet: true); d.Lba = sector; sector += Sectors(d.Size); }
        layout.DataStart = sector;

        if (options.Boot is { } boot)
        {
            var media = boot.EffectiveMedia;
            if (media is BootMediaType.Floppy12M or BootMediaType.Floppy144M or BootMediaType.Floppy288M &&
                boot.Image.Length != media switch { BootMediaType.Floppy12M => 1_228_800, BootMediaType.Floppy144M => 1_474_560, _ => 2_949_120 })
                throw new ArgumentException("Floppy emulation needs a 1.2 MB, 1.44 MB or 2.88 MB boot image.");
            layout.BootImageLba = sector;
            sector += Sectors(boot.Image.Length);
        }

        // Files in directory order, so related files are close together on the disc.
        foreach (var d in layout.PrimaryDirs)
            foreach (var (node, _) in d.Entries.Where(e => !e.Node.IsDirectory))
            {
                if (layout.FileLba.ContainsKey(node)) continue;
                layout.FileLba[node] = node.Size == 0 ? 0 : sector;
                sector += Sectors(node.Size);
            }

        layout.TotalSectors = sector;
        return layout;
    }

    /// <summary>
    /// Names every entry and lists directories breadth-first. Children are visited in
    /// sorted order, so the numbering matches the path table order (level, parent, name).
    /// </summary>
    private static List<DirInfo> CollectDirectories(IsoTreeNode root, IsoBuildOptions options, bool joliet, List<string> warnings)
    {
        var dirs = new List<DirInfo>();
        var queue = new Queue<(DirInfo Info, int Depth)>();
        queue.Enqueue((new DirInfo { Node = root, Id = RootId }, 1));
        bool warnedDepth = false;

        while (queue.Count > 0)
        {
            var (dir, depth) = queue.Dequeue();
            dir.Number = dirs.Count + 1;
            dirs.Add(dir);

            var used = new HashSet<string>(StringComparer.Ordinal);
            var entries = new List<(IsoTreeNode Node, string Id)>();
            // Name in a stable order (directories first) so generated names are deterministic.
            foreach (var child in dir.Node.Children.OrderBy(c => c.IsDirectory ? 0 : 1).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            {
                string id = joliet
                    ? IsoNames.MakeJolietName(child.Name, child.IsDirectory, used)
                    : IsoNames.MakeIsoName(child.Name, child.IsDirectory, options.Level, used, child.PreferredIsoName);
                used.Add(id);
                if (!joliet && IsoVolume.StripVersion(id) != child.Name.ToUpperInvariant() && warnings.Count < 200)
                    warnings.Add($"{child.Path} → {IsoVolume.StripVersion(id)} (ISO 9660 / DOS name)");
                entries.Add((child, id));
            }
            entries.Sort((a, b) => joliet ? string.CompareOrdinal(a.Id, b.Id) : IsoNames.CompareIso(a.Id, b.Id));
            dir.Entries = entries;

            foreach (var (child, id) in entries.Where(e => e.Node.IsDirectory))
            {
                if (!joliet && depth + 1 > 8 && !warnedDepth)
                {
                    warnings.Add($"{child.Path}: directories nested deeper than 8 levels are not ISO 9660 compliant; some systems cannot read them.");
                    warnedDepth = true;
                }
                queue.Enqueue((new DirInfo { Node = child, Id = id, Parent = dir }, depth + 1));
            }
        }
        return dirs;
    }

    private static int IdBytes(string id, bool joliet) => id == "\0" || id == "\u0001" ? 1 : joliet ? id.Length * 2 : id.Length;

    private static int RecordLength(int idBytes) => 33 + idBytes + ((idBytes & 1) == 0 ? 1 : 0);

    private static long DirectorySize(DirInfo dir, bool joliet)
    {
        long size = 0;
        int inSector = 0;
        void Add(int len)
        {
            if (inSector + len > SectorSize) { size += SectorSize; inSector = 0; }
            inSector += len;
        }
        Add(34); // "."
        Add(34); // ".."
        foreach (var (_, id) in dir.Entries) Add(RecordLength(IdBytes(id, joliet)));
        return size + SectorSize; // last (partial) sector
    }

    private static long PathTableSize(List<DirInfo> dirs, bool joliet) =>
        dirs.Sum(d =>
        {
            int len = d.Number == 1 ? 1 : IdBytes(d.Id, joliet);
            return 8L + len + (len & 1);
        });

    // ------------------------------------------------------------------ writing metadata

    private static void WriteBoth16(Span<byte> s, int value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(s, (ushort)value);
        BinaryPrimitives.WriteUInt16BigEndian(s[2..], (ushort)value);
    }

    private static void WriteBoth32(Span<byte> s, long value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(s, (uint)value);
        BinaryPrimitives.WriteUInt32BigEndian(s[4..], (uint)value);
    }

    private static void WriteText(Span<byte> dest, string value, bool joliet, bool dCharsOnly = false)
    {
        if (joliet)
        {
            for (int i = 0; i + 1 < dest.Length; i += 2) { dest[i] = 0; dest[i + 1] = 0x20; }
            var bytes = Encoding.BigEndianUnicode.GetBytes(value);
            bytes.AsSpan(0, Math.Min(bytes.Length, dest.Length & ~1)).CopyTo(dest);
            return;
        }
        dest.Fill((byte)' ');
        string v = value.ToUpperInvariant();
        if (dCharsOnly) v = new string(v.Select(c => IsoNames.IsDChar(c) ? c : '_').ToArray());
        var ascii = Encoding.ASCII.GetBytes(v);
        ascii.AsSpan(0, Math.Min(ascii.Length, dest.Length)).CopyTo(dest);
    }

    private static void WriteVolumeDescriptor(byte[] meta, long sector, IsoBuildOptions o, Layout layout, bool joliet, DateTimeOffset date)
    {
        var s = meta.AsSpan((int)(sector * SectorSize), SectorSize);
        s[0] = (byte)(joliet ? VolumeDescriptorType.Supplementary : VolumeDescriptorType.Primary);
        Encoding.ASCII.GetBytes("CD001").CopyTo(s[1..]);
        s[6] = 1;
        WriteText(s.Slice(8, 32), o.SystemId, joliet);
        WriteText(s.Slice(40, 32), o.VolumeId, joliet, dCharsOnly: true);
        WriteBoth32(s[80..], layout.TotalSectors);
        if (joliet) { s[88] = 0x25; s[89] = 0x2F; s[90] = 0x45; } // "%/E": Joliet level 3
        WriteBoth16(s[120..], 1);
        WriteBoth16(s[124..], 1);
        WriteBoth16(s[128..], SectorSize);
        var dirs = joliet ? layout.JolietDirs : layout.PrimaryDirs;
        WriteBoth32(s[132..], joliet ? layout.JPathSize : layout.PathSize);
        BinaryPrimitives.WriteUInt32LittleEndian(s[140..], (uint)(joliet ? layout.JPathL : layout.PathL));
        BinaryPrimitives.WriteUInt32BigEndian(s[148..], (uint)(joliet ? layout.JPathM : layout.PathM));
        WriteRecord(s.Slice(156, 34), dirs[0].Lba, dirs[0].Size, date, IsoFileFlags.Directory, [0]);
        WriteText(s.Slice(190, 128), o.VolumeSetId, joliet, dCharsOnly: true);
        WriteText(s.Slice(318, 128), o.PublisherId, joliet);
        WriteText(s.Slice(446, 128), o.PreparerId, joliet);
        WriteText(s.Slice(574, 128), o.ApplicationId, joliet);
        WriteText(s.Slice(702, 37), "", joliet);
        WriteText(s.Slice(739, 37), "", joliet);
        WriteText(s.Slice(776, 37), "", joliet);
        IsoDate.EncodeVolume(date, s.Slice(813, 17));
        IsoDate.EncodeVolume(date, s.Slice(830, 17));
        IsoDate.EncodeVolume(null, s.Slice(847, 17));
        IsoDate.EncodeVolume(null, s.Slice(864, 17));
        s[881] = 1;
    }

    private static void WriteBootRecord(byte[] meta, Layout layout)
    {
        var s = meta.AsSpan((int)(layout.BootRecordSector * SectorSize), SectorSize);
        s[0] = (byte)VolumeDescriptorType.BootRecord;
        Encoding.ASCII.GetBytes("CD001").CopyTo(s[1..]);
        s[6] = 1;
        Encoding.ASCII.GetBytes(BootCatalog.Identifier).CopyTo(s[7..]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[71..], (uint)layout.CatalogSector);
    }

    private static void WriteTerminator(byte[] meta, long sector)
    {
        var s = meta.AsSpan((int)(sector * SectorSize), SectorSize);
        s[0] = (byte)VolumeDescriptorType.Terminator;
        Encoding.ASCII.GetBytes("CD001").CopyTo(s[1..]);
        s[6] = 1;
    }

    private static byte[] IdentifierBytes(string id, bool joliet) =>
        id is "\0" ? [0] : id is "\u0001" ? [1] : joliet ? Encoding.BigEndianUnicode.GetBytes(id) : Encoding.ASCII.GetBytes(id);

    private static int WriteRecord(Span<byte> s, long extent, long length, DateTimeOffset date, IsoFileFlags flags, byte[] id)
    {
        int len = RecordLength(id.Length);
        s[..len].Clear();
        s[0] = (byte)len;
        WriteBoth32(s[2..], extent);
        WriteBoth32(s[10..], length);
        IsoDate.EncodeRecord(date, s.Slice(18, 7));
        s[25] = (byte)flags;
        WriteBoth16(s[28..], 1);
        s[32] = (byte)id.Length;
        id.CopyTo(s[33..]);
        return len;
    }

    private static void WritePathTables(byte[] meta, List<DirInfo> dirs, long lSector, long mSector, bool joliet)
    {
        int l = (int)(lSector * SectorSize), m = (int)(mSector * SectorSize);
        foreach (var d in dirs)
        {
            var id = d.Number == 1 ? [0] : IdentifierBytes(d.Id, joliet);
            int parent = d.Parent?.Number ?? 1;
            foreach (bool big in new[] { false, true })
            {
                var s = meta.AsSpan(big ? m : l);
                s[0] = (byte)id.Length;
                s[1] = 0;
                if (big)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(s[2..], (uint)d.Lba);
                    BinaryPrimitives.WriteUInt16BigEndian(s[6..], (ushort)parent);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(s[2..], (uint)d.Lba);
                    BinaryPrimitives.WriteUInt16LittleEndian(s[6..], (ushort)parent);
                }
                id.CopyTo(s[8..]);
                int recLen = 8 + id.Length + (id.Length & 1);
                if (big) m += recLen; else l += recLen;
            }
        }
    }

    private static void WriteDirectories(byte[] meta, List<DirInfo> dirs, Layout layout, bool joliet)
    {
        var byNode = dirs.ToDictionary(d => d.Node);
        foreach (var d in dirs)
        {
            int baseOffset = (int)(d.Lba * SectorSize);
            int pos = 0;
            void Put(long extent, long length, DateTimeOffset date, IsoFileFlags flags, byte[] id)
            {
                int len = RecordLength(id.Length);
                if (pos % SectorSize + len > SectorSize) pos = (pos / SectorSize + 1) * SectorSize;
                WriteRecord(meta.AsSpan(baseOffset + pos), extent, length, date, flags, id);
                pos += len;
            }

            var parent = d.Parent ?? d;
            Put(d.Lba, d.Size, d.Node.Modified, IsoFileFlags.Directory, [0]);
            Put(parent.Lba, parent.Size, parent.Node.Modified, IsoFileFlags.Directory, [1]);
            foreach (var (node, id) in d.Entries)
            {
                var flags = node.Hidden ? IsoFileFlags.Hidden : IsoFileFlags.None;
                if (node.IsDirectory)
                {
                    var child = byNode[node];
                    Put(child.Lba, child.Size, node.Modified, flags | IsoFileFlags.Directory, IdentifierBytes(id, joliet));
                }
                else
                {
                    Put(layout.FileLba[node], node.Size, node.Modified, flags, IdentifierBytes(id, joliet));
                }
            }
        }
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        public long Count { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); Count += count; }
        public override void Write(ReadOnlySpan<byte> buffer) { inner.Write(buffer); Count += buffer.Length; }
    }
}
