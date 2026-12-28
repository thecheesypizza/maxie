using Apfs.Format;
using Apfs.Windows.Ipc;

namespace Apfs.Windows.Tray;

/// <summary>What the person chose in the window "Format a disk for Mac".</summary>
/// <param name="Format">A format of <see cref="Apfs.Format.MacFormat"/>.</param>
public sealed record FormatAnswer(FormatDisk Disk, string Format, IReadOnlyList<MacPartition> Partitions, string? Password = null, string? Hint = null);
