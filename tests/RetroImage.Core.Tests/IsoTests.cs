using System.Text;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.FileSystems.Iso9660;
using RetroImage.Core.Geometry;
using RetroImage.Core.Optical;

namespace RetroImage.Core.Tests;

public class IsoTests
{
    private static byte[] Pattern(int length, int seed = 1)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static IsoTreeNode SampleTree()
    {
        var root = IsoTreeNode.CreateRoot();
        root.SetFile("/README.TXT", new BytesFileData("Hello CD"u8.ToArray()), new DateTimeOffset(1996, 5, 4, 3, 2, 0, TimeSpan.Zero));
        root.SetFile("/Setup Program.exe", new BytesFileData(Pattern(5000)));
        root.SetFile("/DATA/levels/Level one.map", new BytesFileData(Pattern(70_000, 2)));
        root.SetFile("/DATA/empty.dat", new BytesFileData([]));
        root.CreateDirectories("/EMPTYDIR");
        return root;
    }

    private static IsoVolume Open(byte[] iso, IsoNameSpace? ns = null) =>
        IsoVolume.Open(OpticalImage.FromIso(ChunkedData.FromBytes(iso)).Data, ns);

    [Fact]
    public void Build_and_read_back_with_joliet()
    {
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions { VolumeId = "TEST_CD" }, out var result);
        Assert.Equal(0, iso.Length % 2048);
        Assert.Equal(result.TotalBytes, iso.Length);

        var vol = Open(iso);
        Assert.Equal(IsoNameSpace.Joliet, vol.NameSpace);
        Assert.Equal("TEST_CD", vol.Primary.VolumeId);
        Assert.True(vol.HasTerminator);
        Assert.Equal(iso.Length / 2048, vol.Primary.VolumeSpaceSize);

        var names = vol.List("/").Select(e => e.Name).ToList();
        Assert.Equal(["DATA", "EMPTYDIR", "README.TXT", "Setup Program.exe"], names.Order(StringComparer.Ordinal));
        Assert.Equal("Hello CD"u8.ToArray(), vol.ReadFile("/README.TXT"));
        Assert.Equal(Pattern(70_000, 2), vol.ReadFile("/DATA/levels/Level one.map"));
        Assert.Empty(vol.ReadFile("/DATA/empty.dat"));
        Assert.Equal(new DateTimeOffset(1996, 5, 4, 3, 2, 0, TimeSpan.Zero), vol.Find("/README.TXT")!.Recorded);

