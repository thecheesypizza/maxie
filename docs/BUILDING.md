# Building maxie

[Back to the README](../README.md)

## On GitHub

The workflow [Build](../.github/workflows/build.yml) runs for every pull request, every change on `main`, and by hand (**Actions › Build › Run workflow**). In your own fork, turn on Actions first. It builds everything, installs it on a Windows machine, runs the tests below and keeps the setup and the portable version as artifacts.

## On your own PC

You need 64-bit Windows 10 or 11 and:

| Tool | Version used on GitHub |
| --- | --- |
| Visual Studio 2022 or its Build Tools, with **Desktop development with C++** and a Windows SDK | what GitHub's `windows-latest` has |
| [Rust](https://rustup.rs), `x86_64-pc-windows-msvc` | what GitHub's `windows-latest` has |
| [.NET SDK](https://dotnet.microsoft.com/download/dotnet/10.0) | 10.0.404 |
| [Inno Setup 6](https://jrsoftware.org/isdl.php) | 6.7.3 |
| [WinFsp](https://github.com/winfsp/winfsp/releases/tag/v2.2) with its developer files | 2.2.26323 |

Run everything in PowerShell, from the root of the repository.

**1. Get the code.** Line endings must stay as they are.

```powershell
git clone -c core.autocrlf=false https://github.com/thecheesypizza/maxie.git
cd maxie
```

**2. Get and install WinFsp.** The package is also built into the setup. Run this step as administrator.

```powershell
$msi = 'hashido\installer\redist\winfsp-2.2.26323.msi'
New-Item -ItemType Directory -Force (Split-Path $msi) | Out-Null
Invoke-WebRequest https://github.com/winfsp/winfsp/releases/download/v2.2/winfsp-2.2.26323.msi -OutFile $msi
(Get-FileHash $msi).Hash -eq '36CE01F9EEDBBE6842B7FB4BEDC79D7D4F71983E8ACEB6877B46A07B331C7E19'   # must say True
Start-Process msiexec -ArgumentList '/i', "`"$(Resolve-Path $msi)`"", '/qn', '/norestart', 'INSTALLLEVEL=1000' -Wait
```

**3. Build HFSBridge.** This comes first, because the setup includes it.

```powershell
cd hfsbridge
cargo build --release --locked --bin hfsbridge
cd ..
```

**4. Build the program and the setup.**

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File hashido\tools\build-installer.ps1
```

The result is `hashido\publish\maxie-Setup-<version>.exe`. The program without a setup is in `hashido\publish\APFS for Windows`.

**5. Build the portable version** (optional, after step 4).

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File hashido\tools\build-portable.ps1
```

The result is the folder `hashido\publish\maxie-portable`.

## Check the code without Windows

The C# code compiles on Linux and macOS, but doesn't run there:

```bash
dotnet build hashido/src/Apfs.Service -p:EnableWindowsTargeting=true
dotnet build hashido/src/Apfs.Tray -p:EnableWindowsTargeting=true
dotnet build portable -p:EnableWindowsTargeting=true
```

## Tests

> [!CAUTION]
> The scripts attach, change and erase **virtual** disks, need administrator rights, and are made for a machine you can throw away. Don't run them on a PC with a Mac drive connected.

| Test | What it does |
| --- | --- |
| `cargo test` in `hfsbridge/` | Saves on volumes in memory, with simulated power failures |
| `tests/write-hfs-disk.ps1` | Copies, changes, renames and deletes files on an HFS+ disk, ejects it, reads everything back |
| `tests/large-sectors.ps1`, `tests/make-hfs-4k-disk.sh` | Make virtual disks with 4096-byte sectors, empty or with an HFS+ volume, for the tests above |
| `tests/check-hfs-disk.sh` | Checks that disk on Linux with `fsck.hfsplus` and a second reader |
| `tests/read-only-setting.ps1` | Makes sure that a disk doesn't change by a single byte with the read-only setting |
| `tests/format-for-windows.ps1` | Formats a Mac disk as exFAT and NTFS, and makes sure that no other disk changes |
| `tests/format-for-mac.ps1` | Formats an empty disk, a Windows disk and a Mac disk as HFS+, APFS or encrypted APFS, and makes sure that wrong requests are refused and no other disk changes |
| `tests/snapshots/` | Changes files at random on an APFS disk in memory that has snapshots, also nearly full and with the power cut, and compares every file and snapshot; also on a disk whose snapshots Time Machine made (`tests/mac/timemachine.sh`) |
| `tests/raid/`, `tests/raid.ps1` | Read Apple RAID sets that a Mac made (`mac-made.tar.xz`), on Linux and through the installed app on Windows, also with drives missing |
| `tests/format/` | Formats disk images of any size without Windows |
| `tests/check/damage.py` | Damages HFS+ volumes in 15 ways, and expects the check to find each one and the repair to restore it exactly or to change nothing |
| `tests/drive-icon.ps1` | Compares the icon that Windows shows for a Mac drive with maxie's, and checks that its entry goes away |
| `tests/repair-hfs-disk.ps1` | Damages the disk with files on it, and repairs it through the installed app on Windows |
| `tests/portable.ps1` | Runs the portable version, cuts it off, and looks for leftovers. Needs a PC without maxie and WinFsp |
| `tests/mac/` | Disks made on a Mac, written to on Windows, checked with Apple's tools |

The Mac test has a workflow of its own, [Mac test](../.github/workflows/mac-test.yml). It runs by hand, or when a pull request gets the label `mac-test`, and uses the setup of the newest successful build of the same branch.
