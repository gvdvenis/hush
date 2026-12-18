using System.Diagnostics;
using Hush;

var win = OperatingSystem.IsWindows();
var prompt = false; // true inside the prompt: always print, never a message box

// No command, or SHIFT held (whatever the command, so also on the desktop shortcut): open the prompt.
if (args.Length == 0 || (win && WindowsHost.IsShiftDown())) return Interactive();
return Run(args[0], args[1..]);

int Interactive()
{
    if (win) WindowsHost.OpenConsole();
    prompt = true;
    Console.WriteLine(Usage);
    while (true)
    {
        Console.Write("hush> ");
        var parts = Console.ReadLine()?.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts is null) return 0;
        if (parts.Length == 0) continue;
        var cmd = parts[0].TrimStart('-').ToLowerInvariant();
        if (cmd is "exit" or "quit" or "q") return 0;
        Run("--" + cmd, parts.Length > 1 ? [parts[1].Trim('"')] : []);
    }
}

int Run(string cmd, string[] rest)
{
    // -y / --yes may stand anywhere; it skips the confirmation when a pattern matches more than one app
    var tokens = rest.SelectMany(r => r.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Prepend(cmd).ToList();
    var yes = tokens.RemoveAll(t => t is "-y" or "--yes") > 0;
    cmd = tokens.Count > 0 ? tokens[0] : "--toggle";
    var arg = string.Join(' ', tokens.Skip(1));
    switch (cmd.ToLowerInvariant())
    {
        case "--toggle": { var s = Store.Load(); return s.Off ? On(s) : Off(s); }
        case "--on": return On(Store.Load());
        case "--off": return Off(Store.Load());
        case "--status": { var s = Store.Load(); Console.WriteLine(s.Off ? "Apps disabled" : "Apps enabled"); return 0; }
        case "--list": return List();
        case "--add" when arg.Length > 0: return Add(arg);
        case "--remove" when arg.Length > 0: return Remove(arg, yes);
        case "--stop" when arg.Length > 0: return SetStop(arg.Split(' ', StringSplitOptions.RemoveEmptyEntries), yes);
        case "--timeout": return SetTimeout(arg);
        case "--install": return win ? WindowsHost.Install() : LinuxHost.Install();
        case "--uninstall":
            {
                var s = Store.Load();
                if (s.Off) On(s);
                return win ? WindowsHost.Uninstall() : LinuxHost.Uninstall();
            }
        case "--help" or "-h" or "-?" or "/?" or "--": Console.WriteLine(Usage); return 0;
        default: Console.Error.WriteLine($"Unknown command: {cmd} {arg}".TrimEnd()); Console.WriteLine(Usage); return 1;
    }
}

int Off(State s)
{
    if (s.Off) return Say("Apps already disabled");
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // apps from one Store package share a startup task
    foreach (var app in s.Apps)
    {
        app.Autostart = (win ? WindowsHost.FindAutostart(app) : LinuxHost.FindAutostart(app))
            .Where(e => seen.Add($@"{e.Hive}\{e.Key}\{e.Name}"))
            .Where(e => Try($"{app.Name}: autostart '{(e.Name.Length > 0 ? e.Name : Path.GetFileName(e.Key))}'",
                () => { if (OperatingSystem.IsWindows()) WindowsHost.Disable(e); else LinuxHost.Disable(e); }))
            .ToList();
    }
    s.Off = true;
    Store.Save(s); // autostart state is saved before anything is killed
    StopAll(s.Apps, TimeSpan.FromMilliseconds(s.TimeoutMs));
    Store.Save(s);
    return Say("Apps disabled");
}

int On(State s)
{
    if (!s.Off) return Say("Apps already enabled");
    var launched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var started = s.Apps.Where(app => Restore(app, launched)).ToList();
    s.Off = false;
    Store.Save(s);
    var hiding = HideWindows(started); // runs while the message box shows
    Say("Apps enabled");
    hiding.Wait();
    Store.Save(s); // learned start behaviour
    return 0;
}

// Put autostart back and relaunch the app if hush stopped it. One launch per Store app id or path.
// Returns whether it was relaunched.
bool Restore(AppEntry app, HashSet<string> launched)
{
    foreach (var e in app.Autostart)
        Try($"{app.Name}: restore autostart", () => { if (OperatingSystem.IsWindows()) WindowsHost.Restore(e); else LinuxHost.Restore(e); });
    var start = app.WasRunning && launched.Add(app.Aumid ?? app.Path ?? app.Name)
        && Try($"{app.Name}: relaunch", () => { if (OperatingSystem.IsWindows()) WindowsHost.Launch(app); else LinuxHost.Launch(app); });
    app.Autostart.Clear();
    app.WasRunning = false;
    return start;
}

// Relaunched apps should not open "in your face". Per app hush learns what its window does:
//   hidden   = no window shows up, nothing to do
//   tray     = a close request hides it to the tray (WhatsApp, Phone Link): send that
//   minimize = a close request quits it: relaunch once more and minimize without focus
Task HideWindows(List<AppEntry> apps) =>
    OperatingSystem.IsWindows() ? Task.WhenAll(apps.Where(a => a.StartsAs != "hidden").Select(HideWindow)) : Task.CompletedTask;

async Task HideWindow(AppEntry app)
{
    if (!OperatingSystem.IsWindows()) return;
    var watch = Stopwatch.StartNew();
    var settle = TimeSpan.FromSeconds(15);
    var window = await WindowsHost.WaitForWindow(app.Name, settle);
    if (window == 0) { app.StartsAs ??= "hidden"; return; } // a known app that was just slow keeps its value
    if (app.StartsAs == "minimize") { WindowsHost.Minimize(window); return; }

    WindowsHost.Close(window);
    await Task.Delay(2000);
    if (IsRunning(app.Name))
    {
        app.StartsAs = "tray";
        // Some apps show a splash, then their real window, sometimes again later (Phone Link):
        // close every window that shows up until 15 s after the launch.
        while (watch.Elapsed < settle)
        {
            window = await WindowsHost.WaitForWindow(app.Name, settle - watch.Elapsed);
            if (window == 0) break;
            WindowsHost.Close(window);
            await Task.Delay(400);
        }
        return;
    }

    app.StartsAs = "minimize"; // closing quit it: start again, then minimize
    if (!Try($"{app.Name}: relaunch", () => WindowsHost.Launch(app))) return;
    window = await WindowsHost.WaitForWindow(app.Name, TimeSpan.FromSeconds(15));
    if (window != 0) WindowsHost.Minimize(window);
}

bool IsRunning(string name)
{
    var procs = Process.GetProcessesByName(name);
    foreach (var p in procs) p.Dispose();
    return procs.Length > 0;
}

// 1. Windows: ask all apps at once to close through the Restart Manager (the sign-out messages installers use),
//    waiting at most `timeout` in total. In auto mode hush learns per app whether that works; apps that
//    don't close in time are not asked next time.
// 2. Kill what is left, all apps in one pass, then a second pass for anything a parent restarted meanwhile.
void StopAll(List<AppEntry> apps, TimeSpan timeout)
{
    var asked = new List<(AppEntry App, Process[] Procs)>();
    foreach (var app in apps)
    {
        var procs = Process.GetProcessesByName(app.Name);
        app.WasRunning = procs.Length > 0;
        var ask = app.Stop == "close" || (app.Stop == "auto" && app.ClosesGracefully != false);
        if (win && procs.Length > 0 && ask) asked.Add((app, procs));
        else foreach (var p in procs) p.Dispose();
    }

    if (OperatingSystem.IsWindows() && asked.Count > 0)
    {
        WindowsHost.CloseGracefully(asked.Select(a => a.Procs), timeout);
        foreach (var (app, procs) in asked)
        {
            if (app.Stop == "auto") app.ClosesGracefully = procs.All(p => p.HasExited);
            foreach (var p in procs) p.Dispose();
        }
    }

    for (var pass = 0; pass < 2; pass++)
    {
        if (pass == 1) Thread.Sleep(300); // give a restarted helper time to show up
        foreach (var app in apps)
            foreach (var p in Process.GetProcessesByName(app.Name))
                using (p)
                {
                    try { p.Kill(); } // not the tree: apps started from a launcher (Command Palette) are its children
                    catch (InvalidOperationException) { } // exited meanwhile
                    catch (Exception ex) when (pass == 1) { Warn($"{app.Name} ({p.Id}): {ex.Message}"); }
                    catch (Exception) { }
                }
    }
}

int List()
{
    var s = Store.Load();
    Console.WriteLine($"State: {(s.Off ? "apps disabled" : "apps enabled")}   timeout: {Store.FormatDuration(s.TimeoutMs)}   ({Store.File})");
    if (s.Apps.Count == 0) { Console.WriteLine("List is empty. Add an app with --add <path|processname|pid>."); return 0; }
    Console.WriteLine($"{"ID",-4} {"NAME",-28} {"RUNNING",-8} {"STOP",-11} {"START",-9} PATH");
    foreach (var a in s.Apps)
    {
        var running = Process.GetProcessesByName(a.Name);
        var stop = a.Stop != "auto" ? a.Stop
            : "auto:" + a.ClosesGracefully switch { true => "close", false => "kill", null => "?" };
        Console.WriteLine($"{a.Id,-4} {a.Name,-28} {(running.Length > 0 ? "yes" : "no"),-8} {stop,-11} {a.StartsAs ?? "?",-9} {a.Aumid ?? a.Path}");
        foreach (var p in running) p.Dispose();
    }
    return 0;
}

int Add(string arg)
{
    string name; string? path = null; Process? proc = null;
    if (int.TryParse(arg, out var pid))
    {
        try { proc = Process.GetProcessById(pid); } catch (ArgumentException) { return Fail($"No running process with pid {pid}."); }
        name = proc.ProcessName;
    }
    else if (File.Exists(arg))
    {
        path = Path.GetFullPath(arg);
        name = Path.GetFileNameWithoutExtension(path);
    }
    else name = arg.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? arg[..^4] : arg;

    var s = Store.Load();
    if (s.Apps.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } dup)
    {
        proc?.Dispose();
        return Fail($"{name} is already on the list as '{dup.Id}'.");
    }

    proc ??= Process.GetProcessesByName(name).FirstOrDefault();
    string? aumid = null;
    if (proc is not null)
    {
        using (proc)
        {
            path ??= win ? WindowsHost.ExePath(proc) : LinuxHost.ExePath(proc);
            if (win) aumid = WindowsHost.Aumid(proc);
        }
    }
    else if (path is null) Warn($"{name} is not running and no path was given; hush can stop it but not restart it.");

    var app = new AppEntry { Id = Store.NewId(name, s.Apps.Select(a => a.Id)), Name = name, Path = path, Aumid = aumid };
    s.Apps.Add(app);
    Store.Save(s);
    Console.WriteLine($"Added {app.Id}  {app.Name}  {app.Aumid ?? app.Path}");
    if (s.Off) Console.WriteLine("Apps are disabled right now; this app is included from the next --off.");
    return 0;
}

