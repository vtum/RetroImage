# RetroImage

**Create, open, fix and convert floppy disk and CD images for retro PCs.**

RetroImage is a small, self-contained tool for people who use old PCs, emulators (DOSBox, 86Box, PCem, QEMU, MAME…) or floppy emulators such as Gotek/FlashFloppy and HxC. It reads and writes the disk formats itself — no Windows tools, drivers or mounting needed.

[![CI](https://github.com/vtum/RetroImage/actions/workflows/ci.yml/badge.svg)](https://github.com/vtum/RetroImage/actions/workflows/ci.yml)

---

## Try it now

| | |
|---|---|
| **In your browser** | Open **https://vtum.github.io/RetroImage/** — nothing to install. Your files are processed on your own computer and are never uploaded. Chrome or Edge work best (they can save files directly and extract whole folders). Browsers limit the app's memory, so images up to about 1.2 GB (any CD) can be opened there; use the Windows version for DVD-size images. |
| **On Windows 11** | Build `RetroImage.exe` yourself (see [Building the Windows version](#building-the-windows-version)), or download the latest build from the [Actions page](https://github.com/vtum/RetroImage/actions/workflows/ci.yml) → newest successful run → *Artifacts* → **RetroImage-win-x64** (requires a GitHub login). It is a single file; no installation. |

---

## What it can do

### Floppy disks (FAT12, the PC/MS-DOS format)

- **Create** blank disks: 160 KB to 2.88 MB, including 360 KB, 720 KB, 1.2 MB, 1.44 MB and DMF, or a custom geometry.
- **Create a disk from files or a folder** — the smallest size that fits is chosen for you.
- **Open, browse and edit**: add files (also by drag and drop), extract, delete, rename, make folders, change attributes, dates and the volume label. Long file names can be turned off for DOS-only disks.
- **Format** (quick or full), also changing the disk size.
- **Check disk** like CHKDSK: lost clusters, cross-linked files, damaged FATs, broken boot sectors and more, with one-click repairs.
- **Sector view**: look at the raw bytes of any sector and see which file it belongs to.

### CD images (ISO 9660)

- **Open** CDs and browse/extract their files. Names are shown as Windows (Joliet) or Unix (Rock Ridge) long names, next to the 8.3 name DOS sees.
- **Create** a CD image from files or a folder, or a **bootable CD from a floppy image** (the PC boots the CD as drive A:).
- **Edit**: add, delete, rename and hide files; set the disc label; choose DOS-compatible names (for MSCDEX) and/or Windows long names; add, replace or extract the boot image. The image is rebuilt when you save.
- **Check disk**: reports problems such as truncated images, broken path tables (DOS needs them), names DOS cannot read and invalid boot catalogs. For CHD files every compressed block is verified.

### Converting between formats

Open any supported image and use **File › Save as / convert**. Pick the output format, then where to save it.

- Unchanged CD images are copied **sector for sector**, so the conversion is exact.
- **BIN/CUE** keeps every track, including CD audio — use it for games with music tracks.
- **ISO** keeps only the data track (the files), which is what most tools and emulators need.

---

## Supported formats

| Format | Extensions | Open | Save |
|---|---|:-:|:-:|
| Raw floppy image | `.img` `.ima` `.vfd` `.flp` `.dsk` `.bin` | ✔ | ✔ |
| ImageDisk floppy | `.imd` | ✔ | – (save as `.img`) |
| ISO 9660 CD image | `.iso` | ✔ | ✔ |
| BIN/CUE | `.cue` + `.bin` | ✔ | ✔ |
| Raw CD image without track list | `.bin`, `.img` | ✔ | – |
| MAME compressed CD | `.chd` (v5: LZMA, zlib, FLAC) | ✔ | – |
| Alcohol 120% | `.mds` + `.mdf` | ✔ | – |
| Nero | `.nrg` | ✔ | – |
| CloneCD | `.ccd` + `.img` (`.sub` ignored) | ✔ | – |

For formats that come as several files (`.cue`/`.bin`, `.mds`/`.mdf`, `.ccd`/`.img`), open the descriptor file; the data file next to it is found automatically. In the browser, select (or drop) all the files of the image together.

Not supported (yet): CHD with zstd compression, CHD with a parent file, DiscJuggler `.cdi`, writing CHD/MDF/NRG, DVD formats (UDF), and non-PC floppy formats (Amiga, C64, …).

---

## Common tasks

**Convert an `.mdf` (or `.nrg`, `.chd`, …) to `.iso`**
1. *File › Open…* and choose the `.mds` (or the image file itself).
2. *File › Save as / convert…* → **ISO image** → *Continue…* → choose where to save.

**Make a bootable DOS CD**
1. Open (or create) a bootable DOS floppy image.
2. *Disk › Make bootable CD from this floppy…*, set a volume ID, *Create*.
3. Add the files you want on the CD, then *File › Save as / convert…* → **ISO image**.

**Repair a floppy that DOS or an emulator rejects**
1. Open the image and go to the **Check disk** tab.
2. Apply the suggested repairs one by one, or use **Repair all**. Save afterwards.

**Put files on a floppy for a Gotek drive**
*File › Floppy from files…*, choose the files or a folder, keep *Automatic* size, then save as `.img` onto the Gotek USB stick.

---

## Building the Windows version

You need **Windows 10/11 (x64)** and about 1 GB of free disk space.

1. **Install the .NET 10 SDK** from https://dotnet.microsoft.com/download/dotnet/10.0, or from a terminal:
   ```powershell
   winget install Microsoft.DotNet.SDK.10
   ```
   Close and reopen the terminal afterwards so the `dotnet` command is found.
2. **Get the source code** — either *Code › Download ZIP* on GitHub and unzip it, or with Git:
   ```powershell
   git clone https://github.com/vtum/RetroImage.git
   cd RetroImage
   ```
3. **Build the program**:
   ```powershell
   dotnet publish src/RetroImage.Desktop -c Release -r win-x64 -o publish/win
   ```
   The first build downloads the required libraries and takes a few minutes.
4. **Run it**: `publish\win\RetroImage.exe`. It is a single self-contained file (about 50 MB); copy it wherever you like — no installation and no separate .NET runtime needed.

**"An Application Control policy has blocked this file"** — Windows 11's *Smart App Control* blocks programs that are not digitally signed and have no reputation yet, which includes anything you build yourself. Either turn Smart App Control off (Windows Security › App & browser control; on some Windows versions it cannot be turned back on without reinstalling Windows) or use the browser version. Distributing signed builds requires a code-signing certificate.

---

## For developers

```
src/RetroImage.Core      the disk engine: FAT12, ISO 9660/El Torito, CD containers (CUE, CHD, MDS, NRG, CCD),
                         decoders (LZMA, FLAC), checkers — plain C#, no UI or OS dependencies
src/RetroImage.UI        the user interface (Avalonia), shared by both versions
src/RetroImage.Desktop   Windows entry point (macOS planned)
src/RetroImage.Browser   WebAssembly entry point, published to GitHub Pages
tests/RetroImage.Core.Tests
tools/ci                 helper scripts used by the CI pipeline
```

```sh
dotnet build RetroImage.slnx                        # everything
dotnet test tests/RetroImage.Core.Tests             # unit tests
dotnet workload install wasm-tools                  # once, for the browser version
dotnet run --project src/RetroImage.Browser         # browser version on a local web server
```

The SDK version is pinned in `global.json`. Every push to `main` runs the tests on GitHub, builds `RetroImage.exe` and deploys the browser version. The tests also cross-check against independent tools in both directions: images made by `genisoimage`, `mtools` and MAME's `chdman` are read back, and images written by RetroImage are validated with `isovfy`, `isoinfo`, `fsck.vfat` and `mtools`.

Bug reports and pull requests are welcome. If an image does not open or converts incorrectly, please describe where it came from (the tool that made it) — formats such as MDS and NRG are only partly documented.

---

## License and disclaimer

RetroImage is open-source software, released under the **MIT License** — see [LICENSE](LICENSE). You may use, copy, modify and share it freely, including in other projects, as long as the copyright and license notice are kept.

> **Use at your own risk.** This software is provided "as is", without warranty of any kind. The author gives no guarantee that it works correctly or is fit for any purpose, and is not responsible for any damage, data loss or misuse resulting from its use. Always keep backups of disk images you care about before editing, repairing or converting them.

You are responsible for having the right to copy and use the software, games and disc images you process with RetroImage.

Third-party components: [Avalonia UI](https://avaloniaui.net/) and [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) (MIT), [.NET](https://dotnet.microsoft.com/) (MIT), and the [JetBrains Mono](https://www.jetbrains.com/lp/mono/) font used for hex views (SIL Open Font License, see `src/RetroImage.UI/Assets/Fonts/OFL.txt`). File-format details were checked against public documentation, including the libmirage/cdemu project's notes on MDS and NRG; no third-party code is included.
