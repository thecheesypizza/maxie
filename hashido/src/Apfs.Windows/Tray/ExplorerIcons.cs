using System.Runtime.InteropServices;

namespace Apfs.Windows.Tray;

/// <summary>Makes File Explorer read the icons of the drives again. Must run in the person's session.</summary>
internal static class ExplorerIcons
{
    private const int AssociationsChanged = 0x08000000; // SHCNE_ASSOCCHANGED: the shell drops its cached icons

    public static void Refresh() => SHChangeNotify(AssociationsChanged, 0, IntPtr.Zero, IntPtr.Zero);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
