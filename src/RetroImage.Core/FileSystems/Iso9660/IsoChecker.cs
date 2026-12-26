using System.Buffers.Binary;
using RetroImage.Core.Diagnostics;
using RetroImage.Core.Optical;

namespace RetroImage.Core.FileSystems.Iso9660;

/// <summary>
/// Report-only consistency checker for ISO 9660 images. Problems are fixed by
/// rebuilding the image (open it, then save), not by patching it in place.
/// </summary>
public sealed class IsoChecker
{
    private readonly OpticalImage _image;
    private readonly DiagnosticReport _report = new();
    private IsoVolume _volume = null!;
    private long _volumeSectors;

    private IsoChecker(OpticalImage image) => _image = image;

    public static DiagnosticReport Check(OpticalImage image) => new IsoChecker(image).Run();

    private DiagnosticReport Run()
    {
        foreach (var w in _image.LoadWarnings) _report.Add(Severity.Warning, "CONTAINER", w);
        if (_image.Chd is { } chd) CheckChd(chd);

        if (!IsoVolume.TryOpen(_image.Data, out var volume, out var error, IsoNameSpace.Iso9660))
        {
            _report.Add(Severity.Error, "ISO_NO_VOLUME", "No readable ISO 9660 file system: " + error, "Sector 16");
            return _report;
        }
        _volume = volume!;
        _report.FileSystemMounted = true;
        foreach (var w in _volume.Warnings) _report.Add(Severity.Warning, "ISO_READ", w);

        CheckDescriptors();
        var primaryDirs = CheckTree(joliet: false, out int files, out int dirs, out long bytes);
        CheckPathTable(_volume.Primary, primaryDirs, "primary");
        if (_volume.Joliet is { } joliet)
        {
            var jolietDirs = CheckTree(joliet: true, out int jFiles, out int jDirs, out _);
            CheckPathTable(joliet, jolietDirs, "Joliet");
            if (jFiles != files || jDirs != dirs)
                _report.Add(Severity.Warning, "JOLIET_MISMATCH",
                    $"The Joliet tree has {jFiles} files / {jDirs} directories but the ISO 9660 tree has {files} / {dirs}. Windows and DOS will see different contents.");
        }
        CheckBoot();

        string ns = _volume.HasRockRidge ? "ISO 9660 + Rock Ridge" : "ISO 9660";
        if (_volume.Joliet is not null) ns += $" + Joliet (level {_volume.Joliet.JolietLevel})";
        _report.Add(Severity.Info, "SUMMARY",
            $"{ns}. {files} file(s), {dirs} director{(dirs == 1 ? "y" : "ies")}, {bytes:N0} bytes of file data; volume {_volumeSectors:N0} sectors ({_volumeSectors * 2048:N0} bytes).");
        return _report;
    }

    private void CheckChd(Optical.Chd.ChdFile chd)
    {
        var problems = chd.Verify();
        foreach (var p in problems)
            _report.Add(Severity.Error, "CHD_CORRUPT", p, "CHD");
        if (problems.Count == 0)
            _report.Add(Severity.Info, "CHD_OK",
                $"CHD v{chd.Version}: all {chd.HunkCount:N0} hunks decompress and match their checksums (codecs: {string.Join(", ", chd.CodecNames)}).");
    }

