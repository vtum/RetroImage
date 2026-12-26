using System.Buffers.Binary;
using System.Text;
using RetroImage.Core.FileSystems.Iso9660;
using RetroImage.Core.Optical;
using RetroImage.Core.Optical.Formats;

namespace RetroImage.Core.Tests;

public class ConversionTests
{
    private static byte[] SampleIso()
    {
        var root = IsoTreeNode.CreateRoot();
        root.SetFile("/README.TXT", new BytesFileData("Hello CD"u8.ToArray()));
        var big = new byte[50_000];
        new Random(5).NextBytes(big);
        root.SetFile("/DATA/BIG.BIN", new BytesFileData(big));
        return IsoBuilder.BuildToArray(root, new IsoBuildOptions { VolumeId = "CONVERT" }, out _);
    }

    private static byte[] Audio(int frames, int seed = 3)
    {
        var a = new byte[frames * 2352];
        new Random(seed).NextBytes(a);
        return a;
    }

    private static (string Cue, byte[] Bin) ToBinCue(OpticalImage image)
    {
        var bin = new MemoryStream();
        string cue = CdImageWriter.WriteBinCue(image, bin, "out.bin");
        return (cue, bin.ToArray());
    }

    private static byte[] ToIso(OpticalImage image)
    {
        var ms = new MemoryStream();
        CdImageWriter.WriteIso(image, ms);
        return ms.ToArray();
    }

    [Fact]
    public void Iso_to_bincue_and_back_is_lossless()
    {
        var iso = SampleIso();
        var (cue, bin) = ToBinCue(OpticalImage.FromIso(ChunkedData.FromBytes(iso)));
        Assert.Contains("TRACK 01 MODE1/2352", cue);
        Assert.Equal(iso.Length / 2048 * 2352, bin.Length);

        // Every generated sector has a valid sync, header and EDC.
        for (int i = 0; i < bin.Length / 2352; i++)
            Assert.True(CdSector.EdcValid(bin.AsSpan(i * 2352, 2352)), $"sector {i}");

        var back = OpticalImage.FromCue(CueSheet.Parse(cue), new Dictionary<string, ChunkedData> { ["out.bin"] = ChunkedData.FromBytes(bin) });
        Assert.Equal(iso, ToIso(back));
        Assert.Equal("Hello CD"u8.ToArray(), IsoVolume.Open(back.Data).ReadFile("/README.TXT"));
    }

    [Fact]
    public void Mode2_form1_sectors_have_valid_edc()
    {
        var sector = new byte[2352];
        var user = new byte[2048];
        new Random(1).NextBytes(user);
        CdSector.BuildMode2Form1(sector, 1234, user);
        Assert.Equal(2, sector[15]);
        Assert.True(CdSector.EdcValid(sector));
        Assert.Equal(user, sector.AsSpan(24, 2048).ToArray());
    }

    [Fact]
    public void Mixed_mode_bincue_keeps_audio_and_pregap()
    {
        var iso = SampleIso();
        var (_, dataBin) = ToBinCue(OpticalImage.FromIso(ChunkedData.FromBytes(iso)));
        var audio = Audio(300);
        int dataFrames = dataBin.Length / 2352;
        var bin = dataBin.Concat(new byte[150 * 2352]).Concat(audio).ToArray();
        string cue = $"FILE \"game.bin\" BINARY\n  TRACK 01 MODE1/2352\n    INDEX 01 00:00:00\n  TRACK 02 AUDIO\n" +
                     $"    INDEX 00 {CdImageWriter.Msf(dataFrames)}\n    INDEX 01 {CdImageWriter.Msf(dataFrames + 150)}\n";
        var image = OpticalImage.FromCue(CueSheet.Parse(cue), new Dictionary<string, ChunkedData> { ["game.bin"] = ChunkedData.FromBytes(bin) });

        Assert.Equal(2, image.CdTracks.Count);
        Assert.Equal(150, image.CdTracks[1].Pregap);
        var (outCue, outBin) = ToBinCue(image);
        Assert.Contains("PREGAP 00:02:00", outCue);
        Assert.Equal(dataBin.Concat(audio).ToArray(), outBin);
    }

