using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// Linux: the games Heroic Games Launcher (Epic through Legendary, GOG) and Lutris installed, read from the launchers'
/// own records only; no drive is walked. They start only through the launcher's own address
/// (<c>heroic://launch?appName=…&amp;runner=…</c>, <c>lutris:rungameid/&lt;id&gt;</c>), handed to <c>xdg-open</c>, so no
/// program the agent picked is run.
/// </summary>
public sealed partial class OtherGames
{
    /// <summary>The largest launcher record read (a library of a few thousand games is far smaller).</summary>
    private const int MaxRecordBytes = 16 << 20;
    /// <summary>How long <c>lutris --list-games</c> may take; it runs only when the list is read again.</summary>
    internal const int LutrisTimeoutMs = 15_000;

    private static (string Name, Func<IEnumerable<Found>> Read)[] LinuxLaunchers()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c ? c : Path.Combine(home, ".config");
        // the AppImage / package and the Flatpak keep their records apart
        var native = Path.Combine(config, "heroic");
        var flatpak = Path.Combine(home, ".var", "app", HeroicFlatpak, "config", "heroic");
        return
        [
            ("heroic", () => FromHeroic(native).Concat(FromHeroic(flatpak, flatpak: true))),
            ("lutris", () => RunLutris() is { } list ? FromLutris(list.Json, flatpak: list.Flatpak) : []),
        ];
    }

    /// <summary>
    /// Heroic's installed Epic games (<c>legendaryConfig/legendary/installed.json</c>, Legendary's own record: app name →
    /// title, install path, DLC) and GOG games (<c>gog_store/installed.json</c>: {"installed": [appName, install_path…]},
    /// named by the game's own goggame-&lt;id&gt;.info, else its folder). No record: Heroic or that store is not set up.
    /// A record that can't be read fails the look, so the last games found stay (<see cref="Collect"/>).
    /// </summary>
    internal static IEnumerable<Found> FromHeroic(string dir, Func<string, bool>? isLink = null, bool flatpak = false)
    {
        // the copy that listed the game starts it (Launch): the AppImage and the Flatpak keep separate libraries
        var source = flatpak ? "heroic-flatpak" : "heroic";
        var games = new List<Found>();
        if (Record(Path.Combine(dir, "legendaryConfig", "legendary", "installed.json")) is { } epic)
        {
            using var doc = JsonDocument.Parse(epic);
            // anything but an object is not Legendary's record: the look fails, so the last games stay
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Legendary's installed.json is not an object");
            foreach (var entry in doc.RootElement.EnumerateObject())
                {
                    var g = entry.Value;
                    if (g.ValueKind != JsonValueKind.Object || Flag(g, "is_dlc")) continue;
                    var app = Text(g, "app_name") ?? entry.Name;
                    if (!LauncherId().IsMatch(app) || Text(g, "install_path") is not { Length: > 0 } path || !Usable(path, isLink)) continue;
                    var title = Text(g, "title") is { Length: > 0 } t ? t : Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                    games.Add(new Found(IdOf(path), title, source, path, null, HeroicUrl(app, "legendary")));
                }
        }
        if (Record(Path.Combine(dir, "gog_store", "installed.json")) is { } gog)
        {
            using var doc = JsonDocument.Parse(gog);
            // a new store is {} (no "installed" yet: no games); any other shape fails the look
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Heroic's GOG installed.json is not an object");
            var hasList = doc.RootElement.TryGetProperty("installed", out var list);
            if (hasList && list.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Heroic's GOG \"installed\" is not a list");
            if (hasList)
                foreach (var g in list.EnumerateArray())
                {
                    if (g.ValueKind != JsonValueKind.Object || Flag(g, "is_dlc")) continue;
                    if (Text(g, "appName") is not { } app || !LauncherId().IsMatch(app)
                        || Text(g, "install_path") is not { Length: > 0 } path || !Usable(path, isLink)) continue;
                    games.Add(new Found(IdOf(path), GogName(path, app), source, path, null, HeroicUrl(app, "gog")));
                }
        }
        return games;
    }

    internal static string HeroicUrl(string app, string runner) =>
        $"heroic://launch?appName={Uri.EscapeDataString(app)}&runner={runner}";

    /// <summary>A GOG game's name from its goggame-&lt;id&gt;.info (JSON, "name"), else its folder's name.</summary>
    private static string GogName(string dir, string app)
    {
        try
        {
            var info = Path.Combine(dir, $"goggame-{app}.info");
            if (File.Exists(info) && new FileInfo(info).Length < 1 << 20)
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(info));
                if (doc.RootElement.ValueKind == JsonValueKind.Object && Text(doc.RootElement, "name") is { Length: > 0 } name) return name;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
    }

    /// <summary>
    /// Lutris's installed games from <c>lutris --list-games --installed --json</c>: id, name, runner and folder. Games
    /// Lutris runs through Steam are left out (the widget lists Steam's games itself), and so are games without a folder
    /// here. Null output: Lutris is not installed.
    /// </summary>
    internal static IEnumerable<Found> FromLutris(string? json, Func<string, bool>? isLink = null, bool flatpak = false)
    {
        if (json is null) return [];
        var source = flatpak ? "lutris-flatpak" : "lutris";
        // Lutris may print a line or two before the list
        var start = json.IndexOf('[');
        if (start < 0) throw new InvalidDataException("Lutris did not list its games");
        var games = new List<Found>();
        using var doc = JsonDocument.Parse(json[start..]);
        foreach (var g in doc.RootElement.EnumerateArray())
        {
            if (g.ValueKind != JsonValueKind.Object || !g.TryGetProperty("id", out var idValue) || !idValue.TryGetInt64(out var id) || id <= 0) continue;
            if (string.Equals(Text(g, "runner"), "steam", StringComparison.OrdinalIgnoreCase)) continue;
            if (Text(g, "name") is not { Length: > 0 } name || Text(g, "directory") is not { Length: > 0 } dir || !Usable(dir, isLink)) continue;
            games.Add(new Found(IdOf(dir), name, source, dir, null, $"lutris:rungameid/{id}"));
        }
        return games;
    }

    /// <summary>Lutris's list (its own command, or its Flatpak's), or null when Lutris is not installed. A list it
    /// could not give fails the look, so the last games found stay.</summary>
    private const string HeroicFlatpak = "com.heroicgameslauncher.hgl", LutrisFlatpak = "net.lutris.Lutris";

    private static (string Json, bool Flatpak)? RunLutris()
    {
#if WINDOWS
        return null;
#else
        if (LutrisCommand(flatpak: false) is not { } command)
        {
            if (LutrisCommand(flatpak: true) is not { } inFlatpak) return null;
            command = inFlatpak;
        }
        var json = Sh.RunWithTimeout(LutrisTimeoutMs, command[0], [.. command[1..], "--list-games", "--installed", "--json"])
            ?? throw new IOException("lutris did not answer");
        return (json, command[0] != Sh.Which("lutris"));
#endif
    }

    /// <summary>The native Lutris, or its Flatpak: the same one lists the games and starts them.</summary>
    private static string[]? LutrisCommand(bool flatpak)
    {
#if WINDOWS
        return null;
#else
        if (!flatpak) return Sh.Which("lutris") is { } lutris ? [lutris] : null;
        return Sh.Which("flatpak") is { } fp && FlatpakInstalled(LutrisFlatpak) ? [fp, "run", "--command=lutris", LutrisFlatpak] : null;
#endif
    }

    private static bool FlatpakInstalled(string app)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return File.Exists(Path.Combine("/var/lib/flatpak/exports/share/applications", app + ".desktop"))
            || File.Exists(Path.Combine(home, ".local", "share", "flatpak", "exports", "share", "applications", app + ".desktop"));
    }

    /// <summary>
    /// The address handed to the system, always as one argument and never through a shell. On Linux to the copy of the
    /// launcher that listed the game, since a native and a Flatpak copy keep separate libraries: a Flatpak's through
    /// <c>flatpak run</c>, the native Lutris itself, and the native Heroic through <c>xdg-open</c> (its AppImage registers
    /// the handler). Elsewhere to the shell's URL handler, as before.
    /// </summary>
    internal static ProcessStartInfo UrlStart(string url, string? source = null, Func<string, string?>? which = null)
    {
        if (!OperatingSystem.IsLinux()) return new ProcessStartInfo { FileName = url, UseShellExecute = true };
#if WINDOWS
        which ??= _ => null;
#else
        which ??= Sh.Which;
#endif
        string[] command = source switch
        {
            "heroic-flatpak" when which("flatpak") is { } fp => [fp, "run", HeroicFlatpak],
            "lutris-flatpak" when which("flatpak") is { } fp => [fp, "run", LutrisFlatpak],
            "lutris" when which("lutris") is { } lutris => [lutris],
            _ => ["xdg-open"],
        };
        var start = new ProcessStartInfo(command[0]) { UseShellExecute = false, WorkingDirectory = AppPaths.NeutralCwd };
        foreach (var a in command[1..]) start.ArgumentList.Add(a);
        start.ArgumentList.Add(url);
        return start;
    }

    /// <summary>A launcher's record, or null when it isn't there (the launcher or store is not set up).</summary>
    private static string? Record(string path)
    {
        // opened rather than checked: a folder that can't be searched (no permission) makes FileInfo say "not there",
        // while opening it says so, and that fails the look instead of dropping the launcher's games
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length > MaxRecordBytes) throw new InvalidDataException("a launcher record is too large: " + path);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static string? Text(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Flag(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>A launcher's game id: Legendary's app names and GOG's numbers; nothing that could change the address.</summary>
    [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$")]
    private static partial Regex LauncherId();
}
