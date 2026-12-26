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
        if (doc is not null)
        {
            doc.SourcePaths.AddRange(_openedPaths);
            _openedPaths.Clear();
        }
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

    /// <summary>
    /// Opens picked/dropped files: descriptor formats (.cue, .mds, .ccd) together with
    /// their data files, single-file CD images (.iso, .bin, .chd, .nrg, .mdf) or floppy images.
    /// </summary>
    public async Task OpenFilesAsync(IReadOnlyList<IStorageFile> files)
    {
        if (files.Count == 0 || !await ConfirmDiscardAsync()) return;
        _openedPaths.Clear();

        if (files.FirstOrDefault(f => Ext(f.Name) == "cue") is { } cueFile)
        {
            await OpenCueAsync(cueFile, files);
            return;
        }
        if (files.FirstOrDefault(f => Ext(f.Name) == "mds") is { } mdsFile)
        {
            await OpenMdsAsync(mdsFile, files);
            return;
        }
        if (files.FirstOrDefault(f => Ext(f.Name) == "ccd") is { } ccdFile)
        {
            await OpenCcdAsync(ccdFile, files);
            return;
        }

        var file = files[0];
        string ext = Ext(file.Name);
        if (ext == "cdi")
            throw new NotSupportedException("DiscJuggler (.cdi) images are not supported. Convert them to BIN/CUE with another tool first.");

        // An .mdf usually comes with an .mds track list; a CloneCD .img with a .ccd.
        if (ext == "mdf")
        {
            var mds = await FindCompanionAsync(file, files, Path.ChangeExtension(file.Name, ".mds"), ask: false);
            if (mds is null && Storage is not null && await ConfirmAsync("Track list needed",
                    $"{file.Name} is an Alcohol 120% image. Its track list is in a separate .mds file; without it, audio tracks and " +
                    "extra data tracks are mixed into one track, and converted images of games that check their CD will not work.\n\n" +
                    "Pick the .mds file now? (In the browser, you can also select the .mdf and .mds together.)", "Pick .mds…", "Open without it"))
            {
                var picked = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Pick the .mds file" });
                mds = picked.FirstOrDefault();
            }
            if (mds is not null)
            {
                await OpenMdsAsync(mds, [file]);
                return;
            }
        }
        if (ext == "img" && await FindCompanionAsync(file, files, Path.ChangeExtension(file.Name, ".ccd"), ask: false) is { } ccd)
        {
            await OpenCcdAsync(ccd, [file]);
            return;
        }

        var data = await LoadAsync(file);
        OpenData(file.Name, data, file);

        if (Document is IsoDocument { Source: { } src } && src.SourceFormat is not ("ISO" or "CHD" or "NRG") &&
            src.CdTracks.Count == 1 && FirstNonDataFrame(src) is long audioAt)
        {
            await ShowMessageAsync("Several tracks in one file",
                $"{file.Name} has no track list, but it contains non-data (probably CD audio) sectors from sector {audioAt:N0} on. " +
                "It is being read as a single data track, so the tracks are mixed together.\n\n" +
                "Open the matching .cue (or .mds / .ccd) instead — or select it together with this file — to keep the tracks apart. " +
                "Otherwise converted images of games with CD audio or a CD check will not work.", isError: true);
        }
    }

    /// <summary>Index of the first frame without a sync pattern in a raw single-track image, if any (sampled).</summary>
    private static long? FirstNonDataFrame(OpticalImage image)
    {
        var track = image.DataTrack;
        var frame = new byte[2352];
        long step = Math.Max(1, track.Frames / 4000);
        for (long i = 0; i < track.Frames; i += step)
        {
            track.ReadRaw(i, i, frame);
            if (!frame.AsSpan(0, 12).SequenceEqual(RawTrackSectorSource.SyncPattern) && frame.AsSpan(12).IndexOfAnyExcept((byte)0) >= 0)
                return i;
        }
        return null;
    }

    private readonly List<string> _openedPaths = [];

    /// <summary>
    /// Desktop: reads the file directly from disk (nothing is loaded into memory).
    /// Browser: loads it into memory, refusing files too large for the 2 GB WebAssembly limit.
    /// </summary>
    private async Task<ChunkedData> LoadAsync(IStorageFile file)
    {
        if (!Platform.Services.IsBrowser && file.TryGetLocalPath() is { } path && System.IO.File.Exists(path))
        {
            var data = ChunkedData.FromFile(path);
            _openedPaths.Add(data.FilePath!);
            return data;
        }
        var props = await file.GetBasicPropertiesAsync();
        if (props.Size is ulong size && (long)size > Platform.Services.MaxOpenBytes)
            throw new InvalidDataException(
                $"{file.Name} is {size / 1_048_576.0:N0} MB, too large for the browser version (about {Platform.Services.MaxOpenBytes / 1_000_000:N0} MB at most). " +
                "Use the Windows version for DVD-size images.");
        await using var stream = await file.OpenReadAsync();
        return await ChunkedData.LoadAsync(stream);
    }

    private void OpenData(string name, ChunkedData data, IStorageFile? file)
    {
        if (data.Length == 0) throw new InvalidDataException("The file is empty.");

        if (Core.Optical.Chd.ChdFile.IsChd(data))
        {
            SetIso(IsoDocument.Open(OpticalImage.FromChd(data), name, null));
        }
        else if (Ext(name) == "nrg" && Core.Optical.Formats.NrgReader.IsNrg(data))
        {
            SetIso(IsoDocument.Open(Core.Optical.Formats.NrgReader.Read(data), name, null));
        }
        else if (OpticalImage.LooksLikeIso(data))
        {
            SetIso(IsoDocument.Open(OpticalImage.FromIso(data), name, Ext(name) == "iso" ? file : null));
        }
        else if (OpticalImage.LooksLikeRawCd(data))
        {
            SetIso(IsoDocument.Open(OpticalImage.FromRawBin(data, Ext(name).ToUpperInvariant()), name, null));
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
        string tracks = src.CdTracks.Count > 1 ? $", {src.CdTracks.Count} tracks" : "";
        Status = doc.Volume is null
            ? $"Opened {doc.FileName}, but no ISO 9660 file system was found — see Check disk."
            : $"Opened {doc.FileName} ({src.SourceFormat}, {src.Data.SectorCount:N0} sectors{tracks}). Use File › Save as / convert to change the format.";
        if (src.LoadWarnings.Count > 0) Status += $" {src.LoadWarnings.Count} container warning(s) — see Check disk.";
    }

    /// <summary>
    /// Finds a file that belongs to <paramref name="main"/>: among the picked files, then in
    /// the same folder (desktop), then optionally by asking the user to pick it.
    /// </summary>
    private async Task<IStorageFile?> FindCompanionAsync(IStorageFile main, IReadOnlyList<IStorageFile> picked, string name, bool ask)
    {
        name = Path.GetFileName(name.Replace('\\', '/'));
        var found = picked.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
        if (found is not null) return found;
        try
        {
            if (await main.GetParentAsync() is { } folder && await folder.GetFileAsync(name) is { } sibling) return sibling;
        }
        catch (Exception)
        {
            // Not available (browser) or not found.
        }
        if (!ask || Storage is null) return null;
        await ShowMessageAsync("Data file needed",
            $"{main.Name} refers to '{name}'. Please pick that file next.\n\nTip: in the browser, select all files of the image together.");
        var chosen = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = $"Pick {name}" });
        return chosen.FirstOrDefault();
    }

    private async Task OpenCueAsync(IStorageFile cueFile, IReadOnlyList<IStorageFile> others)
    {
        var cue = CueSheet.Parse(System.Text.Encoding.UTF8.GetString(await StorageHelpers.ReadAllBytesAsync(cueFile)));
        var files = new Dictionary<string, ChunkedData>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in cue.FileNames)
        {
            bool needed = cue.Tracks.Any(t => t.IsData && string.Equals(t.FileName, name, StringComparison.OrdinalIgnoreCase)) || cue.FileNames.Count() == 1;
            var file = await FindCompanionAsync(cueFile, others, name, ask: needed);
            if (file is null)
            {
                if (needed) return;
                continue; // a missing audio file only loses that track
            }
            files[name] = await LoadAsync(file);
        }
        SetIso(IsoDocument.Open(OpticalImage.FromCue(cue, files), cueFile.Name, null));
    }

    private async Task OpenMdsAsync(IStorageFile mdsFile, IReadOnlyList<IStorageFile> others)
    {
        var mds = await StorageHelpers.ReadAllBytesAsync(mdsFile);
        string mdfName = Core.Optical.Formats.MdsReader.DataFileName(mds, mdsFile.Name);
        var mdf = others.FirstOrDefault(f => Ext(f.Name) == "mdf") ?? await FindCompanionAsync(mdsFile, others, mdfName, ask: true);
        if (mdf is null) return;
        SetIso(IsoDocument.Open(Core.Optical.Formats.MdsReader.Read(mds, await LoadAsync(mdf)), mdf.Name, null));
    }

    private async Task OpenCcdAsync(IStorageFile ccdFile, IReadOnlyList<IStorageFile> others)
    {
        string ccd = System.Text.Encoding.UTF8.GetString(await StorageHelpers.ReadAllBytesAsync(ccdFile));
        var img = others.FirstOrDefault(f => Ext(f.Name) == "img") ?? await FindCompanionAsync(ccdFile, others, Path.ChangeExtension(ccdFile.Name, ".img"), ask: true);
        if (img is null) return;
        SetIso(IsoDocument.Open(Core.Optical.Formats.CcdReader.Read(ccd, await LoadAsync(img)), img.Name, null));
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
        if (!Document.IsDirty)
        {
            Status = "No changes to save.";
            return;
        }
        var doc = Document;
        await SaveWithReplacementsAsync(async () =>
        {
            await using var stream = await OpenOutputAsync(doc.File!);
            await doc.SaveAsync(doc.SaveFormats[0], stream, doc.FileName, _ => throw new InvalidOperationException("No companion file for in-place save."));
        });
        AfterSave(Document.FileName);
    });

    [RelayCommand(CanExecute = nameof(HasDocument))]
    private Task SaveAs() => RunSafeAsync("Save as", SaveAsCore);

    /// <summary>Save as / convert: choose a format (when there is a choice), then where to save.</summary>
    private async Task SaveAsCore()
    {
        if (Document is not { } doc) return;
        var format = doc.SaveFormats[0];
        if (doc.SaveFormats.Count > 1)
        {
            string source = doc is IsoDocument { Source: { } src }
                ? $"Source: {src.SourceFormat}, {src.CdTracks.Count} track(s){(src.HasAudio ? " including audio" : "")}."
                : "";
            var dlg = new SaveFormatDialogViewModel(doc.SaveFormats, source);
            if (!await ShowDialogAsync(dlg)) return;
            format = dlg.Selected;
            if (format.Id == "iso" && doc is IsoDocument { Source: { CdTracks.Count: > 1 } multi})
            {
                int audio = multi.CdTracks.Count(t => !t.IsData);
                int data = multi.CdTracks.Count - audio;
                if (!await ConfirmAsync("ISO keeps only one track",
                        $"This disc has {multi.CdTracks.Count} tracks ({data} data, {audio} audio). An ISO can hold only the first data track: " +
                        "CD music and the other tracks are left out, and games that check for their original CD usually report \"CD not found\".\n\n" +
                        "For use in emulators, BIN/CUE keeps every track. Save as ISO anyway?", "Save ISO anyway", "Cancel"))
                    return;
            }
        }
        string suggested = Path.GetFileNameWithoutExtension(doc.FileName) + "." + format.Extension;

        if (Storage is { CanSave: true } && !Platform.Services.PreferDownloads)
        {
            var file = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"Save as {format.Name}",
                SuggestedFileName = suggested,
                DefaultExtension = format.Extension,
                FileTypeChoices = [format.FileType],
                ShowOverwritePrompt = true,
            });
            if (file is null) return;
            var folder = await file.GetParentAsync();
            await SaveWithReplacementsAsync(async () =>
            {
                await using var stream = await OpenOutputAsync(file);
                await doc.SaveAsync(format, stream, file.Name, name => OpenCompanionAsync(folder, name));
            });
            doc.File = format == doc.SaveFormats.FirstOrDefault(f => f.Id is "iso" or "raw") ? file : null;
            doc.FileName = file.Name;
        }
        else
        {
            // No file system access (some browsers): the files become downloads, streamed in pieces.
            await using (var main = Platform.Services.OpenDownload(suggested))
                await doc.SaveAsync(format, main, suggested, name => Task.FromResult(Platform.Services.OpenDownload(name)));
            doc.FileName = suggested;
        }
        AfterSave(doc.FileName);
    }

    /// <summary>Creates a file next to the saved one (the .bin of BIN/CUE), or asks where to put it.</summary>
    private async Task<Stream> OpenCompanionAsync(IStorageFolder? folder, string name)
    {
        IStorageFile? file = null;
        // Never let "create file" truncate a file the open image is still being read from.
        if (folder?.TryGetLocalPath() is { } folderPath && Document is { } doc)
        {
            string target = Path.GetFullPath(Path.Combine(folderPath, name));
            if (doc.SourcePaths.Contains(target, StringComparer.OrdinalIgnoreCase)) return CreateReplacement(target);
        }
        if (folder is not null)
        {
            try
            {
                file = await folder.CreateFileAsync(name);
            }
            catch (Exception)
            {
                file = null;
            }
        }
        if (file is null && Storage is not null)
        {
            file = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"Save {name} (the data file that goes with the .cue)",
                SuggestedFileName = name,
                ShowOverwritePrompt = true,
            });
        }
        if (file is null) throw new OperationCanceledException("Saving was cancelled.");
        return await OpenOutputAsync(file);
    }

    /// <summary>
    /// Opens a file for writing. When the open image is being read from that same file
    /// (desktop), the output goes to a temporary file that replaces it when complete.
    /// </summary>
    private async Task<Stream> OpenOutputAsync(IStorageFile file)
    {
        if (file.TryGetLocalPath() is { } path && Document is { } doc &&
            doc.SourcePaths.Contains(Path.GetFullPath(path), StringComparer.OrdinalIgnoreCase))
            return CreateReplacement(Path.GetFullPath(path));
        var stream = await file.OpenWriteAsync();
        TryTruncate(stream);
        return stream;
    }

    /// <summary>Temporary files that replace their targets once the whole save has succeeded.</summary>
    private readonly List<string> _pendingReplacements = [];

    private const string TempSuffix = ".retroimage-tmp";

    private Stream CreateReplacement(string target)
    {
        _pendingReplacements.Add(target);
        return new FileStream(target + TempSuffix, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
    }

    /// <summary>Runs a save; on success temporary files replace their targets, on failure they are deleted.</summary>
    private async Task SaveWithReplacementsAsync(Func<Task> save)
    {
        _pendingReplacements.Clear();
        try
        {
            await save();
            // The source stays readable through its open handle (opened with FileShare.Delete).
            foreach (var target in _pendingReplacements) System.IO.File.Move(target + TempSuffix, target, overwrite: true);
        }
        catch
        {
            foreach (var target in _pendingReplacements)
            {
                try { System.IO.File.Delete(target + TempSuffix); } catch (IOException) { }
            }
            throw;
        }
        finally
        {
            _pendingReplacements.Clear();
        }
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
        if (Storage is { CanSave: true } && !Platform.Services.PreferDownloads)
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
