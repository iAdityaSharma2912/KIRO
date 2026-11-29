using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// Display brightness on KDE Plasma (6.2 and later) through PowerDevil's <c>org.kde.ScreenBrightness</c> on the session
/// bus: the same displays and levels as Plasma's own brightness slider, the laptop panel and external monitors alike
/// (DDC/CI, or KWin's own dimming where a monitor has none). Read and set with <c>busctl --user --json=short</c>, which
/// every systemd desktop has. Without Plasma (GNOME, another desktop, no session bus) nothing is listed.
/// </summary>
internal sealed partial class KdeBrightness(Func<IReadOnlyList<string>, string?> busctl)
{
    private const string Service = "org.kde.ScreenBrightness";
    private const string Root = "/org/kde/ScreenBrightness";
    /// <summary>The ids handed to the phone: "kde:" and PowerDevil's object name ("display0").</summary>
    internal const string Prefix = "kde:";
    /// <summary>SetBrightness flag: no on-screen indicator on the computer for a change made from the phone.</summary>
    private const uint SuppressIndicator = 1;

    /// <summary>The backend on Linux with busctl, or null.</summary>
    public static KdeBrightness? TryCreate() =>
        OperatingSystem.IsLinux() && Sh.Which("busctl") is not null
            ? new(args => Sh.Run("busctl", ["--user", "--json=short", .. args]))
            : null;

    /// <summary>Every display Plasma can dim, with its level in percent; empty without Plasma's brightness service.</summary>
    public IReadOnlyList<DeckMonitor> List()
    {
        var list = new List<DeckMonitor>();
        foreach (var name in Displays())
            if (Display(name) is { } d)
                list.Add(new DeckMonitor(Prefix + name, d.Label, Percent(d.Brightness, d.Max), 0, 0, 0));
        return list;
    }

    /// <summary>Sets a display listed by <see cref="List"/> to <paramref name="percent"/> of its range.</summary>
    public bool Set(string id, int percent)
    {
        if (percent is < 0 or > 100 || !id.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var name = id[Prefix.Length..];
        // only a name Plasma lists right now: the id comes from the phone and becomes part of an object path
        if (!SafeName().IsMatch(name) || !Displays().Contains(name) || Display(name) is not { Max: > 0 } d) return false;
        var level = (int)Math.Round(d.Max * percent / 100d);
        return busctl(["call", Service, Root + "/" + name, Service + ".Display", "SetBrightness", "iu",
            level.ToString(CultureInfo.InvariantCulture), SuppressIndicator.ToString(CultureInfo.InvariantCulture)]) is not null;
    }

    internal static int? Percent(int brightness, int max) =>
        max > 0 ? (int)Math.Round(Math.Clamp(brightness, 0, max) * 100d / max) : null;

    private List<string> Displays()
    {
        var json = busctl(["get-property", Service, Root, Service, "DisplaysDBusNames"]);
        return ParseNames(json);
    }

    internal static List<string> ParseNames(string? json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json ?? "");
            return doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                ? [.. data.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
                    .Where(n => SafeName().IsMatch(n))]
                : [];
        }
        catch (JsonException) { return []; }
    }

    private (string Label, int Brightness, int Max)? Display(string name) =>
        ParseDisplay(busctl(["call", Service, Root + "/" + name, "org.freedesktop.DBus.Properties", "GetAll", "s", Service + ".Display"]), name);

    /// <summary>A display's label and levels from <c>GetAll</c>'s answer: {"type":"a{sv}","data":[{"Label":{"type":"s","data":…},…}]}.</summary>
    internal static (string Label, int Brightness, int Max)? ParseDisplay(string? json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json ?? "");
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0) return null;
            var props = data[0];
            if (props.ValueKind != JsonValueKind.Object) return null;
            JsonElement? Value(string key) => props.TryGetProperty(key, out var p) && p.TryGetProperty("data", out var v) ? v : null;
            if (Value("Brightness") is not { ValueKind: JsonValueKind.Number } b || Value("MaxBrightness") is not { ValueKind: JsonValueKind.Number } m) return null;
            var label = Value("Label") is { ValueKind: JsonValueKind.String } l && l.GetString() is { Length: > 0 } text ? text : name;
            if (Value("IsInternal") is { ValueKind: JsonValueKind.True }) label += " (built-in)";
            return (label, b.GetInt32(), m.GetInt32());
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { return null; }
    }

    [GeneratedRegex("^[A-Za-z0-9_]{1,64}$")]
    private static partial Regex SafeName();
}
