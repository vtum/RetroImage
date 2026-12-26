using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RetroImage.Core.FileSystems.Iso9660;

namespace RetroImage.UI.ViewModels.Dialogs;

public enum BootChoice
{
    None,
    Keep,
    File,
}

/// <summary>Volume, naming and El Torito boot settings used when an ISO is written.</summary>
public sealed partial class IsoSettingsDialogViewModel : DialogViewModel
{
    private readonly string _title;
    private readonly string _acceptText;
    private readonly IsoBootOptions? _existingBoot;
    private readonly Func<Task<(string Name, byte[] Data)?>> _pickBootFile;
    private byte[]? _bootFileData;

    public IsoSettingsDialogViewModel(string title, string acceptText, IsoBuildOptions current, Func<Task<(string Name, byte[] Data)?>> pickBootFile)
    {
        _title = title;
        _acceptText = acceptText;
        _pickBootFile = pickBootFile;
        _existingBoot = current.Boot;
        _volumeId = current.VolumeId;
        _publisherId = current.PublisherId;
        _preparerId = current.PreparerId;
        _applicationId = current.ApplicationId;
        _systemId = current.SystemId;
        _dosNames = current.Level == IsoInterchangeLevel.Level1;
        _joliet = current.Joliet;
        _bootChoice = current.Boot is null ? BootChoice.None : BootChoice.Keep;
    }

    public override string Title => _title;
    public override string AcceptText => _acceptText;

    [ObservableProperty] private string _volumeId;
    [ObservableProperty] private string _publisherId;
    [ObservableProperty] private string _preparerId;
    [ObservableProperty] private string _applicationId;
    [ObservableProperty] private string _systemId;
    [ObservableProperty] private bool _dosNames;
    [ObservableProperty] private bool _joliet;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBootNone), nameof(IsBootKeep), nameof(IsBootFile), nameof(BootSummary))]
    private BootChoice _bootChoice;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BootSummary))]
    private string? _bootFileName;

    public bool HasExistingBoot => _existingBoot is not null;

    public bool IsBootNone { get => BootChoice == BootChoice.None; set { if (value) BootChoice = BootChoice.None; } }
    public bool IsBootKeep { get => BootChoice == BootChoice.Keep; set { if (value) BootChoice = BootChoice.Keep; } }
    public bool IsBootFile { get => BootChoice == BootChoice.File; set { if (value) BootChoice = BootChoice.File; } }

    public string ExistingBootText => _existingBoot is { } b ? $"Keep the current boot image ({Describe(b.Image.Length, b.EffectiveMedia)})" : "";

    public string BootSummary => BootChoice switch
    {
        BootChoice.File when _bootFileData is not null => $"{BootFileName}: {Describe(_bootFileData.Length, BootCatalog.MediaForSize(_bootFileData.Length))}",
        BootChoice.File => "Choose a 1.2/1.44/2.88 MB floppy image (the CD boots as drive A:) or a no-emulation boot loader.",
        _ => "",
    };

    private static string Describe(long size, BootMediaType media) => media switch
    {
        BootMediaType.NoEmulation => $"{size:N0} bytes, no emulation",
        BootMediaType.HardDisk => $"{size:N0} bytes, hard disk emulation",
        _ => $"{size / 1024:N0} KB floppy emulation — boots as drive A:",
    };

    /// <summary>Pre-selects a boot image (used by "bootable CD from this floppy").</summary>
    public void UseBootImage(string name, byte[] data)
    {
        _bootFileData = data;
        BootFileName = name;
        BootChoice = BootChoice.File;
    }

    [RelayCommand]
    private async Task ChooseBootFile()
    {
        var picked = await _pickBootFile();
        if (picked is null) return;
        UseBootImage(picked.Value.Name, picked.Value.Data);
    }

    public IsoBuildOptions ToOptions() => new()
    {
        VolumeId = VolumeId.Trim(),
        PublisherId = PublisherId.Trim(),
        PreparerId = PreparerId.Trim(),
        ApplicationId = ApplicationId.Trim(),
        SystemId = SystemId.Trim(),
        Level = DosNames ? IsoInterchangeLevel.Level1 : IsoInterchangeLevel.Level2,
        Joliet = Joliet,
        Boot = BootChoice switch
        {
            BootChoice.Keep => _existingBoot,
            BootChoice.File when _bootFileData is not null => new IsoBootOptions { Image = _bootFileData },
            _ => null,
        },
    };

    protected override string? Validate()
    {
        if (VolumeId.Trim().Length > 32) return "The volume ID is limited to 32 characters.";
        if (BootChoice == BootChoice.File)
        {
            if (_bootFileData is null) return "Choose a boot image file, or select another boot option.";
            if (_bootFileData.Length == 0) return "The boot image is empty.";
            if (_bootFileData.Length > 64 * 1024 * 1024) return "The boot image is too large.";
        }
        return null;
    }
}
