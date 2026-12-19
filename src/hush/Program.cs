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
        Run(cmd, parts.Length > 1 ? [parts[1].Trim('"')] : []);
    }
}

int Run(string cmd, string[] rest)
{
    // -y / --yes may stand anywhere; it skips the confirmation when a pattern matches more than one app
    var tokens = rest.SelectMany(r => r.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Prepend(cmd).ToList();
    var yes = tokens.RemoveAll(t => t is "-y" or "--yes") > 0;
    // Commands without dashes (hush off); off and -off still work for scripts and old shortcuts.
    cmd = tokens.Count > 0 ? tokens[0].TrimStart('-') : "toggle";
    var arg = string.Join(' ', tokens.Skip(1));
    switch (cmd.ToLowerInvariant())
    {
        case "toggle":
            {
                var s = Load();
                if (!s.Off) return Off(s);
                return yes || ConfirmOn(s.Apps.Count(a => a.AutostartOn == true)) ? On(s) : 0;
            }
        case "on": return On(Load());
        case "off": return Off(Load());
        case "status": { var s = Load(); Console.WriteLine(s.Off ? "Apps disabled" : "Apps enabled"); return 0; }
        case "list": return List();
        case "add" when arg.Length > 0: return Add(arg);
        case "remove" when arg.Length > 0: return Remove(arg, yes);
        case "autostart" when arg.Length > 0: return SetAutostart(arg.Split(' ', StringSplitOptions.RemoveEmptyEntries), yes);
        case "stop" when arg.Length > 0: return SetStop(arg.Split(' ', StringSplitOptions.RemoveEmptyEntries), yes);
        case "timeout": return SetTimeout(arg);
        case "install": return win ? WindowsHost.Install() : LinuxHost.Install();
        case "uninstall":
            {
                var s = Load();
                if (s.Off) On(s);
                return win ? WindowsHost.Uninstall() : LinuxHost.Uninstall();
            }
        case "help" or "h" or "?" or "/?" or "": Console.WriteLine(Usage); return 0;
        default: Console.Error.WriteLine($"Unknown command: {cmd} {arg}".TrimEnd()); Console.WriteLine(Usage); return 1;
    }
}

int Off(State s)
{
    s.Off = true;
    Silence(s, s.Apps);
    if (OperatingSystem.IsWindows()) WindowsHost.ShowState(off: true);
    return Say($"{s.Apps.Count} apps disabled");
}

// Turns off the autostart of these apps (saving each value first) and stops them.
// Entries hush turned off before keep their saved value and are skipped, so running it twice is safe;
// only new ones (an app added while off, a new Run value) are turned off.
// ponytail: an app that switched a saved entry back on itself stays on; re-disable if that shows up
// Apps from one Store package share a startup task, so it is turned off once.
void Silence(State s, List<AppEntry> apps)
{
    var seen = s.Apps.SelectMany(a => a.Autostart).Select(EntryKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
    foreach (var app in apps)
    {
        app.Autostart.AddRange(FindAutostart(app)
            .Where(e => seen.Add(EntryKey(e)))
            .Where(e => Try($"{app.Name}: autostart '{EntryName(e)}'",
                () => { if (OperatingSystem.IsWindows()) WindowsHost.Disable(e); else LinuxHost.Disable(e); })));
        app.Command ??= app.Autostart.FirstOrDefault(e => e.Command is not null)?.Command;
    }
    Store.Save(s); // autostart state is saved before anything is killed
    StopAll(apps, TimeSpan.FromMilliseconds(s.TimeoutMs));
    FlushServices();
    // A service whose start type did not change (prompt cancelled, sc failed, or set back to auto by someone)
    // loses its saved entry, so the next off tries again.
    foreach (var app in apps.Where(a => a.Service is not null))
        if (app.Autostart.RemoveAll(e => e.Kind == "service" && Store.IsOn(e.Kind, CurrentValue(e))) > 0)
            Warn($"{app.Name}: service start type not changed to manual");
    Store.Save(s);
}

// Service steps of this command (start type, stop, start) behind one admin prompt.
void FlushServices()
{
    if (OperatingSystem.IsWindows() && WindowsHost.RunServiceCommands() is { } error) Warn(error);
}

int On(State s)
{
    if (!s.Off) return Say("Apps already enabled");
    var launched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var started = s.Apps.Where(app => Restore(app, launched)).ToList();
    FlushServices();
    s.Off = false;
    Store.Save(s);
    var hiding = HideWindows(started);
    if (OperatingSystem.IsWindows()) WindowsHost.ShowState(off: false);
    Say($"{started.Count} autostart apps started");
    hiding.Wait();
    Store.Save(s); // learned start behaviour
    return 0;
}

// Autostart on: turn the saved entries back on and start the app. Autostart off: entries stay off, app stays stopped.
// removing = the app leaves the list: every entry gets exactly its saved value back.
// One launch per Store app id or path. Returns whether it was started.
bool Restore(AppEntry app, HashSet<string> launched, bool removing = false)
{
    // Setting on but no saved value on (set with autostart while off): turn them all on.
    // Otherwise saved values go back as they were, so an entry you turned off yourself stays off.
    var force = !app.Autostart.Any(e => Store.IsOn(e.Kind, e.Previous));
    foreach (var e in app.Autostart)
    {
        if (!removing && app.AutostartOn != true) continue;
        if (!removing && force) e.Previous = OnValue(app, e.Kind);
        Try($"{app.Name}: restore autostart '{EntryName(e)}'", () => { if (OperatingSystem.IsWindows()) WindowsHost.Restore(e); else LinuxHost.Restore(e); });
    }
    var started = app.AutostartOn == true && Start(app, launched); // before Clear: Launch uses the login command (OneDrive /background)
    app.Autostart.Clear();
    return started;
}

bool Start(AppEntry app, HashSet<string> launched) =>
    launched.Add(app.Aumid ?? app.Path ?? app.Name)
    && Try($"{app.Name}: start", () => { if (OperatingSystem.IsWindows()) WindowsHost.Launch(app); else LinuxHost.Launch(app); });

List<AutostartEntry> FindAutostart(AppEntry app) =>
    OperatingSystem.IsWindows() ? WindowsHost.FindAutostart(app) : LinuxHost.FindAutostart(app);

string? CurrentValue(AutostartEntry e) => OperatingSystem.IsWindows() ? WindowsHost.Current(e) : LinuxHost.Current(e);

// Whether the app starts at login right now: at least one of its entries is on.
// ponytail: an entry another listed app already turned off reads as off; check that app's saved value if it matters
bool HasAutostartNow(AppEntry app) => FindAutostart(app).Any(e => Store.IsOn(e.Kind, CurrentValue(e)));

static string EntryKey(AutostartEntry e) => $@"{e.Hive}\{e.Key}\{e.Name}";
static string EntryName(AutostartEntry e) => e.Name.Length > 0 ? e.Name : Path.GetFileName(e.Key);

// The list, with the autostart setting filled in for apps added before it existed:
// a value saved at off is on, or an entry is on now (also one hush could not turn off, e.g. without admin).
// Saved with the next change.
// A listed service someone set to disabled leaves the list without a word: nobody wants it to start.
State Load()
{
    var s = Store.Load();
    if (s.Apps.RemoveAll(a => a.Service is not null && OperatingSystem.IsWindows() && WindowsHost.StartType(a.Service) == "disabled") > 0)
        Store.Save(s);
    foreach (var a in s.Apps.Where(a => a.AutostartOn is null))
        a.AutostartOn = a.Autostart.Any(e => Store.IsOn(e.Kind, e.Previous)) || HasAutostartNow(a);
    return s;
}

// Relaunched apps should not open "in your face". Per app hush learns what its window does:
//   hidden   = no window showed up last time; still watched 15 s, a window that shows anyway is handled and re-learned
//   tray     = a close request hides it to the tray (WhatsApp, Phone Link): send that
//   minimize = a close request quits it: relaunch once more and minimize without focus
Task HideWindows(List<AppEntry> apps) =>
    OperatingSystem.IsWindows() ? Task.WhenAll(apps.Where(a => a.Service is null).Select(HideWindow)) : Task.CompletedTask;

async Task HideWindow(AppEntry app)
{
    if (!OperatingSystem.IsWindows()) return;
    var watch = Stopwatch.StartNew();
    var settle = TimeSpan.FromSeconds(15);
    var window = await WindowsHost.WaitForWindow(app.Name, settle);
    if (window == 0) { app.StartsAs ??= "hidden"; return; } // a known app that was just slow keeps its value
    // A window after all (also from an app learned as hidden): close or minimize it, and learn which one works.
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

// No access (a service running as another user) counts as still running: it gets the kill, which warns.
static bool Exited(Process p)
{
    try { return p.HasExited; } catch (System.ComponentModel.Win32Exception) { return false; }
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
// Services are not killed (Windows refuses, and may restart them): they get sc stop, run by FlushServices.
void StopAll(List<AppEntry> apps, TimeSpan timeout)
{
    foreach (var app in apps.Where(a => a.Service is not null && IsRunning(a.Name)))
        if (OperatingSystem.IsWindows()) WindowsHost.QueueService(Store.ScCommand("stop", app.Service!));
    apps = apps.Where(a => a.Service is null).ToList();
    var asked = new List<(AppEntry App, Process[] Procs)>();
    foreach (var app in apps)
    {
        var procs = Process.GetProcessesByName(app.Name);
        var ask = app.Stop == "close" || (app.Stop == "auto" && app.ClosesGracefully != false);
        if (win && procs.Length > 0 && ask) asked.Add((app, procs));
        else foreach (var p in procs) p.Dispose();
    }

    if (OperatingSystem.IsWindows() && asked.Count > 0)
    {
        WindowsHost.CloseGracefully(asked.Select(a => a.Procs), timeout);
        foreach (var (app, procs) in asked)
        {
            if (app.Stop == "auto") app.ClosesGracefully = procs.All(Exited);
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
    var s = Load();
    Console.WriteLine($"State: {(s.Off ? "apps disabled" : "apps enabled")}   timeout: {Store.FormatDuration(s.TimeoutMs)}   ({Store.File})");
    if (s.Apps.Count == 0) { Console.WriteLine("List is empty. Add an app with: hush add <path|processname|pid|servicename>"); return 0; }
    Console.WriteLine($"{"ID",-4} {"NAME",-28} {"RUNNING",-8} {"AUTOSTART",-10} {"STOP",-11} {"START",-9} PATH");
    foreach (var a in s.Apps)
    {
        var running = Process.GetProcessesByName(a.Name);
        var stop = a.Service is not null ? "service" : a.Stop != "auto" ? a.Stop
            : "auto:" + a.ClosesGracefully switch { true => "close", false => "kill", null => "?" };
        Console.WriteLine($"{a.Id,-4} {a.Name,-28} {(running.Length > 0 ? "yes" : "no"),-8} {(a.AutostartOn == true ? "on" : "off"),-10} {stop,-11} {a.StartsAs ?? "?",-9} {a.Aumid ?? a.Path}");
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

    proc ??= Process.GetProcessesByName(name).FirstOrDefault();
    var running = proc is not null;
    string? aumid = null;
    if (proc is not null)
    {
        using (proc)
        {
            path ??= win ? WindowsHost.ExePath(proc) : LinuxHost.ExePath(proc);
            if (win) aumid = WindowsHost.Aumid(proc);
        }
    }

    // A service: by its exe, or by service name when no such process or file exists (hush add WavesSysSvc).
    string? service = null;
    if (OperatingSystem.IsWindows() && WindowsHost.FindService(running || path is not null ? null : arg, path, name) is { } svc)
    {
        if (svc.Start is null or "disabled") return Fail($"{svc.Name} is a disabled service; hush only lists services that can start.");
        (service, path, name, aumid) = (svc.Name, svc.Exe, Path.GetFileNameWithoutExtension(svc.Exe), null);
    }
    else if (!running && path is null) Warn($"{name} is not running and no path was given; hush can stop it but not restart it.");

    var s = Load();
    if (s.Apps.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } dup)
        return Fail($"{name} is already on the list as '{dup.Id}'.");

    var app = new AppEntry { Id = Store.NewId(name, s.Apps.Select(a => a.Id)), Name = name, Path = path, Aumid = aumid, Service = service };
    Record(app);
    app.AutostartOn = HasAutostartNow(app); // before Silence turns it off
    s.Apps.Add(app);
    Store.Save(s);
    Console.WriteLine($"Added {app.Id}  {app.Name}  autostart {OnOff(app)}  {Describe(app)}");
    if (s.Off)
    {
        Silence(s, [app]);
        Console.WriteLine("Apps are off, so its autostart is turned off and it is stopped.");
    }
    return 0;
}

int Remove(string pattern, bool yes)
{
    var s = Load();
    if (Pick(s, pattern, "Remove", yes) is not { } apps) return 1;
    var launched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var started = new List<AppEntry>();
    foreach (var app in apps)
    {
        if (s.Off && Restore(app, launched, removing: true)) started.Add(app); // give it back its autostart and restart it
        s.Apps.Remove(app);
        Console.WriteLine($"Removed {app.Id}  {app.Name}");
    }
    FlushServices();
    Store.Save(s);
    HideWindows(started).Wait();
    return 0;
}

int SetStop(string[] a, bool yes)
{
    if (a.Length != 2 || a[1].ToLowerInvariant() is not ("close" or "kill" or "auto"))
        return Fail("Usage: hush stop <id|name|pattern> close|kill|auto");
    var s = Load();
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

// on/off: apps on = applied now (on also starts the app); apps off = applied at the next on.
// record: look again how the app starts at login (after you turned that on in the app) and keep it.
// add: give an app without any autostart a Run value (Linux: a .desktop file), then as on.
int SetAutostart(string[] a, bool yes)
{
    var mode = a.Length == 2 ? a[1].ToLowerInvariant() : "";
    if (mode is not ("on" or "off" or "record" or "add"))
        return Fail("Usage: hush autostart <id|name|pattern> on|off|record|add");
    var s = Load();
    if (Pick(s, a[0], $"Autostart {mode} for", yes) is not { } apps) return 1;
    var launched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var started = new List<AppEntry>();
    var failed = false;
    foreach (var app in apps)
    {
        if (mode == "record") { failed |= !RecordAutostart(s, app); continue; }
        if (mode == "add" && !AddAutostart(app)) { failed = true; continue; }
        var on = mode != "off";
        // On means on in Windows too: without a login entry there is nothing to turn on.
        var entries = FindAutostart(app);
        if (on && entries.Count == 0)
        {
            Console.Error.WriteLine($"{app.Id}  {app.Name}: no autostart entry found (Run key, Startup folder, Store startup task). "
                + $"Turn it on in the app and run: hush autostart {app.Id} record. Or use: hush autostart {app.Id} add.");
            failed = true;
            continue;
        }
        app.AutostartOn = on;
        Console.WriteLine($"{app.Id}  {app.Name}: autostart = {(on ? "on" : "off")}{(s.Off ? ", from the next hush on" : "")}");
        if (s.Off)
        {
            if (mode == "add") Silence(s, [app]); // the new Run value is turned off until on
            continue;
        }
        foreach (var e in entries)
            Try($"{app.Name}: autostart '{EntryName(e)}'", () =>
            {
                if (!on) { if (OperatingSystem.IsWindows()) WindowsHost.Disable(e); else LinuxHost.Disable(e); return; }
                var now = CurrentValue(e);
                e.Previous = Store.IsOn(e.Kind, now) ? now : OnValue(app, e.Kind); // an on value stays as it is (delayed start)
                if (OperatingSystem.IsWindows()) WindowsHost.Restore(e); else LinuxHost.Restore(e);
            });
        if (on && !IsRunning(app.Name) && Start(app, launched)) started.Add(app);
    }
    FlushServices();
    Store.Save(s);
    HideWindows(started).Wait();
    Store.Save(s); // learned start behaviour
    return failed ? 1 : 0;
}

// Finds how the app starts at login now, and keeps its login command (switches and all) to start it with.
// Also notices that an app already on the list is a service (an entry from before service support).
List<AutostartEntry> Record(AppEntry app)
{
    if (OperatingSystem.IsWindows() && app.Service is null
        && WindowsHost.FindService(null, app.Path, app.Path is null ? app.Name : null) is { Start: not (null or "disabled") } svc)
        (app.Service, app.Path) = (svc.Name, svc.Exe);
    var found = FindAutostart(app);
    app.Command = found.FirstOrDefault(e => e.Command is not null)?.Command ?? app.Command;
    if (OperatingSystem.IsWindows() && app.Service is not null && WindowsHost.StartType(app.Service) is "auto" or "delayed")
        app.ServiceStart = WindowsHost.StartType(app.Service);
    return found;
}

// The value that turns an entry on; for a service its own recorded start type, so a delayed service stays delayed.
static string? OnValue(AppEntry app, string kind) =>
    kind == "service" && app.ServiceStart is not null ? app.ServiceStart : Store.OnValue(kind);

bool RecordAutostart(State s, AppEntry app)
{
    var found = Record(app);
    if (found.Count == 0)
    {
        Console.Error.WriteLine($"{app.Id}  {app.Name}: no autostart found. Turn on the app's own 'start with Windows' setting "
            + $"and record again, or use: hush autostart {app.Id} add.");
        return false;
    }
    app.AutostartOn = app.Autostart.Any(e => Store.IsOn(e.Kind, e.Previous)) || found.Any(e => Store.IsOn(e.Kind, CurrentValue(e)));
    Console.WriteLine($"{app.Id}  {app.Name}: autostart {OnOff(app)}  {Describe(app)}");
    if (s.Off) Silence(s, [app]); // apps are off: a newly found entry is turned off at once
    return true;
}

bool AddAutostart(AppEntry app)
{
    var error = app.Service is not null ? $"a service starts through its start type; use: hush autostart {app.Id} on"
        : FindAutostart(app).Count > 0 ? $"it has an autostart entry already; use: hush autostart {app.Id} on (or record)"
        : app.Aumid is null && app.Path is null ? "no path known; remove it and add it again with: hush add <path>"
        : null;
    if (error is not null) { Console.Error.WriteLine($"{app.Id}  {app.Name}: {error}"); return false; }
    var command = app.Aumid is not null ? $@"explorer.exe shell:AppsFolder\{app.Aumid}" : $"\"{app.Path}\"";
    if (!Try($"{app.Name}: add autostart", () =>
        { if (OperatingSystem.IsWindows()) WindowsHost.AddAutostart(app, command); else LinuxHost.AddAutostart(app, command); }))
        return false;
    Console.WriteLine($"{app.Id}  {app.Name}: autostart added: {command}");
    return true;
}

static string OnOff(AppEntry app) => app.AutostartOn == true ? "on" : "off";

string Describe(AppEntry app) =>
    app.Service is not null ? $"service {app.Service} ({(OperatingSystem.IsWindows() ? WindowsHost.StartType(app.Service) : null) ?? "?"})"
    : app.Command ?? app.Aumid ?? app.Path ?? "";

int SetTimeout(string arg)
{
    var s = Load();
    if (arg.Length == 0) { Console.WriteLine($"timeout: {Store.FormatDuration(s.TimeoutMs)}"); return 0; }
    if (Store.ParseDuration(arg) is not { } t || t.TotalMilliseconds is < 0 or > int.MaxValue)
        return Fail("Usage: hush timeout <300ms|5s|1m|2h>");
    s.TimeoutMs = (int)t.TotalMilliseconds;
    Store.Save(s);
    Console.WriteLine($"timeout: {Store.FormatDuration(s.TimeoutMs)}");
    return 0;
}

// Apps whose id or name matches the pattern (* and ? wildcards, case-insensitive).
// More than one match asks for confirmation unless --yes was given. Null = nothing to do.
List<AppEntry>? Pick(State s, string pattern, string verb, bool yes)
{
    var hits = s.Apps.Where(a => Store.Matches(pattern, a.Id) || Store.Matches(pattern, a.Name)
        || (a.Service is not null && Store.Matches(pattern, a.Service))).ToList();
    if (hits.Count == 0) { Fail($"'{pattern}' matches nothing on the list. See: hush list"); return null; }
    if (hits.Count == 1 || yes) return hits;
    foreach (var a in hits) Console.WriteLine($"  {a.Id,-4} {a.Name}");
    Console.Write($"{verb} these {hits.Count} apps? [y/N] ");
    if (Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes") return hits;
    Console.WriteLine("Cancelled. Add --yes to skip this question.");
    return null;
}

// Before toggle turns apps on: a question that answers yes by itself after 5 s.
// Message box: Cancel or ESC stops it. Console: N or ESC stops it, Y or Enter goes on at once.
bool ConfirmOn(int count)
{
    var text = $"This will turn on all {count} apps on the hush list with autostart on. Continue?";
    if (!prompt && !(win ? WindowsHost.HasConsole() : LinuxHost.HasConsole()))
        return !OperatingSystem.IsWindows() || WindowsHost.Confirm(text + "\n\n(Continues by itself in 5 seconds.)", 5000);
    if (Console.IsInputRedirected) return true; // a script can't answer
    Console.Write(text + " [Y/n] (yes in 5s) ");
    var until = DateTime.UtcNow.AddSeconds(5);
    while (DateTime.UtcNow < until)
    {
        if (!Console.KeyAvailable) { Thread.Sleep(50); continue; }
        var key = Console.ReadKey(intercept: true).Key;
        if (key is ConsoleKey.N or ConsoleKey.Escape) { Console.WriteLine("n"); Console.WriteLine("Cancelled."); return false; }
        if (key is ConsoleKey.Y or ConsoleKey.Enter) break;
    }
    Console.WriteLine("y");
    return true;
}

bool Try(string what, Action action)
{
    try { action(); return true; }
    catch (UnauthorizedAccessException) { Warn($"{what}: needs admin, skipped"); return false; }
    catch (Exception ex) { Warn($"{what}: {ex.Message}"); return false; }
}

// Terminal and prompt only: a shortcut start shows nothing, the shortcut icon shows the state.
int Say(string message)
{
    if (prompt || (win ? WindowsHost.HasConsole() : LinuxHost.HasConsole())) Console.WriteLine(message);
    return 0;
}

void Warn(string message) => Console.Error.WriteLine("warning: " + message);

int Fail(string message) { Console.Error.WriteLine(message); return 1; }

partial class Program
{
    const string Usage = """
        hush - stop background apps and their autostart with one click, start them again with the next.

          hush                   open this prompt (also: hold SHIFT while starting hush, whatever the command)
          hush toggle            apps off if on; if off, asks first and turns them on after 5 s unless you say no
          hush off | on          explicit; safe to run twice. off again stops listed apps that are running
          hush status            show whether apps are on or off
          hush list              show the apps on the list
          hush add <path|processname|pid|servicename>
                                 a Windows service is recognised; a disabled one is refused
                                 apps off: its autostart is turned off and it is stopped right away
          hush remove <id|name|pattern>
                                 if apps are off, the app gets its autostart back and restarts
          hush autostart <id|name|pattern> on|off|record|add
                                 on = "hush on" starts the app and turns its autostart back on; off = both stay off.
                                 Set when the app is added, from its autostart at that moment. Apps on: applied now.
                                 record = look again how the app starts at login and keep its exact command.
                                 add = give an app without autostart a Run value, then on.
          hush stop <id|name|pattern> close|kill|auto
                                 how to stop an app: ask it to close first (waits up to the timeout),
                                 kill at once, or auto (default): try asking, remember what worked
          hush timeout [300ms|5s|1m|2h]
                                 time all apps together get to close before the kill (default 5s)
          hush install           copy to a fixed folder, add it to PATH, create the desktop shortcut
          hush uninstall         turn apps back on, remove shortcut, PATH entry, list and exe

        Patterns: * = anything, ? = one character, matched against id and name ("*" = all apps, "*one*").
        More than one match asks for confirmation; -y or --yes skips it. Quote patterns in bash: '*'.
        Commands work with or without dashes: "hush off" = "hush --off".
        """;
}
