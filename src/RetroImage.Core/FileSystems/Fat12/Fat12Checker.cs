using RetroImage.Core.Diagnostics;
using RetroImage.Core.Geometry;
using RetroImage.Core.Images;

namespace RetroImage.Core.FileSystems.Fat12;

/// <summary>
/// CHKDSK-style consistency checker for FAT12 images. Each finding carries
/// optional repairs; after applying one repair the image should be re-checked,
/// because repairs are computed against the state seen during the check.
/// </summary>
public sealed class Fat12Checker
{
    private readonly DiskImage _image;
    private readonly DiagnosticReport _report = new();
    private Fat12FileSystem _fs = null!;
    private readonly Dictionary<int, string> _owner = [];
    private readonly HashSet<int> _visitedDirs = [];
    private int _files, _dirs;

    private Fat12Checker(DiskImage image) => _image = image;

    public static DiagnosticReport Check(DiskImage image) => new Fat12Checker(image).Run();

    private DiagnosticReport Run()
    {
        foreach (var w in _image.LoadWarnings)
            _report.Add(w.StartsWith("IMD header", StringComparison.Ordinal) ? Severity.Info : Severity.Warning, "CONTAINER", w);

        if (!CheckBootSector()) return _report;
        _report.FileSystemMounted = true;

        CheckBootRecordDetails();
        CheckImageSize();
        CheckFatCopies();
        CheckReservedFatEntries();
        CheckFatValues();
        CheckDirectory(_fs.RootRegion, "/", parentCluster: 0);
        CheckLostClusters();
        AddSummary();
        return _report;
    }

    // ------------------------------------------------------------------ boot sector

    private bool CheckBootSector()
    {
        if (_image.Length < BootSector.Size)
        {
            _report.Add(Severity.Error, "TOO_SMALL", "The image is smaller than one sector; there is no file system to check.");
            return false;
        }

        var bpb = BootSector.Parse(_image.Bytes(0, BootSector.Size));
        var errors = bpb.Validate(_image.Length);
        if (errors.Count == 0)
        {
            _fs = Fat12FileSystem.Mount(_image);
            return true;
        }

        var format = StandardFormats.FromSize(_image.Length);
        if (Fat12FileSystem.TryMount(_image, out var inferred, out _) && inferred!.BpbInferred)
        {
            _fs = inferred;
            // Only 160K/320K disks legitimately lack a BPB (DOS 1.x); anywhere else it was damaged.
            bool dos1 = format!.Id is "160K" or "320K";
            _report.Add(dos1 ? Severity.Info : Severity.Warning, "NO_BPB",
                dos1
                    ? $"The boot sector has no BIOS Parameter Block (DOS 1.x style disk). Layout inferred from image size and media byte as {format.Name}."
                    : $"The boot sector has no valid BIOS Parameter Block. Layout inferred from image size and media byte as {format.Name}; files are readable but DOS and emulators will not recognise the disk.",
                "Sector 0",
                new RepairAction($"Write a {format.Id} BPB", () => WriteBpb(format),
                    dos1 ? "Adds a BPB so DOS 2.0+ and emulators can identify the disk. Optional; DOS 1.x does not need it."
                         : "Rewrites the BPB and boot code for the inferred format. FAT and files are not touched."));
            return true;
        }

        var repairs = new List<RepairAction>();
        if (format is not null)
        {
            repairs.Add(new RepairAction($"Rebuild boot sector as {format.Name}", () => WriteBpb(format),
                "Rewrites the BPB and boot code for the standard format matching the image size. FAT and files are not touched."));
        }
        _report.Add(Severity.Error, "BAD_BPB", "The BIOS Parameter Block is invalid: " + string.Join(" ", errors), "Sector 0", [.. repairs]);
        return false;
    }

    /// <summary>Writes a fresh BPB plus non-bootable boot code (old boot code would overlap the BPB anyway).</summary>
    private void WriteBpb(FloppyFormat format)
    {
        var boot = _image.Bytes(0, BootSector.Size);
        var old = BootSector.Parse(boot);
        BootCode.WriteNonBootableStub(boot);
        string? oem = old.OemName.All(c => c >= 0x20 && c < 0x7F) && old.OemName.Length > 0 ? old.OemName : null;
        BootSector.ForFormat(format, oemName: oem).WriteTo(boot);
        _image.IsDirty = true;
    }

