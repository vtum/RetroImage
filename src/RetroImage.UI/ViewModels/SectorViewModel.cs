using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RetroImage.UI.ViewModels;

public sealed record SectorBookmark(string Label, long Lba, IRelayCommand Command);

/// <summary>Hex/ASCII view of a single sector with sector, C/H/S (or MSF) and cluster navigation.</summary>
public sealed partial class SectorViewModel(MainViewModel main) : ViewModelBase
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PreviousCommand), nameof(NextCommand))]
    private long _lba;

    [ObservableProperty] private string _hexText = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private string _positionText = "";
    [ObservableProperty] private string _goToText = "";
    [ObservableProperty] private string? _note;

    public ObservableCollection<SectorBookmark> Bookmarks { get; } = [];

    public long SectorCount => main.Document?.SectorCount ?? 0;

    public void Reset()
    {
        Lba = 0;
        Refresh();
    }

    public void Refresh()
    {
        var doc = main.Document;
        Bookmarks.Clear();
        if (doc is null)
        {
            HexText = Description = PositionText = "";
            Note = null;
            return;
        }
        foreach (var (label, lba) in doc.Bookmarks)
        {
            long target = lba;
            Bookmarks.Add(new SectorBookmark(label, target, new RelayCommand(() => GoTo(target))));
        }
        Note = doc.SectorViewNote;
        if (Lba >= SectorCount) Lba = Math.Max(0, SectorCount - 1);
        Render();
        PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
    }

    partial void OnLbaChanged(long value) => Render();

    public void GoTo(long lba) => Lba = Math.Clamp(lba, 0, Math.Max(0, SectorCount - 1));

    private void Render()
    {
        var doc = main.Document;
        if (doc is null || SectorCount == 0)
        {
            HexText = "";
            PositionText = "";
            Description = "";
            return;
        }

        byte[] bytes;
        try
        {
            bytes = doc.ReadSector(Lba);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentOutOfRangeException)
        {
            HexText = "";
            Description = "Cannot read this sector: " + ex.Message;
            return;
        }

        var sb = new StringBuilder(bytes.Length * 4);
        for (int row = 0; row < bytes.Length; row += 16)
        {
            sb.Append(row.ToString("X3")).Append("  ");
            for (int i = 0; i < 16; i++)
                sb.Append(bytes[row + i].ToString("X2")).Append(i == 7 ? "  " : " ");
            sb.Append(' ');
            for (int i = 0; i < 16; i++)
            {
                byte b = bytes[row + i];
                sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            }
            sb.AppendLine();
        }
        HexText = sb.ToString();

        string chs = doc.ChsText(Lba) is { } c ? $"  ·  {c}" : "";
        PositionText = $"Sector {Lba} of {SectorCount - 1}  ·  offset {Lba * doc.SectorSize:X8}h  ·  {doc.SectorSize} bytes{chs}";
        try
        {
            Description = doc.DescribeSector(Lba);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentOutOfRangeException)
        {
            Description = "";
        }
    }

    private bool CanGoPrevious => Lba > 0;
    private bool CanGoNext => Lba < SectorCount - 1;

    [RelayCommand(CanExecute = nameof(CanGoPrevious))] private void Previous() => Lba--;
    [RelayCommand(CanExecute = nameof(CanGoNext))] private void Next() => Lba++;
    [RelayCommand] private void First() => GoTo(0);
    [RelayCommand] private void Last() => GoTo(SectorCount - 1);

    /// <summary>Accepts "123" (sector), "c45" (floppy cluster) or "10/1/5" (floppy C/H/S).</summary>
    [RelayCommand]
    private void GoToInput()
    {
        string text = GoToText.Trim();
        var doc = main.Document;
        if (text.Length == 0 || doc is null) return;
        try
        {
            if (text.StartsWith('c') || text.StartsWith('C'))
            {
                if (doc.ClusterToLba(int.Parse(text[1..])) is long lba) GoTo(lba);
                else main.Status = "Clusters only exist on floppy images.";
                return;
            }
            var parts = text.Split('/', ',');
            if (parts.Length == 3 && doc is Models.FloppyDocument { Image.Geometry: { } g })
            {
                GoTo(g.ChsToLba(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2])));
                return;
            }
            GoTo(long.Parse(text));
        }
        catch (FormatException)
        {
            main.Status = "Go to: enter a sector number, c<cluster> or cylinder/head/sector.";
        }
    }
}
