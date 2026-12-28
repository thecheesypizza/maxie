# maxie

**Open, copy from and write to Mac drives in Windows File Explorer. Then format them for Windows when you are done. Free and open source.**

Plug in a drive that was formatted on a Mac, and maxie gives it a drive letter like any USB stick. It reads and writes the current Mac format (APFS), the older one (HFS+, also called Mac OS Extended), and password-protected APFS drives.

> [!WARNING]
> **maxie has only been tested on virtual disks, not yet on real drives.** Try it on a spare drive first, and never let it write to the only copy of anything. It comes without any warranty.

**Contents:** [What it does](#what-it-does) · [Which drives work](#which-drives-work) · [Install](#install) · [Quick start](#quick-start) · [Documentation](#documentation) · [What has been tested](#what-has-been-tested) · [What is missing](#what-is-missing) · [Privacy](#privacy) · [Build it yourself](#build-it-yourself) · [Credits and license](#credits-and-license)

## What it does

- **Mac drives in File Explorer.** A background service finds Mac drives and gives every volume a drive letter. No copying through a special window.
- **Writing.** Create, change, rename and delete files. HFS+ drives open for writing right away. APFS drives open read-only until you press **Allow writing**, which first checks the whole drive.
- **Encrypted APFS.** Enter the password you set on the Mac. It is remembered only if you ask for that.
- **Format for Windows.** Erases a Mac drive you no longer need and formats it as exFAT or NTFS.
- **Format for Mac.** Erases an external drive and formats it as HFS+ (Mac OS Extended, Journaled), which every Mac can use, or as APFS, the current format, with a password if you want one.
- **Read-only setting.** One switch that stops maxie from changing any Mac drive.
- **Easy to spot.** Mac drives have their own icon in File Explorer.
- **Check for problems, and repair.** Looks for damage on an HFS+ drive without changing it, and offers a repair if the right values follow from the rest of the drive.
- **Details.** Free space, model, connection and health of a drive.
- **Time Machine.** Backups on APFS drives appear as folders named by date.
- **Mac disk images.** Opens `.dmg`, `.sparseimage` and `.sparsebundle` files, read-only.
- **File recovery.** Copies what is still readable from a damaged drive to another drive.
- **With or without installing.** There is a setup program and a portable version.
- **10 languages.** The parts that are new in maxie are in English only for now.

## Which drives work

| Drive | Read | Write |
| --- | --- | --- |
| APFS | yes | after **Allow writing** (experimental) |
| APFS with a password | yes | after **Allow writing** (experimental) |
| APFS with snapshots | yes | after **Allow writing** (experimental); the snapshots stay as they are |
| Time Machine backup drive (APFS) | yes | no |
| HFS+ (Mac OS Extended, Journaled) | yes | yes, right away |
| HFS+ without a journal, or not ejected properly on the Mac | yes | no |
| HFS+ with hard links or files compressed by macOS | yes | no |
| Case-sensitive HFS+ | yes | yes, unless a folder has two names that differ only in upper and lower case |
| HFS+ beside APFS on the same drive | yes | the APFS part only |
| Apple RAID (striped, mirrored or joined drives, made with Disk Utility) | yes | no |
| Encrypted HFS+, Fusion Drive, SoftRAID | no | no |
| Internal drive of a Mac with a T2 chip or Apple silicon | no | no |

If a drive can't be written, maxie opens it read-only and says why in its window.

## Install

You need Windows 10 (version 1809 or later) or Windows 11 on a 64-bit Intel or AMD PC, and administrator permission.

1. Open the newest successful run of [Build](https://github.com/thecheesypizza/maxie/actions/workflows/build.yml?query=is%3Asuccess). You need to be signed in to GitHub.
2. At the bottom, under **Artifacts**, download one of these:
   - `maxie-Setup-…-unsigned` to install maxie
   - `maxie-portable-…` to use it without installing
3. Right-click the zip, choose **Properties**, tick **Unblock** and press **OK**. maxie isn't code-signed, so Windows may warn you otherwise.
4. Unzip it, then start `maxie-Setup-….exe` or `maxie.exe`.

The full steps, updating and removing are in the [installation guide](docs/INSTALL.md).

## Quick start

1. **Connect the Mac drive.** It appears in File Explorer and in the maxie window after a few seconds. Never let Windows itself format it, even if it offers to.
2. **Unlock it** if it has a password.
3. **Copy your files** in File Explorer.
4. **Open a few of the copies** to make sure they are fine.
5. **Press Safely eject in maxie** before you unplug it.

Finished with the drive for good? Press **Format for Windows…** under it. This erases everything on it and can't be undone.

## Documentation

| Guide | What is in it |
| --- | --- |
| [Installation](docs/INSTALL.md) | Setup, portable version, Windows warnings, updating, removing |
| [Usage](docs/USAGE.md) | Every feature, step by step, and what to do when something goes wrong |
| [Building](docs/BUILDING.md) | Building on your own PC or on GitHub, and running the tests |
| [How it works](docs/ARCHITECTURE.md) | The parts, how they share drives, and what keeps your data safe |

## What has been tested

These tests run on GitHub's machines with virtual disks:

- **Disks made on a real Mac:** maxie wrote to an APFS, an encrypted APFS, an HFS+ and a case-sensitive HFS+ disk. Every file matched afterwards, and Apple's own repair tool found no errors.
- **HFS+ with hard links and compressed files:** all 530 files were there and correct, read-only.
- **Format for Windows:** exFAT and NTFS. Windows found no errors, and no other disk changed.
- **Format for Mac:** HFS+, APFS and encrypted APFS, also with three partitions on one disk (HFS+ and APFS). Windows could write to the new disks, and Apple's repair tool found no errors before or after a Mac used them. All of this was also done on virtual disks with 4096-byte sectors, there with partitions as HFS+ only. For APFS, eleven empty disk images from 202 MB to 12 TB were formatted and checked on the Mac as well, three of them with 4096-byte sectors.
- **APFS with snapshots:** thousands of random changes on disks made by maxie's own test code, also on nearly full ones and with the power cut during a save. All files and all snapshots were right each time. Apple's repair tool found no errors on such disks, before or after macOS deleted some of the snapshots. The same goes for disks with real Time Machine snapshots.
- **Apple RAID:** a striped, a mirrored and a joined set made by macOS, with HFS+ or APFS. All files matched, also with half of the mirror missing or out of date. On Windows, the sets opened as one disk, refused changes, and a mirror went on after losing a drive.
- **HFS+ check:** found all 15 kinds of damage made on purpose, and reported none on sound volumes.
- **HFS+ repair:** brought back the original bytes for the 10 repairable kinds of these, also after being cut off between any two writes, and changed nothing for the other 5.
- **Portable version:** started, wrote to a Mac disk and quit on a PC without maxie. Nothing was left running or installed, even after it was cut off in the middle.

**Not tested:** real drives, USB connections, unplugging during a save, sleep, and very large drives on Windows.

## What is missing

The goal is to do everything the commercial MacDrive does, except SoftRAID. Still missing:

1. Repairing HFS+ drives with heavier damage, such as damaged file lists (wrong counts and space maps can be repaired)
2. Changing the partitions of a drive without erasing it
3. Writing to Apple RAID sets
4. Telling Time Machine about files changed in Windows
5. HFS+ defragmentation, and Mac CDs and DVDs

## Privacy

maxie sends nothing. The update check and the problem reports of the original project are turned off in the code (`Branding.Online` in `hashido/src/Apfs.Windows/Branding.cs`). Logs stay on your PC. They can contain drive and volume names, so read them before you share them.

## Build it yourself

GitHub Actions builds the setup and the portable version for every pull request. To build on your own PC, you need Visual Studio's C++ tools, Rust, the .NET 10 SDK, Inno Setup 6 and WinFsp. The commands are in the [building guide](docs/BUILDING.md).

## Credits and license

maxie joins two open-source projects and could not exist without them:

- **[Hashido](https://github.com/ErsinZorba/Hashido)** 1.9.9 by Ersin Zorba (GPL-3.0-only), in `hashido/`: APFS, the window, the setup, disk images and recovery. Changed here: renamed, updates and reports turned off, connected to HFSBridge, and new features added.
- **[HFSBridge](https://github.com/besjansaidi/hfsbridge)** 0.1.1 (Apache-2.0), in `hfsbridge/`: reading and writing HFS+. Changed here: it leaves drives it can't handle in full to the other service, and an eject error is fixed.
- **[WinFsp](https://winfsp.dev)**, Windows File System Proxy, Copyright (C) Bill Zissimopoulos: the driver that lets both show drives in Windows.

Please report problems with maxie [here](https://github.com/thecheesypizza/maxie/issues), not to the original projects.

The combined app is licensed under the [GNU General Public License, version 3](LICENSE). `hfsbridge/` on its own stays under [Apache-2.0](hfsbridge/LICENSE). Other components are listed in [hashido/THIRD_PARTY_NOTICES.md](hashido/THIRD_PARTY_NOTICES.md) and [hfsbridge/NOTICES.txt](hfsbridge/NOTICES.txt).

maxie is not connected with Apple, OWC or the authors of the projects above. Mac, macOS and Time Machine are trademarks of Apple Inc. MacDrive and SoftRAID belong to their owners.
