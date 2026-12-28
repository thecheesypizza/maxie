# How maxie works

[Back to the README](../README.md)

## The parts

```mermaid
flowchart TD
  E[File Explorer] --> W[WinFsp driver]
  W --> A[APFSforWindows service<br/>C#, from Hashido]
  W --> H[HFSBridge service<br/>Rust and C]
  T[maxie window and icon] -->|requests| A
  A <-->|who has which drive| H
  A --> D1[APFS drives, and HFS+ drives<br/>that can only be read]
  H --> D2[HFS+ drives that can be written]
```

| Folder | What is in it |
| --- | --- |
| `hashido/src/Apfs.Core` | Reads and writes APFS, reads and checks HFS+, disk images, recovery |
| `hashido/src/Apfs.Mount` | Shows volumes to Windows through WinFsp |
| `hashido/src/Apfs.Service` | The service: finds drives, opens them, answers the window |
| `hashido/src/Apfs.Tray` | The window and the icon beside the clock |
| `hashido/src/Apfs.Windows` | Windows-specific parts shared by the others |
| `hashido/src/Apfs.Cli` | The command line, `apfs.exe` |
| `hashido/installer`, `hashido/tools` | The setup and the build scripts |
| `hfsbridge/` | The service that reads and writes HFS+ |
| `portable/` | `maxie.exe`, which starts maxie without installing |
| `tests/` | Tests of the finished app |

## One owner for each drive

HFSBridge locks a whole drive to write to it, so two services can't share one. The rule:

- HFSBridge takes a drive if all its Mac partitions are plain HFS+, and it can write to them and show every file.
- The other service takes all other Mac drives.

The services ask each other every 2 seconds. If HFSBridge doesn't answer for 15 seconds, HFS+ drives are opened read-only by the other service. The code is in `hashido/src/Apfs.Service/MountManager.Bridge.cs` and `hfsbridge/src/service.rs`.

The window talks only to `APFSforWindows`, through a named pipe, with one line of JSON for each request.

## What keeps your data safe

- **APFS:** saved structures are never changed in place. New data goes to free space, and one last step makes it valid. If that step doesn't happen, the drive still has its previous state. Writing is only possible after a full check of the drive.
- **HFS+:** changes go through the drive's journal. A safety copy on the PC lets HFSBridge complete a save that was cut off. See [its design](../hfsbridge/docs/design.md).
- **Read-only** means that the drive is opened without the right to write, not just that a button is hidden.
- **Format for Windows** notes the exact device before it starts, and stops if anything is different or in use before the first change.
- **Format for Mac** does the same. It writes the volume first, reads it back and checks it, and writes the partition map last. If it is cut off, the drive looks empty instead of damaged.
- **Check for problems** closes the drive first and reads it without the right to write.
- **Drive icons** (`DriveIcons.cs`) are entries under `DriveIcons` in the Windows registry, one per drive letter, made by the APFS service for the drives of both services. They carry a mark, so maxie never touches an icon that something else has set. They are removed when a drive goes or the service stops. The window then tells File Explorer to look again.
- **Repair** (`HfsRepair.cs`) works out its changes in memory, runs the whole check on the result, and only then writes. The drive is marked as inconsistent while it writes. If a write fails, the old contents are put back.

None of this replaces a backup.

## The portable version

`maxie.exe` runs as two processes, so that Windows asks for permission only once. The first runs as you and opens the window. The second has administrator rights: it copies the program to `C:\Program Files\maxie portable`, starts the services, and removes everything when the first process ends for any reason. The copy is needed because the services run with system rights: if they ran from a USB stick, anyone who can change the stick could take over the PC.

An unfinished save of HFSBridge (`pending.bin` in its data folder) is never deleted.
