# Uses a Mac-made virtual disk through maxie as a person would: unlock, allow writing, work on files, eject, attach again, compare.
# Talks to maxie's service in the same way as its window does. maxie must be installed. Needs administrator rights.
# With -ReadOnly the disk has files that maxie can read but not keep up when writing: all must be there, and writing must be off.
# The same changes are made to the folder -Expected, which check.sh compares on the Mac. For a new, empty disk the folder need not exist.
param([Parameter(Mandatory)][string]$Disk, [Parameter(Mandatory)][string]$Expected, [string]$Password, [switch]$ReadOnly)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$Disk = (Resolve-Path $Disk).Path
$Expected = (New-Item -ItemType Directory -Force $Expected).FullName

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
function Get-Volume2 {
    foreach ($d in (Send-Request @{ op = 'status' }).disks) {
        foreach ($v in $d.volumes) { return [pscustomobject]@{ Disk = $d.id; V = $v } }
    }
}
function Wait-For([string]$What, [scriptblock]$Test, [int]$Seconds = 90) {
    $until = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $until) {
        $found = Get-Volume2
        if (& $Test $found) { return $found }
        Start-Sleep 1
    }
    throw "Waited $Seconds seconds for: $What. Last state: $($found | ConvertTo-Json -Depth 5 -Compress)"
}
function Open-Disk {
    Mount-DiskImage -ImagePath $Disk -NoDriveLetter | Out-Null
    $x = Wait-For 'the volume to appear' { param($f) $f -and ($f.V.mountPoint -or $f.V.state -eq 'parola-gerekli') }
    if ($x.V.state -eq 'parola-gerekli') {
        $wrong = Send-Request @{ op = 'unlock'; disk = $x.Disk; container = $x.V.container; volume = $x.V.index; password = 'not the password' }
        if ($wrong.ok) { throw 'A wrong password opened the volume' }
        $r = Send-Request @{ op = 'unlock'; disk = $x.Disk; container = $x.V.container; volume = $x.V.index; password = $Password }
        "Unlock: $($r.message)" | Out-Host
        if (-not $r.ok) { throw 'Unlock failed' }
        $x = Wait-For 'the unlocked volume' { param($f) $f -and $f.V.mountPoint }
    }
    return $x
}
function Enable-Writing($x) {
    if ($x.V.format -eq 'hfs+') { return Wait-For 'writing on HFS+' { param($f) $f -and $f.V.writable -and $f.V.mountPoint } 30 }
    $r = Send-Request @{ op = 'set-writable'; disk = $x.Disk; container = $x.V.container; enable = $true }
    "Allow writing: $($r.message)" | Out-Host
    if (-not $r.ok) { throw 'Writing was refused' }
    return Wait-For 'the writable volume' { param($f) $f -and $f.V.writable -and $f.V.mountPoint }
}
function Close-Disk($x) {
    $begun = Get-Date
    while ($true) {
        $r = Send-Request @{ op = 'eject'; disk = $x.Disk; force = $false }
        $seconds = [int]((Get-Date) - $begun).TotalSeconds
        if ($r.ok) { "Ejected after $seconds seconds: $($r.message)" | Out-Host; break }
        # Windows itself can hold files open for a while after copying, for example to scan them for viruses
        if (-not ($r.busy -or $r.message -match 'still open') -or $seconds -gt 90) { throw "Eject failed after $seconds seconds: $($r.message)" }
        Start-Sleep 2
    }
    Dismount-DiskImage -ImagePath $Disk -ErrorAction SilentlyContinue | Out-Null
    Wait-For 'the disk to go away' { param($f) -not $f } 30 | Out-Null
}
function Compare-Files([string]$Root) {
    $count = 0; $wrong = @()
    foreach ($f in Get-ChildItem -LiteralPath $Expected -Recurse -File) {
        $name = $f.FullName.Substring($Expected.Length + 1); $there = Join-Path $Root $name; $count++
        if (-not (Test-Path -LiteralPath $there)) { $wrong += "missing: $name" }
        elseif ((Get-FileHash -LiteralPath $f.FullName).Hash -ne (Get-FileHash -LiteralPath $there).Hash) { $wrong += "different content: $name" }
    }
    "$count files compared, $($wrong.Count) problems" | Out-Host
    if ($wrong) { $wrong | Select-Object -First 30 | Out-Host; throw 'The files on the drive are not as expected' }
}
# maxie's own check for damage; a disk that can be written is closed meanwhile and opened again
function Test-Structure($x) {
    if ($x.V.format -ne 'hfs+') { return $x }
    $r = Send-Request @{ op = 'check-disk'; disk = $x.Disk }
    "Check: $($r.message)" | Out-Host
    if (-not $r.ok -or $r.message -notmatch '^No problems found') { throw 'The check did not pass' }
    return Wait-For 'the volume after the check' { param($f) $f -and $f.V.mountPoint -and $f.V.writable -eq $x.V.writable }
}
# A file or folder that another program still has open disappears only when that program closes it, as on exFAT and network drives.
# Until then the folder around it is "not empty". Windows itself opens things for moments. What stays longer is an error.
function Remove-Folder([string]$Path) {
    $until = (Get-Date).AddSeconds(20)
    while (Test-Path -LiteralPath $Path) {
        try { Remove-Item -LiteralPath $Path -Recurse }
        catch {
            $left = @(Get-ChildItem -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object FullName)
            "Not removed yet: $($_.Exception.Message) Left: $($left -join ', ')" | Out-Host
            if ((Get-Date) -gt $until) { throw }
            Start-Sleep 1
        }
    }
}
# The same on purpose: delete a file while it is open, then close it
function Test-DeleteWhileOpen([string]$Root) {
    $folder = (New-Item -ItemType Directory (Join-Path $Root 'Deleted while open')).FullName
    [IO.File]::WriteAllText("$folder\open.txt", 'open')
    $open = [IO.File]::Open("$folder\open.txt", 'Open', 'Read', 'ReadWrite, Delete')
    try {
        Remove-Item -LiteralPath "$folder\open.txt"
        try { [IO.Directory]::Delete($folder); 'Deleted while open: the folder went at once' | Out-Host }
        catch { "Deleted while open: $($_.Exception.InnerException.Message)" | Out-Host }
    } finally { $open.Dispose() }
    Remove-Folder $folder
}
# One set of changes, made to the drive and to the folder
function Update-Files([string]$Root, [byte[]]$Big) {
    $mac = Join-Path $Root 'From Mac'; $win = Join-Path $Root 'From Windows'
    New-Item -ItemType Directory "$win\Small", "$win\Straße – 東京" | Out-Null
    [IO.File]::WriteAllText("$win\hello.txt", "Hello from Windows`n")
    [IO.File]::WriteAllText("$win\Straße – 東京\übung.txt", 'names')
    [IO.File]::WriteAllBytes("$win\big.bin", $Big)
    [IO.File]::WriteAllBytes("$win\empty.bin", [byte[]]::new(0))
    foreach ($i in 1..300) { [IO.File]::WriteAllText("$win\Small\small $i.txt", "small $i") }

    if (-not (Test-Path $mac)) { return } # a new disk
    [IO.File]::AppendAllText("$mac\report.txt", "and on Windows`n")
    $s = [IO.File]::Open("$mac\edit.bin", 'Open', 'ReadWrite')
    foreach ($at in 0, 4095, 1000000, 8999000) { $s.Position = $at; $s.Write($Big, $at, 9000) }
    $s.Close()
    $s = [IO.File]::Open("$mac\shorten.bin", 'Open', 'ReadWrite'); $s.SetLength(1234567); $s.Close()
    Remove-Item "$mac\old.bin"
    Remove-Folder "$mac\Old folder"
    foreach ($i in 1..100) { Remove-Item "$mac\Many\note $i.txt" }
    foreach ($i in 101..150) { Rename-Item "$mac\Many\note $i.txt" "renamed $i.txt" }
    foreach ($i in 151..170) { Move-Item "$mac\Many\note $i.txt" $win }
    # As many programs save: write a new file, then put it in place of the old one
    [IO.File]::WriteAllText("$mac\Many\new.tmp", 'saved again'); [IO.File]::Move("$mac\Many\new.tmp", "$mac\Many\note 200.txt", $true)
    Rename-Item "$mac\Many" 'Many renamed'
}

