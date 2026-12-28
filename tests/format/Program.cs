// Formats a disk image with maxie's own code: FormatDisk <image> <format> <name>
using Apfs.Format;
using Apfs.IO;

using var disk = new FileImageWriter(args[0], WriteGrant.ForErasing());
MacFormat.Write(disk, args[1], args[2]);
