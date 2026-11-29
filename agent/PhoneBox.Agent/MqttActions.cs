namespace PhoneBox.Agent;

/// <summary>What became of a publish on the live connection. The topic and the payload are never part of it.</summary>
public enum MqttPublishResult { Sent, NotConnected, Refused }

/// <summary>
/// MQTT publish actions sent from the phone (#732): <c>POST /api/mqtt/action/{id}?widget=pageId/widgetId</c>, with
/// <c>&amp;value=</c> for a slider. The phone sends an id and nothing else of the message: the topic, the payloads, the QoS
/// and the retain flag are set on the computer. An action runs only for the asking MQTT widget, on an enabled page that
/// phone shows, when that widget lists it and has its control option on (off by default), the way
/// <see cref="SteamLibrary.LaunchAllowed"/> checks a game.
/// </summary>
public static class MqttActions
{
    /// <summary>The action ids an MQTT widget lists in its "actions" option (separated by commas).</summary>
    internal static IEnumerable<string> Listed(WidgetConfig w) =>
        (w.Str("actions") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal);

    private static bool Controls(WidgetConfig w) => w.Type == "mqtt" && w.Bool("control") == true;

    /// <summary>
    /// Whether the asking widget ("pageId/widgetId", see <see cref="PanelWidgets.Find"/>) is an MQTT widget on an enabled page
    /// this phone shows, with its control option on, that lists this action. No other widget counts: another phone's
    /// widget, or another widget listing the same action, decides nothing for this one.
    /// </summary>
    internal static bool Allowed(AgentConfig cfg, string? deviceId, string? widget, string id) =>
        PanelWidgets.Find(cfg, deviceId, widget, "mqtt") is { } w && Controls(w) && Listed(w).Contains(id, StringComparer.Ordinal);

    /// <summary>
    /// What the phone needs to draw the actions of the widgets it shows: only the actions such a widget lists with its
    /// control option on, and of each only the id, the name, the kind, whether to ask first, the key of its state and a
    /// slider's range. Never the topic, the payloads, the QoS or the retain flag. Null when there are none.
    /// </summary>
    internal static object? ForPhone(MqttConfig mqtt, IEnumerable<WidgetConfig> widgets)
    {
        var wanted = widgets.Where(Controls).SelectMany(Listed).ToHashSet(StringComparer.Ordinal);
        var shown = mqtt.Actions.Where(a => wanted.Contains(a.Id!)).Select(a => new
        {
            a.Id, a.Name, a.Kind, a.AskFirst, a.StateKey,
            Range = a.Range is { } r ? new { r.Min, r.Max, r.Step } : null,
        }).ToList();
        return shown.Count > 0 ? shown : null;
    }

    /// <summary>A refusal: the HTTP status, a code the phone translates, and the agent's own words (never a topic or a payload).</summary>
    public sealed record Refusal(int Status, string Code, string Error);

    private static readonly Refusal NotAllowed = new(StatusCodes.Status403Forbidden, "not-allowed", "This action is not on an MQTT widget that may control it.");
    private static readonly Refusal TakesNoValue = new(StatusCodes.Status400BadRequest, "value", "This action takes no value.");
    private static readonly Refusal NeedsValue = new(StatusCodes.Status400BadRequest, "value", "This action needs a value.");
    private static readonly Refusal StateUnknown = new(StatusCodes.Status409Conflict, "state-unknown", "The state of this toggle is not known yet.");
    private static readonly Refusal NotConnected = new(StatusCodes.Status409Conflict, "not-connected", "MQTT is not connected.");
    private static readonly Refusal NotTaken = new(StatusCodes.Status502BadGateway, "refused", "The broker did not take the message.");
    private static readonly Refusal TooFast = new(StatusCodes.Status429TooManyRequests, "rate", $"At most {ValueRateGate.PerSecond} messages a second for one action.");

    /// <summary>
    /// The message an action publishes. A button sends its payload; a toggle sends "off" when its state is on and "on"
    /// otherwise; a slider sends its payload with the checked number in place of {value}.
    /// </summary>
    internal static (string? Payload, Refusal? Refused) PayloadFor(MqttAction a, string? value, PushStore? push)
    {
        if (a.Kind == MqttAction.Slider)
        {
            if (value is null) return (null, NeedsValue);
            if (ShortcutValues.Clamp(a.Range!, value, out var number) is { } refusal) return (null, new(StatusCodes.Status400BadRequest, "value", refusal));
            return (a.Payload!.Replace(ShortcutValues.Placeholder, number, StringComparison.Ordinal), null);
        }
        if (value is not null) return (null, TakesNoValue);
        if (a.Kind == MqttAction.Toggle)
        {
            // one read for both questions: a value that expires in between must not read as "off" and send "on"; and a state
            // that is not there is not "off" either: guessing could send "on" to a lock that is open already, or open it
            if (push?.Get(a.StateKey!) is not { } state) return (null, StateUnknown);
            return (Shortcuts.DataIsOn(state.Data) ? a.PayloadOff : a.Payload, null);
        }
        return (a.Payload, null);
    }

    /// <summary>The whole check and the publish: the asking widget, the action, its payload, the rate, then the broker.</summary>
    /// <returns>Null when the broker took it, or why not.</returns>
    public static async Task<Refusal?> RunAsync(AgentConfig cfg, string? deviceId, string? widget, string id, string? value, PushStore? push,
        Func<MqttAction, string, CancellationToken, Task<MqttPublishResult>> publish, ValueRateGate gate, CancellationToken ct)
    {
        if (!Allowed(cfg, deviceId, widget, id) || cfg.Mqtt.Actions.FirstOrDefault(a => a.Id == id) is not { } action) return NotAllowed;
        var (payload, refused) = PayloadFor(action, value, push);
        if (refused is not null) return refused;
        // the same limit as a shortcut's values, under a name of its own so an action and a shortcut never share one
        if (!gate.TryTake("mqtt:" + id)) return TooFast;
        return await publish(action, payload!, ct) switch
        {
            MqttPublishResult.Sent => null,
            MqttPublishResult.NotConnected => NotConnected,
            _ => NotTaken,
        };
    }
}