try {
    $x = Open-Disk
    "$($x.Disk) '$($x.V.name)' as $($x.V.mountPoint), format $($x.V.format ?? 'apfs')" | Out-Host
    $root = $x.V.mountPoint.TrimEnd('\') + '\'
    Compare-Files $root
    $x = Test-Structure $x
    if ($ReadOnly) {
        if ($x.V.writable -or -not $x.V.writeBlockReason) { throw 'The disk must be read-only, with a reason' }
        "Read-only: $($x.V.writeBlockReason)" | Out-Host
        Close-Disk $x
        return
    }

    $x = Enable-Writing $x
    $root = $x.V.mountPoint.TrimEnd('\') + '\'
    $big = [byte[]]::new(40MB); [Random]::new(1).NextBytes($big)
    Test-DeleteWhileOpen $root
    Update-Files $root $big
    Update-Files $Expected $big
    Compare-Files $root
    Close-Disk $x

    "--- Attached again" | Out-Host
    $x = Open-Disk
    Compare-Files ($x.V.mountPoint.TrimEnd('\') + '\')
    $x = Test-Structure $x
    Close-Disk $x
}
catch {
    Send-Request @{ op = 'status' } | ConvertTo-Json -Depth 6 | Out-Host
    & "$env:ProgramFiles\maxie\hfsbridge\hfsbridge.exe" ask HFSBridge status | Out-Host
    Get-ChildItem "$env:ProgramFiles\maxie\hfsbridge\data" -Recurse -Filter *.log -ErrorAction SilentlyContinue | ForEach-Object { "--- $($_.Name)"; Get-Content $_.FullName -Tail 30 } | Out-Host
    '--- APFS service', (Get-Content "$env:ProgramData\maxie\log.txt" -Tail 40) | Out-Host
    Dismount-DiskImage -ImagePath $Disk -ErrorAction SilentlyContinue | Out-Null
    throw
}