    [Fact]
    public void Mds_mdf_is_read()
    {
        var iso = SampleIso();
        var (_, dataBin) = ToBinCue(OpticalImage.FromIso(ChunkedData.FromBytes(iso)));
        var audio = Audio(100);
        var mdf = dataBin.Concat(audio).ToArray();
        long dataFrames = dataBin.Length / 2352;
        var mds = BuildMds([(1, (byte)0xAA, 2352, 0L, dataFrames, 0L), (2, (byte)0xA9, 2352, dataBin.Length, 100L, 150L)]);

        Assert.True(MdsReader.IsMds(mds));
        Assert.Equal("disc.mdf", MdsReader.DataFileName(mds, "disc.mds"));
        var image = MdsReader.Read(mds, ChunkedData.FromBytes(mdf));
        Assert.Equal("MDS/MDF", image.SourceFormat);
        Assert.Equal(2, image.CdTracks.Count);
        Assert.Equal(CdTrackKind.Audio, image.CdTracks[1].Kind);
        Assert.Equal(iso, ToIso(image));
        var (_, outBin) = ToBinCue(image);
        Assert.Equal(mdf, outBin);
    }

    [Fact]
    public void Later_data_tracks_are_readable_at_their_disc_position()
    {
        // Like protected game discs: data, audio, then a small second data track after
        // 2-second gaps that are not stored in the .mdf.
        var iso = SampleIso();
        var (_, dataBin) = ToBinCue(OpticalImage.FromIso(ChunkedData.FromBytes(iso)));
        var audio = Audio(100);
        var extraUser = new byte[10 * 2048];
        new Random(11).NextBytes(extraUser);
        var extra = new byte[10 * 2352];
        long dataFrames = dataBin.Length / 2352;
        long extraLba = dataFrames + 150 + 100 + 150;
        for (int i = 0; i < 10; i++) CdSector.BuildMode1(extra.AsSpan(i * 2352, 2352), extraLba + i, extraUser.AsSpan(i * 2048, 2048));
        var mdf = dataBin.Concat(audio).Concat(extra).ToArray();
        var mds = BuildMds([(1, (byte)0xAA, 2352, 0L, dataFrames, 0L), (2, (byte)0xA9, 2352, dataBin.Length, 100L, 150L),
                            (3, (byte)0xAA, 2352, dataBin.Length + audio.Length, 10L, 150L)]);
        var image = MdsReader.Read(mds, ChunkedData.FromBytes(mdf));

        Assert.Equal(extraLba, image.AbsoluteStart(image.CdTracks[2]));
        Assert.Equal(extraUser.AsSpan(3 * 2048, 2048).ToArray(), image.Data.ReadSector(extraLba + 3));
        Assert.All(image.Data.ReadSector(dataFrames + 10), b => Assert.Equal(0, b)); // inside the gap

        // The BIN/CUE keeps the gaps as PREGAP, so the track lands at the same disc position.
        var (cue, bin) = ToBinCue(image);
        Assert.Equal(mdf, bin);
        Assert.Equal(2, cue.Split("PREGAP 00:02:00").Length - 1);
    }

    [Fact]
    public void Mds_with_cooked_2048_sectors_converts_to_raw()
    {
        var iso = SampleIso();
        var mds = BuildMds([(1, (byte)0xAA, 2048, 0L, iso.Length / 2048, 0L)]);
        var image = MdsReader.Read(mds, ChunkedData.FromBytes(iso));
        Assert.Equal(iso, ToIso(image));
        var (_, bin) = ToBinCue(image);
        Assert.True(CdSector.EdcValid(bin.AsSpan(0, 2352)));
    }

    [Fact]
    public void Nrg_dao_is_read()
    {
        var iso = SampleIso();
        var (_, dataBin) = ToBinCue(OpticalImage.FromIso(ChunkedData.FromBytes(iso)));
        var audio = Audio(80);
        var nrg = BuildNrg(dataBin, audio);
        var data = ChunkedData.FromBytes(nrg);
        Assert.True(NrgReader.IsNrg(data));
        var image = NrgReader.Read(data);
        Assert.Equal(2, image.CdTracks.Count);
        Assert.Equal(CdTrackKind.Mode1, image.CdTracks[0].Kind);
        Assert.Equal(CdTrackKind.Audio, image.CdTracks[1].Kind);
        Assert.Equal(iso, ToIso(image));
        Assert.Equal(dataBin.Concat(audio).ToArray(), ToBinCue(image).Bin);
    }

