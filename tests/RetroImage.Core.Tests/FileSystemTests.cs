using RetroImage.Core.FileSystems.Fat12;
using RetroImage.Core.Geometry;
using RetroImage.Core.Images;
using RetroImage.Core.Operations;

namespace RetroImage.Core.Tests;

public class FileSystemTests
{
    private static Fat12FileSystem NewFs(FloppyFormat? format = null) =>
        Fat12FileSystem.Mount(Fat12Formatter.CreateBlank(format ?? StandardFormats.F1440K));

    private static byte[] Pattern(int length, int seed = 1)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static void AssertClean(Fat12FileSystem fs)
    {
        var report = Fat12Checker.Check(fs.Image);
        Assert.True(report.IsClean, string.Join("\n", report.Findings));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(511)]
    [InlineData(512)]
    [InlineData(513)]
    [InlineData(100_000)]
    public void Write_and_read_back(int size)
    {
        var fs = NewFs();
        var data = Pattern(size);
        fs.WriteFile("/DATA.BIN", data);
        Assert.Equal(data, fs.ReadFile("/DATA.BIN"));
        Assert.Equal(size, fs.Find("/data.bin")!.Size);
        AssertClean(fs);
    }

    [Fact]
    public void Fat12_odd_and_even_entries_do_not_clobber_each_other()
    {
        var fs = NewFs();
        var fat = fs.Fat;
        fat.Set(10, 0xABC);
        fat.Set(11, 0x123);
        fat.Set(12, 0xFFF);
        Assert.Equal(0xABC, fat.Get(10));
        Assert.Equal(0x123, fat.Get(11));
        Assert.Equal(0xFFF, fat.Get(12));
        Assert.Equal(0x123, fat.Get(11, 1)); // mirrored to FAT #2
    }

    [Fact]
    public void Overwrite_replaces_content_and_frees_old_clusters()
    {
        var fs = NewFs();
        long free = fs.FreeBytes;
        fs.WriteFile("/A.BIN", Pattern(50_000));
        fs.WriteFile("/A.BIN", Pattern(1000, 2));
        Assert.Equal(Pattern(1000, 2), fs.ReadFile("/A.BIN"));
        Assert.Equal(free - 1024, fs.FreeBytes);
        Assert.Single(fs.List());
        AssertClean(fs);
    }

    [Fact]
    public void Long_names_get_lfn_entries_and_unique_short_names()
    {
        var fs = NewFs();
        fs.WriteFile("/My Long Document.txt", "one"u8);
        fs.WriteFile("/My Long Document 2.txt", "two"u8);
        fs.WriteFile("/readme.md", "three"u8);

        var list = fs.List();
        Assert.Contains(list, e => e.Name == "My Long Document.txt" && e.ShortName == "MYLONG~1.TXT");
        Assert.Contains(list, e => e.Name == "My Long Document 2.txt" && e.ShortName == "MYLONG~2.TXT");
        Assert.Contains(list, e => e.Name == "readme.md" && e.ShortName == "README.MD");
        Assert.Equal("two"u8.ToArray(), fs.ReadFile("/MYLONG~2.TXT"));
        AssertClean(fs);
    }

    [Fact]
    public void Plain_83_names_do_not_use_lfn()
    {
        var fs = NewFs();
        var e = fs.WriteFile("/COMMAND.COM", "x"u8);
        Assert.Null(e.LongName);
        Assert.Empty(e.LfnSlots);
    }

    [Fact]
    public void Long_names_can_be_disabled()
    {
        var fs = NewFs();
        fs.UseLongNames = false;
        var e = fs.WriteFile("/Program Files Setup.exe", "x"u8);
        Assert.Null(e.LongName);
        Assert.Equal("PROGRA~1.EXE", e.Name);
    }

