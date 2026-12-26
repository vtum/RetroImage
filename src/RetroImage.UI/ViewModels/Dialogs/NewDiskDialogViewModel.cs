using CommunityToolkit.Mvvm.ComponentModel;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.Geometry;

namespace RetroImage.UI.ViewModels.Dialogs;

/// <summary>Format choice + FORMAT options. Used for "New disk", "Format" and "Create from files".</summary>
public sealed partial class NewDiskDialogViewModel : DialogViewModel
{
    /// <summary>Sentinel entry meaning "pick the smallest format that fits".</summary>
    public static readonly FloppyFormat AutoFormat =
        new("auto", "Automatic (smallest that fits)", StandardFormats.F1440K.Geometry, 0xF0, 1, 224, 9);

    private readonly string _title;
    private readonly string _acceptText;

    public NewDiskDialogViewModel(string title, string acceptText, bool allowAuto, bool showQuick, FloppyFormat? initial = null, string? initialLabel = null)
    {
        _title = title;
        _acceptText = acceptText;
        ShowQuick = showQuick;
        Formats = allowAuto ? [AutoFormat, .. StandardFormats.All, CustomFormat] : [.. StandardFormats.All, CustomFormat];
        _selectedFormat = allowAuto ? AutoFormat : initial ?? StandardFormats.F1440K;
        _label = initialLabel ?? "";
    }

    public static readonly FloppyFormat CustomFormat =
        new("custom", "Custom geometry…", StandardFormats.F1440K.Geometry, 0xF0, 1, 224, 9);

    public override string Title => _title;
    public override string AcceptText => _acceptText;

    public IReadOnlyList<FloppyFormat> Formats { get; }
    public bool ShowQuick { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustom), nameof(FormatDetails))]
    private FloppyFormat _selectedFormat;

    [ObservableProperty] private string _label;
    [ObservableProperty] private string _oemName = "RETROIMG";
    [ObservableProperty] private bool _writeBootCode = true;
    [ObservableProperty] private bool _quick;
    [ObservableProperty] private bool _useLongNames = true;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FormatDetails))] private decimal? _cylinders = 80;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FormatDetails))] private decimal? _heads = 2;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FormatDetails))] private decimal? _sectorsPerTrack = 18;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FormatDetails))] private decimal? _rootEntries = 224;

    public bool IsCustom => SelectedFormat == CustomFormat;

    public string FormatDetails
    {
        get
        {
            if (SelectedFormat == AutoFormat) return "The smallest standard format that holds all files is chosen.";
            var f = TryGetFormat(out var error);
            if (f is null) return error ?? "";
            return $"{f.Geometry} — {f.SizeBytes:N0} bytes, media {f.MediaDescriptor:X2}h, " +
                   $"{f.SectorsPerCluster * f.Geometry.BytesPerSector} B clusters, {f.RootEntries} root entries";
        }
    }

    /// <summary>The chosen format, or null for "automatic".</summary>
    public FloppyFormat? ResultFormat => SelectedFormat == AutoFormat ? null : TryGetFormat(out _);

    public FormatOptions Options => new()
    {
        VolumeLabel = string.IsNullOrWhiteSpace(Label) ? null : Label.Trim(),
        OemName = string.IsNullOrWhiteSpace(OemName) ? "RETROIMG" : OemName,
        WriteBootCode = WriteBootCode,
        Quick = Quick,
    };

    private FloppyFormat? TryGetFormat(out string? error)
    {
        error = null;
        if (!IsCustom) return SelectedFormat;
        try
        {
            var g = new DiskGeometry((int)(Cylinders ?? 0), (int)(Heads ?? 0), (int)(SectorsPerTrack ?? 0));
            if (g.Cylinders is < 1 or > 255 || g.Heads is < 1 or > 2 || g.SectorsPerTrack is < 1 or > 63)
            {
                error = "Cylinders 1–255, heads 1–2, sectors 1–63.";
                return null;
            }
            return StandardFormats.Custom(g, (int)(RootEntries ?? 0));
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    protected override string? Validate()
    {
        if (SelectedFormat != AutoFormat && TryGetFormat(out var error) is null) return error;
        if (Label.Trim().Length > 11) return "The volume label is limited to 11 characters.";
        if (Label.Any(c => c != ' ' && !ShortNameGenerator.IsValidShortChar(char.ToUpperInvariant(c))))
            return "The volume label contains characters DOS does not allow.";
        if (OemName.Length > 8) return "The OEM name is limited to 8 characters.";
        return null;
    }
}
