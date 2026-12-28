# Attaches a virtual HFS+ disk, uses it like a person would, and ejects it. maxie must be installed. Needs administrator rights.
# The files that must be on the disk afterwards are put in the folder -Expected.
param([Parameter(Mandatory)][string]$Disk, [Parameter(Mandatory)][string]$Expected, [string]$Program = "$env:ProgramFiles\maxie")
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$bridge = "$Program\hfsbridge\hfsbridge.exe"
$Disk = (Resolve-Path $Disk).Path
$Expected = (New-Item -ItemType Directory -Force $Expected).FullName

function Show-Logs {
    & $bridge ask HFSBridge status
    Get-ChildItem "$Program\hfsbridge\data" -Recurse -Filter *.log -ErrorAction SilentlyContinue | ForEach-Object { "--- $($_.Name)"; Get-Content $_.FullName -Tail 40 }
    '--- APFS service'; Get-Content "$env:ProgramData\maxie\log.txt" -Tail 40
}
# The line of the volume: volume, drive number, letter, state, enabled, size, start, note
function Wait-Volume([string]$State) {
    $until = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $until) {
        $line = & $bridge ask HFSBridge status | Where-Object { $_ -like "volume`t*" } | Select-Object -First 1
        if ($line -and ($line -split "`t")[3] -eq $State) { return ($line -split "`t") }
        if ($line -and ($line -split "`t")[7]) { throw "The volume was refused: $(($line -split "`t")[7])" }
        Start-Sleep 1
    }
    throw "The volume did not reach the state '$State' in 90 seconds"
}

# Right after copying, Windows itself can hold files open for a while, for example to scan them for viruses.
# The eject is refused then, and a person would press the button again.
function Invoke-Eject([string]$Letter) {
    $begun = Get-Date
    while ($true) {
        $answer = & $bridge ask HFSBridge eject $Letter 2>&1 | Out-String
        $seconds = [int]((Get-Date) - $begun).TotalSeconds
        if ($LASTEXITCODE -eq 0) { "Ejected after $seconds seconds"; return }
        if ($answer -notmatch 'still open' -or $seconds -gt 90) { throw "Eject failed after $seconds seconds: $answer" }
        Start-Sleep 2
    }
}

try {
    Mount-DiskImage -ImagePath $Disk -NoDriveLetter | Out-Null
    $volume = Wait-Volume 'write'
    $root = "$($volume[2]):\"
    "Open for writing as $root"

    New-Item -ItemType Directory "$Expected\Folder\Inner" -Force | Out-Null
    Set-Content "$Expected\hello.txt" 'Hello from Windows' -NoNewline
    $bytes = [byte[]]::new(20MB); [Random]::new(1).NextBytes($bytes)
    [IO.File]::WriteAllBytes("$Expected\Folder\Inner\big.bin", $bytes)
    Copy-Item "$Expected\*" $root -Recurse
    # Things that must not leave a trace
    Set-Content "$($root)gone.txt" 'x'; Remove-Item "$($root)gone.txt"
    Set-Content "$($root)before.txt" 'renamed' -NoNewline; Rename-Item "$($root)before.txt" 'after.txt'
    Set-Content "$Expected\after.txt" 'renamed' -NoNewline
    # A change in the middle of a large file
    foreach ($file in "$($root)Folder\Inner\big.bin", "$Expected\Folder\Inner\big.bin") {
        $s = [IO.File]::Open($file, 'Open', 'ReadWrite'); $s.Position = 5000000; $s.Write([byte[]](1..200), 0, 200); $s.Close()
    }

    # A second program is turned away while the first has the file for itself. That attempt must not count as an open
    # file afterwards, or the drive could never be ejected.
    $s = [IO.File]::Open("$($root)hello.txt", 'Open', 'ReadWrite', 'None')
    $refused = $false
    try { [IO.File]::Open("$($root)hello.txt", 'Open', 'Read', 'ReadWrite').Close() } catch { $refused = $true }
    if (-not $refused) { throw 'A file was opened twice although the first program wanted it alone' }
    $answer = & $bridge ask HFSBridge eject $volume[2] 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0 -or $answer -notmatch 'still open') { throw "Ejected while a file was open: $answer" }
    $s.Close()

    Invoke-Eject $volume[2]
    Dismount-DiskImage -ImagePath $Disk -ErrorAction SilentlyContinue | Out-Null

    # Attach it again: everything must still be there
    Mount-DiskImage -ImagePath $Disk -NoDriveLetter | Out-Null
    $volume = Wait-Volume 'write'
    $root = "$($volume[2]):\"
    foreach ($f in Get-ChildItem $Expected -Recurse -File) {
        $name = $f.FullName.Substring($Expected.Length + 1)
        if ((Get-FileHash $f.FullName).Hash -ne (Get-FileHash (Join-Path $root $name)).Hash) { throw "Different content: $name" }
        "Same content: $name"
    }
    if (Test-Path "$($root)gone.txt") { throw 'A deleted file is back' }

    pwsh -NoProfile -File "$PSScriptRoot\drive-icon.ps1" -Letter $volume[2] -Program $Program
    if ($LASTEXITCODE -ne 0) { throw 'The drive does not have its icon' }

    # The APFS service must have left this drive alone, or two programs would use it at once
    $mine = Get-Content "$env:ProgramData\maxie\log.txt" | Select-String "PhysicalDrive$($volume[1])\b"
    "APFS service on this drive: $(if ($mine) { $mine -join '; ' } else { 'nothing' })"

    Invoke-Eject $volume[2]
    Dismount-DiskImage -ImagePath $Disk -ErrorAction SilentlyContinue | Out-Null
    & "$PSScriptRoot\drive-icon.ps1" -Letter $volume[2] -Gone
}
catch { Show-Logs; throw }
