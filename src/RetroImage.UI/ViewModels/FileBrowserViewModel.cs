using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.Images;
using RetroImage.Core.Operations;
using RetroImage.UI.Services;
using RetroImage.UI.ViewModels.Dialogs;

namespace RetroImage.UI.ViewModels;

public sealed class FileItemViewModel(FatEntry entry)
{
    public FatEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public string ShortName => Entry.ShortName;
    public bool IsDirectory => Entry.IsDirectory;
    public string Icon => IsDirectory ? "📁" : "📄";
    public long SortSize => IsDirectory ? -1 : Entry.Size;
    public string SizeText => IsDirectory ? "<DIR>" : Entry.Size.ToString("N0");
    public DateTime SortModified => Entry.Modified ?? DateTime.MinValue;
    public string ModifiedText => Entry.Modified?.ToString("yyyy-MM-dd HH:mm") ?? "(invalid)";

    public string AttributesText
    {
        get
        {
            var a = Entry.Attributes;
            return string.Concat(
                a.HasFlag(FatAttributes.ReadOnly) ? "R" : "-",
                a.HasFlag(FatAttributes.Hidden) ? "H" : "-",
                a.HasFlag(FatAttributes.System) ? "S" : "-",
                a.HasFlag(FatAttributes.Archive) ? "A" : "-");
        }
    }
}

public sealed partial class FolderNodeViewModel(string name, string path) : ObservableObject
{
    public string Name { get; } = name;
    public string Path { get; } = path;
    public ObservableCollection<FolderNodeViewModel> Children { get; } = [];

    [ObservableProperty]
    private bool _isExpanded = true;
}