    [Fact]
    public void CloneCd_is_read()
    {
        var iso = SampleIso();
        var (_, dataBin) = ToBinCue(OpticalImage.FromIso(ChunkedData.FromBytes(iso)));
        var audio = Audio(60);
        var img = dataBin.Concat(audio).ToArray();
        int dataFrames = dataBin.Length / 2352;
        string ccd = "[CloneCD]\r\nVersion=3\r\n[Disc]\r\nTocEntries=5\r\n" +
                     "[Entry 0]\r\nSession=1\r\nPoint=0xa0\r\nControl=0x04\r\nPLBA=-150\r\n" +
                     "[Entry 1]\r\nSession=1\r\nPoint=0xa1\r\nControl=0x00\r\nPLBA=4350\r\n" +
                     $"[Entry 2]\r\nSession=1\r\nPoint=0xa2\r\nControl=0x00\r\nPLBA={dataFrames + 60}\r\n" +
                     "[Entry 3]\r\nSession=1\r\nPoint=0x01\r\nControl=0x04\r\nPLBA=0\r\n" +
                     $"[Entry 4]\r\nSession=1\r\nPoint=0x02\r\nControl=0x00\r\nPLBA={dataFrames}\r\n" +
                     "[TRACK 1]\r\nMODE=1\r\nINDEX 1=0\r\n[TRACK 2]\r\nMODE=0\r\n";
        Assert.True(CcdReader.IsCcd(ccd));
        var image = CcdReader.Read(ccd, ChunkedData.FromBytes(img));
        Assert.Equal(2, image.CdTracks.Count);
        Assert.Equal(60, image.CdTracks[1].Frames);
        Assert.Equal(iso, ToIso(image));
        Assert.Equal(img, ToBinCue(image).Bin);
    }