    [Fact]
    public void Directories_nest_and_grow_beyond_one_cluster()
    {
        var fs = NewFs();
        fs.CreateDirectories("/GAMES/ARCADE");
        for (int i = 0; i < 40; i++) fs.WriteFile($"/GAMES/ARCADE/Game number {i}.dat", Pattern(10, i));

        Assert.Equal(40, fs.List("/games/arcade").Count);
        Assert.True(fs.Fat.GetChain(fs.Find("/GAMES/ARCADE")!.FirstCluster).Count > 1);
        Assert.Equal(Pattern(10, 33), fs.ReadFile("/GAMES/ARCADE/Game number 33.dat"));
        AssertClean(fs);
    }

    [Fact]
    public void Root_directory_full_is_reported()
    {
        var fs = NewFs(StandardFormats.F160K); // 64 root entries
        for (int i = 0; i < 64; i++) fs.WriteFile($"/F{i}.TXT", ReadOnlySpan<byte>.Empty);
        Assert.Throws<DirectoryFullException>(() => fs.WriteFile("/ONEMORE.TXT", ReadOnlySpan<byte>.Empty));
        AssertClean(fs);
    }

    [Fact]
    public void Disk_full_is_reported_without_corruption()
    {
        var fs = NewFs(StandardFormats.F160K);
        Assert.Throws<DiskFullException>(() => fs.WriteFile("/BIG.BIN", new byte[200_000]));
        Assert.Empty(fs.List());
        Assert.Equal(fs.TotalBytes, fs.FreeBytes);
    }

    [Fact]
    public void Delete_file_and_recursive_directory()
    {
        var fs = NewFs();
        long free = fs.FreeBytes;
        fs.CreateDirectories("/A/B");
        fs.WriteFile("/A/B/Long file name.txt", Pattern(3000));
        fs.WriteFile("/A/X.TXT", Pattern(10));

        Assert.Throws<IOException>(() => fs.Delete("/A"));
        fs.Delete("/A", recursive: true);
        Assert.Empty(fs.List());
        Assert.Equal(free, fs.FreeBytes);
        AssertClean(fs);
    }

    [Fact]
    public void Rename_and_move()
    {
        var fs = NewFs();
        fs.CreateDirectory("/DOCS");
        fs.CreateDirectory("/DOCS/OLD");
        fs.WriteFile("/a.txt", "data"u8);

        var renamed = fs.Rename("/a.txt", "A much longer name.txt");
        Assert.Equal("/A much longer name.txt", renamed.Path);
        Assert.Null(fs.Find("/a.txt"));

        var moved = fs.Move("/A much longer name.txt", "/DOCS");
        Assert.Equal("/DOCS/A much longer name.txt", moved.Path);
        Assert.Equal("data"u8.ToArray(), fs.ReadFile(moved.Path));

        fs.Move("/DOCS/OLD", "/");
        Assert.NotNull(fs.Find("/OLD"));
        Assert.Throws<IOException>(() => fs.Move("/DOCS", "/DOCS"));
        AssertClean(fs);
    }

    [Fact]
    public void Attributes_and_timestamps()
    {
        var fs = NewFs();
        var when = new DateTime(1991, 6, 15, 13, 45, 30);
        fs.WriteFile("/IO.SYS", "x"u8, when);
        fs.SetAttributes("/IO.SYS", FatAttributes.ReadOnly | FatAttributes.Hidden | FatAttributes.System);
        var e = fs.Find("/IO.SYS")!;
        Assert.Equal(FatAttributes.ReadOnly | FatAttributes.Hidden | FatAttributes.System, e.Attributes);
        Assert.Equal(when, e.Modified);

        fs.SetModified("/IO.SYS", new DateTime(2000, 1, 1, 0, 0, 1));
        Assert.Equal(new DateTime(2000, 1, 1, 0, 0, 0), fs.Find("/IO.SYS")!.Modified); // 2-second resolution
    }

    [Fact]
    public void Volume_label_round_trip_and_removal()
    {
        var fs = NewFs();
        fs.VolumeLabel = "games disk";
        Assert.Equal("GAMES DISK", fs.VolumeLabel);
        Assert.Equal("GAMES DISK", BootSector.Parse(fs.Image.Sector(0)).VolumeLabel);
        Assert.Empty(fs.List()); // label entry is not listed
        fs.VolumeLabel = "";
        Assert.Equal("", fs.VolumeLabel);
    }

