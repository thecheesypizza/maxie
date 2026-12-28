# Erases a virtual disk (empty, used by Windows, or a Mac disk) with maxie's "Format a disk for Mac". maxie must be installed. Needs
# administrator rights. The disk image is changed. Afterwards maxie must open the new volume, and write to it (APFS: when asked to).
# -Password is for -Format apfs-encrypted.
param([Parameter(Mandatory)][string]$Disk, [Parameter(Mandatory)][string]$Name, [string]$Format = 'hfsplus', [string]$Password)
$ErrorActionPreference = 'Stop'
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
function Get-Others { Get-Disk | Where-Object Number -ne $number | ForEach-Object { "$($_.Number) $($_.PartitionStyle) $($_.NumberOfPartitions)" } }

try {
    $number = (Mount-DiskImage -ImagePath $Disk -PassThru | Get-DiskImage).Number
    $others = Get-Others
    Start-Sleep 8 # maxie finds a Mac disk and opens it
    $list = (Send-Request @{ op = 'format-disks' }).disks
    $list | ForEach-Object { "Offered: $($_.id), $($_.description), $($_.volumes -join ', ')" }
    $chosen = @($list | Where-Object { $_.id -match "[^\d]$number$" })
    if ($chosen.Count -ne 1) { throw "The disk $number is offered $($chosen.Count) times" }
    $chosen = $chosen[0]
    $system = (Get-Disk | Where-Object { $_.IsBoot -or $_.IsSystem }).Number
    if ($list | Where-Object { $_.id -match "[^\d]($($system -join '|'))$" }) { throw 'The disk of Windows is offered' }

    # What must not work
    $good = @{ op = 'format-mac'; disk = $chosen.id; instance = $chosen.instance; format = $Format; name = $Name }
    $secrets = @(@{ password = 'x' })
    if ($Password) {
        $good.password = $Password; $good.hint = 'a hint'
        $secrets = @{ password = '' }, @{ hint = "It is $Password" }, @{ hint = 'x' * 256 }, @{ format = 'apfs' }
    }
    foreach ($bad in $secrets + @{ disk = "PhysicalDrive$(@($system)[0])" }, @{ instance = 'another device' }, @{ instance = '' }, @{ format = 'exFAT' }, @{ name = ' ' }) {
        $request = $good.Clone(); foreach ($k in $bad.Keys) { $request[$k] = $bad[$k] }
        $r = Send-Request $request
        "Refused as it should be ($($bad.Keys) = '$($bad.Values)'): $($r.message)"
        if ($r.ok) { throw 'This must be refused' }
    }

    $begun = Get-Date
    while ($true) {
        $r = Send-Request $good.Clone()
        if ($r.ok) { break }
        # Windows itself can hold files open for a while after a drive appears
        if (-not ($r.busy -or $r.message -match 'still (open|being opened)') -or ((Get-Date) - $begun).TotalSeconds -gt 90) { throw "Format failed: $($r.message)" }
        Start-Sleep 2
    }
    "$($r.message) ($([int]((Get-Date) - $begun).TotalSeconds) s)"

    foreach ($i in 1..60) {
        $d = (Send-Request @{ op = 'status' }).disks | Where-Object { $_.device -match "PhysicalDrive$number$" }
        if ($Password -and -not $opened -and $d.volumes.Count -eq 1 -and $d.volumes[0].state -eq 'parola-gerekli') {
            $unlock = @{ op = 'unlock'; disk = $d.id; container = $d.volumes[0].container; volume = $d.volumes[0].index }
            if ($d.volumes[0].hint -ne 'a hint') { throw "The hint is '$($d.volumes[0].hint)'" }
            $wrong = Send-Request ($unlock + @{ password = "$Password " })
            "With a wrong password: $($wrong.message)"
            if ($wrong.ok) { throw 'A wrong password opened the volume' }
            $opened = Send-Request ($unlock + @{ password = $Password })
            "Unlock: $($opened.message)"
            if (-not $opened.ok) { throw 'The password does not open the new volume' }
        }
        if ($d.volumes.Count -eq 1 -and $d.volumes[0].mountPoint) {
            if ($d.volumes[0].writable) { break }
            if ($Format -like 'apfs*' -and -not $allowed) {
                $allowed = Send-Request @{ op = 'set-writable'; disk = $d.id; container = $d.volumes[0].container; enable = $true }
                "Allow writing: $($allowed.message)"
                if (-not $allowed.ok) { throw 'Writing was refused' }
            }
        }
        Start-Sleep 1
    }
    if ($Password -and -not $opened) { throw 'The new volume did not ask for its password' }
    $v = $d.volumes[0]
    if (-not $v.mountPoint) { throw 'maxie does not open the new volume' }
    "The new volume `"$($v.name)`" is $($v.mountPoint), writable: $($v.writable)"
    if (-not $v.writable) { throw 'The new volume is read-only' }
    if ($v.name -ne $Name) { throw 'The name is different' }
    $root = $v.mountPoint.TrimEnd('\') + '\'
    if ($left = Get-ChildItem $root -Force | Where-Object Name -notlike '.*') { throw "The volume is not empty: $($left.Name)" }
    if (Compare-Object @($others) @(Get-Others)) { throw 'Another disk was changed' }

    foreach ($i in 1..30) {
        $r = Send-Request @{ op = 'eject'; disk = $d.id }
        if ($r.ok) { break }
        Start-Sleep 2
    }
    if (-not $r.ok) { throw "Eject failed: $($r.message)" }
    'Formatted, opened and ejected; no other disk changed'
}
catch {
    Send-Request @{ op = 'status' } | ConvertTo-Json -Depth 6
    Get-Disk | Format-Table Number, FriendlyName, BusType, PartitionStyle, Size
    & "$env:ProgramFiles\maxie\hfsbridge\hfsbridge.exe" ask HFSBridge status
    '--- APFS service'; Get-Content "$env:ProgramData\maxie\log.txt" -Tail 40
    throw
}
finally { Dismount-DiskImage -ImagePath $Disk -ErrorAction SilentlyContinue | Out-Null }
