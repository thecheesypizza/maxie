# Opens the Apple RAID sets that a Mac made (tests/raid) from virtual drives, through maxie's service, and compares the files.
# maxie must be installed. Needs administrator rights. -Folder has <set>-<number>.vhd.
param([Parameter(Mandatory)][string]$Folder)
$ErrorActionPreference = 'Stop'
$Folder = (Resolve-Path $Folder).Path
$want = Get-Content "$PSScriptRoot\raid\mac-made.sha256" | Sort-Object

function Send-Request([hashtable]$Request) {
    $Request.lang = 'en'
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'APFSforWindows', 'InOut', 'None', 'Identification')
    try {
        $pipe.Connect(10000)
        $bytes = [Text.Encoding]::UTF8.GetBytes(($Request | ConvertTo-Json -Compress) + "`n")
        $pipe.Write($bytes, 0, $bytes.Length); $pipe.Flush()
        return [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8).ReadLine() | ConvertFrom-Json
    } finally { $pipe.Dispose() }
}
function Get-Set { @((Send-Request @{ op = 'status' }).disks | Where-Object { $_.id -like 'AppleRAID *' }) }
function Wait-Set {
    foreach ($i in 1..90) {
        $set = Get-Set
        if ($set.Count -eq 1 -and $set[0].volumes.Count -eq 1 -and $set[0].volumes[0].mountPoint) { return $set[0] }
        Start-Sleep 1
    }
    throw "The set did not appear: $(Send-Request @{ op = 'status' } | ConvertTo-Json -Depth 6 -Compress)"
}
function Wait-Gone { foreach ($i in 1..60) { if ((Get-Set).Count -eq 0) { return }; Start-Sleep 1 }; throw 'The set is still there' }
function Add-Drive([string]$Name) { Mount-DiskImage -ImagePath "$Folder\$Name.vhd" -NoDriveLetter | Out-Null }
function Remove-Drive([string]$Name) { Dismount-DiskImage -ImagePath "$Folder\$Name.vhd" | Out-Null }
function Compare-Files($Set) {
    $root = $Set.volumes[0].mountPoint.TrimEnd('\') + '\'
    $have = Get-ChildItem $root -Recurse -File | Where-Object { $_.FullName.Substring($root.Length) -notmatch '(^|\\)\.' } | ForEach-Object {
        "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower())  ./$($_.FullName.Substring($root.Length).Replace('\', '/'))" } | Sort-Object
    if (Compare-Object $want @($have)) { Compare-Object $want @($have) | Format-Table | Out-Host; throw 'The files differ' }
    "$($Set.description): $($have.Count) files right"
    $r = Send-Request @{ op = 'set-writable'; disk = $Set.id; container = $Set.volumes[0].container; enable = $true }
    if ($r.ok) { throw 'Writing to a RAID set must be refused' }
    "Writing: $($r.message)"
}
function Close-Set($Set) {
    foreach ($i in 1..45) {
        $r = Send-Request @{ op = 'eject'; disk = $Set.id; force = $false }
        if ($r.ok) { "Eject: $($r.message)"; return }
        if (-not $r.busy) { break }
        Start-Sleep 2
    }
    throw "Eject failed: $($r.message)"
}

$all = [ordered]@{ StripeHfs = 2; MirrorApfs = 2; ConcatHfs = 3; StripeApfs = 3 }
try {
    foreach ($name in $all.Keys) {
        "=== $name"
        $drives = 1..$all[$name] | ForEach-Object { "$name-$_" }
        if ($name -ne 'MirrorApfs') {
            # One drive is not enough
            Add-Drive $drives[0]; Start-Sleep 20
            if ((Get-Set).Count) { throw 'A set with a missing drive was opened' }
            'Not opened while a drive is missing'
            $drives | Select-Object -Skip 1 | ForEach-Object { Add-Drive $_ }
        } else { $drives | ForEach-Object { Add-Drive $_ } }
        $set = Wait-Set
        Compare-Files $set
        Close-Set $set
        # It stays closed until the drives are connected again
        Start-Sleep 20
        if ((Get-Set).Count) { throw 'The set came back after it was ejected' }
        $drives | ForEach-Object { Remove-Drive $_ }
        Start-Sleep 20
    }
    '=== A mirror that loses a drive'
    Add-Drive 'MirrorApfs-1'; Add-Drive 'MirrorApfs-2'
    $null = Wait-Set
    Remove-Drive 'MirrorApfs-1'
    Start-Sleep 25
    $set = Wait-Set
    Compare-Files $set
    Close-Set $set
    Remove-Drive 'MirrorApfs-2'
    Wait-Gone
} catch {
    Get-Content "$env:ProgramData\maxie\log.txt" -Tail 60 | Out-Host
    throw
} finally {
    foreach ($name in $all.Keys) { 1..$all[$name] | ForEach-Object { Dismount-DiskImage -ImagePath "$Folder\$name-$_.vhd" -ErrorAction SilentlyContinue | Out-Null } }
}
