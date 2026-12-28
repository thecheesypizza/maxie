# Divides a virtual disk with maxie's "Format a disk for Mac", writes to every partition, attaches the disk again and compares.
# maxie must be installed. Needs administrator rights. The disk image is changed. -Expected gets one folder per partition (1, 2, ...).
param([Parameter(Mandatory)][string]$Disk, [Parameter(Mandatory)][string]$Expected, [string]$Format = 'hfsplus')
$ErrorActionPreference = 'Stop'
$Disk = (Resolve-Path $Disk).Path
$Expected = (New-Item -ItemType Directory -Force $Expected).FullName

function Send-Request([hashtable]$Request) {
    $Request.lang = 'en'
    # The service must see who asks: only an administrator may erase a disk
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'APFSforWindows', 'InOut', 'None', 'Identification')
    try {
        $pipe.Connect(10000)
        $bytes = [Text.Encoding]::UTF8.GetBytes(($Request | ConvertTo-Json -Compress -Depth 5) + "`n")
        $pipe.Write($bytes, 0, $bytes.Length); $pipe.Flush()
        return [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8).ReadLine() | ConvertFrom-Json
    } finally { $pipe.Dispose() }
}
function Get-MacDisk { (Send-Request @{ op = 'status' }).disks | Where-Object { $_.device -match "PhysicalDrive$number$" } }
# All partitions, open for writing, in the order of their names
function Wait-Volumes([bool]$Writable) {
    $asked = @()
    foreach ($i in 1..90) {
        $d = Get-MacDisk
        $open = @($d.volumes | Where-Object mountPoint)
        if ($open.Count -eq $names.Count -and (-not $Writable -or -not ($open | Where-Object { -not $_.writable }))) { return $open | Sort-Object name }
        if ($Writable -and $Format -eq 'apfs' -and $open.Count -eq $names.Count) {
            foreach ($v in $open | Where-Object { -not $_.writable -and $_.container -notin $asked }) {
                $asked += $v.container
                $r = Send-Request @{ op = 'set-writable'; disk = $d.id; container = $v.container; enable = $true }
                if (-not $r.ok) { throw "Writing was refused: $($r.message)" }
            }
        }
        Start-Sleep 1
    }
    throw "Not all partitions are open: $($d | ConvertTo-Json -Depth 5 -Compress)"
}
function Close-MacDisk {
    foreach ($i in 1..40) {
        $r = Send-Request @{ op = 'eject'; disk = (Get-MacDisk).id }
        if ($r.ok) { return }
        Start-Sleep 2
    }
    throw "Eject failed: $($r.message)"
}

$names = 'Part 1', 'Part 2 ü', 'Part 3'
try {
    $number = (Mount-DiskImage -ImagePath $Disk -PassThru | Get-DiskImage).Number
    $size = (Get-Disk $number).Size
    Start-Sleep 8 # maxie finds a Mac disk and opens it
    $chosen = @((Send-Request @{ op = 'format-disks' }).disks | Where-Object { $_.id -match "[^\d]$number$" })
    if ($chosen.Count -ne 1) { throw "The disk $number is offered $($chosen.Count) times" }
    $request = @{ op = 'format-mac'; disk = $chosen[0].id; instance = $chosen[0].instance; format = $Format }
    $third = [long]($size / 3)

    $before = Get-Disk $number | Select-Object PartitionStyle, NumberOfPartitions | Out-String
    foreach ($bad in @(
            @(@{ name = 'A'; length = $size }, @{ name = 'B'; length = 0 }),
            @(@{ name = 'A'; length = 1MB }, @{ name = 'B'; length = 0 }),
            @(@{ name = 'A'; length = 0 }, @{ name = 'B'; length = 0 }),
            @(@{ name = 'A'; length = -1 }, @{ name = 'B'; length = 0 }),
            @(@{ name = 'A'; length = $third }, @{ name = ' '; length = 0 }),
            @(1..5 | ForEach-Object { @{ name = "P$_"; length = if ($_ -lt 5) { 40MB } else { 0 } } }))) {
        $r = Send-Request ($request + @{ partitions = $bad })
        "Refused as it should be: $($r.message)"
        if ($r.ok -or $r.message -notmatch 'Nothing was erased') { throw 'This must be refused before anything is erased' }
    }
    if ((Get-Disk $number | Select-Object PartitionStyle, NumberOfPartitions | Out-String) -ne $before) { throw 'A refused request changed the disk' }

    $parts = @(@{ name = $names[0]; length = $third }, @{ name = $names[1]; length = $third }, @{ name = $names[2]; length = 0 })
    foreach ($i in 1..40) {
        $r = Send-Request ($request + @{ partitions = $parts })
        if ($r.ok) { break }
        if (-not ($r.busy -or $r.message -match 'still (open|being opened)')) { break }
        Start-Sleep 2
    }
    if (-not $r.ok) { throw "Format failed: $($r.message)" }
    $r.message

    $volumes = @(Wait-Volumes $true)
    if (Compare-Object @($volumes.name) $names) { throw "The names are different: $($volumes.name -join ', ')" }
    foreach ($i in 1..3) {
        $root = $volumes[$i - 1].mountPoint.TrimEnd('\') + '\'
        "$($volumes[$i - 1].name) is $root"
        if ($left = Get-ChildItem $root -Force | Where-Object Name -notlike '.*') { throw "The partition is not empty: $($left.Name)" }
        # Different content on each, so that a mixed-up partition shows
        $bytes = [byte[]]::new(12MB + $i); [Random]::new($i).NextBytes($bytes)
        foreach ($to in $root, (New-Item -ItemType Directory "$Expected\$i").FullName) {
            [IO.File]::WriteAllBytes((Join-Path $to "only on $i.bin"), $bytes)
            New-Item -ItemType Directory (Join-Path $to 'Folder') | Out-Null
            foreach ($n in 1..50) { [IO.File]::WriteAllText((Join-Path $to "Folder\$n.txt"), "partition $i, file $n") }
        }
    }
    Close-MacDisk
    Dismount-DiskImage -ImagePath $Disk | Out-Null
    Start-Sleep 3
    $number = (Mount-DiskImage -ImagePath $Disk -PassThru | Get-DiskImage).Number
    $volumes = @(Wait-Volumes $false)
    foreach ($i in 1..3) {
        $root = $volumes[$i - 1].mountPoint.TrimEnd('\') + '\'
        $files = @(Get-ChildItem "$Expected\$i" -Recurse -File)
        foreach ($f in $files) {
            $there = Join-Path $root $f.FullName.Substring("$Expected\$i\".Length)
            if ((Get-FileHash -LiteralPath $f.FullName).Hash -ne (Get-FileHash -LiteralPath $there).Hash) { throw "Different content: $there" }
        }
        $found = @(Get-ChildItem $root -Recurse -File | Where-Object FullName -notmatch '\\\.').Count
        if ($found -ne $files.Count) { throw "$found files on partition $i instead of $($files.Count)" }
    }
    Close-MacDisk
    "Three partitions as ${Format}: written, attached again, all files right"
}
catch {
    Send-Request @{ op = 'status' } | ConvertTo-Json -Depth 6
    & "$env:ProgramFiles\maxie\hfsbridge\hfsbridge.exe" ask HFSBridge status
    '--- APFS service'; Get-Content "$env:ProgramData\maxie\log.txt" -Tail 40
    throw
}
finally { Dismount-DiskImage -ImagePath $Disk -ErrorAction SilentlyContinue | Out-Null }
