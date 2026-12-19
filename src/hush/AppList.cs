using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hush;

public sealed class AutostartEntry
{
    public string Kind { get; set; } = "";   // approved (StartupApproved value) | task (Store StartupTask) | service (start type) | desktop (Linux .desktop file)
    public string Hive { get; set; } = "";   // HKCU | HKLM, empty on Linux
    public string Key { get; set; } = "";    // registry key, service name, or .desktop file path
    public string Name { get; set; } = "";   // registry value name
    public string? Previous { get; set; }    // value before hush turned it off; null = was absent
    public string? Command { get; set; }     // how the app starts at login, used to relaunch it
}

public sealed class AppEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";   // process name without .exe
    public string? Service { get; set; }     // Windows service name; stopped, started and switched through the service manager
    public string? ServiceStart { get; set; } // auto | delayed: the start type that means on for this service, kept by add and record
    public string? Command { get; set; }     // login command as the app wrote it (OneDrive.exe /background), used to start it
    public string? Path { get; set; }
    public string? Aumid { get; set; }       // Store app id, launched via shell:AppsFolder
    public bool? AutostartOn { get; set; }   // hush on starts it and turns its autostart back on; null = list from before this setting
    public string Stop { get; set; } = "auto";  // auto = learn below | close = always ask first | kill = never ask
    public bool? ClosesGracefully { get; set; } // learned in auto mode: null = not tried yet; false = kill at once
    public string? StartsAs { get; set; }       // learned on relaunch: hidden | tray | minimize; null = not seen yet
    public List<AutostartEntry> Autostart { get; set; } = [];
}

public sealed class State
{
    public bool Off { get; set; }
    public int TimeoutMs { get; set; } = 5000; // how long all apps together get to close before the kill
    public List<AppEntry> Apps { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(State))]
internal partial class HushJson : JsonSerializerContext;

public static class Store
{
    // %APPDATA%\hush on Windows, ~/.config/hush on Linux
    public static string Dir => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "hush");

    public static string File => System.IO.Path.Combine(Dir, "apps.json");

    public static State Load(string? file = null)
    {
        file ??= File;
        return System.IO.File.Exists(file)
            ? JsonSerializer.Deserialize(System.IO.File.ReadAllText(file), HushJson.Default.State) ?? new()
            : new();
    }

    public static void Save(State state, string? file = null)
    {
        file ??= File;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        System.IO.File.WriteAllText(file, JsonSerializer.Serialize(state, HushJson.Default.State));
    }

    /// <summary>First 3 letters/digits of the name; on a clash the last char becomes 2..9, a..z.</summary>
    public static string NewId(string name, IEnumerable<string> taken)
    {
        var used = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
        var stem = new string(name.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).Take(3).ToArray());
        if (stem.Length == 0) stem = "app";
        if (!used.Contains(stem)) return stem;
        var head = stem.Length == 3 ? stem[..2] : stem;
        foreach (var c in "23456789abcdefghijklmnopqrstuvwxyz")
            if (!used.Contains(head + c)) return head + c;
        throw new InvalidOperationException($"No free id left for '{name}'.");
    }

    /// <summary>Wildcard match, case-insensitive: * = any run of characters, ? = one character.</summary>
    public static bool Matches(string pattern, string text) =>
        System.Text.RegularExpressions.Regex.IsMatch(text,
            "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>"300ms", "5s", "1m", "2h", "1.5s"; a bare number is seconds. Null when unreadable.</summary>
    public static TimeSpan? ParseDuration(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text.Trim().ToLowerInvariant(), @"^(\d+(?:\.\d+)?)\s*(ms|s|m|h)?$");
        if (!m.Success) return null;
        var n = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return m.Groups[2].Value switch
        {
            "ms" => TimeSpan.FromMilliseconds(n),
            "m" => TimeSpan.FromMinutes(n),
            "h" => TimeSpan.FromHours(n),
            _ => TimeSpan.FromSeconds(n),
        };
    }

    public static string FormatDuration(int ms) =>
        ms % 3_600_000 == 0 && ms > 0 ? $"{ms / 3_600_000}h"
        : ms % 60_000 == 0 && ms > 0 ? $"{ms / 60_000}m"
        : ms % 1000 == 0 ? $"{ms / 1000}s"
        : $"{ms}ms";

    /// <summary>StartupApproved value as Task Manager writes it: byte 0 = 2 (on) or 3 (off), bytes 4..11 = FILETIME when turned off.</summary>
    public static byte[] ApprovedBytes(bool on)
    {
        var b = new byte[12];
        b[0] = on ? (byte)2 : (byte)3;
        if (!on) BitConverter.TryWriteBytes(b.AsSpan(4), DateTime.UtcNow.ToFileTimeUtc());
        return b;
    }

    /// <summary>Whether a saved or current autostart value means "starts at login". Values as in <see cref="AutostartEntry.Previous"/>.</summary>
    public static bool IsOn(string kind, string? value) => kind switch
    {
        "task" => value is "2" or "4",                // 2 = on, 4 = on by policy
        "service" => value is "auto" or "delayed",
        "desktop" => !string.Equals(value?.Replace(" ", ""), "Hidden=true", StringComparison.OrdinalIgnoreCase),
        _ => value is null || IsApprovedOn(Convert.FromHexString(value)),
    };

    /// <summary>The value that turns an entry on: task State 2; no StartupApproved value or Hidden line at all.</summary>
    public static string? OnValue(string kind) => kind switch { "task" => "2", "service" => "auto", _ => null };

    /// <summary>Service start type from the registry: Start 2 = auto (delayed with DelayedAutostart=1), 3 = manual, 4 = disabled.</summary>
    public static string? StartType(int start, bool delayed) =>
        start switch { 2 => delayed ? "delayed" : "auto", 3 => "manual", 4 => "disabled", _ => null };

    /// <summary>One sc.exe call for the elevated cmd line: config (start type), stop or start.</summary>
    public static string ScCommand(string verb, string service, string? start = null)
    {
        // the line runs as admin: a name that could break out of the quotes is refused
        if (!System.Text.RegularExpressions.Regex.IsMatch(service, @"^[\w.\- ]+$"))
            throw new ArgumentException($"refusing service name '{service}'");
        return verb != "config" ? $"sc.exe {verb} \"{service}\""
            : $"sc.exe config \"{service}\" start= " + start switch
            {
                "auto" => "auto",
                "delayed" => "delayed-auto",
                "manual" => "demand",
                _ => throw new ArgumentException($"unknown start type '{start}'"),
            };
    }

    /// <summary>Odd first byte (3, 7) = turned off; even (2, 6) or missing = on.</summary>
    public static bool IsApprovedOn(byte[]? value) => value is not { Length: > 0 } || (value[0] & 1) == 0;
}
