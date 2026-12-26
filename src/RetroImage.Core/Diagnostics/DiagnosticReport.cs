namespace RetroImage.Core.Diagnostics;

public enum Severity
{
    Info,
    Warning,
    Error,
}

/// <summary>A one-click fix for a finding. <see cref="Apply"/> modifies the disk image in place.</summary>
public sealed record RepairAction(string Label, Action Apply, string? Description = null);

public sealed class Finding
{
    public required Severity Severity { get; init; }

    /// <summary>Stable identifier for the kind of problem (e.g. "FAT_MISMATCH").</summary>
    public required string Code { get; init; }
    public required string Message { get; init; }

    /// <summary>Where the problem is: a path, sector or cluster description.</summary>
    public string? Location { get; init; }
    public List<RepairAction> Repairs { get; init; } = [];

    public override string ToString() => $"[{Severity}] {Code}: {Message}" + (Location is null ? "" : $" ({Location})");
}

public sealed class DiagnosticReport
{
    public List<Finding> Findings { get; } = [];

    /// <summary>False when the file system could not be mounted at all.</summary>
    public bool FileSystemMounted { get; set; }

    public int Errors => Findings.Count(f => f.Severity == Severity.Error);
    public int Warnings => Findings.Count(f => f.Severity == Severity.Warning);
    public bool IsClean => Errors == 0 && Warnings == 0;

    public Finding Add(Severity severity, string code, string message, string? location = null, params RepairAction[] repairs)
    {
        var f = new Finding { Severity = severity, Code = code, Message = message, Location = location, Repairs = [.. repairs] };
        Findings.Add(f);
        return f;
    }
}
