using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.Geometry;
using RetroImage.UI.ViewModels.Dialogs;

namespace RetroImage.UI.ViewModels;

public sealed record InfoRow(string Group, string Name, string Value);

/// <summary>Image, geometry and BPB details of the open disk.</summary>
public sealed partial class DiskInfoViewModel(MainViewModel main) : ViewModelBase
{
    public ObservableCollection<InfoRow> Rows { get; } = [];

    public void Refresh()
    {
        Rows.Clear();
        var doc = main.Document;
        if (doc is null) return;
        var image = doc.Image;

        void Add(string group, string name, string value) => Rows.Add(new InfoRow(group, name, value));

        Add("Image", "File", doc.FileName);
        Add("Image", "Container", image.SourceFormat);
        Add("Image", "Size", $"{image.Length:N0} bytes ({image.SectorCount:N0} sectors)");
        var std = StandardFormats.FromSize(image.Length);
        Add("Image", "Matches format", std?.Name ?? "none (non-standard size)");
        if (image.Geometry is { } g) Add("Image", "Geometry", g.ToString());

        var fs = doc.FileSystem;
        if (fs is null)
        {
            Add("File system", "Status", "Not mounted: " + string.Join(" ", doc.MountProblems));
            return;
        }

        var b = fs.Bpb;
        Add("File system", "Type", fs.BpbInferred ? "FAT12 (no BPB — inferred from media byte)" : "FAT12");
        Add("File system", "Volume label", fs.VolumeLabel.Length > 0 ? fs.VolumeLabel : "(none)");
        if (b.HasExtendedBpb) Add("File system", "Serial number", $"{b.VolumeId >> 16:X4}-{b.VolumeId & 0xFFFF:X4}");
        Add("File system", "Total space", $"{fs.TotalBytes:N0} bytes");
        Add("File system", "Free space", $"{fs.FreeBytes:N0} bytes");
        Add("File system", "Clusters", $"{fs.Fat.ClusterCount:N0} × {fs.ClusterSize:N0} bytes");
        Add("File system", "Long file names", fs.UseLongNames ? "written for non-8.3 names" : "off (8.3 names only)");

        Add("Boot sector (BPB)", "OEM name", b.OemName);
        Add("Boot sector (BPB)", "Bytes per sector", b.BytesPerSector.ToString());
        Add("Boot sector (BPB)", "Sectors per cluster", b.SectorsPerCluster.ToString());
        Add("Boot sector (BPB)", "Reserved sectors", b.ReservedSectors.ToString());
        Add("Boot sector (BPB)", "FATs", $"{b.NumberOfFats} × {b.SectorsPerFat} sectors");
        Add("Boot sector (BPB)", "Root directory", $"{b.RootEntries} entries ({b.RootDirSectors} sectors)");
        Add("Boot sector (BPB)", "Total sectors", b.TotalSectors.ToString("N0"));
        Add("Boot sector (BPB)", "Media descriptor", $"{b.MediaDescriptor:X2}h");
        Add("Boot sector (BPB)", "Sectors per track", b.SectorsPerTrack.ToString());
        Add("Boot sector (BPB)", "Heads", b.Heads.ToString());
        Add("Boot sector (BPB)", "Hidden sectors", b.HiddenSectors.ToString());
        if (b.HasExtendedBpb)
        {
            Add("Boot sector (BPB)", "Drive number", $"{b.DriveNumber:X2}h");
            Add("Boot sector (BPB)", "BPB label", b.VolumeLabel);
            Add("Boot sector (BPB)", "FS type string", b.FileSystemType);
        }
        Add("Boot sector (BPB)", "Boot signature 55AA", b.HasBootSignature ? "present" : "missing");

        Add("Layout", "FAT #1", $"sectors {b.FirstFatSector}–{b.FirstFatSector + b.SectorsPerFat - 1}");
        Add("Layout", "Root directory", $"sectors {b.FirstRootDirSector}–{b.FirstDataSector - 1}");
        Add("Layout", "Data area", $"sectors {b.FirstDataSector}–{b.TotalSectors - 1}");
    }

    [RelayCommand]
    private Task ChangeLabel() => main.RunSafeAsync("Volume label", async () =>
    {
        var fs = main.Document?.FileSystem;
        if (fs is null) return;
        var dlg = new InputDialogViewModel("Volume label", "Label (up to 11 characters, empty to remove):", fs.VolumeLabel, text =>
        {
            text = text.Trim();
            if (text.Length > 11) return "The label is limited to 11 characters.";
            return text.Any(c => c != ' ' && !ShortNameGenerator.IsValidShortChar(char.ToUpperInvariant(c)))
                ? "The label contains characters DOS does not allow." : null;
        });
        if (!await main.ShowDialogAsync(dlg)) return;
        fs.VolumeLabel = dlg.Text;
        main.NotifyDocumentChanged();
    });

    [RelayCommand]
    private void ToggleLongNames()
    {
        var fs = main.Document?.FileSystem;
        if (fs is null) return;
        fs.UseLongNames = !fs.UseLongNames;
        Refresh();
        main.Status = fs.UseLongNames
            ? "New files get long file names when they are not valid 8.3 names."
            : "New files get 8.3 names only (best for DOS before Windows 95).";
    }
}
