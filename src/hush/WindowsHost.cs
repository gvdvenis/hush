using System.ComponentModel;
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
    const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";
    const StringComparison Ic = StringComparison.OrdinalIgnoreCase;

    static string InstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "hush");
    static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Hush toggle.lnk");

    // ---- autostart ----

    /// <summary>Run keys, Startup folders and Store StartupTasks that start this app.</summary>
    public static List<AutostartEntry> FindAutostart(AppEntry app)
    {
        // A service starts through its start type only; a disabled one has nothing to switch.
        if (app.Service is not null)
            return StartType(app.Service) is null or "disabled" ? []
                : [new() { Kind = "service", Hive = "HKLM", Key = app.Service }];

        var found = new List<AutostartEntry>();
        var exe = app.Name + ".exe";
        bool Matches(string text) =>
            text.Contains(@"\" + exe, Ic) || text.StartsWith(exe, Ic) || text.StartsWith('"' + exe, Ic) ||
            (app.Path is not null && text.Contains(app.Path, Ic)) ||
            (app.Aumid is not null && text.Contains(app.Aumid, Ic)); // a Run value made by hush autostart add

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
        e.Previous = Current(e);
        if (e.Kind == "service") // manual, never disabled; no admin prompt when it already is
        {
            if (e.Previous != "manual") QueueService(Store.ScCommand("config", e.Key, "manual"));
            return;
        }
        using var key = Root(e.Hive).CreateSubKey(e.Key, writable: true);
        if (e.Kind == "task") key.SetValue(e.Name, 1, RegistryValueKind.DWord); // 1 = turned off by user, 2 = on
        else key.SetValue(e.Name, Store.ApprovedBytes(on: false), RegistryValueKind.Binary);
    }

    /// <summary>The entry's value now, in the form of <see cref="AutostartEntry.Previous"/>.</summary>
    public static string? Current(AutostartEntry e)
    {
        if (e.Kind == "service") return StartType(e.Key);
        using var key = Root(e.Hive).OpenSubKey(e.Key);
        var value = key?.GetValue(e.Name);
        return e.Kind == "task" ? value?.ToString() : value is byte[] b ? Convert.ToHexString(b) : null;
    }

    public static void Restore(AutostartEntry e)
    {
        if (e.Kind == "service")
        {
            if (e.Previous is not null && e.Previous != StartType(e.Key)) QueueService(Store.ScCommand("config", e.Key, e.Previous));
            return;
        }
        using var key = Root(e.Hive).CreateSubKey(e.Key, writable: true);
        if (e.Kind == "task")
        {
            if (e.Previous is not null) key.SetValue(e.Name, int.Parse(e.Previous), RegistryValueKind.DWord);
        }
        else if (e.Previous is null) key.DeleteValue(e.Name, throwOnMissingValue: false);
        else key.SetValue(e.Name, Convert.FromHexString(e.Previous), RegistryValueKind.Binary);
    }

    static RegistryKey Root(string hive) => hive == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;

    /// <summary>Run value (HKCU) that starts an app that has no autostart of its own.</summary>
    public static void AddAutostart(AppEntry app, string command)
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (run.GetValue(app.Name) is not null) throw new InvalidOperationException($"a Run value named '{app.Name}' exists already");
        run.SetValue(app.Name, command, RegistryValueKind.String);
    }

    // ---- services ----

    static readonly List<string> pending = []; // sc.exe calls for this command, run together behind one admin prompt

    public static void QueueService(string scCommand) => pending.Add(scCommand);

    /// <summary>Runs the queued sc.exe calls in one hidden elevated cmd (one admin prompt). Null = done or nothing to do.</summary>
    public static string? RunServiceCommands()
    {
        if (pending.Count == 0) return null;
        var line = "/c " + string.Join(" & ", pending);
        pending.Clear();
        try
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", line)
                { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            p?.WaitForExit();
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return "admin prompt cancelled: services not changed"; }
        catch (Exception ex) { return "services: " + ex.Message; }
    }

    /// <summary>auto | delayed | manual | disabled; null = no such service (or a driver).</summary>
    public static string? StartType(string service)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesKey}\{service}");
        return key?.GetValue("Start") is int start ? Store.StartType(start, key.GetValue("DelayedAutostart") is 1) : null;
    }

    /// <summary>
    /// The service that runs in its own process (not a shared svchost) and matches: by service name,
    /// else by exe path, else by process name. Null when none does.
    /// </summary>
    public static (string Name, string Exe, string? Start)? FindService(string? serviceName, string? exePath, string? processName)
    {
        using var services = Registry.LocalMachine.OpenSubKey(ServicesKey);
        if (services is null) return null;
        (string, string, string?)? byPath = null, byProcess = null;
        foreach (var name in services.GetSubKeyNames())
        {
            using var key = services.OpenSubKey(name);
            if (key?.GetValue("Type") is not int type || (type & 0x10) == 0) continue; // 0x10 = SERVICE_WIN32_OWN_PROCESS
            if (key.GetValue("ImagePath") is not string image) continue;
            var exe = SplitCommand(image).file;
            if (Path.GetFileName(exe).Equals("svchost.exe", Ic)) continue; // shared host: stopping it stops others too
            var found = (name, exe, StartType(name));
            if (serviceName is not null && name.Equals(serviceName, Ic)) return found;
            if (exePath is not null && exe.Equals(exePath, Ic)) byPath ??= found;
            if (processName is not null && Path.GetFileNameWithoutExtension(exe).Equals(processName, Ic)) byProcess ??= found;
        }
        return byPath ?? (exePath is null ? byProcess : null);
    }

    // ---- processes ----

    public static void Launch(AppEntry app)
    {
        if (app.Service is not null) { QueueService(Store.ScCommand("start", app.Service)); return; }
        if (app.Aumid is not null)
        {
            Process.Start("explorer.exe", @"shell:AppsFolder\" + app.Aumid)?.Dispose();
            return;
        }
        // Prefer the login command (e.g. OneDrive /background); otherwise the exe itself.
        var cmd = app.Command ?? app.Autostart.FirstOrDefault(a => a.Command is not null)?.Command;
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

    /// <summary>First on-screen window of a process with this name, polled every 100 ms; 0 after <paramref name="max"/>.</summary>
    public static async Task<nint> WaitForWindow(string name, TimeSpan max)
    {
        var until = DateTime.UtcNow + max;
        while (DateTime.UtcNow < until)
        {
            var pids = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName(name)) using (p) pids.Add((uint)p.Id);
            if (pids.Count > 0 && TopWindows().FirstOrDefault(h => OnScreen(h, pids)) is var w && w != 0) return w;
            await Task.Delay(100);
        }
        return 0;
    }

    // Not Process.MainWindowHandle: it skips owned windows, and Command Palette's window is owned by an invisible one.
    static unsafe bool OnScreen(nint h, HashSet<uint> pids)
    {
        GetWindowThreadProcessId(h, out var pid);
        if (!pids.Contains(pid) || !IsWindowVisible(h)) return false;
        int cloaked; // Store apps keep "visible" windows that Windows hides from view
        if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, &cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        var owner = GetWindow(h, 4 /* GW_OWNER */);
        return owner == 0 || !IsWindowVisible(owner); // a dialog of a visible window is not the app's window
    }

    static unsafe List<nint> TopWindows()
    {
        var list = new List<nint>();
        var handle = GCHandle.Alloc(list);
        try { EnumWindows(&Collect, GCHandle.ToIntPtr(handle)); }
        finally { handle.Free(); }
        return list;
    }

    [UnmanagedCallersOnly]
    static int Collect(nint h, nint list)
    {
        ((List<nint>)GCHandle.FromIntPtr(list).Target!).Add(h);
        return 1;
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

    /// <summary>OK/Cancel box that picks OK by itself after <paramref name="ms"/>. False only on Cancel, ESC or the close button.</summary>
    public static bool Confirm(string message, uint ms)
    {
        const uint MB_OKCANCEL = 0x1, MB_ICONQUESTION = 0x20, MB_SETFOREGROUND = 0x10000, MB_TOPMOST = 0x40000;
        return MessageBoxTimeoutW(0, message, "hush", MB_OKCANCEL | MB_ICONQUESTION | MB_SETFOREGROUND | MB_TOPMOST, 0, ms) != 2; // 2 = IDCANCEL; 32000 = timed out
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
            Console.Error.WriteLine($"{target} is in use: close the open hush prompt (type exit) and run hush install again.");
            return 1;
        }

        EditUserPath(parts => parts.Any(p => p.TrimEnd('\\').Equals(InstallDir, Ic)) ? parts : [.. parts, InstallDir]);

        WriteShortcut(Store.Load().Off);

        Console.WriteLine($"Installed {target}");
        Console.WriteLine($"Shortcut  {ShortcutPath}");
        Console.WriteLine("PATH updated; open a new terminal to use 'hush'.");
        return 0;
    }

    /// <summary>Re-points the desktop shortcut's icon at the current state, if the shortcut exists.</summary>
    public static void ShowState(bool off)
    {
        if (File.Exists(ShortcutPath)) WriteShortcut(off);
    }

    /// <summary>Desktop shortcut to the installed exe; gray icon = apps off, colored = apps on.</summary>
    static void WriteShortcut(bool off)
    {
        var target = Path.Combine(InstallDir, "hush.exe");
        var gray = Path.Combine(InstallDir, "hush-gray.ico");
        if (!File.Exists(gray))
        {
            Directory.CreateDirectory(InstallDir);
            using var icon = typeof(WindowsHost).Assembly.GetManifestResourceStream("hush-gray.ico")!;
            using var file = File.Create(gray);
            icon.CopyTo(file);
        }
        var q = (string s) => s.Replace("'", "''");
        // ponytail: a PowerShell start (~0.5 s) per state change instead of IShellLink through COM interop
        var ps = $"$s=(New-Object -ComObject WScript.Shell).CreateShortcut('{q(ShortcutPath)}');" +
                 $"$s.TargetPath='{q(target)}';$s.Arguments='toggle';$s.IconLocation='{q(off ? gray : target)},0';" +
                 $"$s.Description='Toggle background apps, now {(off ? "off" : "on")} (hold SHIFT for the hush prompt)';$s.Save()";
        using (var p = Process.Start(new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", ps]) { CreateNoWindow = true }))
            p!.WaitForExit();
        SHChangeNotify(0x2000 /* SHCNE_UPDATEITEM */, 0x0005 /* SHCNF_PATHW */, ShortcutPath, 0); // redraw the desktop icon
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
    [LibraryImport("user32.dll")] private static unsafe partial int EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint param);
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(nint hWnd, out uint pid);
    [LibraryImport("user32.dll")] private static partial nint GetWindow(nint hWnd, uint cmd);
    [LibraryImport("dwmapi.dll")] private static unsafe partial int DwmGetWindowAttribute(nint hWnd, uint attribute, void* value, uint size);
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
    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial void SHChangeNotify(int eventId, uint flags, string item1, nint item2);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeoutW(nint hWnd, uint msg, nuint wParam, string lParam, uint flags, uint timeout, out nuint result);
}