    [Fact]
    public void File_backed_data_reads_like_in_memory_data()
    {
        var bytes = new byte[3 * 1024 * 1024 + 1234];
        new Random(7).NextBytes(bytes);
        string path = Path.Combine(Path.GetTempPath(), $"retroimage-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, bytes);
        try
        {
            var file = ChunkedData.FromFile(path);
            var memory = ChunkedData.FromBytes(bytes);
            Assert.Equal(memory.Length, file.Length);
            var rng = new Random(9);
            for (int i = 0; i < 200; i++)
            {
                long offset = rng.NextInt64(0, bytes.Length + 5000);
                int count = rng.Next(1, i % 10 == 0 ? 2_500_000 : 5000);
                Assert.Equal(memory.Read(offset, count), file.Read(offset, count));
            }
            // The source file can be replaced while it is open (save over the original).
            File.WriteAllBytes(path + ".new", new byte[10]);
            File.Move(path + ".new", path, overwrite: true);
            Assert.Equal(bytes.AsSpan(100, 50).ToArray(), file.Read(100, 50));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Streaming_iso_rebuild_into_bincue_matches_two_step_conversion()
    {
        var iso = SampleIso();
        var vol = IsoVolume.Open(OpticalImage.FromIso(ChunkedData.FromBytes(iso)).Data);
        var tree = IsoTreeNode.FromVolume(vol);
        var options = new IsoBuildOptions { VolumeId = "STREAMED", Date = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero) };

        var rebuilt = IsoBuilder.BuildToArray(tree, options, out var result);
        var (expectedCue, expectedBin) = ToBinCue(OpticalImage.FromIso(ChunkedData.FromBytes(rebuilt)));

        var bin = new MemoryStream();
        string cue = await CdImageWriter.WriteBinCueAsync(OpticalImage.FromIso(ChunkedData.FromBytes(iso)), bin, "out.bin",
            replaceDataTrack: (s => IsoBuilder.BuildAsync(tree, options, s), result.TotalSectors));
        Assert.Equal(expectedCue, cue);
        Assert.Equal(expectedBin, bin.ToArray());
    }

    // ------------------------------------------------------------------ cross-checks in CI

    [Fact]
    public void Bin_writer_matches_independent_python_output()
    {
        if (Environment.GetEnvironmentVariable("RETROIMAGE_CHD_DIR") is not { Length: > 0 } dir) return;
        var iso = File.ReadAllBytes(Path.Combine(Environment.GetEnvironmentVariable("RETROIMAGE_SAMPLES_DIR")!, "sample.iso"));
        var (_, bin) = ToBinCue(OpticalImage.FromIso(ChunkedData.FromBytes(iso)));
        Assert.Equal(File.ReadAllBytes(Path.Combine(dir, "data.bin")), bin);
    }

    [Fact]
    public void Mixed_mode_chd_converts_back_to_original_bin()
    {
        if (Environment.GetEnvironmentVariable("RETROIMAGE_CHD_DIR") is not { Length: > 0 } dir) return;
        var image = OpticalImage.FromChd(ChunkedData.FromBytes(File.ReadAllBytes(Path.Combine(dir, "mixed.chd"))));
        var (cue, bin) = ToBinCue(image);
        Assert.Contains("TRACK 02 AUDIO", cue);
        Assert.Equal(File.ReadAllBytes(Path.Combine(dir, "mixed.bin")), bin);
    }

    // ------------------------------------------------------------------ fixtures

    /// <summary>A minimal .mds following libmirage's documented layout (one session).</summary>
    private static byte[] BuildMds(List<(int Point, byte Mode, int SectorSize, long Offset, long Length, long Pregap)> tracks)
    {
        int headerSize = 0x58, sessionSize = 24, trackSize = 80, extraSize = 8;
        int sessionOffset = headerSize;
        int tracksOffset = sessionOffset + sessionSize;
        int extraOffset = tracksOffset + trackSize * tracks.Count;
        int footerOffset = extraOffset + extraSize * tracks.Count;
        int nameOffset = footerOffset + 16;
        var nameBytes = Encoding.ASCII.GetBytes("*.mdf\0");
        var mds = new byte[nameOffset + nameBytes.Length];

        Encoding.ASCII.GetBytes("MEDIA DESCRIPTOR").CopyTo(mds, 0);
        mds[16] = 1; mds[17] = 3;
        BinaryPrimitives.WriteUInt16LittleEndian(mds.AsSpan(0x14), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mds.AsSpan(0x50), (uint)sessionOffset);

        var session = mds.AsSpan(sessionOffset, sessionSize);
        BinaryPrimitives.WriteInt32LittleEndian(session, -150);
        BinaryPrimitives.WriteUInt16LittleEndian(session[8..], 1);
        session[10] = (byte)tracks.Count;
        BinaryPrimitives.WriteUInt16LittleEndian(session[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(session[14..], (ushort)tracks.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(session[20..], (uint)tracksOffset);

        for (int i = 0; i < tracks.Count; i++)
        {
            var (point, mode, sectorSize, offset, length, pregap) = tracks[i];
            var t = mds.AsSpan(tracksOffset + i * trackSize, trackSize);
            t[0] = mode;
            t[3] = 1;
            t[4] = (byte)point;
            BinaryPrimitives.WriteUInt32LittleEndian(t[12..], (uint)(extraOffset + i * extraSize));
            BinaryPrimitives.WriteUInt16LittleEndian(t[16..], (ushort)sectorSize);
            BinaryPrimitives.WriteUInt64LittleEndian(t[40..], (ulong)offset);
            BinaryPrimitives.WriteUInt32LittleEndian(t[48..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(t[52..], (uint)footerOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(mds.AsSpan(extraOffset + i * extraSize), (uint)pregap);
            BinaryPrimitives.WriteUInt32LittleEndian(mds.AsSpan(extraOffset + i * extraSize + 4), (uint)length);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(mds.AsSpan(footerOffset), (uint)nameOffset);
        nameBytes.CopyTo(mds, nameOffset);
        return mds;
    }

    /// <summary>A minimal NRG v2 (NER5) disc-at-once image with a data and an audio track.</summary>
    private static byte[] BuildNrg(byte[] dataBin, byte[] audio)
    {
        var ms = new MemoryStream();
        ms.Write(dataBin);
        ms.Write(audio);
        long chunkStart = ms.Length;

        var dao = new MemoryStream();
        var header = new byte[22];
        header[20] = 1; header[21] = 2;
        dao.Write(header);
        void Block(int size, byte mode, long i0, long i1, long end)
        {
            var b = new byte[42];
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(12), (ushort)size);
            b[14] = mode;
            BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(18), (ulong)i0);
            BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(26), (ulong)i1);
            BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(34), (ulong)end);
            dao.Write(b);
        }
        Block(2352, 0x05, 0, 0, dataBin.Length);
        Block(2352, 0x07, dataBin.Length, dataBin.Length, dataBin.Length + audio.Length);
        var daoBytes = dao.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(daoBytes, (uint)daoBytes.Length);

        void Chunk(string id, byte[] body)
        {
            ms.Write(Encoding.ASCII.GetBytes(id));
            var size = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(size, (uint)body.Length);
            ms.Write(size);
            ms.Write(body);
        }
        Chunk("DAOX", daoBytes);
        Chunk("END!", []);
        ms.Write(Encoding.ASCII.GetBytes("NER5"));
        var off = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(off, (ulong)chunkStart);
        ms.Write(off);
        return ms.ToArray();
    }
}