    [Fact]
    public void Image_builder_picks_smallest_format()
    {
        var items = new List<SourceItem>
        {
            SourceItem.Directory("DATA"),
            SourceItem.File("DATA/Level one.map", Pattern(200_000)),
            SourceItem.File("SETUP.EXE", Pattern(300_000, 3)),
        };
        var result = ImageBuilder.Build(items);
        Assert.True(result.IsComplete);
        Assert.Equal("720K", result.Format.Id);

        var fs = Fat12FileSystem.Mount(result.Image);
        Assert.Equal(Pattern(200_000), fs.ReadFile("/DATA/Level one.map"));
        AssertClean(fs);
    }

    [Fact]
    public void Image_builder_reports_items_that_do_not_fit()
    {
        var items = new List<SourceItem>
        {
            SourceItem.File("A.BIN", Pattern(100_000)),
            SourceItem.File("B.BIN", Pattern(100_000, 2)),
        };
        var result = ImageBuilder.Build(items, StandardFormats.F160K);
        Assert.False(result.IsComplete);
        Assert.Single(result.Skipped);
    }

    [Fact]
    public void Short_name_generator()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("README.TXT", ShortNameGenerator.Generate("readme.txt", existing));
        Assert.Equal("MYFILE~1.HTM", ShortNameGenerator.Generate("my file.html", existing));
        Assert.Equal("FILE_A~1.TXT", ShortNameGenerator.Generate("file+a.txt", existing));
        Assert.Equal("ARCHIV~1.GZ", ShortNameGenerator.Generate("archive.tar.gz", existing));
        existing.Add("MYFILE~1.HTM");
        Assert.Equal("MYFILE~2.HTM", ShortNameGenerator.Generate("my file.html", existing));
        Assert.Equal("BASHRC~1", ShortNameGenerator.Generate(".bashrc", existing));
    }

    [Fact]
    public void Disk_map_describes_regions()
    {
        var fs = NewFs();
        fs.WriteFile("/HELLO.TXT", "hello"u8);
        var map = new DiskMap(fs);
        Assert.Equal("Boot sector", map.Describe(0));
        Assert.StartsWith("FAT #1", map.Describe(1));
        Assert.StartsWith("FAT #2", map.Describe(10));
        Assert.StartsWith("Root directory", map.Describe(19));
        Assert.Equal("Cluster 2 — /HELLO.TXT", map.Describe(33));
        Assert.Equal("Cluster 3 — free", map.Describe(34));
    }

    [Fact]
    public void Imd_reader_flattens_tracks()
    {
        // Build a tiny IMD: 2 cylinders, 1 head, 2 sectors of 512 bytes, interleaved numbering.
        var ms = new MemoryStream();
        ms.Write("IMD 1.18: test\r\n"u8);
        ms.WriteByte(0x1A);
        for (int cyl = 0; cyl < 2; cyl++)
        {
            ms.Write([0x05, (byte)cyl, 0x00, 0x02, 0x02]); // mode, cyl, head, nsec, size code 2 (512)
            ms.Write([0x02, 0x01]);                       // sector numbering: 2, 1
            ms.WriteByte(0x02); ms.WriteByte((byte)(0x20 + cyl)); // sector 2: compressed fill
            ms.WriteByte(0x01); ms.Write(Enumerable.Repeat((byte)(0x10 + cyl), 512).ToArray()); // sector 1: data
        }
        var image = ImageLoader.Load(ms.ToArray());
        Assert.Equal("IMD", image.SourceFormat);
        Assert.Equal(new DiskGeometry(2, 1, 2), image.Geometry);
        Assert.Equal(0x10, image.Sector(0)[0]);
        Assert.Equal(0x20, image.Sector(1)[0]);
        Assert.Equal(0x11, image.Sector(2)[0]);
        Assert.Equal(0x21, image.Sector(3)[511]);
    }
}
