# Checks the icon that Windows shows for a Mac drive, or, with -Gone, that maxie has left no icon entry for its letter.
# Run it in a process of its own: a process that has asked for the icon before can get the old one again.
param([Parameter(Mandatory)][char]$Letter, [string]$Program = "$env:ProgramFiles\maxie", [switch]$Gone)
$ErrorActionPreference = 'Stop'
$key = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\DriveIcons\$Letter"
$until = (Get-Date).AddSeconds(30)
while ((Test-Path "$key\DefaultIcon") -eq [bool]$Gone) {
    if ((Get-Date) -gt $until) { throw "The icon entry of $Letter is $(if ($Gone) { 'still there' } else { 'missing' })" }
    Start-Sleep 1
}
if ($Gone) { "The icon entry of $Letter is gone"; return }

Add-Type -AssemblyName System.Drawing
Add-Type -Namespace Shell -Name Info -MemberDefinition @'
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct FILEINFO {
    public IntPtr Icon; public int Index; public uint Attributes;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string Type;
}
[DllImport("shell32", CharSet = CharSet.Unicode)]
public static extern IntPtr SHGetFileInfo(string path, uint attributes, ref FILEINFO info, int size, uint flags);
'@
function Get-Shown([string]$Path) {
    $info = [Shell.Info+FILEINFO]::new()
    $size = [Runtime.InteropServices.Marshal]::SizeOf($info)
    if ([Shell.Info]::SHGetFileInfo($Path, 0, [ref]$info, $size, 0x100) -eq 0 -or $info.Icon -eq 0) { throw "Windows has no icon for $Path" }
    return [Drawing.Icon]::FromHandle($info.Icon).ToBitmap()
}
# Mean difference of a color channel, 0 to 255
function Compare-Pictures([Drawing.Bitmap]$A, [Drawing.Bitmap]$B) {
    $sum = 0
    foreach ($x in 0..($A.Width - 1)) { foreach ($y in 0..($A.Height - 1)) {
        $p = $A.GetPixel($x, $y); $q = $B.GetPixel($x, $y)
        $sum += [Math]::Abs($p.A - $q.A) + [Math]::Abs($p.R * $p.A / 255 - $q.R * $q.A / 255) + [Math]::Abs($p.G * $p.A / 255 - $q.G * $q.A / 255) + [Math]::Abs($p.B * $p.A / 255 - $q.B * $q.A / 255)
    } }
    return $sum / ($A.Width * $A.Height * 4)
}
$shown = Get-Shown "$($Letter):\"
$ours = [Drawing.Icon]::new("$Program\drive.ico", $shown.Width, $shown.Height).ToBitmap()
if ($ours.Width -ne $shown.Width) { throw "Sizes differ: $($ours.Width) and $($shown.Width)" }
$mac = Compare-Pictures $shown $ours
$windows = Compare-Pictures (Get-Shown "$env:SystemDrive\") $ours
"Difference from maxie's icon: $([Math]::Round($mac, 1)) for $($Letter):, $([Math]::Round($windows, 1)) for $env:SystemDrive"
if ($mac -gt 3) { throw 'Windows shows another icon for the Mac drive' }
if ($windows -lt 10) { throw 'The Windows drive has the icon too, or this comparison tests nothing' }
