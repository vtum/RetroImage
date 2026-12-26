using Avalonia.Platform.Storage;
using RetroImage.Core.Diagnostics;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.Geometry;
using RetroImage.Core.Images;
using RetroImage.UI.Services;
using RetroImage.UI.ViewModels;

namespace RetroImage.UI.Models;

/// <summary>A FAT12 floppy image. Edits change the in-memory image directly.</summary>
public sealed class FloppyDocument : VolumeDocument
{
    private DiskMap? _map;

    public FloppyDocument(DiskImage image, string fileName, IStorageFile? file) : base(fileName, file)
    {
        Image = image;
        Refresh();
    }

    public DiskImage Image { get; }
    public Fat12FileSystem? FileSystem { get; private set; }
    public IReadOnlyList<string> MountProblems { get; private set; } = [];

    public override string KindName => "Floppy disk";
    public override bool IsDirty { get => Image.IsDirty; set => Image.IsDirty = value; }
    public override bool IsMounted => FileSystem is not null;
    public override string AltNameHeader => "8.3 name";

    public override string RootLabel =>
        FileSystem?.VolumeLabel is { Length: > 0 } label ? $"A:\\ [{label}]" : "A:\\";

    /// <summary>Re-reads the BPB; needed after repairs that rewrite the boot sector or resize the image.</summary>
    public override void Refresh()
    {
        bool useLfn = FileSystem?.UseLongNames ?? true;
        Fat12FileSystem.TryMount(Image, out var fs, out var problems);
        FileSystem = fs;
        if (fs is not null) fs.UseLongNames = useLfn;
        MountProblems = problems;
        _map = null;
    }

    private Fat12FileSystem Fs => FileSystem ?? throw new IOException("The file system is not mounted.");

    // ------------------------------------------------------------------ file tree

    private static VolumeItem ToItem(FatEntry e)
    {
        var a = e.Attributes;
        string attrs = string.Concat(
            a.HasFlag(FatAttributes.ReadOnly) ? "R" : "-",
            a.HasFlag(FatAttributes.Hidden) ? "H" : "-",
            a.HasFlag(FatAttributes.System) ? "S" : "-",
            a.HasFlag(FatAttributes.Archive) ? "A" : "-");
        return new VolumeItem(e.Name, e.ShortName, e.Path, e.IsDirectory, e.Size, e.Modified, attrs);
    }

    public override IReadOnlyList<VolumeItem> List(string path) => Fs.List(path).Select(ToItem).ToList();
    public override VolumeItem? Find(string path) => Fs.Find(path) is { } e ? ToItem(e) : null;
    public override byte[] ReadFile(string path) => Fs.ReadFile(path);
    public override void WriteFile(string path, byte[] data, DateTime? modified) => Fs.WriteFile(path, data, modified);
    public override void CreateDirectory(string path, DateTime? modified) => Fs.CreateDirectory(path, modified);
    public override void Delete(string path) => Fs.Delete(path, recursive: true);
    public override void Rename(string path, string newName) => Fs.Rename(path, newName);

    public FatEntry? FindEntry(string path) => Fs.Find(path);

    public override string? ValidateName(string name)
    {
        name = name.Trim();
        if (!ShortNameGenerator.IsValidLongName(name)) return "Names cannot be empty or contain \\ / : * ? \" < > |";
        if (FileSystem is { UseLongNames: false } && !ShortNameGenerator.IsValidShortName(name.ToUpperInvariant()))
            return "Long names are off for this disk; use an 8.3 name.";
        return null;
    }

    public override (string Text, double Percent)? Space => FileSystem is { } fs
        ? ($"{fs.FreeBytes:N0} bytes free of {fs.TotalBytes:N0}", fs.TotalBytes == 0 ? 0 : 100.0 * (fs.TotalBytes - fs.FreeBytes) / fs.TotalBytes)
        : null;

    // ------------------------------------------------------------------ info and checks

    public override DiagnosticReport Check() => Fat12Checker.Check(Image);

