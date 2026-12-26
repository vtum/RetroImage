using Avalonia.Platform.Storage;
using RetroImage.Core.Diagnostics;
using RetroImage.Core.FileSystems.Iso9660;
using RetroImage.Core.Optical;
using RetroImage.UI.Services;
using RetroImage.UI.ViewModels;

namespace RetroImage.UI.Models;

/// <summary>
/// A CD image. ISO 9660 cannot be edited in place, so edits go to a file tree and
/// the image is rebuilt from it on save. Sector view and checks use the image as
/// last loaded/saved.
/// </summary>
public sealed class IsoDocument : VolumeDocument
{
    /// <summary>An 80-minute CD-R (360,000 sectors).</summary>
    public const long CdCapacity = 737_280_000;

    private IsoDiskMap? _map;
    private bool _dirty;

    private IsoDocument(string fileName, IStorageFile? file, IsoTreeNode tree, IsoBuildOptions options) : base(fileName, file)
    {
        Tree = tree;
        Options = options;
    }

    /// <summary>Opens an existing CD image.</summary>
    public static IsoDocument Open(OpticalImage source, string fileName, IStorageFile? file)
    {
        var doc = new IsoDocument(fileName, file, IsoTreeNode.CreateRoot(), new IsoBuildOptions());
        doc.Load(source);
        return doc;
    }

    /// <summary>A new, unsaved CD image.</summary>
    public static IsoDocument CreateNew(IsoTreeNode tree, IsoBuildOptions options, string fileName) =>
        new(fileName, null, tree, options) { _dirty = true };

    public OpticalImage? Source { get; private set; }
    public IsoVolume? Volume { get; private set; }
    public string? MountError { get; private set; }
    public IsoTreeNode Tree { get; private set; }
    public IsoBuildOptions Options { get; set; }
    public List<string> LastBuildWarnings { get; } = [];

    /// <summary>The source had Rock Ridge data, which a rebuild does not write.</summary>
    public bool SourceHadRockRidge => Volume?.HasRockRidge ?? false;

    public override string KindName => "CD image";
    public override bool IsDirty { get => _dirty; set => _dirty = value; }
    public override bool IsMounted => Volume is not null || Source is null;
    public override string AltNameHeader => "ISO 9660 name";

    public override string RootLabel =>
        string.IsNullOrWhiteSpace(Options.VolumeId) ? "CD" : $"CD [{Options.VolumeId}]";

    private void Load(OpticalImage source)
    {
        Source = source;
        _map = null;
        if (!IsoVolume.TryOpen(source.Data, out var volume, out var error))
        {
            Volume = null;
            MountError = error;
            Tree = IsoTreeNode.CreateRoot();
            return;
        }
        Volume = volume!;
        MountError = null;
        Tree = IsoTreeNode.FromVolume(Volume);
        Options = OptionsFrom(Volume);
    }

    /// <summary>Build settings that reproduce the loaded volume as closely as possible.</summary>
    private static IsoBuildOptions OptionsFrom(IsoVolume v)
    {
        var p = v.Primary;
        bool level1 = true;
        try
        {
            var primary = IsoVolume.Open(v.Source, IsoNameSpace.Iso9660);
            level1 = primary.EnumerateAll().Take(100_000).All(e => IsoNames.IsValid(e.IsoName, e.IsDirectory, IsoInterchangeLevel.Level1));
        }
        catch (InvalidDataException)
        {
        }

        IsoBootOptions? boot = null;
        if (v.Boot?.Entries.FirstOrDefault(e => e.Bootable) is { } entry)
        {
            try
            {
                boot = new IsoBootOptions
                {
                    Image = v.ReadBootImage(entry),
                    Media = entry.Media,
                    LoadSegment = entry.LoadSegment,
                    LoadSectors = entry.Media == BootMediaType.NoEmulation ? entry.SectorCount : null,
                };
            }
            catch (IOException)
            {
            }
        }

        return new IsoBuildOptions
        {
            VolumeId = p.VolumeId,
            SystemId = p.SystemId,
            VolumeSetId = p.VolumeSetId,
            PublisherId = p.PublisherId,
            PreparerId = p.PreparerId,
            ApplicationId = p.ApplicationId,
            Level = level1 ? IsoInterchangeLevel.Level1 : IsoInterchangeLevel.Level2,
            Joliet = v.Joliet is not null,
            Boot = boot,
        };
    }

