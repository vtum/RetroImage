# RetroImage

Create, edit and repair floppy disk and CD images for retro PCs, emulators (DOSBox, 86Box, PCem, QEMU…) and floppy emulators such as Gotek/FlashFloppy and HxC.

RetroImage is self-contained: it uses its own FAT12 and ISO 9660 implementations and does not call Windows tools (`format`, `diskpart`, mounting). It runs as a Windows desktop app and, from the same code, in a web browser: **https://vtum.github.io/RetroImage/**

## Floppy disks

| | |
|---|---|
| **New disk** | Blank FAT12 disks: 160K, 180K, 320K, 360K, 720K, 1.2M, 1.44M, 1.68M DMF, 2.88M, or custom geometry. Volume label, OEM name, non-bootable boot code. |
| **Disk from files** | Pick files or a folder (or drop them on the window); the smallest format that fits is chosen automatically. |
| **Open** | Raw images (`.img .ima .vfd .flp .dsk .bin`) and ImageDisk `.imd` (read; saved as raw `.img`). |
| **Edit** | Add files/folders (also by drag and drop), extract, delete, rename, new folder, attributes, timestamps, volume label. Long file names (VFAT) on or off per disk; 8.3 names are generated like Windows does (`LONGNA~1.TXT`). |
| **Format** | Quick or full format, optionally changing the disk size. |
| **Check disk** | Finds invalid BPB, geometry mismatches, missing boot signature, FAT copy mismatches, invalid FAT entries, lost clusters, cross-linked files, broken or loose cluster chains, size/allocation mismatches, bad `.`/`..` entries, orphaned long-name entries, invalid dates, truncated or oversized images. Most findings have one-click repairs (e.g. recover lost clusters to `FILE0000.CHK`). Disks without a BPB (DOS 1.x) are recognised from the FAT media byte. |
| **Sectors** | Hex view of any sector, with sector number, C/H/S and cluster navigation, and which file each sector belongs to. |

## CD images

| | |
|---|---|
| **Open** | `.iso`, `.cue` + `.bin` (Mode 1 and Mode 2 data tracks; audio tracks are listed but not read), `.bin` without a cue sheet, and MAME `.chd` (version 5; LZMA, zlib and FLAC codecs — zstd and parent CHDs are not supported yet). Names are shown from Rock Ridge (Unix), Joliet (Windows) or plain ISO 9660, with the DOS (ISO 9660) name of every file alongside. |
| **Create** | New empty CD, CD from files or a folder, or **bootable CD from the open floppy** (El Torito floppy emulation: the PC boots the CD as drive A:). |
| **Edit** | Add, extract, delete, rename, new folder, hide/unhide. ISO 9660 cannot be changed in place, so the image is rebuilt from the file list when you save; original DOS names are kept for files you do not rename. |
| **Settings** | Volume ID and descriptor fields, DOS-compatible names (level 1, 8.3, for MSCDEX) or longer level 2 names, Joliet on/off, boot image (floppy emulation or no-emulation loader; extract the existing one). |
| **Check disk** | Report-only: CHD integrity (every hunk decompressed and checked against its CRC), truncated images, path tables that do not match the directories (DOS uses the path table), extents outside the volume, overlapping files, names DOS cannot read, too-deep directories, Joliet/ISO tree mismatches, El Torito catalog problems. Fixing is done by saving, which rebuilds the image. |
| **Sectors** | Hex view of 2048-byte sectors with MSF addresses and what each sector holds (descriptors, path tables, directories, files, boot catalog/image). |

Rock Ridge data is read but not written: a rebuilt image has ISO 9660 + Joliet names only.

Planned: zstd CHDs, IMD writing, other platforms (Amiga ADF, C64 D64), macOS build.

## Project layout

```
src/RetroImage.Core      disk engine: geometry, image containers, FAT12, ISO 9660/El Torito, CD containers, checkers (no UI or OS dependencies)
src/RetroImage.UI        shared Avalonia UI (views + view models)
src/RetroImage.Desktop   Windows (later macOS) entry point
src/RetroImage.Browser   WebAssembly entry point (GitHub Pages)
tests/RetroImage.Core.Tests
```

## Building

Requires the .NET 10 SDK. For the browser version also run `dotnet workload install wasm-tools` once.

```sh
dotnet build RetroImage.slnx
dotnet test tests/RetroImage.Core.Tests

# Windows app: single self-contained RetroImage.exe
dotnet publish src/RetroImage.Desktop -c Release -r win-x64 -o publish/win

# Browser version: static site in publish/web/wwwroot
dotnet publish src/RetroImage.Browser -c Release -o publish/web
dotnet run --project src/RetroImage.Browser     # local dev server
```

Pushing to `main` on GitHub runs the tests, builds `RetroImage.exe` as a workflow artifact, and deploys the browser version to GitHub Pages (enable Pages with source "GitHub Actions" in the repository settings).

CI also cross-checks against independent tools in both directions: images made by `genisoimage` and `mtools` are read by the tests, and images written by RetroImage are verified with `isovfy`, `isoinfo`, `fsck.vfat` and `mtools`, and CHDs made by MAME's `chdman` with each codec are read back and verified.

The monospace font used by the hex views is JetBrains Mono (SIL Open Font License, `src/RetroImage.UI/Assets/Fonts/OFL.txt`).

### Windows Smart App Control

Windows 11 with Smart App Control turned on blocks unsigned programs and DLLs it has no reputation data for. That includes locally built copies of RetroImage and its test assemblies, so they fail with "An Application Control policy has blocked this file". To run local builds, turn Smart App Control off, or sign the binaries with a trusted code-signing certificate (for example Azure Trusted Signing). The browser version is not affected.