    private void CheckBootRecordDetails()
    {
        if (_fs.BpbInferred) return;
        var bpb = _fs.Bpb;
        var boot = _image.Bytes(0, BootSector.Size);

        if (!bpb.HasBootSignature)
        {
            _report.Add(Severity.Warning, "NO_BOOT_SIGNATURE", "Boot sector lacks the 55AA signature; some BIOSes and emulators refuse such disks.", "Sector 0, offset 510",
                new RepairAction("Write 55AA signature", () =>
                {
                    var s = _image.Bytes(0, BootSector.Size);
                    s[510] = 0x55; s[511] = 0xAA;
                    _image.IsDirty = true;
                }));
        }

        bool validJump = boot[0] is 0xEB or 0xE9;
        if (!validJump)
        {
            _report.Add(Severity.Warning, "BAD_JUMP", $"Boot sector does not start with a jump instruction (found {boot[0]:X2}h); DOS may not recognise the disk.", "Sector 0, offset 0",
                new RepairAction("Install non-bootable boot code", () => InstallBootStub(), "Writes a jump and a 'Non-system disk' message; keeps the BPB."));
        }

        if (bpb.MediaDescriptor < 0xF0 && bpb.MediaDescriptor != 0x00)
            _report.Add(Severity.Warning, "BAD_MEDIA", $"Media descriptor {bpb.MediaDescriptor:X2}h is not a valid floppy media type.", "BPB");

        var geometry = _image.Geometry ?? StandardFormats.FromSize(_image.Length)?.Geometry;
        if (geometry is not null && (bpb.SectorsPerTrack != geometry.SectorsPerTrack || bpb.Heads != geometry.Heads))
        {
            _report.Add(Severity.Warning, "GEOMETRY_MISMATCH",
                $"BPB geometry ({bpb.Heads} heads, {bpb.SectorsPerTrack} sectors/track) does not match the image ({geometry.Heads} heads, {geometry.SectorsPerTrack} sectors/track). Real hardware and some emulators read the wrong sectors.",
                "BPB",
                new RepairAction("Correct BPB geometry", () =>
                {
                    bpb.SectorsPerTrack = geometry.SectorsPerTrack;
                    bpb.Heads = geometry.Heads;
                    bpb.WriteTo(_image.Bytes(0, BootSector.Size));
                    _image.IsDirty = true;
                }));
        }
    }

    private void InstallBootStub()
    {
        var boot = _image.Bytes(0, BootSector.Size);
        var bpb = BootSector.Parse(boot);
        if (!bpb.HasExtendedBpb)
        {
            bpb.ExtendedBootSignature = 0x29;
            bpb.VolumeId = BootSector.NewVolumeId(DateTime.Now);
            bpb.VolumeLabel = "NO NAME";
            bpb.FileSystemType = "FAT12";
        }
        BootCode.WriteNonBootableStub(boot);
        bpb.Jump = boot[..3].ToArray();
        bpb.HasBootSignature = true;
        bpb.WriteTo(boot);
        _image.IsDirty = true;
    }

    private void CheckImageSize()
    {
        long volumeBytes = _fs.Bpb.TotalSectors * _fs.Bpb.BytesPerSector;
        if (volumeBytes > _image.Length)
        {
            _report.Add(Severity.Error, "IMAGE_TRUNCATED",
                $"The volume is {volumeBytes:N0} bytes but the image holds only {_image.Length:N0}. Data near the end of the disk is missing.",
                "Image",
                new RepairAction($"Pad image to {volumeBytes:N0} bytes", () => _image.Resize(volumeBytes), "Adds zero-filled sectors; missing data cannot be recovered."));
        }
        else if (volumeBytes < _image.Length)
        {
            _report.Add(Severity.Warning, "IMAGE_OVERSIZED",
                $"The image is {_image.Length:N0} bytes but the volume uses only {volumeBytes:N0}. Some emulators and Gotek firmware select the format by file size.",
                "Image",
                new RepairAction($"Trim image to {volumeBytes:N0} bytes", () => _image.Resize(volumeBytes)));
        }
    }