    // ------------------------------------------------------------------ file tree

    private static VolumeItem ToItem(IsoTreeNode n) => new(
        n.Name,
        n.PreferredIsoName is { } iso ? IsoVolume.StripVersion(iso) : "",
        n.Path,
        n.IsDirectory,
        n.Size,
        n.Modified.LocalDateTime,
        n.Hidden ? "H" : "-");

    private IsoTreeNode Node(string path) => Tree.Find(path) ?? throw new FileNotFoundException($"Not found: {path}");

    public override IReadOnlyList<VolumeItem> List(string path) => Tree.GetDirectory(path).Children.Select(ToItem).ToList();
    public override VolumeItem? Find(string path) => Tree.Find(path) is { } n && n != Tree ? ToItem(n) : null;

    public override byte[] ReadFile(string path)
    {
        var node = Node(path);
        if (node.IsDirectory) throw new IOException($"{path} is a directory.");
        return node.Content?.ReadAll() ?? [];
    }

    public override void WriteFile(string path, byte[] data, DateTime? modified)
    {
        Tree.SetFile(path, new BytesFileData(data), modified is { } m ? new DateTimeOffset(m) : null);
        _dirty = true;
    }

    public override void CreateDirectory(string path, DateTime? modified)
    {
        int slash = path.TrimEnd('/').LastIndexOf('/');
        var parent = Tree.GetDirectory(slash <= 0 ? "/" : path[..slash]);
        parent.AddChild(new IsoTreeNode(path[(slash + 1)..], true) { Modified = modified is { } m ? new DateTimeOffset(m) : DateTimeOffset.Now });
        _dirty = true;
    }

    public override void Delete(string path)
    {
        Node(path).Remove();
        _dirty = true;
    }