int Remove(string pattern, bool yes)
{
    var s = Store.Load();
    if (Pick(s, pattern, "Remove", yes) is not { } apps) return 1;
    var launched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var started = new List<AppEntry>();
    foreach (var app in apps)
    {
        if (s.Off && Restore(app, launched)) started.Add(app); // give it back its autostart and restart it
        s.Apps.Remove(app);
        Console.WriteLine($"Removed {app.Id}  {app.Name}");
    }
    Store.Save(s);
    HideWindows(started).Wait();
    return 0;
}

int SetStop(string[] a, bool yes)
{
    if (a.Length != 2 || a[1].ToLowerInvariant() is not ("close" or "kill" or "auto"))
        return Fail("Usage: hush --stop <id|name|pattern> close|kill|auto");
    var s = Store.Load();
    if (Pick(s, a[0], $"Set stop = {a[1].ToLowerInvariant()} for", yes) is not { } apps) return 1;
    foreach (var app in apps)
    {
        app.Stop = a[1].ToLowerInvariant();
        app.ClosesGracefully = null; // auto starts learning again; close/kill don't use it
        Console.WriteLine($"{app.Id}  {app.Name}: stop = {app.Stop}");
    }
    Store.Save(s);
    return 0;
}

int SetTimeout(string arg)
{
    var s = Store.Load();
    if (arg.Length == 0) { Console.WriteLine($"timeout: {Store.FormatDuration(s.TimeoutMs)}"); return 0; }
    if (Store.ParseDuration(arg) is not { } t || t.TotalMilliseconds is < 0 or > int.MaxValue)
        return Fail("Usage: hush --timeout <300ms|5s|1m|2h>");
    s.TimeoutMs = (int)t.TotalMilliseconds;
    Store.Save(s);
    Console.WriteLine($"timeout: {Store.FormatDuration(s.TimeoutMs)}");
    return 0;
}

