using System.Diagnostics;

namespace Hush;

/// <summary>Linux/WSL: autostart = ~/.config/autostart/*.desktop (turned off with Hidden=true).</summary>
static class LinuxHost
{
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string Config => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData); // ~/.config
    static string Target => Path.Combine(Home, ".local", "bin", "hush");
    static string DesktopFile => Path.Combine(Home, ".local", "share", "applications", "hush.desktop");
    static string IconFile => Path.Combine(Home, ".local", "share", "icons", "hicolor", "256x256", "apps", "hush.png");

    public static List<AutostartEntry> FindAutostart(AppEntry app)
    {
        var dir = Path.Combine(Config, "autostart");
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir, "*.desktop")
            .Where(f => File.ReadLines(f).Any(l => l.StartsWith("Exec=") &&
                (l.Contains(app.Name) || (app.Path is not null && l.Contains(app.Path)))))
            .Select(f => new AutostartEntry { Kind = "desktop", Key = f })
            .ToList();
    }

    public static void Disable(AutostartEntry e)
    {
        e.Previous = Current(e);
        Write(e.Key, File.ReadAllLines(e.Key).ToList(), "Hidden=true");
    }

    /// <summary>~/.config/autostart/&lt;name&gt;.desktop that starts an app that has no autostart of its own.</summary>
    public static void AddAutostart(AppEntry app, string command)
    {
        var dir = Path.Combine(Config, "autostart");
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, app.Name + ".desktop"),
            ["[Desktop Entry]", "Type=Application", $"Name={app.Name}", $"Exec={command}"]);
    }

    public static string? Current(AutostartEntry e) => File.ReadLines(e.Key).FirstOrDefault(l => l.StartsWith("Hidden="));

    public static void Restore(AutostartEntry e) => Write(e.Key, File.ReadAllLines(e.Key).ToList(), e.Previous);

    static void Write(string file, List<string> lines, string? hidden)
    {
        lines.RemoveAll(l => l.StartsWith("Hidden="));
        if (hidden is not null)
        {
            var header = lines.FindIndex(l => l.Trim() == "[Desktop Entry]");
            lines.Insert(header + 1, hidden);
        }
        File.WriteAllLines(file, lines);
    }

    public static void Launch(AppEntry app) =>
        Process.Start(new ProcessStartInfo(app.Path ?? app.Name) { UseShellExecute = false })?.Dispose();

    public static string? ExePath(Process p)
    {
        try { return p.MainModule?.FileName; } catch { return null; }
    }

    public static bool HasConsole() => !Console.IsOutputRedirected;

    public static int Install()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
        if (Path.GetFullPath(Environment.ProcessPath!) != Target) File.Copy(Environment.ProcessPath!, Target, overwrite: true);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Target, (UnixFileMode)0b111_101_101); // 755

        Directory.CreateDirectory(Path.GetDirectoryName(IconFile)!);
        using (var icon = typeof(LinuxHost).Assembly.GetManifestResourceStream("hush.png")!)
        using (var file = File.Create(IconFile)) icon.CopyTo(file);

        Directory.CreateDirectory(Path.GetDirectoryName(DesktopFile)!);
        File.WriteAllText(DesktopFile, $"""
            [Desktop Entry]
            Type=Application
            Name=Hush toggle
            Comment=Toggle background apps
            Exec={Target} toggle
            Icon=hush
            Terminal=false
            """ + "\n");

        Console.WriteLine($"Installed {Target}");
        Console.WriteLine($"Launcher  {DesktopFile}");
        if (!(Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Contains(Path.GetDirectoryName(Target)))
            Console.WriteLine($"Note: {Path.GetDirectoryName(Target)} is not on your PATH.");
        return 0;
    }

    public static int Uninstall()
    {
        foreach (var f in new[] { DesktopFile, IconFile, Target }) File.Delete(f); // Linux can delete a running exe
        if (Directory.Exists(Store.Dir)) Directory.Delete(Store.Dir, recursive: true);
        Console.WriteLine("hush uninstalled.");
        return 0;
    }
}
