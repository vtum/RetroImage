using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RetroImage.Core.Diagnostics;
using RetroImage.Core.FileSystems.Fat12;

namespace RetroImage.UI.ViewModels;

public sealed class RepairViewModel(RepairAction action, IAsyncRelayCommand<RepairAction> apply)
{
    public RepairAction Action { get; } = action;
    public string Label => Action.Label;
    public string? Description => Action.Description;
    public IAsyncRelayCommand<RepairAction> ApplyCommand { get; } = apply;
}

public sealed class FindingViewModel(Finding finding, IAsyncRelayCommand<RepairAction> apply)
{
    public Finding Finding { get; } = finding;
    public string Message => Finding.Message;
    public string? Location => Finding.Location;
    public bool HasLocation => Finding.Location is not null;
    public string Code => Finding.Code;
    public Severity Severity => Finding.Severity;

    public string SeverityText => Finding.Severity switch
    {
        Severity.Error => "ERROR",
        Severity.Warning => "WARNING",
        _ => "INFO",
    };

    public string SeverityColor => Finding.Severity switch
    {
        Severity.Error => "#C42B1C",
        Severity.Warning => "#9D5D00",
        _ => "#0F6CBD",
    };

    public IReadOnlyList<RepairViewModel> Repairs { get; } = finding.Repairs.Select(r => new RepairViewModel(r, apply)).ToList();
    public bool HasRepairs => Repairs.Count > 0;
}

/// <summary>Runs the FAT12 checker and applies the repairs the user picks.</summary>
public sealed partial class CheckDiskViewModel(MainViewModel main) : ViewModelBase
{
    public ObservableCollection<FindingViewModel> Findings { get; } = [];

    [ObservableProperty]
    private string _summary = "Run a check to look for problems in the disk image.";

    [ObservableProperty]
    private bool _hasRun;

    public void Clear()
    {
        Findings.Clear();
        HasRun = false;
        Summary = "Run a check to look for problems in the disk image.";
    }

    [RelayCommand]
    private void RunCheck()
    {
        var doc = main.Document;
        if (doc is null) return;
        var report = Fat12Checker.Check(doc.Image);

        Findings.Clear();
        foreach (var f in report.Findings.OrderByDescending(f => f.Severity))
            Findings.Add(new FindingViewModel(f, ApplyRepairCommand));
        HasRun = true;

        Summary = !report.FileSystemMounted
            ? $"The file system could not be mounted. {report.Errors} error(s) — repair the boot sector to continue."
            : report.IsClean
                ? "No problems found."
                : $"{report.Errors} error(s), {report.Warnings} warning(s) found.";
        main.Status = "Check disk: " + Summary;
    }

    [RelayCommand]
    private Task ApplyRepair(RepairAction? action) => main.RunSafeAsync("Repair", async () =>
    {
        if (action is null || main.Document is null) return;
        if (!await main.ConfirmAsync("Apply repair", $"{action.Label}?\n\n{action.Description}".TrimEnd(), "Apply", "Cancel"))
            return;
        action.Apply();
        main.Document.Image.IsDirty = true;
        // Repairs can rewrite the BPB or resize the image, so remount before refreshing.
        main.NotifyDocumentChanged(remount: true);
        RunCheck();
        main.Status = $"Applied: {action.Label}. " + Summary;
    });

    [RelayCommand]
    private Task RepairAll() => main.RunSafeAsync("Repair all", async () =>
    {
        if (main.Document is null) return;
        if (!await main.ConfirmAsync("Repair all",
                "Apply the first suggested repair for every problem, re-checking after each one? Lost clusters are freed rather than recovered.",
                "Repair all", "Cancel"))
            return;

        int applied = 0;
        for (int round = 0; round < 50; round++)
        {
            var report = Fat12Checker.Check(main.Document.Image);
            var next = report.Findings
                .Where(f => f.Severity != Severity.Info && f.Repairs.Count > 0)
                .OrderByDescending(f => f.Severity)
                .FirstOrDefault();
            if (next is null) break;
            next.Repairs[0].Apply();
            main.Document.Remount();
            applied++;
        }
        main.Document.Image.IsDirty |= applied > 0;
        main.NotifyDocumentChanged(remount: true);
        RunCheck();
        main.Status = $"Applied {applied} repair(s). " + Summary;
    });
}
