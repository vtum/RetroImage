using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RetroImage.Core.Images;
using RetroImage.Core.Operations;
using RetroImage.UI.Models;
using RetroImage.UI.Services;
using RetroImage.UI.ViewModels.Dialogs;

namespace RetroImage.UI.ViewModels;

public sealed class FileItemViewModel(VolumeItem item)
{
    public VolumeItem Item { get; } = item;
    public string Name => Item.Name;
    public string AltName => Item.AltName;
    public string Path => Item.Path;
    public bool IsDirectory => Item.IsDirectory;
    public long SortSize => IsDirectory ? -1 : Item.Size;
    public string SizeText => IsDirectory ? "<DIR>" : Item.Size.ToString("N0");
    public DateTime SortModified => Item.Modified ?? DateTime.MinValue;
    public string ModifiedText => Item.Modified?.ToString("yyyy-MM-dd HH:mm") ?? "(invalid)";
    public string AttributesText => Item.AttributesText;
}

public sealed partial class FolderNodeViewModel(string name, string path) : ObservableObject
{
    public string Name { get; } = name;
    public string Path { get; } = path;
    public ObservableCollection<FolderNodeViewModel> Children { get; } = [];

    [ObservableProperty]
    private bool _isExpanded = true;
}

/// <summary>Explorer-style view of the image: folder tree, file list and file operations.</summary>
public sealed partial class FileBrowserViewModel(MainViewModel main) : ViewModelBase
{
    private bool _syncingTree;

    public ObservableCollection<FolderNodeViewModel> Folders { get; } = [];
    public ObservableCollection<FileItemViewModel> Items { get; } = [];