    private void CheckDescriptors()
    {
        var pvd = _volume.Primary;
        _volumeSectors = pvd.VolumeSpaceSize;
        long available = _image.Data.SectorCount;
        if (pvd.VolumeSpaceSize > available)
            _report.Add(Severity.Error, "ISO_TRUNCATED",
                $"The volume is {pvd.VolumeSpaceSize:N0} sectors but the image holds only {available:N0}. Files near the end of the disc are missing or cut off.",
                "Primary volume descriptor");
        else if (pvd.VolumeSpaceSize < available)
            _report.Add(Severity.Info, "ISO_PADDING",
                $"The image has {available - pvd.VolumeSpaceSize:N0} sector(s) after the end of the volume (padding or a second session/track).");

        if (!_volume.HasTerminator)
            _report.Add(Severity.Warning, "NO_TERMINATOR", "The volume descriptor set has no terminator; some drivers keep reading garbage descriptors.", "Sectors 16+");
        if (pvd.FileStructureVersion != 1)
            _report.Add(Severity.Warning, "FILE_STRUCTURE", $"File structure version is {pvd.FileStructureVersion}, expected 1.", "Primary volume descriptor");
        if (pvd.VolumeSetSize > 1)
            _report.Add(Severity.Info, "MULTI_VOLUME", $"Disc {pvd.VolumeSequenceNumber} of a {pvd.VolumeSetSize}-disc set.");
        if (!pvd.RootRecord.BothEndianConsistent)
            _report.Add(Severity.Error, "ROOT_RECORD", "The root directory record's little- and big-endian fields disagree.", "Primary volume descriptor");
        if (string.IsNullOrWhiteSpace(pvd.VolumeId))
            _report.Add(Severity.Info, "NO_VOLUME_ID", "The volume has no label; DOS shows it as an unlabeled drive.");
        foreach (int offset in new[] { 813, 830, 847, 864 })
            if (!IsoDate.IsValidVolume(pvd.Raw.AsSpan(offset, 17)))
            {
                _report.Add(Severity.Info, "BAD_VOLUME_DATE", "A volume date in the primary descriptor is not a valid date.", "Primary volume descriptor");
                break;
            }
    }

    /// <summary>Walks one directory tree. Returns directory extents in breadth-first order.</summary>
    private List<long> CheckTree(bool joliet, out int files, out int dirs, out long bytes)
    {
        files = dirs = 0;
        bytes = 0;
        var root = joliet ? _volume.Joliet!.RootRecord : _volume.Primary.RootRecord;
        var dirExtents = new List<long>();
        var visited = new HashSet<long>();
        var fileExtents = new List<(long Start, long End, string Path)>();
        var badNames = new List<string>();
        var otherTrackFiles = new List<string>();
        var deepDirs = new List<string>();
        var queue = new Queue<(IsoDirectoryRecord Record, string Path, int Depth)>();
        queue.Enqueue((root, "/", 1));
        string tree = joliet ? "Joliet" : "ISO 9660";

        while (queue.Count > 0)
        {
            var (dir, path, depth) = queue.Dequeue();
            if (!visited.Add(dir.Extent))
            {
                _report.Add(Severity.Error, "DIR_LOOP", $"{tree} directory {path} points to a directory that was already visited (loop).", path);
                continue;
            }
            dirExtents.Add(dir.Extent);
            if (!InVolume(dir.Extent, dir.DataLength))
            {
                _report.Add(Severity.Error, "EXTENT_RANGE", $"{tree} directory {path} lies outside the volume (sector {dir.Extent}).", path);
                continue;
            }

            List<(IsoDirectoryRecord Record, long Sector, int Offset)> records;
            try
            {
                records = _volume.ReadRecords(dir.Extent, dir.DataLength, joliet);
            }
            catch (InvalidDataException ex)
            {
                _report.Add(Severity.Error, "BAD_DIRECTORY", $"{tree} directory {path} is damaged: {ex.Message}", path);
                continue;
            }

            if (records.Count < 2 || !records[0].Record.IsSelf || !records[1].Record.IsParent)
                _report.Add(Severity.Warning, "DIR_DOT_ENTRIES", $"{tree} directory {path} does not start with '.' and '..' records.", path);
            else if (records[0].Record.Extent != dir.Extent)
                _report.Add(Severity.Warning, "DIR_SELF", $"{tree} directory {path}: '.' points to sector {records[0].Record.Extent}, not {dir.Extent}.", path);

            foreach (var (rec, sector, _) in records)
            {
                if (rec.IsSelf || rec.IsParent) continue;
                string name = joliet ? rec.Identifier : IsoVolume.StripVersion(rec.Identifier);
                string childPath = path.TrimEnd('/') + "/" + name;

                if (!rec.BothEndianConsistent)
                    _report.Add(Severity.Error, "RECORD_ENDIAN", "Little- and big-endian fields of the directory record disagree.", childPath);

                if (rec.IsDirectory)
                {
                    dirs++;
                    if (!joliet && depth + 1 > 8) deepDirs.Add(childPath);
                    queue.Enqueue((rec, childPath, depth + 1));
                }
                else
                {
                    files++;
                    bytes += rec.DataLength;
                    if (rec.DataLength > 0)
                    {
                        if (OtherTrackNote(rec.Extent, rec.DataLength) is { } note)
                            otherTrackFiles.Add($"{childPath} ({note})");
                        else if (!InVolume(rec.Extent, rec.DataLength))
                            _report.Add(Severity.Error, "EXTENT_RANGE",
                                $"File data (sector {rec.Extent}, {rec.DataLength:N0} bytes) extends past the end of the volume.", childPath);
                        else
                            fileExtents.Add((rec.Extent, rec.Extent + (rec.DataLength + 2047) / 2048, childPath));
                    }
                }

                if (joliet)
                {
                    if (rec.Identifier.Length > IsoNames.JolietMaxChars)
                        _report.Add(Severity.Warning, "JOLIET_LONG_NAME", $"Joliet name is {rec.Identifier.Length} characters; Windows expects at most 64.", childPath);
                }
                else if (!IsoNames.IsValid(rec.Identifier, rec.IsDirectory, IsoInterchangeLevel.Level1))
                {
                    badNames.Add(childPath);
                }
            }
        }

        if (otherTrackFiles.Count > 0 && !joliet)
            _report.Add(Severity.Warning, "FILES_IN_OTHER_TRACKS",
                $"{otherTrackFiles.Count} file(s) point outside the file system's own track, into other tracks of the disc: " +
                string.Join(", ", otherTrackFiles.Take(6)) + (otherTrackFiles.Count > 6 ? ", …" : "") +
                ". This is typical of copy protection and \"CD not found\" checks. Keep all tracks: use BIN/CUE or the original format — an ISO cannot hold this layout and the game will not recognise it.");

        if (badNames.Count > 0)
            _report.Add(Severity.Warning, "ISO_NAME_NOT_DOS",
                $"{badNames.Count} name(s) in the ISO 9660 tree are not 8.3 upper-case names; MS-DOS with MSCDEX may not find these files: " +
                string.Join(", ", badNames.Take(5)) + (badNames.Count > 5 ? ", …" : "") +
                (_volume.Joliet is null ? "" : " (Windows uses the Joliet names instead)."));
        if (deepDirs.Count > 0)
            _report.Add(Severity.Warning, "ISO_TOO_DEEP",
                $"{deepDirs.Count} directory(ies) are nested deeper than 8 levels, which ISO 9660 does not allow (e.g. {deepDirs[0]}).");

        // Overlapping file data (identical extents are deliberate sharing and are fine).
        var sorted = fileExtents.OrderBy(f => f.Start).ToList();
        for (int i = 1; i < sorted.Count; i++)
        {
            var (prevStart, prevEnd, prevPath) = sorted[i - 1];
            var (start, _, path) = sorted[i];
            if (start < prevEnd && start != prevStart)
            {
                _report.Add(Severity.Warning, "EXTENT_OVERLAP", $"{tree}: file data overlaps with {prevPath}.", path);
                break;
            }
        }
        return dirExtents;
    }