    // ------------------------------------------------------------------ FAT

    private void CheckFatCopies()
    {
        var bpb = _fs.Bpb;
        if (bpb.NumberOfFats < 2) return;
        var fat = _fs.Fat;
        int size = fat.FatSizeBytes;
        if (fat.FatOffset(bpb.NumberOfFats - 1) + size > _image.Length) return;
        var first = _image.Bytes(fat.FatOffset(0), size).ToArray();

        for (int copy = 1; copy < bpb.NumberOfFats; copy++)
        {
            int differences = 0;
            for (int c = 0; c <= fat.MaxCluster; c++)
                if (fat.Get(c, 0) != fat.Get(c, copy)) differences++;
            if (differences == 0) continue;

            int copyIndex = copy;
            _report.Add(Severity.Error, "FAT_MISMATCH",
                $"FAT copy #{copy + 1} differs from FAT #1 in {differences} entr{(differences == 1 ? "y" : "ies")}.",
                $"Sectors {bpb.FirstFatSector + copy * bpb.SectorsPerFat}–{bpb.FirstFatSector + (copy + 1) * bpb.SectorsPerFat - 1}",
                new RepairAction("Copy FAT #1 to all copies", () => CopyFat(0), "Use when FAT #1 is the trustworthy one (normal case)."),
                new RepairAction($"Copy FAT #{copy + 1} over FAT #1", () => CopyFat(copyIndex), "Use when FAT #1 is damaged and the backup is intact."));
        }
    }

    private void CopyFat(int source)
    {
        var fat = _fs.Fat;
        var src = _image.Bytes(fat.FatOffset(source), fat.FatSizeBytes).ToArray();
        for (int i = 0; i < _fs.Bpb.NumberOfFats; i++)
            if (i != source) src.CopyTo(_image.Bytes(fat.FatOffset(i), fat.FatSizeBytes));
        _image.IsDirty = true;
    }

    private void CheckReservedFatEntries()
    {
        var fat = _fs.Fat;
        int e0 = fat.Get(0), e1 = fat.Get(1);
        byte media = _fs.Bpb.MediaDescriptor;
        if ((e0 & 0xFF) != media || (e0 & 0xF00) != 0xF00 || e1 < 0xFF8)
        {
            _report.Add(Severity.Warning, "FAT_HEADER",
                $"FAT reserved entries are {e0:X3}h {e1:X3}h; expected {0xF00 | media:X3}h FFFh for media {media:X2}h.",
                "FAT entries 0–1",
                new RepairAction("Rewrite reserved FAT entries", () => _fs.Fat.WriteReservedEntries(media)));
        }
    }

    private void CheckFatValues()
    {
        var fat = _fs.Fat;
        var invalid = new List<int>();
        int bad = 0;
        for (int c = Fat12Table.FirstDataCluster; c <= fat.MaxCluster; c++)
        {
            int v = fat.Get(c);
            if (v == Fat12Table.Bad) bad++;
            else if (v == 1 || (v > fat.MaxCluster && v < Fat12Table.Bad)) invalid.Add(c);
        }
        if (bad > 0)
            _report.Add(Severity.Info, "BAD_CLUSTERS", $"{bad} cluster(s) are marked bad ({bad * (long)_fs.ClusterSize:N0} bytes unusable).");
        if (invalid.Count > 0)
        {
            var list = invalid.ToList();
            _report.Add(Severity.Error, "FAT_INVALID_VALUES",
                $"{invalid.Count} FAT entr{(invalid.Count == 1 ? "y points" : "ies point")} to clusters that do not exist.",
                "Clusters " + Abbreviate(invalid),
                new RepairAction("Terminate those chains", () => { foreach (int c in list) _fs.Fat.Set(c, Fat12Table.EndOfChain); }));
        }
    }

    // ------------------------------------------------------------------ directories

