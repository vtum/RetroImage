using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.Images;
using RetroImage.Core.Operations;
using RetroImage.UI.Models;
using RetroImage.UI.Services;
using RetroImage.UI.ViewModels.Dialogs;

namespace RetroImage.UI.ViewModels;

public enum MainTab
{
    Files = 0,
    Info = 1,
    Check = 2,
    Sectors = 3,
}

public partial class MainViewModel : ViewModelBase
{
    public MainViewModel()
    {
        Browser = new FileBrowserViewModel(this);
        Info = new DiskInfoViewModel(this);
        Check = new CheckDiskViewModel(this);
        Sectors = new SectorViewModel(this);
    }

    public FileBrowserViewModel Browser { get; }
    public DiskInfoViewModel Info { get; }
    public CheckDiskViewModel Check { get; }
    public SectorViewModel Sectors { get; }

    /// <summary>Set by the view once it is attached (desktop window or browser canvas).</summary>
    public IStorageProvider? Storage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDocument), nameof(HasFileSystem), nameof(Title))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(SaveAsCommand), nameof(FormatCommand), nameof(CloseCommand))]
    private DiskDocument? _document;

    [ObservableProperty]
    private int _selectedTab;

    [ObservableProperty]
    private DialogViewModel? _dialog;

    [ObservableProperty]
    private string _status = "Create a new disk, open an image, or drop an image file here.";

    [ObservableProperty]
    private bool _isBusy;

    public bool HasDocument => Document is not null;
    public bool HasFileSystem => Document?.FileSystem is not null;
    public bool IsDirty => Document?.Image.IsDirty ?? false;
    public bool IsBrowser => Platform.Services.IsBrowser;

    public string Title => Document is null
        ? "RetroImage"
        : $"{(IsDirty ? "• " : "")}{Document.FileName} — RetroImage";

    public string SpaceText
    {
        get
        {
            var fs = Document?.FileSystem;
            if (fs is null) return Document is null ? "" : "File system not mounted";
            return $"{fs.FreeBytes:N0} bytes free of {fs.TotalBytes:N0}";
        }
    }

    public double UsedPercent
    {
        get
        {
            var fs = Document?.FileSystem;
            return fs is null || fs.TotalBytes == 0 ? 0 : 100.0 * (fs.TotalBytes - fs.FreeBytes) / fs.TotalBytes;
        }
    }

    // ------------------------------------------------------------------ dialogs

    public async Task<bool> ShowDialogAsync(DialogViewModel dialog)
    {
        Dialog = dialog;
        try
        {
            return await dialog.Result;
        }
        finally
        {
            Dialog = null;
        }
    }

    public Task ShowMessageAsync(string title, string message, bool isError = false) =>
        ShowDialogAsync(new MessageDialogViewModel(title, message, isError));

    public Task<bool> ConfirmAsync(string title, string message, string accept = "Yes", string cancel = "No") =>
        ShowDialogAsync(new ConfirmDialogViewModel(title, message, accept, cancel));

    /// <summary>Runs a UI action, reporting exceptions as an error dialog.</summary>
    public async Task RunSafeAsync(string what, Func<Task> action)
    {
        try
        {
            IsBusy = true;
            await action();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync(what, ex.Message, isError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ------------------------------------------------------------------ document lifecycle

    /// <summary>Call after anything changed the image so every panel refreshes.</summary>
    public void NotifyDocumentChanged(bool remount = false)
    {
        if (remount) Document?.Remount();
        OnPropertyChanged(nameof(HasFileSystem));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SpaceText));
        OnPropertyChanged(nameof(UsedPercent));
        Browser.Refresh();
        Info.Refresh();
        Sectors.Refresh();
        SaveCommand.NotifyCanExecuteChanged();
    }

    private async Task<bool> ConfirmDiscardAsync()
    {
        if (!IsDirty) return true;
        return await ConfirmAsync("Unsaved changes", $"{Document!.FileName} has unsaved changes. Discard them?", "Discard", "Keep editing");
    }

    private void SetDocument(DiskDocument? doc)
    {
        Document = doc;
        Check.Clear();
        Browser.Reset();
        Sectors.Reset();
        NotifyDocumentChanged();
        if (doc is not null && doc.FileSystem is null)
        {
            SelectedTab = (int)MainTab.Check;
            Check.RunCheckCommand.Execute(null);
        }
        else
        {
            SelectedTab = (int)MainTab.Files;
        }
    }

    public async Task OpenImageAsync(string fileName, byte[] data, IStorageFile? file)
    {
        if (!await ConfirmDiscardAsync()) return;
        var image = ImageLoader.Load(data, fileName);
        var doc = new DiskDocument(image, fileName, file);
        SetDocument(doc);
        Status = doc.FileSystem is null
            ? $"Opened {fileName}, but its file system could not be mounted — see Check disk."
            : $"Opened {fileName} ({image.SourceFormat}, {image.Length:N0} bytes).";
        if (image.LoadWarnings.Count > 0 && doc.FileSystem is not null)
            Status += $" {image.LoadWarnings.Count} container warning(s) — see Check disk.";
    }

    [RelayCommand]
    private Task NewDisk() => RunSafeAsync("New disk", async () =>
    {
        if (!await ConfirmDiscardAsync()) return;
        var dlg = new NewDiskDialogViewModel("New blank disk", "Create", allowAuto: false, showQuick: false);
        if (!await ShowDialogAsync(dlg)) return;
        var format = dlg.ResultFormat!;
        var image = Fat12Formatter.CreateBlank(format, dlg.Options);
        image.IsDirty = true;
        var doc = new DiskDocument(image, $"untitled-{format.Id}.img", null);
        doc.FileSystem!.UseLongNames = dlg.UseLongNames;
        SetDocument(doc);
        Status = $"Created a blank {format.Name} disk.";
    });

    [RelayCommand]
    private Task CreateFromFiles() => RunSafeAsync("Create disk from files", async () =>
    {
        if (Storage is null || !await ConfirmDiscardAsync()) return;

        var choice = new ConfirmDialogViewModel("Create disk from files",
            "Put a whole folder on the disk, or pick individual files?", "Folder…", "Files…");
        bool folder = await ShowDialogAsync(choice);

        List<IStorageItem> picked = [];
        if (folder)
        {
            var folders = await Storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder to put on the disk" });
            if (folders.Count == 0) return;
            // The folder's contents go to the root of the disk.
            await foreach (var item in folders[0].GetItemsAsync()) picked.Add(item);
        }
        else
        {
            var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Files to put on the disk", AllowMultiple = true });
            if (files.Count == 0) return;
            picked.AddRange(files);
        }
        await BuildFromItemsAsync(await StorageHelpers.CollectAsync(picked), "files");
    });

    public async Task BuildFromItemsAsync(List<SourceItem> items, string sourceName)
    {
        var dlg = new NewDiskDialogViewModel("Create disk from files", "Create", allowAuto: true, showQuick: false);
        if (!await ShowDialogAsync(dlg)) return;

        var result = ImageBuilder.Build(items, dlg.ResultFormat, dlg.Options, dlg.UseLongNames);
        result.Image.IsDirty = true;
        var doc = new DiskDocument(result.Image, $"{sourceName}-{result.Format.Id}.img", null);
        doc.FileSystem!.UseLongNames = dlg.UseLongNames;
        SetDocument(doc);

        int files = items.Count(i => !i.IsDirectory);
        Status = $"Created a {result.Format.Name} disk from {files} file(s)" +
                 (result.IsComplete ? "." : $"; {result.Skipped.Count} item(s) skipped.");
        if (!result.IsComplete)
        {
            await ShowMessageAsync("Some items did not fit",
                $"{result.Skipped.Count} item(s) could not be added:\n\n" + string.Join("\n", result.Skipped.Take(30)) +
                (result.Skipped.Count > 30 ? "\n…" : ""), isError: true);
        }
    }

    [RelayCommand]
    private Task Open() => RunSafeAsync("Open image", async () =>
    {
        if (Storage is null) return;
        var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open floppy image",
            FileTypeFilter = [StorageHelpers.DiskImages, StorageHelpers.AnyFile],
        });
        if (files.Count == 0) return;
        var data = await StorageHelpers.ReadAllBytesAsync(files[0]);
        await OpenImageAsync(files[0].Name, data, files[0]);
    });

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private Task Save() => RunSafeAsync("Save", async () =>
    {
        if (Document is null) return;
        if (!Document.CanSaveInPlace)
        {
            await SaveAsCore();
            return;
        }
        await StorageHelpers.WriteAllBytesAsync(Document.File!, Document.Image.ToRawBytes());
        Document.Image.IsDirty = false;
        Status = $"Saved {Document.FileName}.";
        NotifyDocumentChanged();
    });

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private Task SaveAs() => RunSafeAsync("Save as", SaveAsCore);

    private async Task SaveAsCore()
    {
        if (Document is null) return;
        string suggested = Path.ChangeExtension(Document.FileName, ".img");
        var data = Document.Image.ToRawBytes();

        if (Storage is { CanSave: true })
        {
            var file = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save floppy image",
                SuggestedFileName = suggested,
                DefaultExtension = "img",
                FileTypeChoices = [StorageHelpers.RawImage, StorageHelpers.ImaImage, StorageHelpers.VfdImage],
                ShowOverwritePrompt = true,
            });
            if (file is null) return;
            await StorageHelpers.WriteAllBytesAsync(file, data);
            Document.File = file;
            Document.FileName = file.Name;
        }
        else
        {
            await Platform.Services.DownloadAsync(suggested, data);
            Document.FileName = suggested;
        }
        Document.Image.IsDirty = false;
        Status = $"Saved {Document.FileName} ({data.Length:N0} bytes).";
        OnPropertyChanged(nameof(Document));
        NotifyDocumentChanged();
    }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private Task Close() => RunSafeAsync("Close", async () =>
    {
        if (!await ConfirmDiscardAsync()) return;
        SetDocument(null);
        Status = "Closed.";
    });

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private Task Format() => RunSafeAsync("Format", async () =>
    {
        if (Document is null) return;
        var current = Core.Geometry.StandardFormats.FromSize(Document.Image.Length) ?? Core.Geometry.StandardFormats.F1440K;
        var dlg = new NewDiskDialogViewModel("Format disk", "Format", allowAuto: false, showQuick: true, current, Document.FileSystem?.VolumeLabel);
        if (!await ShowDialogAsync(dlg)) return;
        if (!await ConfirmAsync("Format disk", "All files on this disk image will be erased. Continue?", "Format", "Cancel")) return;
        var format = dlg.ResultFormat!;
        Fat12Formatter.Format(Document.Image, format, dlg.Options);
        Document.Image.IsDirty = true;
        NotifyDocumentChanged(remount: true);
        if (Document.FileSystem is not null) Document.FileSystem.UseLongNames = dlg.UseLongNames;
        Check.Clear();
        Status = $"Formatted as {format.Name}{(dlg.Quick ? " (quick)" : "")}.";
    });

    [RelayCommand]
    private void ShowTab(MainTab tab) => SelectedTab = (int)tab;
}
