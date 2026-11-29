using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PhoneBox.Agent;

/// <summary>
/// Linux: the desktop session's variables for an agent started before the session was up. The systemd user service is
/// wanted by default.target, which is reached before KDE Plasma or GNOME start their compositor and import
/// WAYLAND_DISPLAY, DISPLAY and the rest into the user manager (Plasma 6: about half a second later). Started that early,
/// the agent saw neither display: Wayland was taken for X11 (keys through xdotool, the screen off through xset, no
/// "app in front" from KWin) until it was restarted. This looks at the user manager's environment for the first minutes
/// and takes the session's variables that the agent's own environment lacks, so its checks and the programs it starts
/// see them. Nothing is replaced, and nothing is done once a display is known.
/// </summary>
internal sealed class SessionEnvironment(ILogger<SessionEnvironment> log) : BackgroundService
{
    /// <summary>The session's variables taken over (only the missing ones).</summary>
    internal static readonly string[] Keys =
    [
        "WAYLAND_DISPLAY", "DISPLAY", "XAUTHORITY", "XDG_CURRENT_DESKTOP", "XDG_SESSION_TYPE", "XDG_SESSION_DESKTOP",
        "DESKTOP_SESSION", "KDE_FULL_SESSION", "KDE_SESSION_VERSION", "GNOME_SETUP_DISPLAY",
    ];

    /// <summary>How long the agent waits for a session to appear (a login that is slow, or none at all).</summary>
    internal static readonly TimeSpan WaitFor = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    /// <summary>Whether no display is known yet.</summary>
    internal static bool NoDisplay(Func<string, string?> env) =>
        env("WAYLAND_DISPLAY") is not { Length: > 0 } && env("DISPLAY") is not { Length: > 0 };

    /// <summary>
    /// Takes from <paramref name="shown"/> (<c>systemctl --user show-environment</c>: KEY=VALUE lines) the
    /// <see cref="Keys"/> the agent lacks. A value systemd had to escape (<c>$'…'</c>) or with a control character is
    /// left alone. Returns the names taken.
    /// </summary>
    internal static List<string> Adopt(string? shown, Func<string, string?> get, Action<string, string> set)
    {
        var taken = new List<string>();
        foreach (var raw in (shown ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq];
            var value = line[(eq + 1)..];
            if (!Keys.Contains(key) || get(key) is { Length: > 0 }) continue;
            if (value.Length == 0 || value.StartsWith("$'", StringComparison.Ordinal) || value.Any(char.IsControl)) continue;
            set(key, value);
            taken.Add(key);
        }
        return taken;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || !NoDisplay(Environment.GetEnvironmentVariable)) return;
        var until = DateTime.UtcNow + WaitFor;
        while (!ct.IsCancellationRequested && DateTime.UtcNow < until)
        {
            var taken = Adopt(Sh.Run("systemctl", "--user", "show-environment"), Environment.GetEnvironmentVariable,
                (k, v) => Environment.SetEnvironmentVariable(k, v));
            if (!NoDisplay(Environment.GetEnvironmentVariable))
            {
                log.LogInformation("desktop session found after the agent started: took {Vars} from the user manager", string.Join(", ", taken));
                return;
            }
            try { await Task.Delay(Every, ct); } catch (OperationCanceledException) { return; }
        }
        if (!ct.IsCancellationRequested) log.LogInformation("no desktop session (no Wayland or X11 display) in the user manager");
    }
}
