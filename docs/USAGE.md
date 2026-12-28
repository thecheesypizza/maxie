# Using maxie

[Back to the README](../README.md)

- [The window](#the-window)
- [Copy files from a Mac drive](#copy-files-from-a-mac-drive)
- [Write to a Mac drive](#write-to-a-mac-drive)
- [Drives with a password](#drives-with-a-password)
- [Eject a drive](#eject-a-drive)
- [Format a drive for Windows](#format-a-drive-for-windows)
- [Format a drive for Mac](#format-a-drive-for-mac)
- [Open all drives read-only](#open-all-drives-read-only)
- [Details and health](#details-and-health)
- [Check an HFS+ drive for problems](#check-an-hfs-drive-for-problems)
- [Time Machine](#time-machine)
- [Mac disk images](#mac-disk-images)
- [Recover files from a damaged drive](#recover-files-from-a-damaged-drive)
- [Command line](#command-line)
- [Good to know](#good-to-know)
- [When something goes wrong](#when-something-goes-wrong)

## The window

Open maxie from the Start menu or by clicking its icon beside the clock. Every Mac drive is listed with its volumes, their drive letters and their free space. Closing the window doesn't close maxie: your drives stay open. In File Explorer, Mac drives have an icon with a blue M. The gear leads to the settings, and the language button at the bottom changes the language.

## Copy files from a Mac drive

1. Connect the drive. If Windows offers to format it, press **Cancel**.
2. Wait until it appears in maxie, then press **Open**.
3. Copy the files in File Explorer as usual.
4. Open a few copies before you erase the original.

If maxie can't show every file while keeping an HFS+ drive writable, it opens the drive read-only with everything visible and says why. The exception is Mac shortcuts (symbolic links), which may not be shown. They hold no data of their own.

Tags, comments and other Mac extras are not part of a normal copy in Windows. For a complete backup of a Mac, use a Mac.

## Write to a Mac drive

**Keep a copy of everything important first.**

**HFS+** drives can be written as soon as they open. The first time, maxie checks the drive and stores a safety copy of its file lists on the PC. To keep one drive from being changed, use **Back to read-only** under it.

**APFS** drives open read-only:

1. Unlock the drive if it has a password.
2. Press **Allow writing** and read the warning. maxie checks the whole drive, which can take a while.
3. Work on your files in File Explorer.
4. Press **Back to read-only**, or eject the drive. Both save the latest changes.

Changes are saved every few seconds. If the power fails or the cable comes off, the drive should open in its last saved state, and the last few seconds can be lost. For HFS+, connect the drive to the **same PC** again before you use it on a Mac, so that maxie can complete the save.

## Drives with a password

Press **Unlock** and enter the password you set on the Mac. Tick **Remember on this computer** only if you want the drive to open by itself next time. The password is then kept in Windows Credential Manager, and you can delete it in the settings.

The internal drive of a Mac with a T2 chip or Apple silicon can't be opened, even with the password, because its key never leaves that Mac.

## Eject a drive

Press **Safely eject** beside the drive, **every time** before you unplug it. Wait until maxie says that you can unplug it. If a file is still open, close the program that uses it and try again. Right after copying, Windows itself may hold files open for up to a minute, for example to scan them.

## Apple RAID sets

Connect all drives of the set. maxie shows them as one disk with the name of the set, and you can copy from it like from any other Mac drive. It can't write to a RAID set yet.

- **A drive is missing:** a mirror still opens, and maxie tells you that a drive is missing. A striped or joined set needs all of its drives, so maxie waits for them.
- **Eject:** **Safely eject** closes the set and ejects all of its drives.
- **Older sets:** maxie can't read sets made before Mac OS X 10.4, nor SoftRAID sets.

## Format a drive for Windows

For a Mac drive whose files you no longer need.

> [!CAUTION]
> This erases **everything** on the whole drive, including partitions that aren't Mac ones. It can't be undone.

1. Make sure your copies are complete, and open a few of them.
2. Disconnect other drives you don't need, so you can't pick the wrong one.
3. Press **Format for Windows…** under the drive.
4. Choose the format:
   - **exFAT** works on Windows and on Macs. Best for most external drives.
   - **NTFS** is the format of Windows itself. Macs can only read it.
5. Check the name and size of the drive, and confirm twice.

maxie offers this only for Mac drives in its list, never for the drive Windows runs from. If something isn't as expected before the first change, for example because a file is in use, nothing is erased.

This is a quick format. The old data isn't overwritten, and special software may be able to bring some of it back. Don't rely on it before selling or giving away a drive.

## Format a drive for Mac

Makes an external drive an empty Mac drive that maxie can also write to.

> [!CAUTION]
> This erases **everything** on the whole drive, including partitions the window doesn't show. It can't be undone.

1. Disconnect other drives you don't need, so you can't pick the wrong one.
2. Press the drive button at the top of the window (**Format a disk for Mac…**).
3. Choose the drive. The list shows Mac drives and external drives, with what is on them. It leaves out other drives built into the PC, and never shows the one Windows runs from.
4. Choose how many partitions you want, up to four, and type a name for each. With more than one, type their sizes in GB. The last one gets what is left.
5. Choose the format, which is the same for all of them:
   - **Mac OS Extended (Journaled)**, also called HFS+, works with every Mac and is best for hard disks. Newer Macs can't start from it. maxie writes to it right away.
   - **APFS** is the current format and best for SSDs. It needs macOS 10.13 or later. Press **Allow writing** under the drive before you copy files to it.
   - **APFS (Encrypted)** is the same, but nobody can read the files without the password you type here. A Mac and maxie ask for it when you connect the drive. All partitions get the same password. The hint is optional, and anyone who has the drive can read it.
6. Press **Continue…** and confirm once more.

Each partition appears as a drive of its own. Drives with 4096-byte sectors can't be formatted yet, nor can drives over 16 TB (HFS+) or 20 TB (APFS). HFS+ needs at least 32 MB per partition and APFS 200 MB, plus 2 MB for the drive.

> [!IMPORTANT]
> Keep the password of an encrypted drive safe. If you forget it, nobody can open the drive again, and maxie can't either.

This is a quick format too: the old data isn't overwritten. That is also true for an encrypted drive: only what you copy to it afterwards is encrypted, and special software may still find old files.

## Open all drives read-only

Turn on **Open all Mac drives read-only** in the settings. maxie then changes nothing on Mac drives. The only exceptions are completing a save that was cut short, and formatting a drive. The setting also covers drives you connect later. It can't be turned on while a file on a Mac drive is open.

It's a good choice if you only want to copy files off old drives.

## Details and health

**Details** shows the free space, format, model and connection of a drive, and the health that Windows reports. Many USB cases don't pass the health on. "Healthy" is no guarantee: copy important files off an old drive first, and check it later.

## Check an HFS+ drive for problems

**Check for problems** compares the drive's internal lists with each other and reports what doesn't fit. It changes nothing. The drive is closed during the check and opened again afterwards.

It doesn't check whether the contents of your files are intact.

If it finds problems, copy your files to another drive first. Then:

- **If maxie can repair everything it found**, it offers **Repair**. It corrects wrong counts, the maps of used space and the spare copy of the drive's header, because their right values follow from the rest of the drive. It tries the repair in memory first, and checks the drive again afterwards. If the drive is unplugged or the power fails in between, run the check and the repair again.
- **If anything else is damaged**, maxie changes nothing, because it would have to guess which files are right. Use Disk Utility on a Mac.

APFS drives are checked when you press **Allow writing**.

## Time Machine

An APFS drive with Time Machine backups has a folder `Time Machine` with one folder for each backup, named by date. Copy only what you need: copying every date takes many times the space of the drive. Time Machine drives are read-only.

Other APFS drives can have snapshots too. Those are in a folder `Snapshots`, which is there while the drive is open read-only. You can allow writing on such a drive: the snapshots keep the old state of your files, so deleting a file that is in a snapshot doesn't free its space.

Backups on older HFS+ drives are ordinary folders under `Backups.backupdb`.

## Mac disk images

Open `.dmg`, `.sparseimage` and `.sparsebundle` files with **Open disk image…**, or drag them onto the window. They open read-only and close when you exit maxie.

## Recover files from a damaged drive

Choose **Recover files…** from the menu of the icon beside the clock. Pick the damaged drive and a folder on **another** drive. maxie copies what it can still read and writes a report. It never writes to the damaged drive.

It doesn't bring back deleted files. If the drive clicks or keeps disconnecting, stop and take it to a data recovery service.

## Command line

`apfs.exe` is in `C:\Program Files\maxie`. Run it in a terminal opened as administrator.

```powershell
$apfs = "C:\Program Files\maxie\apfs.exe"
& $apfs info \\.\PhysicalDrive2                          # disk and volumes
& $apfs ls \\.\PhysicalDrive2 /Users                     # what a folder holds
& $apfs extract \\.\PhysicalDrive2 /Users/a.txt C:\a.txt # copy one file
& $apfs check \\.\PhysicalDrive2 --full                  # check an APFS drive, changes nothing
& $apfs recover \\.\PhysicalDrive2 D:\Rescue             # copy readable files off a damaged drive
```

`Get-Disk` shows the number of each drive. A disk image file can take the place of `\\.\PhysicalDrive2`. For encrypted drives add `--password-prompt`.

For HFS+ drives, `& "C:\Program Files\maxie\hfsbridge\hfsbridge.exe" ask HFSBridge status` shows what the other service sees.

## Good to know

- **File names:** characters Windows doesn't allow, such as `?` and `:`, look different in Windows. The name on the drive stays the same.
- **Owners:** files you create in Windows have no known owner on the Mac. Everyone there can open them.
- **Other people on the PC** can use an open Mac drive too, as with a USB stick.

The [guide of Hashido](../hashido/docs/GUIDE.md) goes deeper into APFS, disk images and recovery. It describes the original program, so its name, updates and reports don't apply to maxie.

## When something goes wrong

| What you see | What to do |
| --- | --- |
| The drive doesn't appear | Press **Scan again**. Try another cable or port. Check that the format is [supported](../README.md#which-drives-work). |
| Windows wants to format the drive | Press **Cancel**. Windows doesn't know Mac formats. |
| The drive is read-only | The reason is under the volume. Often the drive wasn't ejected on the Mac: connect it there once, eject it, and try again. |
| "The background service is not running" | Press **Start the service** in the window, or restart the PC. |
| The drive can't be ejected | Close programs and File Explorer windows that use it, wait a minute, try again. |
| `maxie.exe` says that files are missing | Unzip the whole folder first. |
| `maxie.exe` says that maxie is installed | Open maxie from the Start menu, or uninstall it to use the portable version. |

**Report a problem** under [Issues](https://github.com/thecheesypizza/maxie/issues). Say which Windows version and drive format you have, what you did and what happened. These logs help. Read them first, because they can contain names of drives and volumes:

- `C:\ProgramData\maxie\log.txt`
- `C:\Program Files\maxie\hfsbridge\data\service.log`. Don't share other files from that folder: they contain the names of your files.