// Apps whose id or name matches the pattern (* and ? wildcards, case-insensitive).
// More than one match asks for confirmation unless --yes was given. Null = nothing to do.
List<AppEntry>? Pick(State s, string pattern, string verb, bool yes)
{
    var hits = s.Apps.Where(a => Store.Matches(pattern, a.Id) || Store.Matches(pattern, a.Name)).ToList();
    if (hits.Count == 0) { Fail($"'{pattern}' matches nothing on the list. See --list."); return null; }
    if (hits.Count == 1 || yes) return hits;
    foreach (var a in hits) Console.WriteLine($"  {a.Id,-4} {a.Name}");
    Console.Write($"{verb} these {hits.Count} apps? [y/N] ");
    if (Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes") return hits;
    Console.WriteLine("Cancelled. Add --yes to skip this question.");
    return null;
}

bool Try(string what, Action action)
{
    try { action(); return true; }
    catch (UnauthorizedAccessException) { Warn($"{what}: needs admin, skipped"); return false; }
    catch (Exception ex) { Warn($"{what}: {ex.Message}"); return false; }
}

int Say(string message)
{
    if (prompt || (win ? WindowsHost.HasConsole() : LinuxHost.HasConsole())) Console.WriteLine(message);
    else if (win) WindowsHost.Notify(message);
    else LinuxHost.Notify(message);
    return 0;
}

void Warn(string message) => Console.Error.WriteLine("warning: " + message);

int Fail(string message) { Console.Error.WriteLine(message); return 1; }

partial class Program
{
    const string Usage = """
        hush - stop background apps and their autostart with one click, start them again with the next.

          hush                     open this prompt (also: hold SHIFT while starting hush, whatever the command)
          hush --toggle            apps off if on, on if off
          hush --off | --on        explicit; safe to run twice
          hush --status            show whether apps are on or off
          hush --list              show the apps on the list
          hush --add <path|processname|pid>
          hush --remove <id|name|pattern>
                                   if apps are off, the app gets its autostart back and restarts
          hush --stop <id|name|pattern> close|kill|auto
                                   how to stop an app: ask it to close first (waits up to the timeout),
                                   kill at once, or auto (default): try asking, remember what worked
          hush --timeout [300ms|5s|1m|2h]
                                   time all apps together get to close before the kill (default 5s)

        Patterns: * = anything, ? = one character, matched against id and name ("*" = all apps, "*one*").
        More than one match asks for confirmation; -y or --yes skips it. Quote patterns in bash: '*'.
          hush --install           copy to a fixed folder, add it to PATH, create the desktop shortcut
          hush --uninstall         turn apps back on, remove shortcut, PATH entry, list and exe
        """;
}