    /// <summary>Kept in sync by the view (DataGrid.SelectedItems is not bindable).</summary>
    public List<FileItemViewModel> SelectedItems { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpCommand))]
    private string _currentPath = "/";

    [ObservableProperty]
    private FolderNodeViewModel? _selectedFolder;

    [ObservableProperty]
    private string _itemsSummary = "";

    [ObservableProperty]
    private string _altNameHeader = "8.3 name";

    private VolumeDocument? Doc => main.Document is { IsMounted: true } d ? d : null;

    partial void OnSelectedFolderChanged(FolderNodeViewModel? value)
    {
        if (!_syncingTree && value is not null && value.Path != CurrentPath) Navigate(value.Path);
    }

    public void Reset()
    {
        CurrentPath = "/";
        Refresh();
    }

    public void Refresh()
    {
        Items.Clear();
        Folders.Clear();
        SelectedItems.Clear();
        var doc = Doc;
        if (doc is null)
        {
            ItemsSummary = "";
            return;
        }
        AltNameHeader = doc.AltNameHeader;

        var root = new FolderNodeViewModel(doc.RootLabel, "/");
        try
        {
            BuildTree(doc, root, depth: 0);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentOutOfRangeException)
        {
            // Damaged directories: show what could be read.
        }
        Folders.Add(root);

        if (!doc.Exists(CurrentPath)) CurrentPath = "/";
        try
        {
            foreach (var e in doc.List(CurrentPath).OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
                Items.Add(new FileItemViewModel(e));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentOutOfRangeException)
        {
            main.Status = $"Could not read {CurrentPath}: {ex.Message}";
        }

        long bytes = Items.Where(i => !i.IsDirectory).Sum(i => i.Item.Size);
        int dirs = Items.Count(i => i.IsDirectory);
        ItemsSummary = $"{Items.Count - dirs} file(s), {dirs} folder(s), {bytes:N0} bytes";

        _syncingTree = true;
        SelectedFolder = FindNode(root, CurrentPath);
        _syncingTree = false;
    }

    private static void BuildTree(VolumeDocument doc, FolderNodeViewModel node, int depth)
    {
        if (depth > 32) return; // guards against directory loops in damaged images
        foreach (var dir in doc.List(node.Path).Where(e => e.IsDirectory).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            var child = new FolderNodeViewModel(dir.Name, dir.Path) { IsExpanded = depth < 1 };
            node.Children.Add(child);
            BuildTree(doc, child, depth + 1);
        }
    }

    private static FolderNodeViewModel? FindNode(FolderNodeViewModel node, string path)
    {
        if (string.Equals(node.Path, path, StringComparison.OrdinalIgnoreCase)) return node;
        foreach (var c in node.Children)
            if (FindNode(c, path) is { } found) return found;
        return null;
    }

    public void Navigate(string path)
    {
        CurrentPath = "/" + string.Join('/', path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries));
        Refresh();
    }

    private bool CanGoUp => CurrentPath != "/";

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private void Up()
    {
        int slash = CurrentPath.LastIndexOf('/');
        Navigate(slash <= 0 ? "/" : CurrentPath[..slash]);
    }

    /// <summary>Double-click: enter directories, extract files.</summary>
    public async Task OpenItemAsync(FileItemViewModel item)
    {
        if (item.IsDirectory) Navigate(item.Path);
        else
        {
            SelectedItems.Clear();
            SelectedItems.Add(item);
            await ExtractCommand.ExecuteAsync(null);
        }
    }

    // ------------------------------------------------------------------ adding files

    [RelayCommand]
    private Task AddFiles() => main.RunSafeAsync("Add files", async () =>
    {
        if (main.Storage is null || Doc is null) return;
        var files = await main.Storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Add files", AllowMultiple = true });
        if (files.Count > 0) await ImportAsync(files);
    });

    [RelayCommand]
    private Task AddFolder() => main.RunSafeAsync("Add folder", async () =>
    {
        if (main.Storage is null || Doc is null) return;
        var folders = await main.Storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Add folder" });
        if (folders.Count > 0) await ImportAsync(folders);
    });

    /// <summary>Copies files/folders (from pickers or drag and drop) into the current directory.</summary>
    public async Task ImportAsync(IEnumerable<IStorageItem> storageItems)
    {
        var doc = Doc;
        if (doc is null) return;
        var items = await StorageHelpers.CollectAsync(storageItems);
        await ImportItemsAsync(doc, items);
    }

    private async Task ImportItemsAsync(VolumeDocument doc, List<SourceItem> items)
    {
        string basePath = CurrentPath.TrimEnd('/');
        var conflicts = items.Where(i => !i.IsDirectory && doc.Find(basePath + "/" + i.RelativePath) is { IsDirectory: false }).ToList();
        if (conflicts.Count > 0 &&
            !await main.ConfirmAsync("Replace files?", $"{conflicts.Count} file(s) already exist (e.g. {conflicts[0].RelativePath}). Replace them?", "Replace", "Cancel"))
            return;

        var failures = new List<string>();
        int added = 0;
        foreach (var item in items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenBy(i => i.RelativePath.Count(c => c == '/')))
        {
            string path = basePath + "/" + item.RelativePath;
            try
            {
                int slash = path.LastIndexOf('/');
                if (slash > 0) doc.CreateDirectories(path[..slash]);
                if (item.IsDirectory)
                {
                    if (!doc.Exists(path)) doc.CreateDirectory(path, item.Modified);
                }
                else
                {
                    doc.WriteFile(path, item.Content!, item.Modified);
                    added++;
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException)
            {
                failures.Add($"{item.RelativePath}: {ex.Message}");
            }
        }
        main.NotifyDocumentChanged();
        main.Status = $"Added {added} file(s) to {CurrentPath}.";
        if (failures.Count > 0)
            await main.ShowMessageAsync("Some items could not be added",
                string.Join("\n", failures.Take(30)) + (failures.Count > 30 ? "\n…" : ""), isError: true);
    }

    /// <summary>Handles a drop: images open as documents (when nothing is open), everything else is imported.</summary>
    public async Task HandleDropAsync(IReadOnlyList<IStorageItem> dropped)
    {
        await main.RunSafeAsync("Drop", async () =>
        {
            var files = dropped.OfType<IStorageFile>().ToList();
            bool allImages = files.Count == dropped.Count && files.Count > 0 && files.All(f => IsImageFile(f.Name)) &&
                             (files.Count == 1 || files.Any(f => Ext(f.Name) is "cue" or "mds" or "ccd"));
            if (main.Document is null)
            {
                if (allImages) await main.OpenFilesAsync(files);
                else await main.BuildFloppyFromItemsAsync(await StorageHelpers.CollectAsync(dropped), "dropped");
                return;
            }
            if (Doc is null)
            {
                await main.ShowMessageAsync("Drop", "The file system of this image is not readable. See Check disk.");
                return;
            }
            await ImportAsync(dropped);
        });
    }

    private static string Ext(string name) => System.IO.Path.GetExtension(name).TrimStart('.').ToLowerInvariant();

    private static bool IsImageFile(string name) =>
        ImageLoader.SupportedExtensions.Contains(Ext(name)) || StorageHelpers.CdExtensions.Contains(Ext(name));

    // ------------------------------------------------------------------ extracting

    [RelayCommand]
    private Task Extract() => main.RunSafeAsync("Extract", async () =>
    {
        var doc = Doc;
        if (doc is null || main.Storage is null) return;
        var selection = SelectedItems.Count > 0 ? SelectedItems.ToList() : Items.ToList();
        if (selection.Count == 0) return;

        if (selection is [{ IsDirectory: false } single])
        {
            var data = doc.ReadFile(single.Path);
            if (main.Storage.CanSave && !Platform.Services.PreferDownloads)
            {
                var file = await main.Storage.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Extract file",
                    SuggestedFileName = single.Name,
                    ShowOverwritePrompt = true,
                });
                if (file is null) return;
                await StorageHelpers.WriteAllBytesAsync(file, data);
            }
            else
            {
                await Platform.Services.DownloadAsync(single.Name, data);
            }
            main.Status = $"Extracted {single.Name} ({data.Length:N0} bytes).";
            return;
        }

        if (main.Storage.CanPickFolder)
        {
            var folders = await main.Storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Extract to folder" });
            if (folders.Count == 0) return;
            int count = 0;
            foreach (var item in selection) count += await ExtractToAsync(doc, item.Item, folders[0]);
            main.Status = $"Extracted {count} file(s) to {folders[0].Name}.";
        }
        else
        {
            // No folder access (some browsers): download files one by one.
            int count = 0;
            foreach (var item in selection.Where(i => !i.IsDirectory))
            {
                await Platform.Services.DownloadAsync(item.Name, doc.ReadFile(item.Path));
                count++;
            }
            main.Status = $"Downloaded {count} file(s). Folders need a browser with folder access (Chrome, Edge).";
        }
    });

    private static async Task<int> ExtractToAsync(VolumeDocument doc, VolumeItem entry, IStorageFolder target)
    {
        if (!entry.IsDirectory)
        {
            var file = await target.CreateFileAsync(entry.Name) ?? throw new IOException($"Cannot create {entry.Name}.");
            await StorageHelpers.WriteAllBytesAsync(file, doc.ReadFile(entry.Path));
            return 1;
        }
        var folder = await target.CreateFolderAsync(entry.Name) ?? throw new IOException($"Cannot create folder {entry.Name}.");
        int count = 0;
        foreach (var child in doc.List(entry.Path)) count += await ExtractToAsync(doc, child, folder);
        return count;
    }

    // ------------------------------------------------------------------ editing

    [RelayCommand]
    private Task NewFolder() => main.RunSafeAsync("New folder", async () =>
    {
        var doc = Doc;
        if (doc is null) return;
        var dlg = new InputDialogViewModel("New folder", "Folder name:", doc is IsoDocument ? "New folder" : "NEWDIR", doc.ValidateName);
        if (!await main.ShowDialogAsync(dlg)) return;
        doc.CreateDirectory(CurrentPath.TrimEnd('/') + "/" + dlg.Text.Trim(), null);
        main.NotifyDocumentChanged();
    });

    [RelayCommand]
    private Task Rename() => main.RunSafeAsync("Rename", async () =>
    {
        var doc = Doc;
        if (doc is null || SelectedItems.Count != 1) return;
        var item = SelectedItems[0];
        var dlg = new InputDialogViewModel("Rename", $"New name for {item.Name}:", item.Name, doc.ValidateName);
        if (!await main.ShowDialogAsync(dlg)) return;
        doc.Rename(item.Path, dlg.Text.Trim());
        main.NotifyDocumentChanged();
    });

    [RelayCommand]
    private Task Delete() => main.RunSafeAsync("Delete", async () =>
    {
        var doc = Doc;
        if (doc is null || SelectedItems.Count == 0) return;
        var selection = SelectedItems.ToList();
        string what = selection.Count == 1 ? selection[0].Name : $"{selection.Count} items";
        bool hasDirs = selection.Any(s => s.IsDirectory);
        if (!await main.ConfirmAsync("Delete", $"Delete {what}{(hasDirs ? " (folders with all their contents)" : "")}?", "Delete", "Cancel"))
            return;
        foreach (var item in selection) doc.Delete(item.Path);
        main.NotifyDocumentChanged();
        main.Status = $"Deleted {what}.";
    });

    [RelayCommand]
    private Task Properties() => main.RunSafeAsync("Properties", async () =>
    {
        if (SelectedItems.Count != 1) return;
        var item = SelectedItems[0];
        switch (Doc)
        {
            case FloppyDocument floppy when floppy.FindEntry(item.Path) is { } entry:
            {
                var dlg = new PropertiesDialogViewModel(entry, floppy.FileSystem!.Fat.GetChain(entry.FirstCluster));
                if (!await main.ShowDialogAsync(dlg)) return;
                floppy.FileSystem.SetAttributes(entry.Path, dlg.Attributes);
                floppy.FileSystem.SetModified(entry.Path, dlg.Modified);
                main.NotifyDocumentChanged();
                break;
            }
            case IsoDocument iso:
            {
                bool hidden = item.AttributesText.Contains('H');
                string iso9660 = item.AltName.Length > 0 ? item.AltName : "(assigned when saved)";
                var dlg = new ConfirmDialogViewModel($"Properties — {item.Name}",
                    $"{(item.IsDirectory ? "Directory" : $"File, {item.Item.Size:N0} bytes")}\nISO 9660 name: {iso9660}\nDate: {item.ModifiedText}\n\n" +
                    $"The entry is {(hidden ? "hidden" : "visible")} in directory listings.",
                    hidden ? "Make visible" : "Hide", "Close");
                if (!await main.ShowDialogAsync(dlg)) return;
                iso.SetHidden(item.Path, !hidden);
                main.NotifyDocumentChanged();
                break;
            }
        }
    });

    [RelayCommand]
    private void ShowInSectors()
    {
        if (SelectedItems.Count != 1 || Doc is not { } doc) return;
        var item = SelectedItems[0];
        if (doc.DataLba(item.Path) is not long lba)
        {
            main.Status = doc is IsoDocument
                ? $"{item.Name} has no data on the disc yet (new or empty file); save the image first."
                : $"{item.Name} has no data clusters.";
            return;
        }
        main.Sectors.GoTo(lba);
        main.SelectedTab = (int)MainTab.Sectors;
    }
}
