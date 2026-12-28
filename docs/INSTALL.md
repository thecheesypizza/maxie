# Installing maxie

[Back to the README](../README.md)

## Setup or portable?

| | Setup | Portable |
| --- | --- | --- |
| Starts with Windows | yes | no, you start `maxie.exe` |
| Asks for administrator permission | once, when installing | every time you start it |
| Drives open when nobody has started maxie | yes | no |
| What stays on the PC | the program, until you uninstall it | a log and settings |
| Good for | your own PC | a PC you use now and then |

Both are the same program. They can't run at the same time.

## What you need

- Windows 10 version 1809 or later, or Windows 11
- A 64-bit Intel or AMD processor. Windows on ARM hasn't been tested.
- Administrator permission
- A few hundred MB of free space for the program. HFSBridge also keeps a safety copy of the file lists of each HFS+ drive you write to. Its author measured about 600 MB for a 1 TB drive.

.NET and the WinFsp driver come with maxie.

## Download

1. Sign in to GitHub. Without an account you can't download builds.
2. Open the [successful builds](https://github.com/thecheesypizza/maxie/actions/workflows/build.yml?query=is%3Asuccess) and choose the newest.
3. Scroll to **Artifacts** and download `maxie-Setup-…-unsigned` or `maxie-portable-…`. GitHub deletes these files after a while (90 days by default). If they are gone, use a newer build.

## The Windows warning

maxie isn't code-signed, so Windows can't show who made it and may say "Windows protected your PC".

- **Before unzipping:** right-click the zip, choose **Properties**, tick **Unblock**, press **OK**.
- **If the warning still appears:** press **More info**, then **Run anyway**.

Only do this for a file you downloaded from this repository yourself. You can also [build it yourself](BUILDING.md).

## Install with the setup

1. Unzip the download and start `maxie-Setup-….exe`.
2. Allow it to make changes, and follow the wizard.
3. maxie opens, and its icon sits beside the clock, possibly behind the small arrow.

The setup puts the program in `C:\Program Files\maxie`, adds the WinFsp driver if it is missing, and registers two services, `APFSforWindows` and `HFSBridge`. It adds maxie to **Open with** for `.dmg` and `.sparseimage` files, without changing the program that opens them now.

**If HFSBridge or Hashido is already installed,** uninstall it first. They use the same services.

**Update:** maxie doesn't look for updates. Eject your Mac drives, then run a newer setup over the old one.

**Uninstall:** eject your Mac drives, then use Windows **Settings › Apps › Installed apps › maxie › Uninstall**. These stay:

- `C:\Program Files\maxie\hfsbridge\data`: may hold what is needed to complete an interrupted save. Delete it only after all your HFS+ drives have been ejected properly.
- `C:\ProgramData\maxie\log.txt`: the log
- The WinFsp driver, because other programs may use it. You can uninstall it in the same list.

## Use the portable version

1. Unzip the **whole** folder, for example to a USB stick. maxie can't run from inside the zip.
2. Start `maxie.exe` and allow it to make changes.
3. To quit, right-click the maxie icon beside the clock and choose **Exit**. Closing the window alone keeps maxie running.

Windows can only show Mac drives through a driver and a service, so "portable" can't mean that nothing is touched. While maxie is open it adds:

- the folder `C:\Program Files\maxie portable`
- the two services, set so that they never start with Windows
- the WinFsp driver, if the PC doesn't have it

When you quit, it saves and closes all drives and removes all of these. What stays is the log in `C:\ProgramData\maxie`, your settings, and passwords if you asked maxie to remember them.

- **Power failure:** leftovers stay on the PC but don't start with Windows. The next start of `maxie.exe` cleans them up.
- **Drive unplugged during a save:** maxie tells you and keeps what is needed to complete the save. Connect the drive and start maxie on the same PC again.
- **Another program uses WinFsp:** the driver stays.
- **Another program still has a file of the driver open:** Windows deletes that file at the next restart. maxie doesn't close your other programs.
- **Log of starting and quitting:** `maxie-portable.log` in the temporary folder of the account that gave permission (`%TEMP%`).
