using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Maxie.Portable;

/// <summary>
/// maxie without an installation: sets up what it needs, opens its window, and removes everything again when maxie is closed.
/// <para>
/// Two processes, so that Windows asks for permission only once. This one runs as the person, opens the window and waits until it is
/// closed. The other one ("--serve") is elevated: it copies the program to a folder that only administrators can write to (its services
/// run as SYSTEM, and must not start from a USB stick), adds the WinFsp driver if it is missing, starts the services, and undoes all
/// of it as soon as this process has ended, for whatever reason.
/// </para>
/// Stays behind: the log and the settings. And, if a drive was unplugged during a save, what is needed to complete that save.
/// </summary>
internal static class Program
{
    private const string ApfsService = "APFSforWindows", HfsService = "HFSBridge", TrayMutex = @"Local\APFSforWindows.Tray";
    private const string Msi = "winfsp-2.2.26323.msi", MsiSha256 = "36CE01F9EEDBBE6842B7FB4BEDC79D7D4F71983E8ACEB6877B46A07B331C7E19";
    /// <summary>
    /// Without the last part, Windows Installer closes every program that has WinFsp's DLL loaded, and that can be any program that has
    /// opened a Mac drive. With it, the files in use go away at the next restart of the PC.
    /// </summary>
    private const string MsiOptions = "/qn /norestart MSIRESTARTMANAGERCONTROL=Disable";
    private static readonly Version OldestWinFsp = new(2, 1);

    private static readonly string Package = AppDomain.CurrentDomain.BaseDirectory;
    private static readonly string Target = Path.Combine(ProgramFiles, "maxie portable");
    /// <summary>There while the WinFsp driver on this PC is one that this program has added.</summary>
    private static readonly string OwnDriver = Path.Combine(Target, "winfsp-added");
    private static readonly string BridgeData = Path.Combine(Target, "hfsbridge", "data");