    public override IEnumerable<InfoRow> InfoRows()
    {
        yield return new InfoRow("Image", "File", FileName);
        yield return new InfoRow("Image", "Container", Image.SourceFormat);
        yield return new InfoRow("Image", "Size", $"{Image.Length:N0} bytes ({Image.SectorCount:N0} sectors)");
        yield return new InfoRow("Image", "Matches format", StandardFormats.FromSize(Image.Length)?.Name ?? "none (non-standard size)");
        if (Image.Geometry is { } g) yield return new InfoRow("Image", "Geometry", g.ToString());

        if (FileSystem is not { } fs)
        {
            yield return new InfoRow("File system", "Status", "Not mounted: " + string.Join(" ", MountProblems));
            yield break;
        }

        var b = fs.Bpb;
        yield return new InfoRow("File system", "Type", fs.BpbInferred ? "FAT12 (no BPB — inferred from media byte)" : "FAT12");
        yield return new InfoRow("File system", "Volume label", fs.VolumeLabel.Length > 0 ? fs.VolumeLabel : "(none)");
        if (b.HasExtendedBpb) yield return new InfoRow("File system", "Serial number", $"{b.VolumeId >> 16:X4}-{b.VolumeId & 0xFFFF:X4}");
        yield return new InfoRow("File system", "Total space", $"{fs.TotalBytes:N0} bytes");
        yield return new InfoRow("File system", "Free space", $"{fs.FreeBytes:N0} bytes");
        yield return new InfoRow("File system", "Clusters", $"{fs.Fat.ClusterCount:N0} × {fs.ClusterSize:N0} bytes");
        yield return new InfoRow("File system", "Long file names", fs.UseLongNames ? "written for non-8.3 names" : "off (8.3 names only)");

        const string bs = "Boot sector (BPB)";
        yield return new InfoRow(bs, "OEM name", b.OemName);
        yield return new InfoRow(bs, "Bytes per sector", b.BytesPerSector.ToString());
        yield return new InfoRow(bs, "Sectors per cluster", b.SectorsPerCluster.ToString());
        yield return new InfoRow(bs, "Reserved sectors", b.ReservedSectors.ToString());
        yield return new InfoRow(bs, "FATs", $"{b.NumberOfFats} × {b.SectorsPerFat} sectors");
        yield return new InfoRow(bs, "Root directory", $"{b.RootEntries} entries ({b.RootDirSectors} sectors)");
        yield return new InfoRow(bs, "Total sectors", b.TotalSectors.ToString("N0"));
        yield return new InfoRow(bs, "Media descriptor", $"{b.MediaDescriptor:X2}h");
        yield return new InfoRow(bs, "Sectors per track", b.SectorsPerTrack.ToString());
        yield return new InfoRow(bs, "Heads", b.Heads.ToString());
        yield return new InfoRow(bs, "Hidden sectors", b.HiddenSectors.ToString());
        if (b.HasExtendedBpb)
        {
            yield return new InfoRow(bs, "Drive number", $"{b.DriveNumber:X2}h");
            yield return new InfoRow(bs, "BPB label", b.VolumeLabel);
            yield return new InfoRow(bs, "FS type string", b.FileSystemType);
        }
        yield return new InfoRow(bs, "Boot signature 55AA", b.HasBootSignature ? "present" : "missing");

        yield return new InfoRow("Layout", "FAT #1", $"sectors {b.FirstFatSector}–{b.FirstFatSector + b.SectorsPerFat - 1}");
        yield return new InfoRow("Layout", "Root directory", $"sectors {b.FirstRootDirSector}–{b.FirstDataSector - 1}");
        yield return new InfoRow("Layout", "Data area", $"sectors {b.FirstDataSector}–{b.TotalSectors - 1}");
    }

    // ------------------------------------------------------------------ sectors

    public override int SectorSize => Image.BytesPerSector;
    public override long SectorCount => Image.SectorCount;
    public override byte[] ReadSector(long lba) => Image.ReadSector(lba);

    public override string DescribeSector(long lba)
    {
        if (FileSystem is null) return lba == 0 ? "Boot sector" : "File system not mounted";
        _map ??= new DiskMap(FileSystem);
        return _map.Describe(lba);
    }

    public override string? ChsText(long lba)
    {
        var g = Image.Geometry ?? FileSystem?.Bpb.ToGeometry();
        if (g is null) return null;
        var (c, h, s) = g.LbaToChs(lba);
        return $"C/H/S {c}/{h}/{s}";
    }

    public override IReadOnlyList<(string Label, long Lba)> Bookmarks => FileSystem is { } fs
        ? [("Boot", 0), ("FAT", fs.Bpb.FirstFatSector), ("Root dir", fs.Bpb.FirstRootDirSector), ("Data", fs.Bpb.FirstDataSector)]
        : [("Boot", 0)];

    public override long? DataLba(string path) =>
        FileSystem?.Find(path) is { FirstCluster: > 0 } e ? FileSystem.ClusterToLba(e.FirstCluster) : null;

    public override long? ClusterToLba(int cluster) => FileSystem?.ClusterToLba(cluster);

    // ------------------------------------------------------------------ saving

    public static readonly SaveFormat RawFormat = new("raw", "Raw floppy image (.img / .ima / .vfd / .flp)",
        "A plain sector dump, used by emulators, Gotek/FlashFloppy and WinImage. The extension does not change the content.",
        "img", new FilePickerFileType("Raw floppy image") { Patterns = ["*.img", "*.ima", "*.vfd", "*.flp"] });

    public override IReadOnlyList<SaveFormat> SaveFormats => [RawFormat];

    /// <summary>Only raw images are written back to their original file (IMD is saved as raw).</summary>
    public override bool CanSaveInPlace => File is not null && Image.SourceFormat == "Raw";

    public override async Task SaveAsync(SaveFormat format, Stream output, string outputName, Func<string, Task<Stream>> openCompanion)
    {
        await output.WriteAsync(Image.Data);
        IsDirty = false;
    }
}