    private void CheckDirectory(DirectoryRegion dir, string path, int parentCluster)
    {
        List<FatEntry> entries;
        try
        {
            entries = _fs.ReadEntries(dir, path, includeSpecial: true);
        }
        catch (ArgumentOutOfRangeException)
        {
            _report.Add(Severity.Error, "DIR_UNREADABLE", "Directory extends beyond the end of the image.", path);
            return;
        }

        CheckOrphanedLongNames(dir, path, entries);

        if (!dir.IsRoot)
        {
            var dot = entries.FirstOrDefault(e => e.ShortName == ".");
            var dotdot = entries.FirstOrDefault(e => e.ShortName == "..");
            if (dot is null || dot.SlotIndex != 0 || dot.FirstCluster != dir.FirstCluster ||
                dotdot is null || dotdot.SlotIndex != 1 || dotdot.FirstCluster != parentCluster)
            {
                int self = dir.FirstCluster, parent = parentCluster;
                _report.Add(Severity.Warning, "DIR_DOT_ENTRIES", "The '.' and '..' entries of this directory are missing or wrong.", path,
                    new RepairAction("Rewrite '.' and '..'", () => RewriteDotEntries(self, parent)));
            }
        }

        var shortNames = new Dictionary<string, FatEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            if (e.ShortName is "." or "..") continue;
            if (!shortNames.TryAdd(e.ShortName, e))
                _report.Add(Severity.Warning, "DUPLICATE_NAME", $"Two entries share the short name {e.ShortName}; only one is reachable from DOS.", e.Path);
            CheckEntry(e);
        }
    }

    private void CheckOrphanedLongNames(DirectoryRegion dir, string path, List<FatEntry> entries)
    {
        var used = entries.SelectMany(e => e.LfnSlots).ToHashSet();
        var offsets = dir.SlotOffsets();
        var orphans = new List<long>();
        for (int i = 0; i < offsets.Count; i++)
        {
            var s = _image.Bytes(offsets[i], DirectoryEntry.Size);
            if (s[0] == DirectoryEntry.EndMarker) break;
            if (s[0] == DirectoryEntry.DeletedMarker) continue;
            if ((s[11] & 0x0F) == 0x0F && !used.Contains(i)) orphans.Add(offsets[i]);
        }
        if (orphans.Count == 0) return;
        _report.Add(Severity.Warning, "LFN_ORPHAN",
            $"{orphans.Count} long-file-name entr{(orphans.Count == 1 ? "y is" : "ies are")} not attached to a file (broken sequence or checksum). The files still show under their 8.3 names.",
            path,
            new RepairAction("Remove orphaned long-name entries", () =>
            {
                foreach (var o in orphans) _image.Bytes(o, 1)[0] = DirectoryEntry.DeletedMarker;
                _image.IsDirty = true;
            }));
    }

    private void RewriteDotEntries(int self, int parent)
    {
        long baseOffset = _fs.ClusterOffset(self);
        var stamp = DateTime.Now;
        _fs.WriteSlot(baseOffset, new DirectoryEntry { RawName = DirectoryEntry.EncodeShortName("."), Attributes = FatAttributes.Directory, FirstCluster = (ushort)self, Modified = stamp });
        _fs.WriteSlot(baseOffset + DirectoryEntry.Size, new DirectoryEntry { RawName = DirectoryEntry.EncodeShortName(".."), Attributes = FatAttributes.Directory, FirstCluster = (ushort)parent, Modified = stamp });
    }

    private void UpdateEntry(FatEntry e, Action<DirectoryEntry> change)
    {
        var offset = e.Parent.SlotOffsets()[e.SlotIndex];
        var raw = _fs.ReadSlot(offset);
        change(raw);
        _fs.WriteSlot(offset, raw);
    }

    private void CheckEntry(FatEntry e)
    {
        var raw = e.Raw;
        if (e.IsDirectory) _dirs++; else _files++;

        if (!IsValidRawShortName(raw.RawName))
            _report.Add(Severity.Warning, "BAD_SHORT_NAME", $"Short name '{e.ShortName}' contains characters DOS does not allow.", e.Path);

        if (((byte)raw.Attributes & 0xC0) != 0)
        {
            _report.Add(Severity.Warning, "BAD_ATTRIBUTES", $"Reserved attribute bits are set ({(byte)raw.Attributes:X2}h).", e.Path,
                new RepairAction("Clear reserved attribute bits", () => UpdateEntry(e, r => r.Attributes = (FatAttributes)((byte)r.Attributes & 0x3F))));
        }

        if (!DosDateTime.IsValid(raw.WriteDate, raw.WriteTime))
        {
            _report.Add(Severity.Warning, "BAD_DATE", "Modification date/time is not a valid DOS timestamp.", e.Path,
                new RepairAction("Set to current date and time", () => UpdateEntry(e, r => r.Modified = DateTime.Now)));
        }

        if (raw.HighCluster != 0)
        {
            _report.Add(Severity.Warning, "HIGH_CLUSTER", "The FAT32 high-cluster field is non-zero on a FAT12 volume.", e.Path,
                new RepairAction("Clear high-cluster field", () => UpdateEntry(e, r => r.HighCluster = 0)));
        }

        if (e.IsDirectory) CheckDirectoryEntry(e);
        else CheckFileEntry(e);
    }

    private static bool IsValidRawShortName(byte[] raw)
    {
        if (raw[0] == ' ') return false;
        for (int i = 0; i < 11; i++)
        {
            byte b = raw[i];
            if (i == 0 && b == 0x05) continue;
            if (b < 0x20 || b == 0x7F || (b >= 'a' && b <= 'z') || "\"*+,./:;<=>?[\\]|".Contains((char)b)) return false;
        }
        return true;
    }

    private void CheckFileEntry(FatEntry e)
    {
        var fat = _fs.Fat;
        int cs = _fs.ClusterSize;
        long size = e.Size;

        if (e.FirstCluster == 0)
        {
            if (size > 0)
            {
                _report.Add(Severity.Error, "SIZE_WITHOUT_DATA", $"File claims {size:N0} bytes but has no clusters allocated.", e.Path,
                    new RepairAction("Set file size to 0", () => UpdateEntry(e, r => r.FileSize = 0)));
            }
            return;
        }

        if (!fat.IsValidCluster(e.FirstCluster))
        {
            _report.Add(Severity.Error, "BAD_START_CLUSTER", $"First cluster {e.FirstCluster} is outside the data area.", e.Path,
                new RepairAction("Empty the file (data is lost)", () => UpdateEntry(e, r => { r.FirstCluster = 0; r.FileSize = 0; })));
            return;
        }

        var walk = WalkChain(e);
        if (walk.CrossLinked) return;
        int expected = (int)((size + cs - 1) / cs);
        int length = walk.Chain.Count;

        if (walk.Problem is not null)
        {
            int keep = length;
            long newSize = Math.Min(size, (long)keep * cs);
            var chain = walk.Chain;
            _report.Add(Severity.Error, "BROKEN_CHAIN", $"Cluster chain is damaged: {walk.Problem}.", e.Path,
                new RepairAction($"End chain after {keep} cluster(s) and set size to {newSize:N0} bytes", () =>
                {
                    if (chain.Count > 0) _fs.Fat.Set(chain[^1], Fat12Table.EndOfChain);
                    UpdateEntry(e, r => { r.FileSize = (uint)newSize; if (chain.Count == 0) r.FirstCluster = 0; });
                }));
            return;
        }

        if (length > expected)
        {
            var chain = walk.Chain;
            _report.Add(Severity.Warning, "CHAIN_TOO_LONG",
                $"File has {length} cluster(s) allocated but its size ({size:N0} bytes) needs only {expected}.", e.Path,
                new RepairAction($"Free {length - expected} extra cluster(s)", () => TruncateChain(e, chain, expected)),
                new RepairAction($"Grow file size to {(long)length * cs:N0} bytes", () => UpdateEntry(e, r => r.FileSize = (uint)((long)length * cs)),
                    "Keeps all allocated data; the file may end with garbage."));
        }
        else if (length < expected)
        {
            long newSize = (long)length * cs;
            _report.Add(Severity.Error, "CHAIN_TOO_SHORT",
                $"File size is {size:N0} bytes but only {length} cluster(s) ({newSize:N0} bytes) are allocated.", e.Path,
                new RepairAction($"Truncate size to {newSize:N0} bytes", () => UpdateEntry(e, r => r.FileSize = (uint)newSize)));
        }
    }

    private void TruncateChain(FatEntry e, List<int> chain, int keep)
    {
        if (keep == 0)
        {
            UpdateEntry(e, r => r.FirstCluster = 0);
        }
        else
        {
            _fs.Fat.Set(chain[keep - 1], Fat12Table.EndOfChain);
        }
        for (int i = keep; i < chain.Count; i++) _fs.Fat.Set(chain[i], Fat12Table.Free);
    }

    private void CheckDirectoryEntry(FatEntry e)
    {
        if (e.Size != 0)
        {
            _report.Add(Severity.Warning, "DIR_SIZE", "Directory entry has a non-zero size.", e.Path,
                new RepairAction("Set size to 0", () => UpdateEntry(e, r => r.FileSize = 0)));
        }

        if (e.FirstCluster == 0 || !_fs.Fat.IsValidCluster(e.FirstCluster))
        {
            _report.Add(Severity.Error, "DIR_NO_CLUSTER", $"Directory points to invalid cluster {e.FirstCluster}.", e.Path,
                new RepairAction("Remove the directory entry", () => RemoveEntry(e), "The directory contents are lost (they may show up as lost clusters)."));
            return;
        }

        if (_visitedDirs.Contains(e.FirstCluster))
        {
            _report.Add(Severity.Error, "DIR_LOOP", "Directory shares its clusters with another directory (directory loop).", e.Path,
                new RepairAction("Remove the directory entry", () => RemoveEntry(e)));
            return;
        }

        var walk = WalkChain(e);
        if (walk.Problem is not null)
        {
            var chain = walk.Chain;
            _report.Add(Severity.Error, "BROKEN_CHAIN", $"Directory cluster chain is damaged: {walk.Problem}.", e.Path,
                new RepairAction("End chain at the last valid cluster", () => { if (chain.Count > 0) _fs.Fat.Set(chain[^1], Fat12Table.EndOfChain); }));
        }
        if (walk.Chain.Count == 0) return;

        _visitedDirs.Add(e.FirstCluster);
        int parent = e.Parent.FirstCluster;
        CheckDirectory(DirectoryRegion.ForCluster(_fs, e.FirstCluster), e.Path, parent);
    }

    private void RemoveEntry(FatEntry e)
    {
        var offsets = e.Parent.SlotOffsets();
        foreach (int slot in e.LfnSlots.Append(e.SlotIndex))
            _image.Bytes(offsets[slot], 1)[0] = DirectoryEntry.DeletedMarker;
        _image.IsDirty = true;
    }

    private sealed record ChainWalk(List<int> Chain, string? Problem, bool CrossLinked = false);

    /// <summary>Follows a chain, claiming clusters for <paramref name="e"/> and reporting cross-links.</summary>
    private ChainWalk WalkChain(FatEntry e)
    {
        var fat = _fs.Fat;
        var chain = new List<int>();
        var seen = new HashSet<int>();
        int c = e.FirstCluster;
        while (true)
        {
            if (!seen.Add(c)) return new ChainWalk(chain, $"loops back to cluster {c}");
            if (_owner.TryGetValue(c, out var other))
            {
                ReportCrossLink(e, other, c);
                return new ChainWalk(chain, null, CrossLinked: true);
            }
            _owner[c] = e.Path;
            chain.Add(c);

            int next = fat.Get(c);
            if (Fat12Table.IsEndOfChain(next)) return new ChainWalk(chain, null);
            if (next == Fat12Table.Free) return new ChainWalk(chain, $"cluster {c} links to a free cluster");
            if (next == Fat12Table.Bad) return new ChainWalk(chain, $"cluster {c} links to a cluster marked bad");
            if (!fat.IsValidCluster(next)) return new ChainWalk(chain, $"cluster {c} links to invalid cluster {next:X3}h");
            c = next;
        }
    }

    private void ReportCrossLink(FatEntry e, string otherPath, int cluster)
    {
        var repairs = new List<RepairAction>();
        if (!e.IsDirectory)
            repairs.Add(new RepairAction($"Give {e.Name} its own copy of the data", () => UnshareFile(e),
                "Copies the file's data to new clusters so the two files no longer overlap. One of them probably holds wrong data."));
        _report.Add(Severity.Error, "CROSS_LINK", $"Shares cluster {cluster} with {otherPath} (cross-linked).", e.Path, [.. repairs]);
    }

    private void UnshareFile(FatEntry e)
    {
        var data = _fs.ReadChain(e.FirstCluster, e.Size);
        int first = _fs.WriteNewChain(data);
        UpdateEntry(e, r => { r.FirstCluster = (ushort)first; r.FileSize = (uint)data.Length; });
        // Clusters previously only used by this file become lost; a re-check offers to free them.
    }

    // ------------------------------------------------------------------ lost clusters

    private void CheckLostClusters()
    {
        var fat = _fs.Fat;
        var lost = new HashSet<int>();
        for (int c = Fat12Table.FirstDataCluster; c <= fat.MaxCluster; c++)
        {
            int v = fat.Get(c);
            if (v != Fat12Table.Free && v != Fat12Table.Bad && !_owner.ContainsKey(c)) lost.Add(c);
        }
        if (lost.Count == 0) return;

        var pointedTo = new HashSet<int>(lost.Select(c => fat.Get(c)).Where(lost.Contains));
        var heads = lost.Where(c => !pointedTo.Contains(c)).OrderBy(c => c).ToList();
        if (heads.Count == 0) heads.Add(lost.Min()); // pure loop

        var lostList = lost.ToList();
        _report.Add(Severity.Warning, "LOST_CLUSTERS",
            $"{lost.Count} cluster(s) ({lost.Count * (long)_fs.ClusterSize:N0} bytes) in {heads.Count} chain(s) are allocated but not used by any file.",
            "Clusters " + Abbreviate(lostList.OrderBy(c => c).ToList()),
            new RepairAction("Free lost clusters", () => { foreach (int c in lostList) _fs.Fat.Set(c, Fat12Table.Free); }),
            new RepairAction("Recover as FILEnnnn.CHK files", () => RecoverLostChains(heads, lost),
                "Each lost chain becomes a file in the root directory so its data can be inspected."));
    }

    private void RecoverLostChains(List<int> heads, HashSet<int> lost)
    {
        var fat = _fs.Fat;
        int n = 0;
        foreach (int head in heads)
        {
            var chain = new List<int>();
            var seen = new HashSet<int>();
            int c = head;
            while (lost.Contains(c) && seen.Add(c))
            {
                chain.Add(c);
                c = fat.Get(c);
            }
            fat.Set(chain[^1], Fat12Table.EndOfChain);

            string name;
            do name = $"FILE{n++:D4}.CHK"; while (_fs.Exists("/" + name));

            var data = _fs.ReadChain(head, (long)chain.Count * _fs.ClusterSize);
            // Write the entry pointing at the existing clusters instead of copying.
            var entry = _fs.WriteFile("/" + name, ReadOnlySpan<byte>.Empty);
            UpdateEntry(entry, r => { r.FirstCluster = (ushort)head; r.FileSize = (uint)data.Length; });
        }
    }

    // ------------------------------------------------------------------ summary

    private void AddSummary()
    {
        var fat = _fs.Fat;
        int free = fat.CountFree();
        int used = fat.ClusterCount - free;
        _report.Add(Severity.Info, "SUMMARY",
            $"{_files} file(s), {_dirs} director{(_dirs == 1 ? "y" : "ies")}; {used * (long)_fs.ClusterSize:N0} bytes used, {free * (long)_fs.ClusterSize:N0} bytes free of {_fs.TotalBytes:N0} ({fat.ClusterCount} clusters × {_fs.ClusterSize} bytes).");
    }

    private static string Abbreviate(List<int> clusters) =>
        clusters.Count <= 8 ? string.Join(", ", clusters) : string.Join(", ", clusters.Take(8)) + $", … ({clusters.Count} total)";
}
