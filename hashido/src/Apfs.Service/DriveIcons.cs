using System.Security;
using Apfs.Windows;
using Microsoft.Win32;

namespace Apfs.Service;

/// <summary>
/// Gives Mac drives their own icon in File Explorer, through Windows' list of icons by drive letter (DriveIcons). Entries of maxie carry a
/// mark: only those are ever changed or removed, and an icon that someone else has set for a letter stays.
/// The tray tells Explorer to look again, because a service runs outside the person's session.
/// </summary>
internal static class DriveIcons
{
    private const string Root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\DriveIcons", Mark = "maxie";

    private static readonly Lock Gate = new();
    private static string? _failure; // the last one, so that it is logged once

    private static string IconPath => Path.Combine(AppContext.BaseDirectory, "drive.ico");

    /// <summary>The letters that have the icon now, in order.</summary>
    public static string Letters { get; private set; } = "";

    /// <summary>Exactly these letters have the icon afterwards. Never throws: a drive without its icon works all the same.</summary>
    public static void Set(IReadOnlySet<char> letters)
    {
        lock (Gate)
        {
            string wanted = string.Concat(letters.Order());
            if (wanted == Letters && _failure is null && _swept) return;
            try
            {
                Apply(letters);
                Letters = wanted;
                _swept = true;
                _failure = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
            {
                if (_failure != e.Message) ServiceLog.Write($"Drive icons: {e.Message}");
                _failure = e.Message;
            }
        }
    }

    private static bool _swept; // entries left by a power failure are gone

    private static void Apply(IReadOnlySet<char> letters)
    {
        using var root = Registry.LocalMachine.CreateSubKey(Root);
        foreach (string name in root.GetSubKeyNames())
            if (!(name.Length == 1 && letters.Contains(char.ToUpperInvariant(name[0]))) && IsOurs(root, name)) root.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
        foreach (char letter in letters)
        {
            string name = letter.ToString();
            using (var there = root.OpenSubKey(name))
                if (there is not null && there.GetValue(Mark) is null) continue;
            using var key = root.CreateSubKey(name);
            key.SetValue(Mark, 1, RegistryValueKind.DWord); // first, so that a half-written entry is known as ours
            using var icon = key.CreateSubKey("DefaultIcon");
            icon.SetValue("", IconPath);
        }
    }

    private static bool IsOurs(RegistryKey root, string name)
    {
        using var key = root.OpenSubKey(name);
        return key?.GetValue(Mark) is not null;
    }
}
