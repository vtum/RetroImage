using RetroImage.Core.Diagnostics;
using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.Geometry;
using RetroImage.Core.Images;

namespace RetroImage.Core.Tests;

/// <summary>Each test damages a healthy image in one specific way, then checks detection and repair.</summary>
public class CheckerTests
{
    private static (DiskImage Image, Fat12FileSystem Fs) Healthy()
    {
        var image = Fat12Formatter.CreateBlank(StandardFormats.F1440K, new FormatOptions { VolumeLabel = "CHECK" });
        var fs = Fat12FileSystem.Mount(image);
        fs.CreateDirectory("/DIR");
        fs.WriteFile("/DIR/Long named file.txt", new byte[1500]);
        fs.WriteFile("/A.BIN", Enumerable.Range(0, 3000).Select(i => (byte)i).ToArray());
        fs.WriteFile("/B.BIN", new byte[2000]);
        Assert.True(Fat12Checker.Check(image).IsClean);
        return (image, fs);
    }

    private static Finding Expect(DiskImage image, string code)
    {
        var report = Fat12Checker.Check(image);
        var finding = report.Findings.FirstOrDefault(f => f.Code == code);
        Assert.True(finding is not null, $"Expected {code}; got:\n{string.Join("\n", report.Findings)}");
        return finding!;
    }

    /// <summary>Applies the given repair, then keeps applying first repairs of remaining issues until clean.</summary>
    private static void RepairAndVerify(DiskImage image, RepairAction action)
    {
        action.Apply();
        for (int i = 0; i < 10; i++)
        {
            var report = Fat12Checker.Check(image);
            if (report.IsClean) return;
            var next = report.Findings.FirstOrDefault(f => f.Severity != Severity.Info && f.Repairs.Count > 0);
            Assert.True(next is not null, "Unrepairable findings remain:\n" + string.Join("\n", report.Findings));
            next!.Repairs[0].Apply();
        }
        Assert.Fail("Image did not become clean after repeated repairs.");
    }

    [Fact]
    public void Fat_copy_mismatch()
    {
        var (image, fs) = Healthy();
        fs.Fat.Set(100, 0xFFF, fatIndex: 1);
        var f = Expect(image, "FAT_MISMATCH");
        RepairAndVerify(image, f.Repairs[0]);
    }

    [Fact]
    public void Lost_clusters_freed()
    {
        var (image, fs) = Healthy();
        fs.Fat.Set(500, 501);
        fs.Fat.Set(501, 0xFFF);
        var f = Expect(image, "LOST_CLUSTERS");
        Assert.Contains("2 cluster", f.Message);
        RepairAndVerify(image, f.Repairs.Single(r => r.Label.StartsWith("Free")));
        Assert.Equal(0, fs.Fat.Get(500));
    }

    [Fact]
    public void Lost_clusters_recovered_to_chk_files()
    {
        var (image, fs) = Healthy();
        fs.Fat.Set(500, 501);
        fs.Fat.Set(501, 0xFFF);
        image.Bytes(fs.ClusterOffset(500), 4).Fill(0x42);
        var f = Expect(image, "LOST_CLUSTERS");
        RepairAndVerify(image, f.Repairs.Single(r => r.Label.StartsWith("Recover")));
        var chk = fs.ReadFile("/FILE0000.CHK");
        Assert.Equal(1024, chk.Length);
        Assert.Equal(0x42, chk[0]);
    }

    [Fact]
    public void Cross_linked_files()
    {
        var (image, fs) = Healthy();
        var a = fs.Find("/A.BIN")!;
        var b = fs.Find("/B.BIN")!;
        int sharedTarget = fs.Fat.GetChain(a.FirstCluster)[2];
        var bChain = fs.Fat.GetChain(b.FirstCluster);
        fs.Fat.Set(bChain[0], sharedTarget); // B now runs into A's third cluster
        var f = Expect(image, "CROSS_LINK");
        Assert.Contains("B.BIN", f.Location);
        RepairAndVerify(image, f.Repairs[0]);
        Assert.NotEqual(fs.Fat.GetChain(fs.Find("/B.BIN")!.FirstCluster)[1], sharedTarget);
    }

    [Fact]
    public void File_size_larger_than_chain()
    {
        var (image, fs) = Healthy();
        var e = fs.Find("/A.BIN")!;
        var chain = fs.Fat.GetChain(e.FirstCluster);
        fs.Fat.Set(chain[1], 0xFFF);
        for (int i = 2; i < chain.Count; i++) fs.Fat.Set(chain[i], 0);
        var f = Expect(image, "CHAIN_TOO_SHORT");
        RepairAndVerify(image, f.Repairs[0]);
        Assert.Equal(1024, fs.Find("/A.BIN")!.Size);
    }

