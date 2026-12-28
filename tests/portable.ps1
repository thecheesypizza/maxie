# The portable version on a PC without maxie and without WinFsp: starts it, uses a Mac disk, quits, and looks for anything left behind.
# Needs administrator rights (then Windows does not ask for permission).
param([Parameter(Mandatory)][string]$Folder, [Parameter(Mandatory)][string]$Disk, [Parameter(Mandatory)][string]$Expected)
$ErrorActionPreference = 'Stop'
$exe = Join-Path (Resolve-Path $Folder).Path 'maxie.exe'
$target = "$env:ProgramFiles\maxie portable"

function Get-Left {
    Get-Service APFSforWindows, HFSBridge, 'WinFsp*' -ErrorAction SilentlyContinue | ForEach-Object { "service $($_.Name)" }
    # maxie can be deleting the folder right now: a file that can't be listed is no error, the folder still counts
    if (Test-Path $target) { "folder: $((Get-ChildItem $target -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 10).FullName -join ', ')" }
    if (Test-Path "${env:ProgramFiles(x86)}\WinFsp\bin\winfsp-x64.dll") { 'WinFsp' }
    Get-Process maxie, apfs-tray, apfs-service, hfsbridge -ErrorAction SilentlyContinue | ForEach-Object { "process $($_.Name)" }
    Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\DriveIcons' -ErrorAction SilentlyContinue |
        Where-Object { $null -ne $_.GetValue('maxie') } | ForEach-Object { "icon of $($_.PSChildName)" }
}
function Wait-Until([string]$What, [int]$Seconds, [scriptblock]$Test) {
    $until = (Get-Date).AddSeconds($Seconds)
    while (-not (& $Test)) {
        if ((Get-Date) -gt $until) { throw "Waited too long for: $What" }
        Start-Sleep 1
    }
}
function Start-Portable {
    $p = Start-Process $exe -PassThru
    Wait-Until 'the window' 180 {
        if ($p.HasExited) { throw "maxie.exe ended with code $($p.ExitCode)" }
        Get-Process apfs-tray -ErrorAction SilentlyContinue
    }
    foreach ($s in 'APFSforWindows', 'HFSBridge') {
        Wait-Until $s 30 { (Get-Service $s).Status -eq 'Running' }
        if ((Get-Service $s).StartType -ne 'Manual') { throw "$s would start with Windows" }
    }
    Start-Sleep 5
    if ($p.HasExited -or -not (Get-Process apfs-tray -ErrorAction SilentlyContinue)) { throw 'maxie closed by itself' }
    return $p
}
function Wait-Clean { Wait-Until 'everything to be removed' 180 { -not (Get-Left) } }
# Any program that has opened a Mac drive can have the DLL of the driver loaded. Removing the driver must not close such programs.
function Start-Witness {
    $dll = "${env:ProgramFiles(x86)}\WinFsp\bin\winfsp-x64.dll"
    $code = @"
Add-Type -Namespace W -Name K -MemberDefinition '[DllImport("kernel32", CharSet=CharSet.Unicode)] public static extern IntPtr LoadLibrary(string f);'
if ([W.K]::LoadLibrary('$dll') -eq [IntPtr]::Zero) { exit 7 }
Start-Sleep 900
"@
    $w = Start-Process powershell -ArgumentList '-NoProfile', '-EncodedCommand', ([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))) -PassThru
    Wait-Until 'the witness to load the DLL' 30 { if ($w.HasExited) { throw "The witness ended with code $($w.ExitCode)" }; (Get-Process -Id $w.Id).Modules.ModuleName -contains 'winfsp-x64.dll' }
    return $w
}

try {
    if ($left = Get-Left) { throw "Not a clean PC: $left" }

    '--- Open, write, quit'
    $p = Start-Portable
    & "$PSScriptRoot\write-hfs-disk.ps1" -Disk $Disk -Expected $Expected -Program $target
    # A second start only shows the window again
    $second = Start-Process $exe -PassThru
    if (-not $second.WaitForExit(20000)) { throw 'A second start does not end' }
    if ($p.HasExited) { throw 'A second start closed the first' }
    $witness = Start-Witness
    Stop-Process -Name apfs-tray -Force
    Wait-Clean
    Start-Sleep 3
    if ($witness.HasExited) { throw 'Removing the driver closed another program' }
    'Another program that had the DLL of the driver loaded is still open'
    # It stays open: the next start must work although the old DLL is still in use

    '--- The starter is cut off: the rest is still removed'
    $p = Start-Portable
    Stop-Process -Id $p.Id -Force
    Wait-Clean

    '--- Everything is cut off, as in a power failure: the next start works and cleans up'
    Start-Portable | Out-Null
    Stop-Process -Name maxie, apfs-tray, apfs-service, hfsbridge -Force
    Start-Sleep 3
    if (-not (Get-Left)) { throw 'Nothing was left, so this tests nothing' }
    Start-Portable | Out-Null
    Stop-Process -Name apfs-tray -Force
    Wait-Clean
    'The portable version works and leaves nothing behind.'
} catch {
    "Left now: $((Get-Left) -join '; ')"
    Get-Process maxie, apfs-tray -ErrorAction SilentlyContinue | Format-Table Name, Id, MainWindowTitle
    throw
} finally {
    if ($witness) { Stop-Process -Id $witness.Id -Force -ErrorAction SilentlyContinue }
}
