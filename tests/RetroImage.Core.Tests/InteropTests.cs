using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.FileSystems.Iso9660;
using RetroImage.Core.Geometry;
using RetroImage.Core.Images;
using RetroImage.Core.Optical;

namespace RetroImage.Core.Tests;

/// <summary>
/// Cross-checks against independent tools. CI creates images with genisoimage and
/// mtools for these tests to read, and validates the samples written here with
/// isovfy/isoinfo and fsck.vfat/mtools. Locally (no environment variables) they do nothing.
/// </summary>
public class InteropTests
{
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    [Fact]
    public void Write_samples_for_external_validation()
    {
        if (Env("RETROIMAGE_SAMPLES_OUT") is not { } dir) return;
        Directory.CreateDirectory(dir);

        var floppy = Fat12Formatter.CreateBlank(StandardFormats.F1440K, new FormatOptions { VolumeLabel = "RETROIMAGE" });
        var fs = Fat12FileSystem.Mount(floppy);
        fs.WriteFile("/HELLO.TXT", "Hello from RetroImage"u8);
        fs.CreateDirectories("/Long Directory Name/Sub");
        fs.WriteFile("/Long Directory Name/Sub/A long file name.txt", "long name content"u8);
        for (int i = 0; i < 40; i++) fs.WriteFile($"/Long Directory Name/file{i:D2}.bin", new byte[700 * (i + 1)]);
        File.WriteAllBytes(Path.Combine(dir, "floppy.img"), floppy.ToRawBytes());

        var root = IsoTreeNode.CreateRoot();
        root.SetFile("/README.TXT", new BytesFileData("Hello CD"u8.ToArray()));
        root.SetFile("/Setup Program.exe", new BytesFileData(new byte[5000]));
        root.SetFile("/DATA/levels/Level one.map", new BytesFileData(new byte[70_000]));
        for (int i = 0; i < 120; i++) root.SetFile($"/MANY/Item {i:D3}.txt", new BytesFileData([(byte)i]));
        var iso = IsoBuilder.BuildToArray(root, new IsoBuildOptions
        {
            VolumeId = "RETROIMAGE",
            Boot = new IsoBootOptions { Image = floppy.ToRawBytes() },
        }, out _);
        File.WriteAllBytes(Path.Combine(dir, "sample.iso"), iso);
    }

    [Fact]
    public void Reads_iso_made_by_genisoimage()
    {
        if (Env("RETROIMAGE_EXTERNAL_ISO") is not { } path) return;
        var image = OpticalImage.FromIso(ChunkedData.FromBytes(File.ReadAllBytes(path)));

        var rr = IsoVolume.Open(image.Data);
        Assert.True(rr.HasRockRidge);
        Assert.Equal(IsoNameSpace.RockRidge, rr.NameSpace);
        Assert.Equal("hello from genisoimage\n"u8.ToArray(), rr.ReadFile("/hello.txt"));
        Assert.Equal("nested\n"u8.ToArray(), rr.ReadFile("/Long Directory Name/nested file.txt"));

        var joliet = IsoVolume.Open(image.Data, IsoNameSpace.Joliet);
        Assert.Equal(IsoNameSpace.Joliet, joliet.NameSpace);
        Assert.NotNull(joliet.Find("/Long Directory Name/nested file.txt"));

        var report = IsoChecker.Check(image);
        Assert.DoesNotContain(report.Findings, f => f.Severity == Diagnostics.Severity.Error);
    }

    [Fact]
    public void Reads_floppy_made_by_mtools()
    {
        if (Env("RETROIMAGE_EXTERNAL_FLOPPY") is not { } path) return;
        var image = ImageLoader.Load(File.ReadAllBytes(path));
        var fs = Fat12FileSystem.Mount(image);
        Assert.Equal("hello from mtools\n"u8.ToArray(), fs.ReadFile("/HELLO.TXT"));
        Assert.Equal("long\n"u8.ToArray(), fs.ReadFile("/Long File Name.text"));
        var report = Fat12Checker.Check(image);
        Assert.True(report.IsClean, string.Join("\n", report.Findings));
    }
}
