# Damages a virtual HFS+ disk (made by make-hfs-disk.sh, with files on it) and repairs it with maxie. maxie must be installed.
# Needs administrator rights. The files in the folder -Expected must be on the disk afterwards, and it must be writable again.
param([Parameter(Mandatory)][string]$Disk, [Parameter(Mandatory)][string]$Expected)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$Disk = (Resolve-Path $Disk).Path
$Expected = (Resolve-Path $Expected).Path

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
# Windows itself can hold a file open for a moment
function Send-Patiently([hashtable]$Request) {
    foreach ($try in 1..15) {
        $r = Send-Request $Request
        if ($r.ok) { break }
        Start-Sleep 2
    }
    return $r
}
# The volume header is 1 KB into the partition, which begins at 1 MB. Numbers in it are big-endian.
function Edit-Header([int]$At, [scriptblock]$Change) {
    $file = [IO.File]::Open($Disk, 'Open', 'ReadWrite', 'None')
    try {
        $b = [byte[]]::new(4)
        $file.Position = 1MB + 1024 + $At
        $file.ReadExactly($b, 0, 4)
        $new = [uint32](& $Change ([Buffers.Binary.BinaryPrimitives]::ReadUInt32BigEndian($b)))
        [Buffers.Binary.BinaryPrimitives]::WriteUInt32BigEndian($b, $new)
        $file.Position = 1MB + 1024 + $At
        $file.Write($b, 0, 4)
    } finally { $file.Dispose() }
}

try {
    Edit-Header 32 { param($n) $n + 40 }        # number of files
    Edit-Header 48 { param($n) $n - 7 }         # free blocks
    Edit-Header 4 { param($n) $n -bor 0x800 }   # marked as inconsistent
    Mount-DiskImage -ImagePath $Disk -NoDriveLetter | Out-Null
    $x = Wait-For 'the damaged volume' { param($f) $f -and $f.V.mountPoint }
    "The damaged volume is open, writable: $($x.V.writable)"
    if ($x.V.writable) { throw 'A damaged drive was opened for writing' }

    $r = Send-Patiently @{ op = 'check-disk'; disk = $x.Disk }
    '--- Check'; $r.message; '---'
    if (-not $r.ok -or $r.code -ne 'repairable') { throw 'The check did not offer a repair' }
    # It can have changed hands between the two services
    $x = Wait-For 'the volume after the check' { param($f) $f -and $f.V.mountPoint }

    $r = Send-Patiently @{ op = 'repair-disk'; disk = $x.Disk }
    '--- Repair'; $r.message; '---'
    if (-not $r.ok -or $r.message -notmatch 'is repaired') { throw 'The repair failed' }

    $x = Wait-For 'the writable volume' { param($f) $f -and $f.V.writable -and $f.V.mountPoint }
    $root = $x.V.mountPoint.TrimEnd('\') + '\'
    foreach ($f in Get-ChildItem $Expected -Recurse -File) {
        $name = $f.FullName.Substring($Expected.Length + 1)
        if ((Get-FileHash $f.FullName).Hash -ne (Get-FileHash (Join-Path $root $name)).Hash) { throw "Different content: $name" }
        "Same content: $name"
    }
    [IO.File]::WriteAllText("$($root)after the repair.txt", 'x')
    $r = Send-Patiently @{ op = 'check-disk'; disk = $x.Disk }
    '--- Check after writing'; $r.message; '---'
    if (-not $r.ok -or $r.message -notmatch '^No problems found') { throw 'The drive still has problems' }

    $x = Wait-For 'the volume after the check' { param($f) $f -and $f.V.mountPoint }
    $r = Send-Patiently @{ op = 'eject'; disk = $x.Disk; force = $false }
    if (-not $r.ok) { throw "Eject failed: $($r.message)" }
    Dismount-DiskImage -ImagePath $Disk -ErrorAction SilentlyContinue | Out-Null
    Wait-For 'the disk to go away' { param($f) -not $f } | Out-Null
}
catch {
    & "$env:ProgramFiles\maxie\hfsbridge\hfsbridge.exe" ask HFSBridge status
    Get-ChildItem "$env:ProgramFiles\maxie\hfsbridge\data" -Recurse -Filter *.log -ErrorAction SilentlyContinue | ForEach-Object { "--- $($_.Name)"; Get-Content $_.FullName -Tail 30 }
    '--- APFS service'; Get-Content "$env:ProgramData\maxie\log.txt" -Tail 40
    Dismount-DiskImage -ImagePath $Disk -ErrorAction SilentlyContinue | Out-Null
    throw
}