    [Fact]
    public void Chain_longer_than_size()
    {
        var (image, fs) = Healthy();
        var e = fs.Find("/B.BIN")!;
        var last = fs.Fat.GetChain(e.FirstCluster)[^1];
        fs.Fat.Set(last, 900);
        fs.Fat.Set(900, 0xFFF);
        var f = Expect(image, "CHAIN_TOO_LONG");
        RepairAndVerify(image, f.Repairs[0]);
        Assert.Equal(0, fs.Fat.Get(900));
    }

    [Fact]
    public void Chain_into_free_cluster()
    {
        var (image, fs) = Healthy();
        var e = fs.Find("/A.BIN")!;
        fs.Fat.Set(fs.Fat.GetChain(e.FirstCluster)[2], 1000); // 1000 is free
        var f = Expect(image, "BROKEN_CHAIN");
        RepairAndVerify(image, f.Repairs[0]);
    }

    [Fact]
    public void Invalid_fat_values()
    {
        var (image, fs) = Healthy();
        fs.Fat.Set(2000, 0xF00); // above max cluster, below reserved range
        var f = Expect(image, "FAT_INVALID_VALUES");
        RepairAndVerify(image, f.Repairs[0]);
    }

    [Fact]
    public void Missing_boot_signature()
    {
        var (image, _) = Healthy();
        image.Sector(0)[510] = 0;
        var f = Expect(image, "NO_BOOT_SIGNATURE");
        RepairAndVerify(image, f.Repairs[0]);
    }

    [Fact]
    public void Destroyed_bpb_is_inferred_from_fat_and_rebuilt()
    {
        var (image, _) = Healthy();
        image.Bytes(11, 20).Clear();
        var f = Expect(image, "NO_BPB");
        Assert.Equal(Severity.Warning, f.Severity);
        RepairAndVerify(image, f.Repairs[0]);
        Assert.Equal(3000, Fat12FileSystem.Mount(image).ReadFile("/A.BIN").Length);
    }

    [Fact]
    public void Destroyed_bpb_and_fat_header_is_rebuilt_from_image_size()
    {
        var (image, fs) = Healthy();
        image.Bytes(11, 20).Clear();
        fs.Fat.Set(0, 0);
        var report = Fat12Checker.Check(image);
        Assert.False(report.FileSystemMounted);
        var f = Assert.Single(report.Findings, x => x.Code == "BAD_BPB");
        RepairAndVerify(image, f.Repairs[0]);
        Assert.Equal(3000, Fat12FileSystem.Mount(image).ReadFile("/A.BIN").Length);
    }

    [Fact]
    public void Truncated_image_is_padded()
    {
        var (image, _) = Healthy();
        image.Resize(1_400_000);
        var f = Expect(image, "IMAGE_TRUNCATED");
        RepairAndVerify(image, f.Repairs[0]);
        Assert.Equal(1_474_560, image.Length);
    }

    [Fact]
    public void Orphaned_long_name_entries()
    {
        var (image, fs) = Healthy();
        var e = fs.Find("/DIR/Long named file.txt")!;
        // Corrupt the short name so the LFN checksum no longer matches.
        var offsets = e.Parent.SlotOffsets();
        image.Bytes(offsets[e.SlotIndex], 1)[0] = (byte)'Z';
        var f = Expect(image, "LFN_ORPHAN");
        RepairAndVerify(image, f.Repairs[0]);
    }

    [Fact]
    public void Invalid_dates()
    {
        var (image, fs) = Healthy();
        var e = fs.Find("/B.BIN")!;
        long off = e.Parent.SlotOffsets()[e.SlotIndex];
        image.Bytes(off + 24, 2).Fill(0xFF); // month 15
        var f = Expect(image, "BAD_DATE");
        RepairAndVerify(image, f.Repairs[0]);
    }

    [Fact]
    public void Bad_dot_entries()
    {
        var (image, fs) = Healthy();
        var dir = fs.Find("/DIR")!;
        image.Bytes(fs.ClusterOffset(dir.FirstCluster) + 32 + 26, 2).Fill(0x05); // corrupt ".." cluster
        var f = Expect(image, "DIR_DOT_ENTRIES");
        RepairAndVerify(image, f.Repairs[0]);
    }

    [Fact]
    public void Geometry_mismatch()
    {
        var (image, _) = Healthy();
        var bpb = BootSector.Parse(image.Sector(0));
        bpb.SectorsPerTrack = 9;
        bpb.WriteTo(image.Sector(0));
        var f = Expect(image, "GEOMETRY_MISMATCH");
        RepairAndVerify(image, f.Repairs[0]);
    }

    [Fact]
    public void Imd_load_warnings_surface_in_report()
    {
        var image = Fat12Formatter.CreateBlank(StandardFormats.F360K);
        image.LoadWarnings.Add("Cyl 3 head 0 sector 5: read error recorded.");
        var report = Fat12Checker.Check(image);
        Assert.Contains(report.Findings, f => f.Code == "CONTAINER" && f.Severity == Severity.Warning);
    }
}