    private static string ProgramFiles => Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        try { return args.Length == 3 && args[0] == "--serve" ? Serve(int.Parse(args[1]), args[2]) : Open(); }
        catch (Exception e)
        {
            Log(e.ToString());
            Say(e is Problem ? e.Message : $"maxie could not be started: {e.Message}", MessageBoxIcon.Error);
            return 1;
        }
    }

    // ---------------- The person's side ----------------

    private static int Open()
    {
        string tray = Path.Combine(Target, "apfs-tray.exe");
        using var single = new Mutex(true, @"Local\maxie.portable", out bool first);
        if (!first)
        {
            if (File.Exists(tray) && TrayRuns()) Process.Start(tray, "--show");
            return 0;
        }
        if (InstalledElsewhere()) throw new Problem("maxie is installed on this PC. Open it from the Start menu, or uninstall it first to use the portable version.");
        if (!Directory.Exists(Path.Combine(Package, "app"))) throw new Problem("Files are missing. Unzip the whole download first, then start maxie.exe from the unzipped folder.");

        string name = $@"Local\maxie.portable.ready.{Guid.NewGuid():N}";
        // Permission can be given with another account's password: that account must be able to signal, too
        var access = new EventWaitHandleSecurity();
        access.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize, AccessControlType.Allow));
        access.AddAccessRule(new EventWaitHandleAccessRule(WindowsIdentity.GetCurrent().User!, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name, out _, access);
        Process helper;
        try
        {
            helper = Process.Start(new ProcessStartInfo(Application.ExecutablePath, $"--serve {Process.GetCurrentProcess().Id} {name}") { UseShellExecute = true, Verb = "runas" })!;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return 0; } // the person said no
        while (!ready.WaitOne(250))
            if (helper.HasExited) return 1; // it has said why

        using (var window = Process.Start(new ProcessStartInfo(tray, "--show") { UseShellExecute = false, WorkingDirectory = Target })!) window.WaitForExit();
        // A change of language starts the window again in a new process
        for (int quiet = 0; quiet < 10; quiet++)
        {
            if (TrayRuns()) quiet = 0;
            Thread.Sleep(500);
        }
        return 0;
    }

    private static bool TrayRuns()
    {
        if (!Mutex.TryOpenExisting(TrayMutex, MutexRights.Synchronize, out var m)) return false;
        m.Dispose();
        return true;
    }

    // ---------------- The elevated side ----------------

    private static int Serve(int opener, string readyName)
    {
        using var alone = new Mutex(false, @"Global\maxie.portable.serve");
        try { if (!alone.WaitOne(TimeSpan.FromMinutes(3))) throw new Problem("maxie is still closing. Try again in a moment."); }
        catch (AbandonedMutexException) { } // the last run was cut off; SetUp cleans up after it
        try
        {
            using var person = Process.GetProcessById(opener);
            try
            {
                SetUp();
                using var ready = EventWaitHandle.OpenExisting(readyName, EventWaitHandleRights.Modify);
                ready.Set();
            }
            catch
            {
                try { TakeDown(); } catch (Exception e) { Log($"after a failed start: {e}"); }
                throw;
            }
            person.WaitForExit();
            TakeDown();
            return 0;
        }
        finally { alone.ReleaseMutex(); }
    }

    private static void SetUp()
    {
        if (InstalledElsewhere()) throw new Problem("maxie is installed on this PC. Open it from the Start menu.");
        RemoveServices(); // left over if the PC was switched off while maxie was open
        Log($"start from {Package}");
        Directory.CreateDirectory(Target);
        if ((File.GetAttributes(Target) & FileAttributes.ReparsePoint) != 0) throw new Problem($"{Target} is a link. Remove it first.");
        Clear();
        Copy(Path.Combine(Package, "app"), Target);
        AddDriver();

        string service = Path.Combine(Target, "apfs-service.exe");
        // Started by hand only: if the PC is switched off meanwhile, nothing starts with Windows
        Must("sc.exe", $"create {ApfsService} binPath= \"\\\"{service}\\\"\" start= demand DisplayName= \"maxie (portable)\"");
        Must(Path.Combine(Target, "hfsbridge", "hfsbridge.exe"), "register");
        Must("sc.exe", $"config {HfsService} start= demand");
        using var c = new ServiceController(ApfsService);
        c.Start();
        c.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
        Log("running");
    }

    private static void AddDriver()
    {
        if (WinFspVersion() is { } have)
        {
            if (have < OldestWinFsp) throw new Problem($"This PC has version {have} of the WinFsp driver, which is too old for maxie. Install the current one from https://winfsp.dev and try again.");
            return;
        }
        // The copy, not the original: nobody else can change it between the check and the use
        string msi = Path.Combine(Target, Msi);
        File.Copy(Path.Combine(Package, Msi), msi, true);
        using (var sha = SHA256.Create())
        using (var file = File.OpenRead(msi))
            if (BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") != MsiSha256) throw new Problem("The driver file is damaged. Download maxie again.");
        File.WriteAllText(OwnDriver, "");
        int code = Run("msiexec.exe", $"/i \"{msi}\" {MsiOptions}");
        Log($"WinFsp added: {code}");
        if (code is not (0 or 3010)) throw new Problem($"The WinFsp driver could not be set up (code {code}).");
    }

    private static void TakeDown()
    {
        Log("closing");
        foreach (var p in Process.GetProcesses())
            using (p)
                try
                {
                    if (p.MainModule?.FileName is { } path && Inside(path) && Path.GetFileName(path) is "apfs-tray.exe" or "apfs.exe") { p.Kill(); p.WaitForExit(5000); }
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { } // protected, or gone by now
        RemoveServices();
        // Installed from the setup in the meantime: the driver and the rest belong to that installation now
        if (!InstalledElsewhere()) RemoveDriver();

        bool unfinished = Unfinished();
        Clear();
        if (unfinished)
            Say("A drive was disconnected before everything was saved. What is missing is kept on this PC. Connect the drive and start maxie here again to complete it.", MessageBoxIcon.Warning);
        else if (!File.Exists(OwnDriver))
            try { Directory.Delete(Target, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log($"folder kept: {e.Message}"); }
        Log("closed");
    }

    private static void RemoveDriver()
    {
        if (!File.Exists(OwnDriver)) return;
        string msi = Path.Combine(Target, Msi);
        if (!File.Exists(msi)) File.Copy(Path.Combine(Package, Msi), msi);
        // Another program may have begun to use it
        string tool = Path.Combine(WinFspDir() ?? "", "bin", "fsptool-x64.exe");
        if (File.Exists(tool) && Run(tool, "lsvol", out string volumes) == 0 && volumes.Trim().Length > 0) { Log("WinFsp kept, in use"); return; }
        int code = Run("msiexec.exe", $"/x \"{msi}\" {MsiOptions}");
        Log($"WinFsp removed: {code}");
        if (code is 0 or 3010 or 1605) File.Delete(OwnDriver); // 1605: not installed any more
    }

    /// <summary>Stops and deletes our two services. HFSBridge saves and closes all drives first.</summary>
    private static void RemoveServices()
    {
        if (Command(ApfsService) is { } a && Inside(a))
        {
            using (var c = new ServiceController(ApfsService))
            {
                if (c.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)) c.Stop();
                c.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(120));
            }
            Must("sc.exe", $"delete {ApfsService}");
        }
        if (Command(HfsService) is { } h && Inside(h)) Must(Path.Combine(Target, "hfsbridge", "hfsbridge.exe"), "unregister");
    }

    // ---------------- Files ----------------

    /// <summary>A save that HFSBridge could not complete: must never be deleted.</summary>
    private static bool Unfinished() => Directory.Exists(BridgeData) && Directory.EnumerateFiles(BridgeData, "pending.bin", SearchOption.AllDirectories).Any();

    /// <summary>Empties our folder, but for the note about the driver and for an unfinished save.</summary>
    private static void Clear()
    {
        if (!Directory.Exists(Target)) return;
        string keep = Unfinished() ? BridgeData + "\\" : "";
        foreach (string f in Directory.GetFiles(Target, "*", SearchOption.AllDirectories))
        {
            if (f == OwnDriver || f == Path.Combine(Target, Msi) && File.Exists(OwnDriver) || keep.Length > 0 && f.StartsWith(keep, StringComparison.OrdinalIgnoreCase)) continue;
            for (int attempt = 0; ; attempt++)
                try { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A process that has just ended can hold its files for a moment
                    if (attempt == 20) { Log($"kept: {f}: {e.Message}"); break; }
                    Thread.Sleep(250);
                }
        }
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (string d in Directory.GetDirectories(from)) Copy(d, Path.Combine(to, Path.GetFileName(d)));
    }

    // ---------------- State of the PC ----------------

    private static bool InstalledElsewhere() => new[] { ApfsService, HfsService }.Any(s => Command(s) is { } c && !Inside(c));

    private static bool Inside(string command) => command.TrimStart('"').StartsWith(Target + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>The program that a service runs; null if there is no such service.</summary>
    private static string? Command(string service)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
        return key?.GetValue("ImagePath") as string;
    }

    private static string? WinFspDir()
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var key = root.OpenSubKey(@"SOFTWARE\WinFsp");
        return key?.GetValue("InstallDir") as string;
    }

    private static Version? WinFspVersion()
    {
        if (WinFspDir() is not { } dir || Path.Combine(dir, "bin", "winfsp-x64.dll") is var dll && !File.Exists(dll)) return null;
        var v = FileVersionInfo.GetVersionInfo(dll);
        return new Version(v.FileMajorPart, v.FileMinorPart);
    }

    // ---------------- Small things ----------------

    private sealed class Problem(string message) : Exception(message);

    private static void Must(string program, string arguments)
    {
        int code = Run(program, arguments, out string output);
        if (code != 0) throw new Problem($"maxie could not be set up: {Path.GetFileNameWithoutExtension(program)} ended with code {code}. {output.Trim()}");
    }

    private static int Run(string program, string arguments) => Run(program, arguments, out _);

    private static int Run(string program, string arguments, out string output)
    {
        if (!Path.IsPathRooted(program)) program = Path.Combine(Environment.SystemDirectory, program);
        using var p = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = Environment.SystemDirectory })!;
        output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }

    private static void Say(string text, MessageBoxIcon icon) => MessageBox.Show(text, "maxie", MessageBoxButtons.OK, icon);

    private static void Log(string line)
    {
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "maxie-portable.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