        // Joliet entries know their ISO 9660 (DOS) names.
        Assert.Equal("SETUPPRO.EXE;1", vol.Find("/Setup Program.exe")!.IsoName);
        Assert.Equal("LEVELS", vol.Find("/DATA/levels")!.IsoName);
        Assert.Equal("DATA", vol.Find("/DATA")!.IsoName); // contains only a subdirectory
        Assert.Equal("EMPTYDIR", vol.Find("/EMPTYDIR")!.IsoName); // empty: matched by name
    }

    [Fact]
    public void Primary_tree_uses_dos_compatible_names()
    {
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions(), out _);
        var vol = Open(iso, IsoNameSpace.Iso9660);
        Assert.Equal(IsoNameSpace.Iso9660, vol.NameSpace);
        foreach (var e in vol.EnumerateAll())
            Assert.True(IsoNames.IsValid(e.IsoName, e.IsDirectory, IsoInterchangeLevel.Level1), e.IsoName);
        Assert.Equal(Pattern(5000), vol.ReadFile("/SETUPPRO.EXE"));
    }

    [Fact]
    public void Without_joliet_only_primary_descriptor_exists()
    {
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions { Joliet = false }, out _);
        var vol = Open(iso);
        Assert.Null(vol.Joliet);
        Assert.Equal(IsoNameSpace.Iso9660, vol.NameSpace);
        Assert.NotNull(vol.Find("/DATA/LEVELS/LEVELONE.MAP"));
    }

    [Fact]
    public void Level2_allows_longer_names()
    {
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions { Joliet = false, Level = IsoInterchangeLevel.Level2 }, out _);
        var vol = Open(iso);
        Assert.NotNull(vol.Find("/SETUPPROGRAM.EXE"));
    }

    [Fact]
    public void Path_table_matches_directories()
    {
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions(), out _);
        var vol = Open(iso);
        var report = IsoChecker.Check(OpticalImage.FromIso(ChunkedData.FromBytes(iso)));
        Assert.True(report.IsClean, string.Join("\n", report.Findings));
    }

    [Fact]
    public void Many_files_span_several_directory_sectors()
    {
        var root = IsoTreeNode.CreateRoot();
        for (int i = 0; i < 300; i++) root.SetFile($"/BIG/File number {i:D3}.txt", new BytesFileData(Encoding.ASCII.GetBytes($"#{i}")));
        var iso = IsoBuilder.BuildToArray(root, new IsoBuildOptions(), out _);
        var vol = Open(iso);
        Assert.Equal(300, vol.List("/BIG").Count);
        Assert.Equal("#123"u8.ToArray(), vol.ReadFile("/BIG/File number 123.txt"));
        Assert.True(Open(iso, IsoNameSpace.Iso9660).List("/BIG").Count == 300);
        Assert.True(IsoChecker.Check(OpticalImage.FromIso(ChunkedData.FromBytes(iso))).IsClean);
    }

    [Fact]
    public void Bootable_cd_with_floppy_emulation_round_trips()
    {
        var floppy = Fat12Formatter.CreateBlank(StandardFormats.F1440K, new FormatOptions { VolumeLabel = "BOOT" });
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions { Boot = new IsoBootOptions { Image = floppy.ToRawBytes() } }, out _);
        var vol = Open(iso);
        Assert.NotNull(vol.Boot);
        Assert.True(vol.Boot!.ValidationChecksumOk);
        Assert.True(vol.Boot.ValidationKeyOk);
        var entry = Assert.Single(vol.Boot.Entries);
        Assert.True(entry.Bootable);
        Assert.Equal(BootMediaType.Floppy144M, entry.Media);
        Assert.Equal(floppy.ToRawBytes(), vol.ReadBootImage(entry));
        // The catalog is not visible as a file.
        Assert.DoesNotContain(vol.EnumerateAll(), e => e.FirstLba == vol.Boot.CatalogSector);
        Assert.True(IsoChecker.Check(OpticalImage.FromIso(ChunkedData.FromBytes(iso))).IsClean);
    }

    [Fact]
    public void No_emulation_boot_image()
    {
        var loader = Pattern(6000, 9);
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions { Boot = new IsoBootOptions { Image = loader } }, out _);
        var entry = Open(iso).Boot!.Entries[0];
        Assert.Equal(BootMediaType.NoEmulation, entry.Media);
        Assert.Equal(4, entry.SectorCount);
    }

    [Fact]
    public void Rebuild_from_existing_volume_keeps_content_and_iso_names()
    {
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions(), out _);
        var vol = Open(iso);
        var tree = IsoTreeNode.FromVolume(vol);
        tree.Find("/README.TXT")!.Remove();
        tree.SetFile("/NEW/added.txt", new BytesFileData("new"u8.ToArray()));
        tree.Find("/Setup Program.exe")!.Name = "Installer.exe";

        var rebuilt = Open(IsoBuilder.BuildToArray(tree, new IsoBuildOptions(), out _));
        Assert.Null(rebuilt.Find("/README.TXT"));
        Assert.Equal("new"u8.ToArray(), rebuilt.ReadFile("/NEW/added.txt"));
        Assert.Equal(Pattern(5000), rebuilt.ReadFile("/Installer.exe"));
        // The DOS name of the renamed file is preserved.
        Assert.Equal("SETUPPRO.EXE;1", rebuilt.Find("/Installer.exe")!.IsoName);
        Assert.Equal(Pattern(70_000, 2), rebuilt.ReadFile("/DATA/levels/Level one.map"));
    }

    [Fact]
    public void Bin_cue_raw_mode1_track_is_read()
    {
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions(), out _);
        var bin = ToRawMode1(iso);
        var cue = CueSheet.Parse("FILE \"game.bin\" BINARY\n  TRACK 01 MODE1/2352\n    INDEX 01 00:00:00\n  TRACK 02 AUDIO\n    INDEX 00 00:30:00\n    INDEX 01 00:32:00\n");
        // Append fake audio after the data track (30 seconds = 2250 frames from the start).
        var full = new byte[2250 * 2352 + 2352 * 200];
        bin.CopyTo(full, 0);
        Assert.True(bin.Length <= 2250 * 2352);

        var image = OpticalImage.FromCue(cue, new Dictionary<string, ChunkedData> { ["GAME.BIN"] = ChunkedData.FromBytes(full) });
        Assert.Equal("BIN/CUE", image.SourceFormat);
        Assert.Equal(2250, image.Data.SectorCount);
        var vol = IsoVolume.Open(image.Data);
        Assert.Equal(Pattern(70_000, 2), vol.ReadFile("/DATA/levels/Level one.map"));
        Assert.Equal(2, image.Tracks.Count);
    }

    [Fact]
    public void Bin_without_cue_is_detected()
    {
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions(), out _);
        var data = ChunkedData.FromBytes(ToRawMode1(iso));
        Assert.True(OpticalImage.LooksLikeRawCd(data));
        var vol = IsoVolume.Open(OpticalImage.FromRawBin(data).Data);
        Assert.Equal("Hello CD"u8.ToArray(), vol.ReadFile("/README.TXT"));
    }

    [Fact]
    public void Cue_parser_handles_quotes_and_msf()
    {
        var cue = CueSheet.Parse("REM test\r\nFILE \"My Game (Disc 1).bin\" BINARY\r\n  TRACK 01 MODE2/2352\r\n    INDEX 01 01:02:03\r\n");
        var t = Assert.Single(cue.Tracks);
        Assert.Equal("My Game (Disc 1).bin", t.FileName);
        Assert.Equal((60 + 2) * 75 + 3, t.StartFrame);
        Assert.Equal(2352, t.FrameSize);
        Assert.True(t.IsData);
    }

    [Fact]
    public void Iso_name_generation()
    {
        var used = new HashSet<string>();
        Assert.Equal("README.TXT;1", IsoNames.MakeIsoName("readme.txt", false, IsoInterchangeLevel.Level1, used));
        Assert.Equal("MYLONGNA.HTM;1", IsoNames.MakeIsoName("my long name.html", false, IsoInterchangeLevel.Level1, used));
        used.Add("MYLONGNA.HTM;1");
        Assert.Equal("MYLONG01.HTM;1", IsoNames.MakeIsoName("my long name.html", false, IsoInterchangeLevel.Level1, used));
        Assert.Equal("PROGRAMF", IsoNames.MakeIsoName("Program Files", true, IsoInterchangeLevel.Level1, used));
        Assert.Equal("KEEPME.DAT;1", IsoNames.MakeIsoName("whatever.dat", false, IsoInterchangeLevel.Level1, used, "KEEPME.DAT;1"));
        Assert.True(IsoNames.IsValid("A.B;1", false, IsoInterchangeLevel.Level1));
        Assert.False(IsoNames.IsValid("toolongname.txt;1", false, IsoInterchangeLevel.Level1));
        Assert.Equal("a_b_c.txt", IsoNames.MakeJolietName("a:b?c.txt", false, new HashSet<string>()));
    }

    [Fact]
    public void Checker_reports_truncated_image_and_bad_boot_catalog()
    {
        var floppy = Fat12Formatter.CreateBlank(StandardFormats.F1440K);
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions { Boot = new IsoBootOptions { Image = floppy.ToRawBytes() } }, out _);
        var vol = Open(iso);
        iso[vol.Boot!.CatalogSector * 2048 + 30] = 0; // break the 55AA key
        var truncated = iso.AsSpan(0, iso.Length - 4096).ToArray();

        var report = IsoChecker.Check(OpticalImage.FromIso(ChunkedData.FromBytes(truncated)));
        Assert.Contains(report.Findings, f => f.Code == "ISO_TRUNCATED");
        Assert.Contains(report.Findings, f => f.Code == "BOOT_CATALOG");
    }

    [Fact]
    public void Checker_flags_names_dos_cannot_read()
    {
        var iso = IsoBuilder.BuildToArray(SampleTree(), new IsoBuildOptions { Joliet = false, Level = IsoInterchangeLevel.Level2 }, out _);
        var report = IsoChecker.Check(OpticalImage.FromIso(ChunkedData.FromBytes(iso)));
        Assert.Contains(report.Findings, f => f.Code == "ISO_NAME_NOT_DOS");
    }

    /// <summary>Wraps 2048-byte sectors into raw Mode 1 frames (sync + header; EDC/ECC left zero).</summary>
    internal static byte[] ToRawMode1(byte[] iso)
    {
        int sectors = iso.Length / 2048;
        var raw = new byte[sectors * 2352];
        for (int i = 0; i < sectors; i++)
        {
            var f = raw.AsSpan(i * 2352, 2352);
            RawTrackSectorSource.SyncPattern.CopyTo(f);
            int lba = i + 150;
            f[12] = Bcd(lba / 75 / 60);
            f[13] = Bcd(lba / 75 % 60);
            f[14] = Bcd(lba % 75);
            f[15] = 1;
            iso.AsSpan(i * 2048, 2048).CopyTo(f[16..]);
        }
        return raw;

        static byte Bcd(int v) => (byte)((v / 10 << 4) | (v % 10));
    }
}