    public override void Rename(string path, string newName)
    {
        var node = Node(path);
        if (node.Parent!.Children.Any(c => c != node && string.Equals(c.Name, newName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"An entry named {newName} already exists.");
        node.Name = newName;
        node.PreferredIsoName = null; // a new name gets a new ISO 9660 name
        _dirty = true;
    }

    public void SetHidden(string path, bool hidden)
    {
        Node(path).Hidden = hidden;
        _dirty = true;
    }

    public override string? ValidateName(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name is "." or "..") return "Enter a name.";
        if (name.IndexOfAny(['*', '/', ':', ';', '?', '\\', '"', '<', '>', '|']) >= 0)
            return "Names on a CD cannot contain * / : ; ? \\ \" < > |";
        if (Options.Joliet && name.Length > IsoNames.JolietMaxChars)
            return $"Joliet names are limited to {IsoNames.JolietMaxChars} characters.";
        return null;
    }

    public long EstimatedSize()
    {
        try
        {
            return IsoBuilder.Measure(Tree, Options).TotalBytes;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            return Tree.Descendants().Sum(n => n.Size);
        }
    }

    public override (string Text, double Percent)? Space
    {
        get
        {
            // Unchanged images are copied as they are; only a rebuild has a new size.
            long size = NeedsRebuild ? EstimatedSize() : Source!.DataTrack.Frames * 2048L;
            string text = $"{size / 1_048_576.0:N1} MB of 700 MB CD" + (size > CdCapacity ? " — too large for a CD-R" : "");
            return (text, Math.Min(100, 100.0 * size / CdCapacity));
        }
    }

    // ------------------------------------------------------------------ info and checks

    public override IEnumerable<InfoRow> InfoRows()
    {
        yield return new InfoRow("Image", "File", FileName);
        if (Source is { } src)
        {
            yield return new InfoRow("Image", "Container", src.SourceFormat);
            if (src.Chd is { } chd)
                yield return new InfoRow("Image", "CHD", $"version {chd.Version}, codecs {string.Join(", ", chd.CodecNames)}, {chd.HunkCount:N0} hunks of {chd.HunkBytes:N0} bytes");
            yield return new InfoRow("Image", "Data track size", $"{src.Data.SectorCount:N0} sectors ({src.Data.SectorCount * 2048:N0} bytes)");
            foreach (var t in src.Tracks)
                yield return new InfoRow("Image", $"Track {t.Number}", $"{t.Type}{(t.Frames > 0 ? $", {t.Frames:N0} frames" : "")} — {t.Location}");
        }
        else
        {
            yield return new InfoRow("Image", "Container", "new (not saved yet)");
        }
        if (IsDirty) yield return new InfoRow("Image", "Unsaved changes", "the image is rebuilt from the file list when you save");

        if (Volume is { } v)
        {
            var p = v.Primary;
            const string vol = "Volume (as loaded)";
            yield return new InfoRow(vol, "Volume ID", p.VolumeId.Length > 0 ? p.VolumeId : "(none)");
            if (v.Joliet is { } j && j.VolumeId != p.VolumeId) yield return new InfoRow(vol, "Joliet volume ID", j.VolumeId);
            yield return new InfoRow(vol, "System ID", p.SystemId);
            yield return new InfoRow(vol, "Publisher", p.PublisherId);
            yield return new InfoRow(vol, "Data preparer", p.PreparerId);
            yield return new InfoRow(vol, "Application", p.ApplicationId);
            if (p.VolumeSetId.Length > 0) yield return new InfoRow(vol, "Volume set", p.VolumeSetId);
            if (p.VolumeSetSize > 1) yield return new InfoRow(vol, "Disc", $"{p.VolumeSequenceNumber} of {p.VolumeSetSize}");
            yield return new InfoRow(vol, "Volume size", $"{p.VolumeSpaceSize:N0} sectors ({p.VolumeSpaceSize * 2048:N0} bytes)");
            yield return new InfoRow(vol, "Created", p.Created?.ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "—");
            yield return new InfoRow(vol, "Modified", p.Modified?.ToString("yyyy-MM-dd HH:mm:ss zzz") ?? "—");
            string ns = "ISO 9660";
            if (v.Joliet is { } jl) ns += $", Joliet level {jl.JolietLevel}";
            if (v.HasRockRidge) ns += ", Rock Ridge";
            yield return new InfoRow(vol, "Name spaces", ns);
            yield return new InfoRow(vol, "Names shown", v.NameSpace switch
            {
                IsoNameSpace.RockRidge => "Rock Ridge (Unix)",
                IsoNameSpace.Joliet => "Joliet (Windows)",
                _ => "ISO 9660 (DOS)",
            });
            if (v.Boot is { } boot)
            {
                int n = 0;
                foreach (var e in boot.Entries)
                    yield return new InfoRow(vol, $"Boot image {++n}", $"{(e.Bootable ? "bootable" : "not bootable")}, {e.PlatformText}, {e.MediaText}, {e.ImageSize(v.Source):N0} bytes at sector {e.LoadRba}");
            }
            else
            {
                yield return new InfoRow(vol, "Bootable", "no");
            }
        }
        else if (MountError is not null)
        {
            yield return new InfoRow("Volume", "Status", "Not readable: " + MountError);
        }

        const string save = "Saved as";
        yield return new InfoRow(save, "Volume ID", Options.VolumeId);
        yield return new InfoRow(save, "ISO 9660 names", Options.Level == IsoInterchangeLevel.Level1
            ? "level 1 (8.3, readable by DOS/MSCDEX)"
            : "level 2 (up to 31 characters, not for DOS)");
        yield return new InfoRow(save, "Joliet (Windows long names)", Options.Joliet ? "yes" : "no");
        yield return new InfoRow(save, "Boot image", Options.Boot is { } b
            ? $"{b.Image.Length:N0} bytes, {b.EffectiveMedia switch { BootMediaType.NoEmulation => "no emulation", BootMediaType.HardDisk => "hard disk emulation", _ => "floppy emulation" }}"
            : "none");
        if (SourceHadRockRidge)
            yield return new InfoRow(save, "Rock Ridge", "not written — Linux will show the Joliet names instead");
        yield return new InfoRow(save, "Estimated size", $"{EstimatedSize():N0} bytes");
    }

    public override DiagnosticReport Check()
    {
        if (!NeedsRebuild) return IsoChecker.Check(Source!);

        // Check what would be written.
        var writer = new ChunkedData.Writer();
        IsoBuilder.Build(Tree, Options, writer);
        var report = IsoChecker.Check(OpticalImage.FromIso(writer.ToChunkedData()));
        report.Findings.Insert(0, new Finding
        {
            Severity = Severity.Info,
            Code = "PREVIEW",
            Message = "There are unsaved changes, so this checks the image as it will be written when you save.",
        });
        return report;
    }

    // ------------------------------------------------------------------ sectors

    public override int SectorSize => 2048;
    public override long SectorCount => Source?.Data.SectorCount ?? 0;
    public override byte[] ReadSector(long lba) => Source!.Data.ReadSector(lba);

    public override string DescribeSector(long lba)
    {
        if (Volume is null) return lba < 16 ? "System area" : "File system not readable";
        _map ??= new IsoDiskMap(Volume);
        return _map.Describe(lba);
    }

    public override string? ChsText(long lba)
    {
        long frame = lba + 150; // data area starts 2 seconds in
        return $"MSF {frame / 75 / 60:D2}:{frame / 75 % 60:D2}:{frame % 75:D2}";
    }

    public override IReadOnlyList<(string Label, long Lba)> Bookmarks =>
        Volume is null ? [("Descriptors", 16)] : IsoDiskMap.Bookmarks(Volume);

    public override long? DataLba(string path) =>
        !_sourceStale && Tree.Find(path)?.Content is VolumeFileData v && v.Entry.Size > 0 ? v.Entry.FirstLba : null;

    public override string? SectorViewNote => Source is null
        ? "This CD image was created here; open the saved file to see its sectors."
        : IsDirty ? "Showing the image as it was opened. Unsaved changes are not shown."
        : _sourceStale ? "Showing the image as it was opened. Open the saved file to see its new layout." : null;

    // ------------------------------------------------------------------ saving

    public static readonly SaveFormat IsoFormat = new("iso", "ISO image (.iso)",
        "The data track as 2048-byte sectors. The most widely supported format; audio tracks are left out.",
        "iso", new FilePickerFileType("ISO 9660 CD image") { Patterns = ["*.iso"] });

    public static readonly SaveFormat BinCueFormat = new("bincue", "BIN/CUE (.cue + .bin)",
        "Raw 2352-byte sectors of every track, including CD audio, plus a .cue track list. Best for games with music tracks.",
        "cue", new FilePickerFileType("Cue sheet (with .bin)") { Patterns = ["*.cue"] }, CompanionExtension: "bin");

    public override IReadOnlyList<SaveFormat> SaveFormats =>
        Source?.HasAudio == true ? [BinCueFormat, IsoFormat] : [IsoFormat, BinCueFormat];

    public override bool CanSaveInPlace => File is not null && Source?.SourceFormat == "ISO";

    public override async Task SaveAsync(SaveFormat format, Stream output, string outputName, Func<string, Task<Stream>> openCompanion)
    {
        // Everything is streamed to the output in ~1 MB blocks; nothing is built in memory.
        // Unchanged images are copied sector for sector (exact conversion); edited ones are rebuilt.
        bool rebuild = NeedsRebuild;
        var tree = Tree;
        var options = Options;
        LastBuildWarnings.Clear();

        if (format == BinCueFormat)
        {
            string binName = Path.ChangeExtension(Path.GetFileName(outputName), ".bin");
            string cue;
            await using (var bin = await openCompanion(binName))
            {
                if (!rebuild)
                {
                    cue = await CdImageWriter.WriteBinCueAsync(Source!, bin, binName);
                }
                else
                {
                    var measured = IsoBuilder.Measure(tree, options);
                    LastBuildWarnings.AddRange(measured.Warnings);
                    var image = Source ?? OpticalImage.FromIso(ChunkedData.FromBytes(new byte[2048]));
                    cue = await CdImageWriter.WriteBinCueAsync(image, bin, binName,
                        replaceDataTrack: (s => IsoBuilder.BuildAsync(tree, options, s), measured.TotalSectors));
                }
            }
            await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(cue));
        }
        else if (rebuild)
        {
            var result = await IsoBuilder.BuildAsync(tree, options, output);
            LastBuildWarnings.AddRange(result.Warnings);
        }
        else
        {
            await CdImageWriter.WriteIsoAsync(Source!, output);
        }

        // The written file is not read back (that would need a second copy in memory); the
        // document keeps reading the original image and remembers that it is out of date.
        if (rebuild) _sourceStale = true;
        _dirty = false;
    }

    private bool _sourceStale;

    /// <summary>True when the output must be rebuilt from the file list rather than copied from the source image.</summary>
    private bool NeedsRebuild => IsDirty || Source is null || _sourceStale;
}
