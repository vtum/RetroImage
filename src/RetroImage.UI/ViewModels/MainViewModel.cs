using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.FileSystems.Iso9660;
using RetroImage.Core.Geometry;
using RetroImage.Core.Images;
using RetroImage.Core.Operations;
using RetroImage.Core.Optical;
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
    /// <summary>Images larger than this are not floppies.</summary>
    private const long MaxFloppyBytes = 4 * 1024 * 1024;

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
    [NotifyPropertyChangedFor(nameof(HasDocument), nameof(IsFloppy), nameof(IsIso), nameof(Title))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(SaveAsCommand), nameof(CloseCommand), nameof(FormatCommand),
        nameof(IsoSettingsCommand), nameof(ExtractBootImageCommand), nameof(MakeBootableCdCommand))]
    private VolumeDocument? _document;

    [ObservableProperty]
    private int _selectedTab;

    [ObservableProperty]
    private DialogViewModel? _dialog;

    [ObservableProperty]
    private string _status = "Create a new disk or CD image, open an image, or drop an image file here.";

    [ObservableProperty]
    private bool _isBusy;

    public bool HasDocument => Document is not null;
    public bool IsFloppy => Document is FloppyDocument;
    public bool IsIso => Document is IsoDocument;
    public bool HasFileSystem => Document?.IsMounted ?? false;
    public bool IsDirty => Document?.IsDirty ?? false;
    public bool IsBrowser => Platform.Services.IsBrowser;

    public string Title => Document is null
        ? "RetroImage"
        : $"{(IsDirty ? "• " : "")}{Document.FileName} — RetroImage";

    public string SpaceText => Document is null ? "" : Document.Space?.Text ?? "File system not mounted";
    public double UsedPercent => Document?.Space?.Percent ?? 0;
    public bool HasSpace => Document?.Space is not null;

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
    public void NotifyDocumentChanged(bool refresh = false)
    {
        if (refresh) Document?.Refresh();
        OnPropertyChanged(nameof(HasFileSystem));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(SpaceText));
        OnPropertyChanged(nameof(UsedPercent));
        OnPropertyChanged(nameof(HasSpace));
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

    private void SetDocument(VolumeDocument? doc)
    {
        Document = doc;
        Check.Clear();
        Browser.Reset();
        Sectors.Reset();
        NotifyDocumentChanged();
        if (doc is not null && !doc.IsMounted)
        {
            SelectedTab = (int)MainTab.Check;
            Check.RunCheckCommand.Execute(null);
        }
        else
        {
            SelectedTab = (int)MainTab.Files;
        }
    }

    /// <summary>Opens one or more picked/dropped files: a .cue (with its .bin files), a CD image or a floppy image.</summary>
    public async Task OpenFilesAsync(IReadOnlyList<IStorageFile> files)
    {
        if (files.Count == 0 || !await ConfirmDiscardAsync()) return;

        var cueFile = files.FirstOrDefault(f => Ext(f.Name) == "cue");
        if (cueFile is not null)
        {
            await OpenCueAsync(cueFile, files);
            return;
        }

        var file = files[0];
        if (Ext(file.Name) == "chd")
            throw new NotSupportedException("CHD images are not supported yet; this is the next step of the CD work.");

        await using var stream = await file.OpenReadAsync();
        var data = await ChunkedData.LoadAsync(stream);
        OpenData(file.Name, data, file);
    }

    private void OpenData(string name, ChunkedData data, IStorageFile? file)
    {
        if (data.Length == 0) throw new InvalidDataException("The file is empty.");

        if (OpticalImage.LooksLikeIso(data))
        {
            SetIso(IsoDocument.Open(OpticalImage.FromIso(data), name, file));
        }
        else if (OpticalImage.LooksLikeRawCd(data))
        {
            SetIso(IsoDocument.Open(OpticalImage.FromRawBin(data), name, null));
        }
        else if (data.Length <= MaxFloppyBytes)
        {
            var image = ImageLoader.Load(data.ToArray(), name);
            var doc = new FloppyDocument(image, name, file);
            SetDocument(doc);
            Status = !doc.IsMounted
                ? $"Opened {name}, but its file system could not be mounted — see Check disk."
                : $"Opened {name} ({image.SourceFormat}, {image.Length:N0} bytes).";
            if (image.LoadWarnings.Count > 0 && doc.IsMounted)
                Status += $" {image.LoadWarnings.Count} container warning(s) — see Check disk.";
        }
        else
        {
            throw new InvalidDataException($"{name} is not a recognised floppy or CD image (no ISO 9660 volume and too large for a floppy).");
        }
    }

    private void SetIso(IsoDocument doc)
    {
        SetDocument(doc);
        var src = doc.Source!;
        Status = doc.Volume is null
            ? $"Opened {doc.FileName}, but no ISO 9660 file system was found — see Check disk."
            : $"Opened {doc.FileName} ({src.SourceFormat}, {src.Data.SectorCount:N0} sectors). Changes are written by rebuilding the image on save.";
        if (src.LoadWarnings.Count > 0) Status += $" {src.LoadWarnings.Count} container warning(s) — see Check disk.";
    }

    private async Task OpenCueAsync(IStorageFile cueFile, IReadOnlyList<IStorageFile> others)
    {
        var cue = CueSheet.Parse(System.Text.Encoding.UTF8.GetString(await StorageHelpers.ReadAllBytesAsync(cueFile)));
        var files = new Dictionary<string, ChunkedData>(StringComparer.OrdinalIgnoreCase);
        var dataTrack = cue.Tracks.FirstOrDefault(t => t.IsData)
            ?? throw new InvalidDataException("The cue sheet has no data track (audio CD?). Only data tracks can be browsed.");

        // Look for the track file among the picked files, then next to the .cue (desktop only).
        IStorageFile? binFile = others.FirstOrDefault(f => string.Equals(f.Name, Path.GetFileName(dataTrack.FileName), StringComparison.OrdinalIgnoreCase));
        if (binFile is null && await cueFile.GetParentAsync() is { } folder)
        {
            try
            {
                binFile = await folder.GetFileAsync(Path.GetFileName(dataTrack.FileName));
            }
            catch (Exception)
            {
                binFile = null;
            }
        }
        if (binFile is null && Storage is not null)
        {
            await ShowMessageAsync("Track file needed",
                $"The cue sheet refers to '{dataTrack.FileName}'. Please pick that file next.\n\nTip: in the browser, select the .cue and .bin files together.");
            var picked = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = $"Pick {dataTrack.FileName}" });
            binFile = picked.FirstOrDefault();
        }
        if (binFile is null) return;

        await using (var stream = await binFile.OpenReadAsync())
            files[dataTrack.FileName] = await ChunkedData.LoadAsync(stream);

        var image = OpticalImage.FromCue(cue, files);
        SetIso(IsoDocument.Open(image, cueFile.Name, null));
    }

    private static string Ext(string name) => Path.GetExtension(name).TrimStart('.').ToLowerInvariant();

    // ------------------------------------------------------------------ new images

    [RelayCommand]
    private Task NewDisk() => RunSafeAsync("New floppy disk", async () =>
    {
        if (!await ConfirmDiscardAsync()) return;
        var dlg = new NewDiskDialogViewModel("New blank floppy disk", "Create", allowAuto: false, showQuick: false);
        if (!await ShowDialogAsync(dlg)) return;
        var format = dlg.ResultFormat!;
        var image = Fat12Formatter.CreateBlank(format, dlg.Options);
        image.IsDirty = true;
        var doc = new FloppyDocument(image, $"untitled-{format.Id}.img", null);
        doc.FileSystem!.UseLongNames = dlg.UseLongNames;
        SetDocument(doc);
        Status = $"Created a blank {format.Name} disk.";
    });

    [RelayCommand]
    private Task NewIso() => RunSafeAsync("New CD image", async () =>
    {
        if (!await ConfirmDiscardAsync()) return;
        var dlg = new IsoSettingsDialogViewModel("New CD image (ISO)", "Create", new IsoBuildOptions(), PickBootFileAsync);
        if (!await ShowDialogAsync(dlg)) return;
        SetDocument(IsoDocument.CreateNew(IsoTreeNode.CreateRoot(), dlg.ToOptions(), "untitled.iso"));
        Status = "Created an empty CD image. Add files, then save to write the ISO.";
    });

    [RelayCommand]
    private Task CreateFromFiles() => RunSafeAsync("Floppy from files", async () =>
    {
        var items = await PickSourceItemsAsync("Create floppy from files");
        if (items is null) return;
        await BuildFloppyFromItemsAsync(items, "files");
    });

    [RelayCommand]
    private Task CreateIsoFromFiles() => RunSafeAsync("CD image from files", async () =>
    {
        var items = await PickSourceItemsAsync("Create CD image from files");
        if (items is null) return;
        await BuildIsoFromItemsAsync(items, "files");
    });

    private async Task<List<SourceItem>?> PickSourceItemsAsync(string title)
    {
        if (Storage is null || !await ConfirmDiscardAsync()) return null;
        bool folder = await ShowDialogAsync(new ConfirmDialogViewModel(title,
            "Put the contents of a folder on the image, or pick individual files?", "Folder…", "Files…"));

        List<IStorageItem> picked = [];
        if (folder)
        {
            var folders = await Storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder to put on the image" });
            if (folders.Count == 0) return null;
            await foreach (var item in folders[0].GetItemsAsync()) picked.Add(item);
        }
        else
        {
            var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Files to put on the image", AllowMultiple = true });
            if (files.Count == 0) return null;
            picked.AddRange(files);
        }
        return await StorageHelpers.CollectAsync(picked);
    }

    public async Task BuildFloppyFromItemsAsync(List<SourceItem> items, string sourceName)
    {
        var dlg = new NewDiskDialogViewModel("Create floppy from files", "Create", allowAuto: true, showQuick: false);
        if (!await ShowDialogAsync(dlg)) return;

        var result = ImageBuilder.Build(items, dlg.ResultFormat, dlg.Options, dlg.UseLongNames);
        result.Image.IsDirty = true;
        var doc = new FloppyDocument(result.Image, $"{sourceName}-{result.Format.Id}.img", null);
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

    public async Task BuildIsoFromItemsAsync(List<SourceItem> items, string sourceName)
    {
        var dlg = new IsoSettingsDialogViewModel("Create CD image from files", "Create",
            new IsoBuildOptions { VolumeId = sourceName.ToUpperInvariant() }, PickBootFileAsync);
        if (!await ShowDialogAsync(dlg)) return;

        var tree = IsoTreeNode.CreateRoot();
        foreach (var item in items.OrderBy(i => i.RelativePath.Count(c => c == '/')))
        {
            if (item.IsDirectory) tree.CreateDirectories(item.RelativePath);
            else tree.SetFile(item.RelativePath, new BytesFileData(item.Content!), item.Modified is { } m ? new DateTimeOffset(m) : null);
        }
        var doc = IsoDocument.CreateNew(tree, dlg.ToOptions(), $"{sourceName}.iso");
        SetDocument(doc);
        Status = $"Prepared a CD image with {items.Count(i => !i.IsDirectory)} file(s). Save to write the ISO.";
    }

    private async Task<(string Name, byte[] Data)?> PickBootFileAsync()
    {
        if (Storage is null) return null;
        var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Boot image (floppy image or no-emulation loader)",
            FileTypeFilter = [StorageHelpers.DiskImages, StorageHelpers.AnyFile],
        });
        if (files.Count == 0) return null;
        return (files[0].Name, await StorageHelpers.ReadAllBytesAsync(files[0]));
    }

    [RelayCommand]
    private Task Open() => RunSafeAsync("Open image", async () =>
    {
        if (Storage is null) return;
        var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open floppy or CD image (for BIN/CUE you can select both files)",
            AllowMultiple = true,
            FileTypeFilter = [StorageHelpers.AllImages, StorageHelpers.DiskImages, StorageHelpers.CdImages, StorageHelpers.AnyFile],
        });
        await OpenFilesAsync(files);
    });

    // ------------------------------------------------------------------ saving

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private Task Save() => RunSafeAsync("Save", async () =>
    {
        if (Document is null) return;
        if (!Document.CanSaveInPlace)
        {
            await SaveAsCore();
            return;
        }
        await using (var stream = await Document.File!.OpenWriteAsync())
        {
            TryTruncate(stream);
            await Document.SaveAsync(stream);
        }
        AfterSave(Document.FileName);
    });

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private Task SaveAs() => RunSafeAsync("Save as", SaveAsCore);

    private async Task SaveAsCore()
    {
        if (Document is null) return;
        string suggested = Path.ChangeExtension(Document.FileName, "." + Document.DefaultExtension);

        if (Storage is { CanSave: true })
        {
            var file = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Document is IsoDocument ? "Save CD image" : "Save floppy image",
                SuggestedFileName = suggested,
                DefaultExtension = Document.DefaultExtension,
                FileTypeChoices = Document.SaveTypes,
                ShowOverwritePrompt = true,
            });
            if (file is null) return;
            await using (var stream = await file.OpenWriteAsync())
            {
                TryTruncate(stream);
                await Document.SaveAsync(stream);
            }
            Document.File = file;
            Document.FileName = file.Name;
        }
        else
        {
            await Platform.Services.DownloadAsync(suggested, await Document.SaveToArrayAsync());
            Document.FileName = suggested;
        }
        AfterSave(Document.FileName);
    }

    private static void TryTruncate(Stream stream)
    {
        try
        {
            if (stream.CanSeek) stream.SetLength(0);
        }
        catch (NotSupportedException)
        {
        }
    }

    private void AfterSave(string name)
    {
        Status = $"Saved {name}.";
        if (Document is IsoDocument { LastBuildWarnings.Count: > 0 } iso)
            Status += $" {iso.LastBuildWarnings.Count(w => w.Contains("→"))} name(s) were converted for the ISO 9660 (DOS) directory.";
        OnPropertyChanged(nameof(Document));
        Check.Clear();
        NotifyDocumentChanged();
    }

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private Task Close() => RunSafeAsync("Close", async () =>
    {
        if (!await ConfirmDiscardAsync()) return;
        SetDocument(null);
        Status = "Closed.";
    });

    // ------------------------------------------------------------------ floppy commands

    [RelayCommand(CanExecute = nameof(IsFloppy))]
    private Task Format() => RunSafeAsync("Format", async () =>
    {
        if (Document is not FloppyDocument doc) return;
        var current = StandardFormats.FromSize(doc.Image.Length) ?? StandardFormats.F1440K;
        var dlg = new NewDiskDialogViewModel("Format disk", "Format", allowAuto: false, showQuick: true, current, doc.FileSystem?.VolumeLabel);
        if (!await ShowDialogAsync(dlg)) return;
        if (!await ConfirmAsync("Format disk", "All files on this disk image will be erased. Continue?", "Format", "Cancel")) return;
        var format = dlg.ResultFormat!;
        Fat12Formatter.Format(doc.Image, format, dlg.Options);
        doc.IsDirty = true;
        NotifyDocumentChanged(refresh: true);
        if (doc.FileSystem is not null) doc.FileSystem.UseLongNames = dlg.UseLongNames;
        Check.Clear();
        Status = $"Formatted as {format.Name}{(dlg.Quick ? " (quick)" : "")}.";
    });

    [RelayCommand(CanExecute = nameof(IsFloppy))]
    private Task MakeBootableCd() => RunSafeAsync("Bootable CD from this floppy", async () =>
    {
        if (Document is not FloppyDocument floppy) return;
        var bootImage = floppy.Image.ToRawBytes();
        if (BootCatalog.MediaForSize(bootImage.Length) == BootMediaType.NoEmulation &&
            !await ConfirmAsync("Bootable CD", "Floppy emulation needs a 1.2, 1.44 or 2.88 MB image. This one will be used as a no-emulation boot image instead, which only works for special boot loaders. Continue?", "Continue", "Cancel"))
            return;
        string bootName = floppy.FileName;
        if (!await ConfirmDiscardAsync()) return;

        var dlg = new IsoSettingsDialogViewModel("Bootable CD from this floppy", "Create",
            new IsoBuildOptions { VolumeId = "BOOTCD" }, PickBootFileAsync);
        dlg.UseBootImage(bootName, bootImage);
        if (!await ShowDialogAsync(dlg)) return;
        SetDocument(IsoDocument.CreateNew(IsoTreeNode.CreateRoot(), dlg.ToOptions(), Path.ChangeExtension(bootName, ".iso")));
        Status = "Created a bootable CD image that starts from the floppy (as drive A:). Add files, then save.";
    });

    // ------------------------------------------------------------------ CD commands

    [RelayCommand(CanExecute = nameof(IsIso))]
    private Task IsoSettings() => RunSafeAsync("CD image settings", async () =>
    {
        if (Document is not IsoDocument doc) return;
        var dlg = new IsoSettingsDialogViewModel("CD image settings", "Apply", doc.Options, PickBootFileAsync);
        if (!await ShowDialogAsync(dlg)) return;
        doc.Options = dlg.ToOptions();
        doc.IsDirty = true;
        NotifyDocumentChanged();
        Status = "Settings changed; they take effect when the image is saved.";
    });

    [RelayCommand(CanExecute = nameof(IsIso))]
    private Task ExtractBootImage() => RunSafeAsync("Extract boot image", async () =>
    {
        if (Document is not IsoDocument doc) return;
        var boot = doc.Options.Boot;
        if (boot is null)
        {
            await ShowMessageAsync("Extract boot image", "This CD image has no boot image.");
            return;
        }
        string name = Path.GetFileNameWithoutExtension(doc.FileName) + (boot.EffectiveMedia == BootMediaType.NoEmulation ? "-boot.bin" : "-boot.img");
        if (Storage is { CanSave: true })
        {
            var file = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Save boot image", SuggestedFileName = name, ShowOverwritePrompt = true });
            if (file is null) return;
            await StorageHelpers.WriteAllBytesAsync(file, boot.Image);
        }
        else
        {
            await Platform.Services.DownloadAsync(name, boot.Image);
        }
        Status = boot.EffectiveMedia == BootMediaType.NoEmulation
            ? $"Saved the boot loader ({boot.Image.Length:N0} bytes)."
            : $"Saved the boot floppy image ({boot.Image.Length:N0} bytes); open it to see or edit its files.";
    });

    [RelayCommand]
    private void ShowTab(MainTab tab) => SelectedTab = (int)tab;
}