    /// <summary>When a file reaches beyond the data track into other tracks of the image, names them.</summary>
    private string? OtherTrackNote(long extent, long length)
    {
        long end = extent + (length + 2047) / 2048;
        if (_image.CdTracks.Count < 2 || end <= _image.DataTrack.Frames) return null;
        long dataStart = _image.AbsoluteStart(_image.DataTrack);
        var hit = _image.CdTracks
            .Where(t => t != _image.DataTrack)
            .Where(t =>
            {
                long s = _image.AbsoluteStart(t) - dataStart;
                return extent < s + t.Frames && end > s;
            })
            .Select(t => $"{(t.IsData ? "data" : "audio")} track {t.Number}")
            .ToList();
        return hit.Count == 0 ? null : "reaches " + string.Join(", ", hit);
    }

    private bool InVolume(long extent, long length) =>
        extent >= 0 && extent + (length + 2047) / 2048 <= Math.Max(_volumeSectors, 1) && extent < _image.Data.SectorCount;

    private void CheckPathTable(VolumeDescriptor vd, List<long> treeDirs, string which)
    {
        if (vd.PathTableSize == 0 || vd.PathTableSize > 1024 * 1024)
        {
            _report.Add(Severity.Error, "PATH_TABLE", $"The {which} path table size ({vd.PathTableSize:N0}) is invalid.", "Volume descriptor");
            return;
        }
        var l = _image.Data.ReadBytes(vd.PathTableL * 2048, (int)vd.PathTableSize);
        var m = _image.Data.ReadBytes(vd.PathTableM * 2048, (int)vd.PathTableSize);
        var lExtents = new List<long>();
        int pos = 0;
        bool mOk = true;
        while (pos + 8 <= l.Length)
        {
            int idLen = l[pos];
            if (idLen == 0) break;
            uint extentL = BinaryPrimitives.ReadUInt32LittleEndian(l.AsSpan(pos + 2));
            ushort parentL = BinaryPrimitives.ReadUInt16LittleEndian(l.AsSpan(pos + 6));
            if (pos + 8 <= m.Length)
            {
                uint extentM = BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(pos + 2));
                ushort parentM = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(pos + 6));
                if (extentM != extentL || parentM != parentL) mOk = false;
            }
            if (parentL == 0 || parentL > lExtents.Count + 1)
            {
                _report.Add(Severity.Error, "PATH_TABLE", $"The {which} path table has an invalid parent number in entry {lExtents.Count + 1}.", $"Sector {vd.PathTableL}");
                return;
            }
            lExtents.Add(extentL);
            pos += 8 + idLen + (idLen & 1);
        }

        if (!mOk)
            _report.Add(Severity.Warning, "PATH_TABLE_M", $"The big-endian (type M) {which} path table differs from the little-endian one.", $"Sector {vd.PathTableM}");

        var tableSet = lExtents.ToHashSet();
        var treeSet = treeDirs.ToHashSet();
        if (!tableSet.SetEquals(treeSet))
        {
            int missing = treeSet.Except(tableSet).Count(), extra = tableSet.Except(treeSet).Count();
            _report.Add(Severity.Error, "PATH_TABLE",
                $"The {which} path table does not match the directory tree ({missing} directories missing from it, {extra} unknown entries). DOS (MSCDEX) finds directories through the path table, so they would be invisible or wrong.",
                $"Sector {vd.PathTableL}");
        }
    }

    private void CheckBoot()
    {
        if (_volume.BootRecordSectors.Count > 0 && _volume.Boot is null)
        {
            _report.Add(Severity.Warning, "BOOT_RECORD", "A boot record descriptor exists but is not a valid El Torito record.", $"Sector {_volume.BootRecordSectors[0]}");
            return;
        }
        if (_volume.Boot is not { } boot) return;

        if (!boot.ValidationChecksumOk || !boot.ValidationKeyOk)
            _report.Add(Severity.Error, "BOOT_CATALOG",
                $"The El Torito validation entry is invalid ({(boot.ValidationKeyOk ? "bad checksum" : "missing 55AA key")}); BIOSes will not boot this disc.",
                $"Sector {boot.CatalogSector}");
        if (!boot.Entries.Any(e => e.Bootable))
            _report.Add(Severity.Warning, "BOOT_NOT_BOOTABLE", "The boot catalog has no entry marked bootable.", $"Sector {boot.CatalogSector}");

        int n = 0;
        foreach (var e in boot.Entries)
        {
            n++;
            long size = e.ImageSize(_image.Data);
            if (!InVolume(e.LoadRba, size))
                _report.Add(Severity.Error, "BOOT_IMAGE_RANGE", $"Boot image {n} (sector {e.LoadRba}) extends past the end of the disc.", $"Sector {e.LoadRba}");
            if (e.Media == BootMediaType.NoEmulation && e.SectorCount == 0)
                _report.Add(Severity.Warning, "BOOT_LOAD_SIZE", $"Boot image {n} loads 0 sectors.", $"Sector {boot.CatalogSector}");
            if ((byte)e.Media > 4)
                _report.Add(Severity.Error, "BOOT_MEDIA", $"Boot image {n} has unknown media type {(byte)e.Media}.", $"Sector {boot.CatalogSector}");
            _report.Add(Severity.Info, "BOOT_ENTRY",
                $"Boot image {n}: {(e.Bootable ? "bootable" : "not bootable")}, {e.PlatformText}, {e.MediaText}, {size:N0} bytes at sector {e.LoadRba}.");
        }
    }
}
