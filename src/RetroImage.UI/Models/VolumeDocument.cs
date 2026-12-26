using Avalonia.Platform.Storage;
using RetroImage.Core.Diagnostics;
using RetroImage.UI.ViewModels;

namespace RetroImage.UI.Models;

/// <summary>A file or folder as shown in the file browser, independent of the file system.</summary>
public sealed record VolumeItem(
    string Name,
    string AltName,
    string Path,
    bool IsDirectory,
    long Size,
    DateTime? Modified,
    string AttributesText);

/// <summary>
/// An open image (floppy or CD) as seen by the UI: a browsable/editable file tree,
/// information rows, a checker and raw sector access.
/// </summary>
public abstract class VolumeDocument
{
    protected VolumeDocument(string fileName, IStorageFile? file)
    {
        FileName = fileName;
        File = file;
    }

    public string FileName { get; set; }

    /// <summary>The file the image was loaded from / last saved to (null for new images).</summary>
    public IStorageFile? File { get; set; }

    /// <summary>Local files the image is still being read from (desktop); saving over them needs care.</summary>
    public List<string> SourcePaths { get; } = [];

    /// <summary>"Floppy disk" or "CD image".</summary>
    public abstract string KindName { get; }

    public abstract bool IsDirty { get; set; }

    /// <summary>False when the file system is too damaged to browse (checker and sectors still work).</summary>
    public abstract bool IsMounted { get; }

    public abstract string RootLabel { get; }

    /// <summary>Header of the second name column ("8.3 name" / "ISO 9660 name").</summary>
    public abstract string AltNameHeader { get; }

    // ------------------------------------------------------------------ file tree

    public abstract IReadOnlyList<VolumeItem> List(string path);
    public abstract VolumeItem? Find(string path);
    public bool Exists(string path) => path.Trim('/').Length == 0 || Find(path) is not null;
    public abstract byte[] ReadFile(string path);
    public abstract void WriteFile(string path, byte[] data, DateTime? modified);
    public abstract void CreateDirectory(string path, DateTime? modified);
    public abstract void Delete(string path);
    public abstract void Rename(string path, string newName);

    /// <summary>Returns an error message when <paramref name="name"/> cannot be used for a new entry.</summary>
    public abstract string? ValidateName(string name);

    public void CreateDirectories(string path)
    {
        string current = "";
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + part;
            var e = Find(current);
            if (e is null) CreateDirectory(current, null);
            else if (!e.IsDirectory) throw new IOException($"{current} exists and is not a directory.");
        }
    }

    /// <summary>Status bar space summary and fill percentage, or null when unknown.</summary>
    public abstract (string Text, double Percent)? Space { get; }

    // ------------------------------------------------------------------ info and checks

    public abstract IEnumerable<InfoRow> InfoRows();
    public abstract DiagnosticReport Check();

    /// <summary>Called after repairs or rebuilds so cached state is re-read.</summary>
    public virtual void Refresh() { }

    // ------------------------------------------------------------------ sectors

    public abstract int SectorSize { get; }
    public abstract long SectorCount { get; }
    public abstract byte[] ReadSector(long lba);
    public abstract string DescribeSector(long lba);
    public virtual string? ChsText(long lba) => null;
    public abstract IReadOnlyList<(string Label, long Lba)> Bookmarks { get; }

    /// <summary>First sector of a file's data, if known.</summary>
    public abstract long? DataLba(string path);

    /// <summary>Cluster → sector for "c123" navigation (floppies only).</summary>
    public virtual long? ClusterToLba(int cluster) => null;

    /// <summary>Note shown above the sector view (e.g. "showing the image as last saved").</summary>
    public virtual string? SectorViewNote => null;

    // ------------------------------------------------------------------ saving

    /// <summary>Formats this image can be saved (converted) to; the first is the default.</summary>
    public abstract IReadOnlyList<SaveFormat> SaveFormats { get; }

    /// <summary>True when Save can overwrite the original file in its own format.</summary>
    public abstract bool CanSaveInPlace { get; }

    /// <summary>
    /// Writes the image in <paramref name="format"/>. <paramref name="openCompanion"/>
    /// opens additional files the format needs (the .bin of a BIN/CUE pair).
    /// Implementations may rebuild (ISO) and reload their own state.
    /// </summary>
    public abstract Task SaveAsync(SaveFormat format, Stream output, string outputName, Func<string, Task<Stream>> openCompanion);
}

/// <summary>An output format offered by Save as.</summary>
public sealed record SaveFormat(string Id, string Name, string Description, string Extension, FilePickerFileType FileType, string? CompanionExtension = null);
