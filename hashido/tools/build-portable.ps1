# Puts together publish\maxie-portable: maxie.exe, the program in app\ and the WinFsp package. Run build-installer.ps1 first: it builds
# the program and checks the signature of the WinFsp package.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$out = Join-Path $root 'publish\maxie-portable'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $out | Out-Null
& dotnet build (Join-Path (Split-Path -Parent $root) 'portable') -c Release -o $out
if ($LASTEXITCODE -ne 0) { throw 'maxie.exe could not be built' }
Copy-Item (Join-Path $root 'publish\APFS for Windows') (Join-Path $out 'app') -Recurse
Copy-Item (Join-Path $root 'installer\redist\winfsp-2.2.26323.msi') $out
@'
maxie, portable version

1. Unzip the whole folder. Do not start maxie from inside the zip.
2. Start maxie.exe and allow it to make changes. Windows asks this every time.
3. To quit: right-click the maxie icon beside the clock and choose Exit. Closing the window alone does not quit maxie.

While it is open, maxie adds two services, a folder in Program Files and, if this PC does not have it, the WinFsp driver.
It removes all of them when you quit. What stays: a log and settings in C:\ProgramData\maxie and in your user account, and
passwords only if you asked maxie to remember them.
If a drive was unplugged during a save, what is needed to complete the save stays, too: connect the drive and start maxie again.

If maxie is installed on this PC, use that instead: the two cannot run at the same time.
'@ | Set-Content (Join-Path $out 'Read me.txt') -Encoding UTF8
