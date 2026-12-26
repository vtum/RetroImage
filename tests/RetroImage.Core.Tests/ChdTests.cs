using RetroImage.Core.FileSystems.Iso9660;
using RetroImage.Core.Optical;
using RetroImage.Core.Optical.Chd;

namespace RetroImage.Core.Tests;

/// <summary>
/// CHD reading is verified against images made by MAME's chdman in CI
/// (RETROIMAGE_CHD_DIR). They are built from the sample ISO written by
/// <see cref="InteropTests.Write_samples_for_external_validation"/>.
/// </summary>
public class ChdTests
{
    private static string? ChdDir => Environment.GetEnvironmentVariable("RETROIMAGE_CHD_DIR") is { Length: > 0 } v ? v : null;

    [Fact]
    public void Crc16_matches_ccitt_false()
    {
        Assert.Equal(0x29B1, ChdFile.Crc16("123456789"u8));
    }

    [Fact]
    public void Non_chd_data_is_not_detected()
    {
        Assert.False(ChdFile.IsChd(ChunkedData.FromBytes(new byte[4096])));
    }

    [Theory]
    [InlineData("default.chd")]
    [InlineData("cdlz.chd")]
    [InlineData("cdzl.chd")]
    [InlineData("cdfl.chd")]
    [InlineData("mixed.chd")]
    public void Reads_chd_made_by_chdman(string file)
    {
        if (ChdDir is not { } dir) return;
        var data = ChunkedData.FromBytes(File.ReadAllBytes(Path.Combine(dir, file)));
        Assert.True(ChdFile.IsChd(data));

        var image = OpticalImage.FromChd(data);
        Assert.Equal("CHD", image.SourceFormat);
        Assert.Empty(image.Chd!.Verify());

        var vol = IsoVolume.Open(image.Data);
        Assert.Equal("RETROIMAGE", vol.Primary.VolumeId);
        Assert.Equal("Hello CD"u8.ToArray(), vol.ReadFile("/README.TXT"));
        Assert.Equal(new byte[70_000], vol.ReadFile("/DATA/levels/Level one.map"));
        Assert.Equal(120, vol.List("/MANY").Count);
        Assert.NotNull(vol.Boot);

        var report = IsoChecker.Check(image);
        Assert.Contains(report.Findings, f => f.Code == "CHD_OK");
        Assert.DoesNotContain(report.Findings, f => f.Severity == Diagnostics.Severity.Error);
    }

    [Fact]
    public void Mixed_mode_chd_lists_audio_track()
    {
        if (ChdDir is not { } dir) return;
        var image = OpticalImage.FromChd(ChunkedData.FromBytes(File.ReadAllBytes(Path.Combine(dir, "mixed.chd"))));
        Assert.Equal(2, image.Tracks.Count);
        Assert.StartsWith("AUDIO", image.Tracks[1].Type);
    }

    [Fact]
    public void Zstd_chd_reports_unsupported_codec()
    {
        if (ChdDir is not { } dir || !File.Exists(Path.Combine(dir, "cdzs.chd"))) return;
        var data = ChunkedData.FromBytes(File.ReadAllBytes(Path.Combine(dir, "cdzs.chd")));
        var ex = Assert.Throws<NotSupportedException>(() => OpticalImage.FromChd(data));
        Assert.Contains("zstd", ex.Message);
    }
}
