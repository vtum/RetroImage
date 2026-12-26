using Avalonia.Platform.Storage;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.Images;

namespace RetroImage.UI.Models;

/// <summary>An open disk image plus its mounted file system (null when the FS is too damaged to mount).</summary>
public sealed class DiskDocument
{
    public DiskDocument(DiskImage image, string fileName, IStorageFile? file)
    {
        Image = image;
        FileName = fileName;
        File = file;
        Remount();
    }

    public DiskImage Image { get; }
    public string FileName { get; set; }

    /// <summary>The file the image was loaded from / last saved to (null for new disks).</summary>
    public IStorageFile? File { get; set; }

    public Fat12FileSystem? FileSystem { get; private set; }
    public IReadOnlyList<string> MountProblems { get; private set; } = [];

    /// <summary>Saving back to the original file is only possible for raw images.</summary>
    public bool CanSaveInPlace => File is not null && Image.SourceFormat == "Raw";

    /// <summary>Re-reads the BPB; call after operations that rewrite the boot sector or resize the image.</summary>
    public void Remount()
    {
        bool useLfn = FileSystem?.UseLongNames ?? true;
        Fat12FileSystem.TryMount(Image, out var fs, out var problems);
        FileSystem = fs;
        if (fs is not null) fs.UseLongNames = useLfn;
        MountProblems = problems;
    }
}
