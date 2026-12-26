# RetroImage

Create, edit and repair floppy disk images for retro PCs, emulators (DOSBox, 86Box, PCem, QEMU…) and floppy emulators such as Gotek/FlashFloppy and HxC.

RetroImage is self-contained: it uses its own FAT12 implementation and does not call Windows tools (`format`, `diskpart`, mounting). It runs as a Windows desktop app and, from the same code, in a web browser.

## Features (v1)

| | |
|---|---|
| **New disk** | Blank FAT12 disks: 160K, 180K, 320K, 360K, 720K, 1.2M, 1.44M, 1.68M DMF, 2.88M, or custom geometry. Volume label, OEM name, non-bootable boot code. |
| **Disk from files** | Pick files or a folder (or drop them on the window); the smallest format that fits is chosen automatically. |
| **Open** | Raw images (`.img .ima .vfd .flp .dsk .bin`) and ImageDisk `.imd` (read; saved as raw `.img`). |
| **Edit** | Add files/folders (also by drag and drop), extract, delete, rename, new folder, attributes, timestamps, volume label. Long file names (VFAT) on or off per disk; 8.3 names are generated like Windows does (`LONGNA~1.TXT`). |
| **Format** | Quick or full format, optionally changing the disk size. |
| **Check disk** | Finds invalid BPB, geometry mismatches, missing boot signature, FAT copy mismatches, invalid FAT entries, lost clusters, cross-linked files, broken or loose cluster chains, size/allocation mismatches, bad `.`/`..` entries, orphaned long-name entries, invalid dates, truncated or oversized images. Most findings have one-click repairs (e.g. recover lost clusters to `FILE0000.CHK`). Disks without a BPB (DOS 1.x) are recognised from the FAT media byte. |
| **Sectors** | Hex view of any sector, with sector number, C/H/S and cluster navigation, and which file each sector belongs to. |

Planned: ISO 9660 images, IMD writing, other platforms (Amiga ADF, C64 D64), macOS build.

## Project layout

```
src/RetroImage.Core      disk engine: geometry, image containers, FAT12, checker (no UI or OS dependencies)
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

### Windows Smart App Control

Windows 11 with Smart App Control turned on blocks unsigned programs and DLLs it has no reputation data for. That includes locally built copies of RetroImage and its test assemblies, so they fail with "An Application Control policy has blocked this file". To run local builds, turn Smart App Control off, or sign the binaries with a trusted code-signing certificate (for example Azure Trusted Signing). The browser version is not affected.
