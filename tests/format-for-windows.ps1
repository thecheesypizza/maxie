# Erases a virtual Mac disk with maxie's "Format for Windows" and uses the result as a normal Windows drive.
# maxie must be installed. Needs administrator rights. The disk image is changed.
param([Parameter(Mandatory)][string]$Disk, [Parameter(Mandatory)][ValidateSet('exFAT', 'NTFS')][string]$Format)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$Disk = (Resolve-Path $Disk).Path

function Send-Request([hashtable]$Request) {
    $Request.lang = 'en'
    # The service must see who asks: only an administrator may erase a disk
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'APFSforWindows', 'InOut', 'None', 'Identification')
    try {
        $pipe.Connect(10000)
        $bytes = [Text.Encoding]::UTF8.GetBytes(($Request | ConvertTo-Json -Compress) + "`n")
        $pipe.Write($bytes, 0, $bytes.Length); $pipe.Flush()
        return [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8).ReadLine() | ConvertFrom-Json
    } finally { $pipe.Dispose() }
}
function Wait-Disk([int]$Number) {
    foreach ($i in 1..90) {
        $found = (Send-Request @{ op = 'status' }).disks | Where-Object { $_.device -match "PhysicalDrive$Number$" -and $_.volumes.Count -gt 0 }
        if ($found) { return $found }
        Start-Sleep 1
    }
    throw 'maxie does not show the disk'
}

try {
    $number = (Mount-DiskImage -ImagePath $Disk -NoDriveLetter -PassThru | Get-DiskImage).Number
    $others = Get-Disk | Where-Object Number -ne $number | ForEach-Object { "$($_.Number) $($_.PartitionStyle) $($_.NumberOfPartitions)" }
    $shown = Wait-Disk $number
    "maxie shows $($shown.id): $($shown.volumes.name -join ', ')"
    # Until the volume is ready
    foreach ($i in 1..60) { if ((Wait-Disk $number).volumes[0].mountPoint) { break }; Start-Sleep 1 }

    # What must not work
    foreach ($bad in @{ disk = $shown.id; format = 'FAT32' }, @{ disk = 'PhysicalDrive0'; format = $Format }, @{ disk = 'HFSBridge:0'; format = $Format }) {
        $r = Send-Request (@{ op = 'erase' } + $bad)
        "Refused as it should be ($($bad.disk), $($bad.format)): $($r.message)"
        if ($r.ok) { throw 'This must be refused' }
    }

    $begun = Get-Date
    while ($true) {
        $r = Send-Request @{ op = 'erase'; disk = $shown.id; format = $Format }
        if ($r.ok) { break }
        # Windows itself can hold files open for a while after a drive appears
        if (-not ($r.busy -or $r.message -match 'still (open|being opened)') -or ((Get-Date) - $begun).TotalSeconds -gt 90) { throw "Erase failed: $($r.message)" }
        Start-Sleep 2
    }
    "$($r.message) ($([int]((Get-Date) - $begun).TotalSeconds) s)"

    $d = Get-Disk -Number $number
    if ($d.PartitionStyle -ne 'GPT') { throw "Partition style $($d.PartitionStyle)" }
    $p = @(Get-Partition -DiskNumber $number | Where-Object Type -ne 'Reserved')
    $p | Format-Table PartitionNumber, DriveLetter, Type, Size
    if ($p.Count -ne 1 -or -not $p[0].DriveLetter) { throw 'Expected one partition with a drive letter' }
    if ($p[0].Size -lt $d.Size - 40MB) { throw 'The partition does not fill the disk' }
    $v = Get-Volume -Partition $p[0]
    if ($v.FileSystem -ne $Format) { throw "File system $($v.FileSystem)" }
    $root = "$($p[0].DriveLetter):\"
    if (Get-ChildItem $root) { throw 'The drive is not empty' }

    $bytes = [byte[]]::new(20MB); [Random]::new(1).NextBytes($bytes)
    [IO.File]::WriteAllBytes("$($root)big.bin", $bytes)
    Dismount-DiskImage -ImagePath $Disk | Out-Null
    $number = (Mount-DiskImage -ImagePath $Disk -PassThru | Get-DiskImage).Number
    Start-Sleep 5
    $letter = (Get-Partition -DiskNumber $number | Where-Object DriveLetter | Select-Object -First 1).DriveLetter
    $back = [IO.File]::ReadAllBytes("$($letter):\big.bin")
    if (-not [Linq.Enumerable]::SequenceEqual[byte]($bytes, $back)) { throw 'The file is different after attaching the disk again' }
    # Only looks, without /f. Repair-Volume cannot scan exFAT.
    $check = chkdsk "$($letter):" | Out-String
    if ($LASTEXITCODE -ne 0) { throw "chkdsk ended with $LASTEXITCODE on the new drive: $check" }
    Start-Sleep 10
    if ((Send-Request @{ op = 'status' }).disks | Where-Object device -match "PhysicalDrive$number$") { throw 'maxie still shows the disk as a Mac disk' }
    $now = Get-Disk | Where-Object Number -ne $number | ForEach-Object { "$($_.Number) $($_.PartitionStyle) $($_.NumberOfPartitions)" }
    if (Compare-Object @($others) @($now)) { throw 'Another disk was changed' }
    "Formatted as $Format, file kept, no errors, no other disk changed"
}
catch {
    Send-Request @{ op = 'status' } | ConvertTo-Json -Depth 6
    & "$env:ProgramFiles\maxie\hfsbridge\hfsbridge.exe" ask HFSBridge status
    '--- APFS service'; Get-Content "$env:ProgramData\maxie\log.txt" -Tail 40
    throw
}
finally { Dismount-DiskImage -ImagePath $Disk -ErrorAction SilentlyContinue | Out-Null }