/// <summary>Explorer-style view of the disk: folder tree, file list and file operations.</summary>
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

    private Fat12FileSystem? Fs => main.Document?.FileSystem;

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
        var fs = Fs;
        if (fs is null)
        {
            ItemsSummary = "";
            return;
        }

        string label = fs.VolumeLabel;
        var root = new FolderNodeViewModel(label.Length > 0 ? $"A:\\ [{label}]" : "A:\\", "/");
        try
        {
            BuildTree(fs, root, depth: 0);
        }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException)
        {
            // Damaged directories: show what could be read.
        }
        Folders.Add(root);

        if (!fs.Exists(CurrentPath)) CurrentPath = "/";
        try
        {
            foreach (var e in fs.List(CurrentPath).OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
                Items.Add(new FileItemViewModel(e));
        }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException)
        {
            main.Status = $"Could not read {CurrentPath}: {ex.Message}";
        }

        long bytes = Items.Where(i => !i.IsDirectory).Sum(i => i.Entry.Size);
        int dirs = Items.Count(i => i.IsDirectory);
        ItemsSummary = $"{Items.Count - dirs} file(s), {dirs} folder(s), {bytes:N0} bytes";

        _syncingTree = true;
        SelectedFolder = FindNode(root, CurrentPath);
        _syncingTree = false;
    }

    private static void BuildTree(Fat12FileSystem fs, FolderNodeViewModel node, int depth)
    {
        if (depth > 32) return; // guards against directory loops in damaged images
        foreach (var dir in fs.List(node.Path).Where(e => e.IsDirectory).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            var child = new FolderNodeViewModel(dir.Name, dir.Path);
            node.Children.Add(child);
            BuildTree(fs, child, depth + 1);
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
        CurrentPath = Fat12FileSystem.NormalizePath(path);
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
        if (item.IsDirectory) Navigate(item.Entry.Path);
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
        if (main.Storage is null || Fs is null) return;
        var files = await main.Storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Add files to disk", AllowMultiple = true });
        if (files.Count > 0) await ImportAsync(files);
    });

    [RelayCommand]
    private Task AddFolder() => main.RunSafeAsync("Add folder", async () =>
    {
        if (main.Storage is null || Fs is null) return;
        var folders = await main.Storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Add folder to disk" });
        if (folders.Count > 0) await ImportAsync(folders);
    });

    /// <summary>Copies files/folders (from pickers or drag and drop) into the current directory.</summary>
    public async Task ImportAsync(IEnumerable<IStorageItem> storageItems)
    {
        var fs = Fs;
        if (fs is null) return;
        var items = await StorageHelpers.CollectAsync(storageItems);
        await ImportItemsAsync(fs, items);
    }

    private async Task ImportItemsAsync(Fat12FileSystem fs, List<SourceItem> items)
    {
        string basePath = CurrentPath.TrimEnd('/');
        var conflicts = items.Where(i => !i.IsDirectory && fs.Find(basePath + "/" + i.RelativePath) is { IsDirectory: false }).ToList();
        if (conflicts.Count > 0 &&
            !await main.ConfirmAsync("Replace files?", $"{conflicts.Count} file(s) already exist on the disk (e.g. {conflicts[0].RelativePath}). Replace them?", "Replace", "Cancel"))
            return;

        var failures = new List<string>();
        int added = 0;
        foreach (var item in items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenBy(i => i.RelativePath.Count(c => c == '/')))
        {
            string path = basePath + "/" + item.RelativePath;
            try
            {
                int slash = path.LastIndexOf('/');
                if (slash > 0) fs.CreateDirectories(path[..slash]);
                if (item.IsDirectory)
                {
                    if (!fs.Exists(path)) fs.CreateDirectory(path, item.Modified);
                }
                else
                {
                    fs.WriteFile(path, item.Content, item.Modified);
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

    /// <summary>Handles a drop: disk images open as documents (when nothing is open), everything else is imported.</summary>
    public async Task HandleDropAsync(IReadOnlyList<IStorageItem> dropped)
    {
        await main.RunSafeAsync("Drop", async () =>
        {
            if (main.Document is null)
            {
                if (dropped is [IStorageFile single] && IsImageFile(single.Name))
                {
                    await main.OpenImageAsync(single.Name, await StorageHelpers.ReadAllBytesAsync(single), single);
                }
                else
                {
                    await main.BuildFromItemsAsync(await StorageHelpers.CollectAsync(dropped), "dropped");
                }
                return;
            }
            if (Fs is null)
            {
                await main.ShowMessageAsync("Drop", "The file system of this image is not mounted. Repair it in Check disk first.");
                return;
            }
            await ImportAsync(dropped);
        });
    }

    private static bool IsImageFile(string name) =>
        ImageLoader.SupportedExtensions.Contains(Path.GetExtension(name).TrimStart('.').ToLowerInvariant());

    // ------------------------------------------------------------------ extracting

    [RelayCommand]
    private Task Extract() => main.RunSafeAsync("Extract", async () =>
    {
        var fs = Fs;
        if (fs is null || main.Storage is null) return;
        var selection = SelectedItems.Count > 0 ? SelectedItems.ToList() : Items.ToList();
        if (selection.Count == 0) return;

        if (selection is [{ IsDirectory: false } single])
        {
            var data = fs.ReadFile(single.Entry.Path);
            if (main.Storage.CanSave)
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
            foreach (var item in selection) count += await ExtractToAsync(fs, item.Entry, folders[0]);
            main.Status = $"Extracted {count} file(s) to {folders[0].Name}.";
        }
        else
        {
            // No folder access (some browsers): download files one by one.
            int count = 0;
            foreach (var item in selection.Where(i => !i.IsDirectory))
            {
                await Platform.Services.DownloadAsync(item.Name, fs.ReadFile(item.Entry.Path));
                count++;
            }
            main.Status = $"Downloaded {count} file(s). Folders need a browser with folder access (Chrome, Edge).";
        }
    });

    private static async Task<int> ExtractToAsync(Fat12FileSystem fs, FatEntry entry, IStorageFolder target)
    {
        if (!entry.IsDirectory)
        {
            var file = await target.CreateFileAsync(entry.Name) ?? throw new IOException($"Cannot create {entry.Name}.");
            await StorageHelpers.WriteAllBytesAsync(file, fs.ReadFile(entry.Path));
            return 1;
        }
        var folder = await target.CreateFolderAsync(entry.Name) ?? throw new IOException($"Cannot create folder {entry.Name}.");
        int count = 0;
        foreach (var child in fs.List(entry.Path)) count += await ExtractToAsync(fs, child, folder);
        return count;
    }

    // ------------------------------------------------------------------ editing

    [RelayCommand]
    private Task NewFolder() => main.RunSafeAsync("New folder", async () =>
    {
        var fs = Fs;
        if (fs is null) return;
        var dlg = new InputDialogViewModel("New folder", "Folder name:", "NEWDIR", ValidateName);
        if (!await main.ShowDialogAsync(dlg)) return;
        fs.CreateDirectory(CurrentPath.TrimEnd('/') + "/" + dlg.Text.Trim());
        main.NotifyDocumentChanged();
    });

    [RelayCommand]
    private Task Rename() => main.RunSafeAsync("Rename", async () =>
    {
        var fs = Fs;
        if (fs is null || SelectedItems.Count != 1) return;
        var item = SelectedItems[0];
        var dlg = new InputDialogViewModel("Rename", $"New name for {item.Name}:", item.Name, ValidateName);
        if (!await main.ShowDialogAsync(dlg)) return;
        fs.Rename(item.Entry.Path, dlg.Text.Trim());
        main.NotifyDocumentChanged();
    });

    [RelayCommand]
    private Task Delete() => main.RunSafeAsync("Delete", async () =>
    {
        var fs = Fs;
        if (fs is null || SelectedItems.Count == 0) return;
        var selection = SelectedItems.ToList();
        string what = selection.Count == 1 ? selection[0].Name : $"{selection.Count} items";
        bool hasDirs = selection.Any(s => s.IsDirectory);
        if (!await main.ConfirmAsync("Delete", $"Delete {what}{(hasDirs ? " (folders with all their contents)" : "")}?", "Delete", "Cancel"))
            return;
        foreach (var item in selection) fs.Delete(item.Entry.Path, recursive: true);
        main.NotifyDocumentChanged();
        main.Status = $"Deleted {what}.";
    });

    [RelayCommand]
    private Task Properties() => main.RunSafeAsync("Properties", async () =>
    {
        var fs = Fs;
        if (fs is null || SelectedItems.Count != 1) return;
        var entry = SelectedItems[0].Entry;
        var dlg = new PropertiesDialogViewModel(entry, fs.Fat.GetChain(entry.FirstCluster));
        if (!await main.ShowDialogAsync(dlg)) return;
        fs.SetAttributes(entry.Path, dlg.Attributes);
        fs.SetModified(entry.Path, dlg.Modified);
        main.NotifyDocumentChanged();
    });

    [RelayCommand]
    private void ShowInSectors()
    {
        if (SelectedItems.Count != 1 || Fs is null) return;
        var entry = SelectedItems[0].Entry;
        if (entry.FirstCluster == 0)
        {
            main.Status = $"{entry.Name} has no data clusters.";
            return;
        }
        main.Sectors.GoToCluster(entry.FirstCluster);
        main.SelectedTab = (int)MainTab.Sectors;
    }

    private string? ValidateName(string name)
    {
        name = name.Trim();
        if (!ShortNameGenerator.IsValidLongName(name)) return "Names cannot be empty or contain \\ / : * ? \" < > |";
        if (Fs is { UseLongNames: false } && !ShortNameGenerator.IsValidShortName(name.ToUpperInvariant()))
            return "Long names are off for this disk; use an 8.3 name.";
        return null;
    }
}
