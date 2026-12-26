using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.Geometry;
using RetroImage.Core.Images;

namespace RetroImage.Core.Operations;

/// <summary>A file or folder to put on a new disk. Paths are relative and use '/'.</summary>
public sealed record SourceItem(string RelativePath, byte[]? Content, DateTime? Modified = null)
{
    public bool IsDirectory => Content is null;

    public static SourceItem File(string path, byte[] content, DateTime? modified = null) => new(path, content, modified);
    public static SourceItem Directory(string path, DateTime? modified = null) => new(path, null, modified);
}

public sealed class BuildResult
{
    public required DiskImage Image { get; init; }
    public required FloppyFormat Format { get; init; }
    public List<string> Skipped { get; } = [];
    public bool IsComplete => Skipped.Count == 0;
}

/// <summary>Creates a formatted disk image populated with a set of files.</summary>
public static class ImageBuilder
{
    /// <summary>
    /// Builds an image. When <paramref name="format"/> is null, the smallest standard
    /// format that holds everything is chosen; items that do not fit a fixed format
    /// are reported in <see cref="BuildResult.Skipped"/>.
    /// </summary>
    public static BuildResult Build(IReadOnlyList<SourceItem> items, FloppyFormat? format = null,
        FormatOptions? options = null, bool useLongNames = true)
    {
        if (format is not null) return BuildInto(items, format, options, useLongNames);

        // Cheap lower bound to skip formats that clearly cannot fit.
        long totalBytes = items.Where(i => !i.IsDirectory).Sum(i => (long)i.Content!.Length);
        foreach (var candidate in StandardFormats.All.Where(f => f.Id != "1680K"))
        {
            if (candidate.SizeBytes < totalBytes) continue;
            var result = BuildInto(items, candidate, options, useLongNames);
            if (result.IsComplete) return result;
        }
        return BuildInto(items, StandardFormats.F2880K, options, useLongNames);
    }

    private static BuildResult BuildInto(IReadOnlyList<SourceItem> items, FloppyFormat format,
        FormatOptions? options, bool useLongNames)
    {
        var image = DiskImage.CreateBlank(format.Geometry);
        var fs = Fat12Formatter.Format(image, format, options);
        fs.UseLongNames = useLongNames;
        var result = new BuildResult { Image = image, Format = format };

        // Directories first (shallowest first), then files in a stable order.
        var ordered = items
            .OrderBy(i => i.IsDirectory ? 0 : 1)
            .ThenBy(i => i.RelativePath.Count(c => c == '/'))
            .ThenBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase);

        foreach (var item in ordered)
        {
            string path = "/" + item.RelativePath.Replace('\\', '/').Trim('/');
            try
            {
                int slash = path.LastIndexOf('/');
                if (slash > 0) fs.CreateDirectories(path[..slash]);
                if (item.IsDirectory)
                {
                    if (!fs.Exists(path)) fs.CreateDirectory(path, item.Modified);
                }
                else
                {
                    fs.WriteFile(path, item.Content, item.Modified);
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException)
            {
                result.Skipped.Add($"{item.RelativePath}: {ex.Message}");
            }
        }
        image.IsDirty = false;
        return result;
    }
}
