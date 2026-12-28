# The setting "Open all Mac drives read-only" on a virtual Mac disk that can be written. maxie must be installed. Needs administrator rights.
# Refused while a file is open, then in force at once, after a restart of both services and for a newly attached disk, which must not
# change by a single byte. Afterwards turned off again. Also shows the disk details once.
param([Parameter(Mandatory)][string]$Disk)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$Disk = (Resolve-Path $Disk).Path

function Send-Request([hashtable]$Request) {
    $Request.lang = 'en'
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'APFSforWindows', 'InOut')
    try {
        $pipe.Connect(10000)
        $bytes = [Text.Encoding]::UTF8.GetBytes(($Request | ConvertTo-Json -Compress) + "`n")
        $pipe.Write($bytes, 0, $bytes.Length); $pipe.Flush()
        return [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8).ReadLine() | ConvertFrom-Json
    } finally { $pipe.Dispose() }
}
function Wait-For([string]$What, [scriptblock]$Test) {
    $until = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $until) {
        $status = Send-Request @{ op = 'status' }
        $d = $status.disks | Select-Object -First 1
        $found = if ($d) { [pscustomobject]@{ Disk = $d.id; V = $d.volumes[0] } }
        if (& $Test $found) { return $found }
        Start-Sleep 1
    }
    throw "Waited too long for: $What. Last state: $($status | ConvertTo-Json -Depth 6 -Compress)"
}
function Open-Disk {
    Mount-DiskImage -ImagePath $Disk -NoDriveLetter | Out-Null
    return Wait-For 'the volume' { param($f) $f -and $f.V.mountPoint }
}
function Close-Disk($x) {
    foreach ($try in 1..30) {
        $r = Send-Request @{ op = 'eject'; disk = $x.Disk; force = $false }
        if ($r.ok) { break }
        Start-Sleep 2
    }
    if (-not $r.ok) { throw "Eject failed: $($r.message)" }
    Dismount-DiskImage -ImagePath $Disk -ErrorAction SilentlyContinue | Out-Null
    Wait-For 'the disk to go away' { param($f) -not $f } | Out-Null
}
function Set-ReadOnly([bool]$On) {
    foreach ($try in 1..15) {
        $r = Send-Request @{ op = 'set-read-only'; enable = $On }
        # Windows itself can hold a new file open for a moment
        if ($r.ok) { return }
        Start-Sleep 2
    }
    throw "The setting could not be changed: $($r.message)"
}
function Test-Refused([string]$Root) {
    try { [IO.File]::WriteAllText("$($Root)must not exist.txt", 'x') } catch { return }
    throw 'A file was written although all drives are read-only'
}

try {
    $x = Open-Disk
    if ($x.V.format -ne 'hfs+') {
        $r = Send-Request @{ op = 'set-writable'; disk = $x.Disk; container = $x.V.container; enable = $true }
        if (-not $r.ok) { throw "Writing was refused: $($r.message)" }
    }
    $x = Wait-For 'the writable volume' { param($f) $f -and $f.V.writable -and $f.V.mountPoint }
    $root = $x.V.mountPoint.TrimEnd('\') + '\'

    $r = Send-Request @{ op = 'disk-details'; disk = $x.Disk }
    '--- Details'; $r.message; '---'
    if (-not $r.ok -or $r.message -notmatch ' free of ' -or $r.message -notmatch 'Model: ') { throw 'The disk details are incomplete' }

    if ($x.V.format -eq 'hfs+') {
        $s = [IO.File]::Open("$($root)check.txt", 'Create', 'ReadWrite', 'None')
        $r = Send-Request @{ op = 'check-disk'; disk = $x.Disk }
        if ($r.ok) { throw 'The disk was checked while a file was open for writing' }
        "Not checked with an open file: $($r.message)"
        $s.Close()
        foreach ($try in 1..15) {
            $r = Send-Request @{ op = 'check-disk'; disk = $x.Disk }
            if ($r.ok) { break }
            Start-Sleep 2
        }
        "--- Check"; $r.message; '---'
        if (-not $r.ok -or $r.message -notmatch '^No problems found') { throw 'The check did not pass' }
        $x = Wait-For 'the volume after the check' { param($f) $f -and $f.V.writable -and $f.V.mountPoint }
        $root = $x.V.mountPoint.TrimEnd('\') + '\'
    }

    $s = [IO.File]::Open("$($root)setting.txt", 'Create', 'ReadWrite', 'None')
    $r = Send-Request @{ op = 'set-read-only'; enable = $true }
    if ($r.ok) { throw 'The setting was accepted while a file was open for writing' }
    "Refused with an open file: $($r.message)"
    if ((Send-Request @{ op = 'status' }).readOnly) { throw 'The setting is shown as on although it was refused' }
    $s.Write([byte[]](1..100), 0, 100); $s.Close()

    Set-ReadOnly $true
    $x = Wait-For 'the read-only volume' { param($f) $f -and $f.V.mountPoint -and -not $f.V.writable }
    if (-not (Send-Request @{ op = 'status' }).readOnly) { throw 'The setting is not shown as on' }
    $root = $x.V.mountPoint.TrimEnd('\') + '\'
    if ([IO.File]::ReadAllBytes("$($root)setting.txt").Length -ne 100) { throw 'The file written last is incomplete' }
    Test-Refused $root
    $r = Send-Request @{ op = 'set-writable'; disk = $x.Disk; container = $x.V.container; enable = $true }
    if ($r.ok) { throw 'One drive could be made writable although all are read-only' }
    "Refused for one drive: $($r.message)"
    Close-Disk $x

    Restart-Service HFSBridge, APFSforWindows -Force
    $before = (Get-FileHash $Disk).Hash
    $x = Open-Disk
    Start-Sleep 5 # nothing may turn it writable a moment later
    $x = Wait-For 'the volume' { param($f) $f -and $f.V.mountPoint }
    if ($x.V.writable) { throw 'The disk was opened for writing after a restart' }
    $root = $x.V.mountPoint.TrimEnd('\') + '\'
    Get-ChildItem $root -Recurse -File | Get-FileHash | Out-Null
    Test-Refused $root
    Close-Disk $x
    if ((Get-FileHash $Disk).Hash -ne $before) { throw 'The disk has changed although all drives are read-only' }
    'Read-only after a restart, and not one byte of the disk has changed'

    Set-ReadOnly $false
    if ($x.V.format -eq 'hfs+') {
        Open-Disk | Out-Null
        $x = Wait-For 'the writable volume' { param($f) $f -and $f.V.writable -and $f.V.mountPoint }
        Close-Disk $x
        'Writable again after turning the setting off'
    }
}
catch {
    & "$env:ProgramFiles\maxie\hfsbridge\hfsbridge.exe" ask HFSBridge status
    Get-ChildItem "$env:ProgramFiles\maxie\hfsbridge\data" -Recurse -Filter *.log -ErrorAction SilentlyContinue | ForEach-Object { "--- $($_.Name)"; Get-Content $_.FullName -Tail 30 }
    '--- APFS service'; Get-Content "$env:ProgramData\maxie\log.txt" -Tail 40
    Send-Request @{ op = 'set-read-only'; enable = $false } | Out-Null
    Dismount-DiskImage -ImagePath $Disk -ErrorAction SilentlyContinue | Out-Null
    throw
}
