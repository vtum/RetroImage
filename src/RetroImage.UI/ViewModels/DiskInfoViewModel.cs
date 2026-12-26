using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.UI.Models;
using RetroImage.UI.ViewModels.Dialogs;

namespace RetroImage.UI.ViewModels;

public sealed record InfoRow(string Group, string Name, string Value);

/// <summary>Image, geometry and file system details of the open image.</summary>
public sealed partial class DiskInfoViewModel(MainViewModel main) : ViewModelBase
{
    public ObservableCollection<InfoRow> Rows { get; } = [];

    public void Refresh()
    {
        Rows.Clear();
        if (main.Document is not { } doc) return;
        try
        {
            foreach (var row in doc.InfoRows()) Rows.Add(row);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            Rows.Add(new InfoRow("Error", "Reading details failed", ex.Message));
        }
    }

    [RelayCommand]
    private Task ChangeLabel() => main.RunSafeAsync("Volume label", async () =>
    {
        if (main.Document is not FloppyDocument { FileSystem: { } fs }) return;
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
        if (main.Document is not FloppyDocument { FileSystem: { } fs }) return;
        fs.UseLongNames = !fs.UseLongNames;
        Refresh();
        main.Status = fs.UseLongNames
            ? "New files get long file names when they are not valid 8.3 names."
            : "New files get 8.3 names only (best for DOS before Windows 95).";
    }
}
