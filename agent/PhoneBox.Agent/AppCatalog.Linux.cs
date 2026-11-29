using System.Globalization;

namespace PhoneBox.Agent;

/// <summary>
/// Linux: the applications are the launchers (.desktop files) the desktop's own menu shows: Type=Application, not
/// NoDisplay or Hidden, and shown on this desktop (OnlyShowIn / NotShowIn against XDG_CURRENT_DESKTOP). A launcher's id
/// (its file name) belongs to the first folder that has it, the user's first, as the menu does. Named in the session's
/// language when the launcher has that name (Name[es]); opened with <c>gio launch</c> on the launcher's file (no shell,
/// the launcher's own Exec line, Flatpak and Snap apps included), or KDE's <c>kioclient exec</c> without gio.
/// </summary>
public sealed partial class AppCatalog
{
    internal sealed record Launcher(string Path, string Name, string? Icon);

    /// <summary>The menu's applications in <paramref name="dirs"/> (first folder wins per launcher id).</summary>
    internal static List<Launcher> ReadLaunchers(IEnumerable<string> dirs, string? desktops, string? language, Func<string, bool>? runnable = null)
    {
        var current = (desktops ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<Launcher>();
        foreach (var dir in dirs)
        {
            List<string> files;
            // subfolders too (applications/kde4/foo.desktop): the id is the path under the folder with "/" as "-"
            try { files = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.desktop", Walk).Order(StringComparer.Ordinal).ToList() : []; }
            catch { continue; }
            foreach (var file in files)
            {
                var id = System.IO.Path.GetRelativePath(dir, file).Replace(System.IO.Path.DirectorySeparatorChar, '-');
                if (!ids.Add(id)) continue; // a user's copy (even a hidden one) replaces the system's
                try { if (ReadLauncher(file, current, language, runnable) is { } l) found.Add(l); }
                catch { }
            }
        }
        return found;
    }

    private static readonly EnumerationOptions Walk = new()
    {
        // linked launchers are the norm (Flatpak's exports, many packages' launchers): nothing is skipped for being a
        // link, and the depth bounds a folder link that loops
        RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.None,
    };

    /// <summary>The Name keys to try for a locale, as the desktop entry spec orders them: lang_COUNTRY@MODIFIER,
    /// lang_COUNTRY, lang@MODIFIER, lang ("sr_RS.UTF-8@latin" → sr_RS@latin, sr_RS, sr@latin, sr).</summary>
    internal static List<string> NameKeys(string? language)
    {
        var l = language ?? "";
        var at = l.IndexOf('@');
        var modifier = at >= 0 ? l[(at + 1)..] : "";
        var head = (at >= 0 ? l[..at] : l).Split('.')[0];
        var us = head.IndexOf('_');
        var lang = us >= 0 ? head[..us] : head;
        var country = us >= 0 ? head[(us + 1)..] : "";
        var keys = new List<string>();
        if (lang.Length == 0 || lang is "C" or "POSIX") return keys;
        if (country.Length > 0 && modifier.Length > 0) keys.Add($"{lang}_{country}@{modifier}");
        if (country.Length > 0) keys.Add($"{lang}_{country}");
        if (modifier.Length > 0) keys.Add($"{lang}@{modifier}");
        keys.Add(lang);
        return keys;
    }

    internal static Launcher? ReadLauncher(string file, IReadOnlyList<string> desktops, string? language, Func<string, bool>? runnable = null)
    {
        var info = new FileInfo(file);
        if (info.Length > 256 * 1024) return null;
        var nameKeys = NameKeys(language);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        string? name = null, icon = null, type = null, exec = null, only = null, not = null, tryExec = null;
        bool hidden = false, inEntry = false, dbus = false;
        foreach (var raw in File.ReadLines(file))
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) { if (inEntry) break; inEntry = line == "[Desktop Entry]"; continue; }
            if (!inEntry || line.Length == 0 || line[0] == '#') continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].TrimEnd();
            var value = line[(eq + 1)..].TrimStart();
            switch (key)
            {
                case "Name": name ??= Unescape(value); break;
                case "Icon": icon ??= Unescape(value); break;
                case "Type": type ??= value; break;
                case "Exec": exec ??= value; break;
                case "OnlyShowIn": only ??= value; break;
                case "NotShowIn": not ??= value; break;
                case "TryExec": tryExec ??= Unescape(value); break;
                case "NoDisplay" or "Hidden": hidden |= value.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                case "DBusActivatable": dbus = value.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                default:
                    if (key.StartsWith("Name[", StringComparison.Ordinal) && key.EndsWith(']')) names.TryAdd(key[5..^1], Unescape(value));
                    break;
            }
        }
        // a D-Bus activated app may have no Exec line: gio starts it through its bus name, which is the file's name, so
        // GLib activates it only when that name is a valid well-known bus name (else "didn't specify Exec field")
        if (hidden || type != "Application" || (exec is null && !(dbus && BusName(System.IO.Path.GetFileNameWithoutExtension(file))))) return null;
        if (!ShownOn(desktops, only, not)) return null;
        // TryExec names a program that must be there; gio refuses the launcher otherwise, so it is not listed
        if (!string.IsNullOrWhiteSpace(tryExec) && !(runnable ?? Runnable)(tryExec)) return null;
        var shown = nameKeys.Select(k => names.GetValueOrDefault(k)).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? name;
        // an escaped \n or \t is a real control character now: the tile and the log line get a space instead, and a
        // name made of control characters only is no name
        if (string.IsNullOrWhiteSpace(shown) || string.IsNullOrWhiteSpace(Printable(shown))) return null;
        return new Launcher(file, Printable(shown), string.IsNullOrWhiteSpace(icon) ? null : icon);
    }

    internal static string Printable(string name) =>
        string.Create(name.Length, name, (span, n) => { for (var i = 0; i < n.Length; i++) span[i] = char.IsControl(n[i]) ? ' ' : n[i]; });

    /// <summary>
    /// A well-known D-Bus name as GLib checks it before activating a launcher: two or more dot-separated elements, each
    /// [A-Za-z_-][A-Za-z0-9_-]*, 255 characters at most.
    /// </summary>
    internal static bool BusName(string name) => name.Length <= 255 && WellKnownBusName().IsMatch(name);

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z_-][A-Za-z0-9_-]*(\.[A-Za-z_-][A-Za-z0-9_-]*)+\z")]
    private static partial System.Text.RegularExpressions.Regex WellKnownBusName();

    /// <summary>
    /// Whether a launcher shows on this desktop, as GLib decides (g_desktop_app_info_get_show_in): the session's desktops
    /// (XDG_CURRENT_DESKTOP, in order) are tried one by one, and the first one named in OnlyShowIn shows it, or in
    /// NotShowIn hides it. When none is named, it shows unless it has an OnlyShowIn list.
    /// </summary>
    internal static bool ShownOn(IReadOnlyList<string> desktops, string? onlyShowIn, string? notShowIn)
    {
        static string[] List(string? v) => (v ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var only = List(onlyShowIn);
        var not = List(notShowIn);
        foreach (var d in desktops)
        {
            if (only.Contains(d, StringComparer.Ordinal)) return true; // exact, as GLib compares
            if (not.Contains(d, StringComparer.Ordinal)) return false;
        }
        return onlyShowIn is null;
    }

    /// <summary>
    /// A desktop entry string value with its escapes read (\s space, \n, \t, \r, \\ backslash), as the spec defines
    /// them for string and localestring values: "My\sApp" names "My App". An unknown escape is kept as it is.
    /// </summary>
    internal static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        var b = new System.Text.StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\' || i + 1 == value.Length) { b.Append(value[i]); continue; }
            var c = value[++i];
            b.Append(c switch { 's' => " ", 'n' => "\n", 't' => "\t", 'r' => "\r", '\\' => "\\", _ => "\\" + c });
        }
        return b.ToString();
    }

    /// <summary>
    /// Whether a TryExec program can run, as GLib checks it: an absolute path, or a name found on PATH, that is a file
    /// with an execute bit (a folder or a plain file of that name does not count). Only PATH is searched, as gio does with
    /// the agent's PATH, so nothing is listed that gio would refuse; with PATH unset, GLib's own default /bin:/usr/bin.
    /// </summary>
    internal static bool Runnable(string program) => Runnable(program, Environment.GetEnvironmentVariable("PATH"));

    internal static bool Runnable(string program, string? path)
    {
        if (OperatingSystem.IsWindows()) return true;
        if (System.IO.Path.IsPathRooted(program)) return Executable(program);
        if (program.Contains('/')) return false; // a relative path is not looked up
        return (path ?? "/bin:/usr/bin").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => System.IO.Path.IsPathRooted(dir) && Executable(System.IO.Path.Combine(dir, program)));
    }

    private static bool Executable(string file)
    {
        try
        {
            return !OperatingSystem.IsWindows() && File.Exists(file)
                && (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The launcher folders, the user's first (see UnixProc.DesktopDirs).</summary>
    private static IEnumerable<string> LinuxRoots() =>
#if WINDOWS
        [];
#else
        UnixProc.DesktopDirs();
#endif

    private static byte[]? LinuxIcon(string? icon) =>
#if WINDOWS
        null;
#else
        icon is null ? null : UnixProc.IconNamed(icon);
#endif

    /// <summary>How a launcher is opened: <c>gio launch</c> with its file, or <c>kioclient exec</c> (KDE) without gio.</summary>
    internal static string[]? LinuxOpenCommand(string launcher, Func<string, string?> which) =>
        which("gio") is { } gio ? [gio, "launch", launcher]
        : which("kioclient") is { } kio ? [kio, "exec", launcher]
        : which("kioclient5") is { } kio5 ? [kio5, "exec", launcher]
        : null;

    private static string Language() =>
        Environment.GetEnvironmentVariable("LC_ALL") is { Length: > 0 } all ? all
        : Environment.GetEnvironmentVariable("LC_MESSAGES") is { Length: > 0 } messages ? messages
        : Environment.GetEnvironmentVariable("LANG") ?? CultureInfo.CurrentUICulture.Name.Replace('-', '_');
}
