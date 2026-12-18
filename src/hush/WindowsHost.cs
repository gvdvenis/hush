using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace Hush;

[SupportedOSPlatform("windows")]
static partial class WindowsHost
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Run32Key = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
    const string TasksKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
    const StringComparison Ic = StringComparison.OrdinalIgnoreCase;

    static string InstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "hush");
    static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Hush toggle.lnk");

    // ---- autostart ----

    /// <summary>Run keys, Startup folders and Store StartupTasks that start this app.</summary>
    public static List<AutostartEntry> FindAutostart(AppEntry app)
    {
        var found = new List<AutostartEntry>();
        var exe = app.Name + ".exe";
        bool Matches(string text) =>
            text.Contains(@"\" + exe, Ic) || text.StartsWith(exe, Ic) || text.StartsWith('"' + exe, Ic) ||
            (app.Path is not null && text.Contains(app.Path, Ic));

        foreach (var (root, hive, key, approved) in new[]
        {
            (Registry.CurrentUser, "HKCU", RunKey, "Run"),
            (Registry.LocalMachine, "HKLM", RunKey, "Run"),
            (Registry.LocalMachine, "HKLM", Run32Key, "Run32"),
        })
        {
            using var run = root.OpenSubKey(key);
            if (run is null) continue;
            foreach (var name in run.GetValueNames())
                if (run.GetValue(name) is string cmd && Matches(cmd))
                    found.Add(new() { Kind = "approved", Hive = hive, Key = ApprovedKey + approved, Name = name, Command = cmd });
        }

        foreach (var (folder, hive) in new[]
        {
            (Environment.SpecialFolder.Startup, "HKCU"),
            (Environment.SpecialFolder.CommonStartup, "HKLM"),
        })
        {
            var dir = Environment.GetFolderPath(folder);
            if (!Directory.Exists(dir)) continue;
            foreach (var lnk in Directory.GetFiles(dir, "*.lnk"))
            {
                // ponytail: searches the raw .lnk bytes for the exe name instead of resolving the target via COM
                var bytes = File.ReadAllBytes(lnk);
                if (Matches(Encoding.Latin1.GetString(bytes)) || Matches(Encoding.Unicode.GetString(bytes)))
                    found.Add(new() { Kind = "approved", Hive = hive, Key = ApprovedKey + "StartupFolder", Name = Path.GetFileName(lnk), Command = lnk });
            }
        }

        if (app.Aumid is not null)
        {
            var family = app.Aumid.Split('!')[0];
            using var pkg = Registry.CurrentUser.OpenSubKey(TasksKey + @"\" + family);
            foreach (var task in pkg?.GetSubKeyNames() ?? [])
            {
                using var t = pkg!.OpenSubKey(task);
                if (t?.GetValue("State") is int)
                    found.Add(new() { Kind = "task", Hive = "HKCU", Key = $@"{TasksKey}\{family}\{task}", Name = "State" });
            }
        }
        return found;
    }

    /// <summary>Turns the entry off the way Task Manager does, after saving its current value.</summary>
    public static void Disable(AutostartEntry e)
    {
        using var key = Root(e.Hive).CreateSubKey(e.Key, writable: true);
        if (e.Kind == "task")
        {
            e.Previous = key.GetValue(e.Name)?.ToString();
            key.SetValue(e.Name, 1, RegistryValueKind.DWord); // 1 = turned off by user, 2 = on
            return;
        }
        e.Previous = key.GetValue(e.Name) is byte[] cur ? Convert.ToHexString(cur) : null;
        key.SetValue(e.Name, Store.ApprovedBytes(on: false), RegistryValueKind.Binary);
    }

    public static void Restore(AutostartEntry e)
    {
        using var key = Root(e.Hive).CreateSubKey(e.Key, writable: true);
        if (e.Kind == "task")
        {
            if (e.Previous is not null) key.SetValue(e.Name, int.Parse(e.Previous), RegistryValueKind.DWord);
        }
        else if (e.Previous is null) key.DeleteValue(e.Name, throwOnMissingValue: false);
        else key.SetValue(e.Name, Convert.FromHexString(e.Previous), RegistryValueKind.Binary);
    }

    static RegistryKey Root(string hive) => hive == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;

    // ---- processes ----

    public static void Launch(AppEntry app)
    {
        if (app.Aumid is not null)
        {
            Process.Start("explorer.exe", @"shell:AppsFolder\" + app.Aumid)?.Dispose();
            return;
        }
        // Prefer the login command (e.g. OneDrive /background); otherwise the exe itself.
        var cmd = app.Autostart.FirstOrDefault(a => a.Command is not null)?.Command;
        var (file, args) = cmd is null ? (app.Path, "") : SplitCommand(cmd);
        if (file is null) throw new InvalidOperationException("no path known");
        Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(file) })?.Dispose();
    }

    internal static (string file, string args) SplitCommand(string cmd)
    {
        cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
        if (cmd.StartsWith('"'))
        {
            var end = cmd.IndexOf('"', 1);
            return (cmd[1..end], cmd[(end + 1)..].Trim());
        }
        var exe = cmd.IndexOf(".exe", Ic);
        return exe < 0 ? (cmd, "") : (cmd[..(exe + 4)], cmd[(exe + 4)..].Trim());
    }

    /// <summary>
    /// Restart Manager: sends WM_QUERYENDSESSION/WM_ENDSESSION, as at sign-out, so tray apps really exit.
    /// One session per app, all in parallel: in a shared session one refusing app (WhatsApp) fails them all.
    /// Returns when all are done or after <paramref name="max"/>; the caller kills the rest.
    /// </summary>
    public static void CloseGracefully(IEnumerable<Process[]> apps, TimeSpan max) =>
        Task.WaitAll(apps.Select(procs => Task.Run(() => CloseGracefully(procs))).ToArray(), max);

    static unsafe void CloseGracefully(Process[] procs)
    {
        var ids = new List<RmUniqueProcess>();
        foreach (var p in procs)
        {
            try
            {
                var ft = p.StartTime.ToFileTime();
                ids.Add(new RmUniqueProcess { Pid = (uint)p.Id, StartLow = (uint)ft, StartHigh = (uint)(ft >> 32) });
            }
            catch { } // exited, or no access: gets killed
        }
        if (ids.Count == 0) return;

        var key = stackalloc char[33]; // CCH_RM_SESSION_KEY + 1
        if (RmStartSession(out var session, 0, key) != 0) return;
        var arr = ids.ToArray();
        fixed (RmUniqueProcess* pa = arr)
        {
            if (RmRegisterResources(session, 0, 0, (uint)arr.Length, pa, 0, 0) != 0) { RmEndSession(session); return; }
        }
        RmShutdown(session, 0, 0); // can block ~30 s on a refusing app; the caller's cap stops waiting for it
        RmEndSession(session);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RmUniqueProcess { public uint Pid; public uint StartLow; public uint StartHigh; }

    /// <summary>First visible main window of a process with this name, polled every 100 ms; 0 after <paramref name="max"/>.</summary>
    public static async Task<nint> WaitForWindow(string name, TimeSpan max)
    {
        var until = DateTime.UtcNow + max;
        while (DateTime.UtcNow < until)
        {
            foreach (var p in Process.GetProcessesByName(name))
                using (p)
                    if (p.MainWindowHandle is var h && h != 0 && IsWindowVisible(h)) return h;
            await Task.Delay(100);
        }
        return 0;
    }

    public static void Close(nint window) => PostMessageW(window, 0x0010 /* WM_CLOSE */, 0, 0);

    public static void Minimize(nint window) => ShowWindow(window, 7 /* SW_SHOWMINNOACTIVE: minimized, focus stays where it is */);

    public static string? ExePath(Process p)
    {
        try { return p.MainModule?.FileName; } catch { return null; }
    }

    /// <summary>Store app id (e.g. 5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App), null for normal apps.</summary>
    public static unsafe string? Aumid(Process p)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)p.Id);
        if (h == 0) return null;
        try
        {
            uint len = 256;
            var buf = stackalloc char[(int)len];
            return GetApplicationUserModelId(h, ref len, buf) == 0 ? new string(buf, 0, (int)len - 1) : null;
        }
        finally { CloseHandle(h); }
    }

    // ---- console and feedback ----

    public static bool IsShiftDown() => GetAsyncKeyState(0x10) < 0;

    /// <summary>True when started from a terminal. False when the console is our own (shortcut start without the detached policy).</summary>
    public static unsafe bool HasConsole()
    {
        var stdout = GetStdHandle(-11 /* STD_OUTPUT_HANDLE */);
        if (stdout is 0 or -1) return false;          // shortcut start: nowhere to print
        if (GetConsoleWindow() == 0) return true;     // piped or captured by a script
        var ids = stackalloc uint[2];
        return GetConsoleProcessList(ids, 2) > 1;
    }

    public static void OpenConsole()
    {
        if (GetConsoleWindow() == 0) AllocConsole();
    }

    public static void Notify(string message)
    {
        const uint MB_ICONINFORMATION = 0x40, MB_SETFOREGROUND = 0x10000, MB_TOPMOST = 0x40000;
        MessageBoxTimeoutW(0, message, "hush", MB_ICONINFORMATION | MB_SETFOREGROUND | MB_TOPMOST, 0, 3000);
    }

    // ---- install ----

    public static int Install()
    {
        var target = Path.Combine(InstallDir, "hush.exe");
        Directory.CreateDirectory(InstallDir);
        var self = Environment.ProcessPath!;
        try
        {
            if (!string.Equals(Path.GetFullPath(self), target, Ic)) File.Copy(self, target, overwrite: true);
        }
        catch (IOException)
        {
            Console.Error.WriteLine($"{target} is in use: close the open hush prompt (type exit) and run --install again.");
            return 1;
        }

        EditUserPath(parts => parts.Any(p => p.TrimEnd('\\').Equals(InstallDir, Ic)) ? parts : [.. parts, InstallDir]);

        var q = (string s) => s.Replace("'", "''");
        var ps = $"$s=(New-Object -ComObject WScript.Shell).CreateShortcut('{q(ShortcutPath)}');" +
                 $"$s.TargetPath='{q(target)}';$s.Arguments='--toggle';$s.IconLocation='{q(target)},0';" +
                 "$s.Description='Toggle background apps (hold SHIFT for the hush prompt)';$s.Save()";
        using (var p = Process.Start(new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", ps]) { CreateNoWindow = true }))
            p!.WaitForExit();

        Console.WriteLine($"Installed {target}");
        Console.WriteLine($"Shortcut  {ShortcutPath}");
        Console.WriteLine("PATH updated; open a new terminal to use 'hush'.");
        return 0;
    }

    public static int Uninstall()
    {
        File.Delete(ShortcutPath);
        EditUserPath(parts => parts.Where(p => !p.TrimEnd('\\').Equals(InstallDir, Ic)).ToArray());
        if (Directory.Exists(Store.Dir)) Directory.Delete(Store.Dir, recursive: true);
        Console.WriteLine("hush uninstalled.");

        if (!Directory.Exists(InstallDir)) return 0;
        if (Path.GetDirectoryName(Path.GetFullPath(Environment.ProcessPath!))!.Equals(InstallDir, Ic))
        {
            // A running exe can't delete itself: let cmd remove the folder once we have exited.
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{InstallDir}\"")
                { CreateNoWindow = true, UseShellExecute = false })?.Dispose();
        }
        else Directory.Delete(InstallDir, recursive: true);
        return 0;
    }

    /// <summary>Edits the user PATH in the registry without expanding %VARS% (Environment.SetEnvironmentVariable would).</summary>
    static void EditUserPath(Func<string[], string[]> edit)
    {
        using var env = Registry.CurrentUser.CreateSubKey("Environment", writable: true);
        var old = env.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        var parts = old.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var updated = edit(parts);
        if (updated.SequenceEqual(parts)) return;
        env.SetValue("Path", string.Join(';', updated), RegistryValueKind.ExpandString);
        SendMessageTimeoutW(0xffff /* HWND_BROADCAST */, 0x1A /* WM_SETTINGCHANGE */, 0, "Environment", 2 /* SMTO_ABORTIFHUNG */, 5000, out _);
    }

    // ---- Win32 ----

    [LibraryImport("user32.dll")] private static partial short GetAsyncKeyState(int vKey);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindowVisible(nint hWnd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindow(nint hWnd, int cmd);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);
    [LibraryImport("kernel32.dll")] private static partial nint GetConsoleWindow();
    [LibraryImport("kernel32.dll")] private static partial nint GetStdHandle(int which);
    [LibraryImport("kernel32.dll")] private static unsafe partial uint GetConsoleProcessList(uint* ids, uint count);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AllocConsole();
    [LibraryImport("kernel32.dll")] private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint h);
    [LibraryImport("kernel32.dll")] private static unsafe partial int GetApplicationUserModelId(nint hProcess, ref uint length, char* id);
    [LibraryImport("rstrtmgr.dll")] private static unsafe partial int RmStartSession(out uint session, int flags, char* key);
    [LibraryImport("rstrtmgr.dll")] private static unsafe partial int RmRegisterResources(uint session, uint nFiles, nint files, uint nApps, RmUniqueProcess* apps, uint nServices, nint services);
    [LibraryImport("rstrtmgr.dll")] private static partial int RmShutdown(uint session, uint flags, nint progress);
    [LibraryImport("rstrtmgr.dll")] private static partial int RmEndSession(uint session);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxTimeoutW(nint hWnd, string text, string caption, uint type, ushort lang, uint ms);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeoutW(nint hWnd, uint msg, nuint wParam, string lParam, uint flags, uint timeout, out nuint result);
}
