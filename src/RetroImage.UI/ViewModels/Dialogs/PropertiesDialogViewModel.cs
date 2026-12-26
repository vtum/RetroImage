using CommunityToolkit.Mvvm.ComponentModel;
using RetroImage.Core.FileSystems.Fat12;

namespace RetroImage.UI.ViewModels.Dialogs;

/// <summary>Shows entry details and edits DOS attributes and the modification time.</summary>
public sealed partial class PropertiesDialogViewModel : DialogViewModel
{
    public PropertiesDialogViewModel(FatEntry entry, IReadOnlyList<int> clusters)
    {
        Entry = entry;
        _readOnly = entry.Attributes.HasFlag(FatAttributes.ReadOnly);
        _hidden = entry.Attributes.HasFlag(FatAttributes.Hidden);
        _system = entry.Attributes.HasFlag(FatAttributes.System);
        _archive = entry.Attributes.HasFlag(FatAttributes.Archive);
        var modified = entry.Modified ?? DateTime.Now;
        _modifiedDate = modified.Date;
        _modifiedTime = modified.TimeOfDay;
        Clusters = clusters.Count == 0 ? "none" : FormatClusterRuns(clusters);
    }

    public FatEntry Entry { get; }
    public override string Title => $"Properties — {Entry.Name}";

    public string Kind => Entry.IsDirectory ? "Directory" : "File";
    public string SizeText => Entry.IsDirectory ? "—" : $"{Entry.Size:N0} bytes";
    public string CreatedText => Entry.Created?.ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
    public string Clusters { get; }

    [ObservableProperty] private bool _readOnly;
    [ObservableProperty] private bool _hidden;
    [ObservableProperty] private bool _system;
    [ObservableProperty] private bool _archive;
    [ObservableProperty] private DateTime? _modifiedDate;
    [ObservableProperty] private TimeSpan? _modifiedTime;

    public FatAttributes Attributes =>
        (ReadOnly ? FatAttributes.ReadOnly : 0) | (Hidden ? FatAttributes.Hidden : 0) |
        (System ? FatAttributes.System : 0) | (Archive ? FatAttributes.Archive : 0);

    public DateTime Modified => (ModifiedDate?.Date ?? DateTime.Today) + (ModifiedTime ?? TimeSpan.Zero);

    protected override string? Validate() =>
        Modified < DosDateTime.MinValue || Modified > DosDateTime.MaxValue ? "DOS dates must be between 1980 and 2107." : null;

    /// <summary>"2–5, 9, 12–14" style list of cluster runs.</summary>
    private static string FormatClusterRuns(IReadOnlyList<int> clusters)
    {
        var runs = new List<string>();
        int start = clusters[0], prev = clusters[0];
        foreach (int c in clusters.Skip(1).Append(-1))
        {
            if (c == prev + 1) { prev = c; continue; }
            runs.Add(start == prev ? $"{start}" : $"{start}–{prev}");
            start = prev = c;
        }
        string text = string.Join(", ", runs);
        return runs.Count > 1 ? $"{text}  ({runs.Count} fragments)" : text;
    }
}
