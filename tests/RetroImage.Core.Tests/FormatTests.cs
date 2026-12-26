using RetroImage.Core.Diagnostics;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.Geometry;
using RetroImage.Core.Images;

namespace RetroImage.Core.Tests;

public class FormatTests
{
    public static TheoryData<string> AllFormats()
    {
        var data = new TheoryData<string>();
        foreach (var f in StandardFormats.All) data.Add(f.Id);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllFormats))]
    public void Blank_image_has_expected_size_and_mounts_clean(string id)
    {
        var format = StandardFormats.FromId(id)!;
        var image = Fat12Formatter.CreateBlank(format, new FormatOptions { VolumeLabel = "TEST" });

        Assert.Equal(format.SizeBytes, image.Length);
        var fs = Fat12FileSystem.Mount(image);
        Assert.False(fs.BpbInferred);
        Assert.Equal("TEST", fs.VolumeLabel);
        Assert.Empty(fs.List());
        Assert.Equal(fs.TotalBytes, fs.FreeBytes);

        var report = Fat12Checker.Check(image);
        Assert.True(report.IsClean, string.Join("\n", report.Findings));
    }

    [Theory]
    [InlineData("1440K", 2847)] // well-known DOS values
    [InlineData("720K", 713)]
    [InlineData("360K", 354)]
    [InlineData("1200K", 2371)]
    public void Cluster_counts_match_dos(string id, int clusters)
    {
        var fs = Fat12FileSystem.Mount(Fat12Formatter.CreateBlank(StandardFormats.FromId(id)!));
        Assert.Equal(clusters, fs.Fat.ClusterCount);
    }

    [Fact]
    public void Boot_sector_has_signature_jump_and_bpb()
    {
        var image = Fat12Formatter.CreateBlank(StandardFormats.F1440K);
        var s = image.Sector(0);
        Assert.Equal(0xEB, s[0]);
        Assert.Equal(0x90, s[2]);
        Assert.Equal(0x55, s[510]);
        Assert.Equal(0xAA, s[511]);
        var bpb = BootSector.Parse(s);
        Assert.Equal(2880, bpb.TotalSectors);
        Assert.Equal(0xF0, bpb.MediaDescriptor);
        Assert.Equal("FAT12", bpb.FileSystemType);
        Assert.Equal(0xFF0, new Fat12Table(image, bpb).Get(0));
    }

    [Fact]
    public void Custom_geometry_produces_valid_fat12()
    {
        var format = StandardFormats.Custom(new DiskGeometry(82, 2, 10));
        var image = Fat12Formatter.CreateBlank(format);
        var fs = Fat12FileSystem.Mount(image);
        Assert.True(fs.Fat.ClusterCount < 4085);
        Assert.True(Fat12Checker.Check(image).IsClean);
    }

    [Fact]
    public void Quick_format_wipes_files()
    {
        var image = Fat12Formatter.CreateBlank(StandardFormats.F720K);
        var fs = Fat12FileSystem.Mount(image);
        fs.WriteFile("/A.TXT", new byte[5000]);
        fs = Fat12Formatter.Format(image, StandardFormats.F720K, new FormatOptions { Quick = true });
        Assert.Empty(fs.List());
        Assert.Equal(fs.TotalBytes, fs.FreeBytes);
    }

    [Fact]
    public void Format_can_change_size()
    {
        var image = Fat12Formatter.CreateBlank(StandardFormats.F720K);
        Fat12Formatter.Format(image, StandardFormats.F1440K);
        Assert.Equal(1_474_560, image.Length);
        Assert.Equal(2880, Fat12FileSystem.Mount(image).Bpb.TotalSectors);
    }

    [Fact]
    public void Dos1_disk_without_bpb_is_inferred()
    {
        var image = Fat12Formatter.CreateBlank(StandardFormats.F160K);
        Fat12FileSystem.Mount(image).WriteFile("/HELLO.TXT", "hi"u8);
        image.Bytes(0, 512).Clear(); // remove BPB, keep FAT (media FE)

        var fs = Fat12FileSystem.Mount(image);
        Assert.True(fs.BpbInferred);
        Assert.Equal("hi"u8.ToArray(), fs.ReadFile("/HELLO.TXT"));

        var report = Fat12Checker.Check(image);
        var finding = Assert.Single(report.Findings, f => f.Code == "NO_BPB");
        Assert.Equal(Severity.Info, finding.Severity);
    }

    [Fact]
    public void Code_page_437_has_128_upper_characters_and_round_trips()
    {
        for (int b = 0; b < 256; b++)
        {
            char c = CodePage437.ToChar((byte)b);
            Assert.True(CodePage437.TryGetByte(c, out var back));
            Assert.Equal((byte)b, back);
        }
    }

    [Fact]
    public void Image_loader_recognises_standard_sizes()
    {
        var img = ImageLoader.Load(new byte[737_280]);
        Assert.Equal(StandardFormats.F720K.Geometry, img.Geometry);
        Assert.Empty(img.LoadWarnings);

        var odd = ImageLoader.Load(new byte[1000]);
        Assert.Null(odd.Geometry);
        Assert.NotEmpty(odd.LoadWarnings);
    }
}
