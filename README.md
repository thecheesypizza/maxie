# maxie

A Windows app that shows Mac drives in File Explorer, for reading and writing. Private build for personal use.

| Drive | Reading | Writing | Part that does it |
| --- | --- | --- | --- |
| HFS+ (Mac OS Extended) | yes | yes, right away | `hfsbridge/` |
| APFS | yes | after "Allow writing" (experimental) | `hashido/` |
| APFS with a password | yes | after "Allow writing" (experimental) | `hashido/` |
| Case-sensitive HFS+, or HFS+ next to APFS on one drive | yes | HFS+ part no | `hashido/` |
| Mac RAID sets | no | no | not built yet |

**Not tested on a real drive yet.** Use a spare drive first, and never the only copy of anything.

## How it fits together

Two Windows services do the work, and one window shows all drives. A drive belongs to exactly one service. `HFSBridge` takes drives whose Mac partitions are all plain HFS+. `APFSforWindows` takes all others, and asks HFSBridge every 2 seconds which drives it has (`hashido/src/Apfs.Service/MountManager.Bridge.cs`). If HFSBridge does not answer for 15 seconds, HFS+ drives are opened read-only.

## Without installing

`portable/` builds `maxie.exe`, which starts maxie from an unzipped folder. It asks for permission once, copies the program to an administrator-only folder, adds the two services and, if missing, the WinFsp driver, and removes all of it when maxie is closed. After a power failure the next start cleans up. A save that could not be completed is never deleted. `tests/portable.ps1` checks this on a machine without maxie and WinFsp.

## Building

GitHub Actions builds the setup for every pull request and every change on `main`: open the run and download `maxie-Setup-…-unsigned`. The steps are in `.github/workflows/build.yml`.

## Changes from the original projects

- `hashido/`: [Hashido](https://github.com/ErsinZorba/Hashido) 1.9.9 (6b35824), by Ersin Zorba, GPL-3.0. Renamed to maxie, updates and problem reports turned off, connected to HFSBridge.
- `hfsbridge/`: [HFSBridge](https://github.com/besjansaidi/hfsbridge) 0.1.1 (cf3dd00), Apache-2.0. Leaves drives with other Mac partitions alone, reports its drives to the other service, can be set up by the maxie installer. The code that writes to drives is unchanged.

The combined app is under GPL-3.0 (`hashido/LICENSE`). Anyone you give it to must be able to get this source code too.
