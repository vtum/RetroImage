using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.Geometry;

namespace RetroImage.UI.ViewModels;

/// <summary>Hex/ASCII view of a single sector with LBA, CHS and cluster navigation.</summary>
public sealed partial class SectorViewModel(MainViewModel main) : ViewModelBase
{
    private DiskMap? _map;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PreviousCommand), nameof(NextCommand))]
    private long _lba;

    [ObservableProperty] private string _hexText = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private string _positionText = "";
    [ObservableProperty] private string _goToText = "";

    public long SectorCount => main.Document?.Image.SectorCount ?? 0;

    public void Reset()
    {
        Lba = 0;
        Refresh();
    }

    public void Refresh()
    {
        var doc = main.Document;
        if (doc is null)
        {
            HexText = Description = PositionText = "";
            _map = null;
            return;
        }
        _map = doc.FileSystem is null ? null : new DiskMap(doc.FileSystem);
        if (Lba >= SectorCount) Lba = Math.Max(0, SectorCount - 1);
        Render();
    }

    partial void OnLbaChanged(long value) => Render();

    private DiskGeometry? Geometry =>
        main.Document?.Image.Geometry ?? main.Document?.FileSystem?.Bpb.ToGeometry();

    private void Render()
    {
        var doc = main.Document;
        if (doc is null || SectorCount == 0) return;
        var bytes = doc.Image.ReadSector(Lba);

        var sb = new StringBuilder();
        for (int row = 0; row < bytes.Length; row += 16)
        {
            sb.Append(row.ToString("X3")).Append("  ");
            for (int i = 0; i < 16; i++)
            {
                sb.Append(bytes[row + i].ToString("X2")).Append(i == 7 ? "  " : " ");
            }
            sb.Append(' ');
            for (int i = 0; i < 16; i++)
            {
                byte b = bytes[row + i];
                sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            }
            sb.AppendLine();
        }
        HexText = sb.ToString();

        string chs = Geometry is { } g ? $"  ·  C/H/S {g.LbaToChs(Lba).Cylinder}/{g.LbaToChs(Lba).Head}/{g.LbaToChs(Lba).Sector}" : "";
        PositionText = $"Sector {Lba} of {SectorCount - 1}  ·  offset {Lba * doc.Image.BytesPerSector:X6}h{chs}";
        Description = _map?.Describe(Lba) ?? (Lba == 0 ? "Boot sector" : "File system not mounted");
    }

    private bool CanGoPrevious => Lba > 0;
    private bool CanGoNext => Lba < SectorCount - 1;

    [RelayCommand(CanExecute = nameof(CanGoPrevious))] private void Previous() => Lba--;
    [RelayCommand(CanExecute = nameof(CanGoNext))] private void Next() => Lba++;
    [RelayCommand] private void First() => Lba = 0;
    [RelayCommand] private void Last() => Lba = Math.Max(0, SectorCount - 1);

    [RelayCommand]
    private void GoToFat()
    {
        if (main.Document?.FileSystem is { } fs) Lba = fs.Bpb.FirstFatSector;
    }

    [RelayCommand]
    private void GoToRoot()
    {
        if (main.Document?.FileSystem is { } fs) Lba = fs.Bpb.FirstRootDirSector;
    }

    [RelayCommand]
    private void GoToData()
    {
        if (main.Document?.FileSystem is { } fs) Lba = fs.Bpb.FirstDataSector;
    }

    public void GoToCluster(int cluster)
    {
        if (main.Document?.FileSystem is { } fs) Lba = Math.Min(fs.ClusterToLba(cluster), SectorCount - 1);
    }

    /// <summary>Accepts "123" (LBA), "c45" (cluster) or "10/1/5" (C/H/S).</summary>
    [RelayCommand]
    private void GoTo()
    {
        string text = GoToText.Trim();
        if (text.Length == 0) return;
        try
        {
            if (text.StartsWith('c') || text.StartsWith('C'))
            {
                GoToCluster(int.Parse(text[1..]));
                return;
            }
            var parts = text.Split('/', ',');
            if (parts.Length == 3 && Geometry is { } g)
            {
                long lba = g.ChsToLba(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]));
                Lba = Math.Clamp(lba, 0, SectorCount - 1);
                return;
            }
            Lba = Math.Clamp(long.Parse(text), 0, SectorCount - 1);
        }
        catch (FormatException)
        {
            main.Status = "Go to: enter a sector number, c<cluster> or cylinder/head/sector.";
        }
    }
}
