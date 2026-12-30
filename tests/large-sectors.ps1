# Moves the content of a disk to and from a virtual disk with 4096-byte sectors. Needs administrator rights.
# large-sectors.ps1 -Image x.img -Disk x.vhdx          makes the virtual disk
# large-sectors.ps1 -Image x.img -Disk x.vhdx -Back    reads it into the image
# large-sectors.ps1 -Empty 300MB -Disk x.vhdx          makes an empty virtual disk
param([string]$Image, [Parameter(Mandatory)][string]$Disk, [switch]$Back, [long]$Empty)
$ErrorActionPreference = 'Stop'
if (-not $Image -eq -not $Empty) { throw 'Either -Image or -Empty' }
if ($Image) { $Image = [IO.Path]::GetFullPath($Image, $PWD.Path) }
$Disk = [IO.Path]::GetFullPath($Disk, $PWD.Path)
$step = 1MB

if (-not $Back) {
    Add-Type -Namespace Maxie -Name VirtDisk -MemberDefinition @'
[DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
public static extern int CreateVirtualDisk(byte[] type, string path, int access, IntPtr security, int flags, int provider, byte[] parameters, IntPtr overlapped, out IntPtr handle);
[DllImport("kernel32.dll")]
public static extern bool CloseHandle(IntPtr handle);
'@
    # VIRTUAL_STORAGE_TYPE: VHDX by Microsoft
    $type = [BitConverter]::GetBytes(3) + [Guid]::new('ec984aec-a0f9-47e9-901f-71415a66345b').ToByteArray()
    # CREATE_VIRTUAL_DISK_PARAMETERS, version 2: size at 24, block size at 32, logical and physical sector size at 36 and 40
    $p = [byte[]]::new(256)
    foreach ($x in @(0, 2), @(32, 2MB), @(36, 4096), @(40, 4096)) { [BitConverter]::GetBytes([int]$x[1]).CopyTo($p, $x[0]) }
    $size = if ($Empty) { $Empty } else { (Get-Item $Image).Length }
    [BitConverter]::GetBytes([long]$size).CopyTo($p, 24)
    $handle = [IntPtr]::Zero
    $result = [Maxie.VirtDisk]::CreateVirtualDisk([byte[]]$type, $Disk, 0, [IntPtr]::Zero, 0, 0, $p, [IntPtr]::Zero, [ref]$handle)
    if ($result -ne 0) { throw "CreateVirtualDisk: error $result" }
    [Maxie.VirtDisk]::CloseHandle($handle) | Out-Null
    if ($Empty) { return }
}

$access = $Back ? 'ReadOnly' : 'ReadWrite'
$drive = Mount-DiskImage -ImagePath $Disk -NoDriveLetter -Access $access -PassThru | Get-DiskImage | Get-Disk
try {
    "Disk $($drive.Number): $($drive.LogicalSectorSize)-byte sectors, $($drive.Size) bytes"
    if ($drive.LogicalSectorSize -ne 4096) { throw 'The disk does not have 4096-byte sectors' }
    if ($Back) {
        $from = [IO.FileStream]::new("\\.\PhysicalDrive$($drive.Number)", 'Open', 'Read', 'ReadWrite', 1)
        $to = [IO.File]::Create($Image); $data = [byte[]]::new($step)
        for ($at = 0L; $at -lt $drive.Size; $at += $step) { $from.ReadExactly($data, 0, $step); $to.Write($data, 0, $step) }
    } else {
        if ($drive.IsOffline) { Set-Disk $drive.Number -IsOffline $false }
        $from = [IO.File]::OpenRead($Image); $data = [byte[]]::new($step)
        $to = [IO.FileStream]::new("\\.\PhysicalDrive$($drive.Number)", 'Open', 'Write', 'ReadWrite', 1)
        # The start with the partition table goes last. Until then nobody sees a Mac drive.
        for ($at = $from.Length - $step; $at -ge 0; $at -= $step) {
            $from.Position = $at; $from.ReadExactly($data, 0, $step)
            $to.Position = $at; $to.Write($data, 0, $step)
        }
        $to.Flush($true)
    }
} finally {
    if ($to) { $to.Dispose() }; if ($from) { $from.Dispose() }
    Dismount-DiskImage -ImagePath $Disk | Out-Null
}
