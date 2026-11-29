using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>Configured control actions. Phones never supply executable paths, credentials or shell commands.</summary>
public sealed partial class ControlDeck : BackgroundService
{
    private readonly ConfigStore _config;
    private readonly ILogger<ControlDeck> _log;
    private readonly IDeckNative _native;
    private readonly Func<long> _now;
    private readonly SpotifyControl? _spotify;
    private readonly PlexControl? _plex;
    private readonly ControlTasks _tasks;
    private readonly MicrophoneLeases _ptt;
    // Serializes push-to-talk with panic, so a hold cannot begin between panic dropping the leases and muting.
    private readonly Lock _pttGate = new();
    // Microphones panic could not mute; retried until the mute lands or the user sets the device's mute state.
    private readonly HashSet<string> _panicPending = [];
    // Microphones panic or "Mics off, camera off" closed while they were open (guarded by _pttGate): "mics-on" (#645)
    // opens these again, and only these, so a microphone the user keeps muted stays muted.
    private readonly HashSet<string> _micsToReopen = [];
    // Bumped whenever panic or "Mics off" records microphones (under _pttGate), so a prune based on an older device
    // reading never removes a newer record.
    private int _micsRecorded;
    private readonly PowerConfirmations _power = new(() => Environment.TickCount64);
    private readonly SemaphoreSlim _profiles = new(1, 1);
    private readonly SemaphoreSlim _listeners = new(2, 2);
    private readonly Lock _state = new();
    private DeckAudio? _audio;
    private long _audioAt;
    private readonly Dictionary<string, (int Original, int Applied)> _duck = [];
    private int? _duckPercent;
    private readonly Dictionary<string, long> _sleep = [];
    private readonly RadioLogoCache _logos;
    private readonly Lock _radioGate = new();
    private readonly Lock _radioState = new();
    private readonly SemaphoreSlim _focusGate = new(1, 1);
    private readonly HashSet<string> _activeRadios = [];
    private string? _lastRadioId;
    private long _radioStartedAt, _radioElapsedMs;
    private Task? _hardwareJob;
    private long _hardwareAt;
    // whether the last monitor read asked the monitors for their brightness (guarded by _state)
    private bool _hardwareBrightness;
    private IReadOnlyList<DeckMonitor> _monitors = [];
    // Brightness levels set since the running monitor read began (guarded by _state): that read may have seen the monitor
    // before the set, and must not bring the old level back for the next 30 s (#360).
    private readonly Dictionary<string, int> _brightnessSet = new(StringComparer.Ordinal);
    private readonly object _brightnessGate = new();
    private IReadOnlyList<DeckItem> _plans = [], _midi = [];
    // counts the power plans shown by a selection (under _state): a read of the plans that started before one does not
    // replace what that selection showed. Selections run one at a time, so the mark is the plan set last.
    private long _plansGeneration;
    private readonly SemaphoreSlim _planGate = new(1, 1);

    private readonly PushStore? _push;
    private readonly AudioControl? _master;
    private readonly IVirtualCamera? _camera;
    public ControlDeck(ConfigStore config, AudioControl audio, MediaMonitor media, ILogger<ControlDeck> log, SpotifyControl spotify, PlexControl plex, PushStore push, ObsMonitor obs)
        : this(config, CreateNative(audio, media, log), log, null, push, audio, spotify, plex: plex, camera: obs) { }

    private static IDeckNative CreateNative(AudioControl audio, MediaMonitor media, ILogger log)
    {
#if WINDOWS
        return new WindowsDeckNative(media, log);
#else
        return new PortableDeckNative(audio, media, pulse: PulseDeckAudio.TryCreate(), brightness: KdeBrightness.TryCreate());
#endif
    }
    internal ControlDeck(ConfigStore config, IDeckNative native, ILogger<ControlDeck> log, Func<long>? now = null, PushStore? push = null, AudioControl? master = null, SpotifyControl? spotify = null, RadioLogoCache? logos = null, PlexControl? plex = null, IVirtualCamera? camera = null)
    {
        _config = config; _log = log; _push = push; _master = master; _spotify = spotify; _plex = plex; _camera = camera;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _tasks = new(config, log);
        _native = native;
        _logos = logos ?? new RadioLogoCache();
        _native.SoundStopped += OnNativeSoundStopped;
        _ptt = new(id => _native.MicrophoneMuted(id),
            (id, muted) => { try { var ok = _native.Device(id, null, muted); Invalidate(); return ok; } catch { return false; } }, () => Environment.TickCount64);
    }
    private DeckAudio Audio()
    {
        lock (_state)
        {
            if (_audio is not null && Environment.TickCount64 - _audioAt < 400) return _audio;
            _audioAt = Environment.TickCount64;
            return _audio = _native.Audio();
        }
    }
    /// <summary>The deck widgets that draw level meters. The Microphone widget is left out: Linux meters no microphone,
    /// so it would only start output meters nobody sees.</summary>
    private static readonly HashSet<string> MeterWidgets =
        new(["audio-mixer", "app-volume", "device-volume", "audio-balance", "audio-meter"], StringComparer.Ordinal);

    /// <summary>Whether an enabled page holds a widget with a level meter: only then may the phone's state request start
    /// on-demand meters (parec on Linux).</summary>
    internal static bool MetersShown(AgentConfig config) =>
        config.Widgets(enabledPagesOnly: true).Any(w => MeterWidgets.Contains(w.Type));

    /// <summary>
    /// Whether an enabled page holds a Display brightness widget: only then are the monitors asked for their brightness
    /// (DDC/CI on Windows), since some monitors and drivers blank the screen for a moment on that traffic (#902). The
    /// monitor list itself (names and modes) is read either way.
    /// </summary>
    internal static bool BrightnessShown(AgentConfig config) =>
        config.Widgets(enabledPagesOnly: true).Any(w => w.Type == "brightness");

    /// <summary>Whether a phone's state request may start meters: read now, not from a config taken before an await, so a
    /// request in flight while "Show sound levels on Linux" is turned off starts nothing.</summary>
    private bool LevelsAllowed()
    {
        var c = _config.Get();
        return c.Controls.LinuxLevels && MetersShown(c);
    }

    private DeckAudio AudioForPhone(bool wantLevels = false)
    {
        if (wantLevels) _native.WantLevels();
        // the switch is off (or no page shows meters): what a phone asked for before stops now, not after IdleMs
        else if (!LevelsAllowed()) _native.DropLevels();
        return ByApplication(Audio());
    }

    /// <summary>The application streams as the phone sees them: one per application ("application:&lt;key&gt;"), with
    /// the loudest stream's peak.</summary>
    private static DeckAudio ByApplication(DeckAudio audio)
    {
        if (!audio.Available || audio.Sessions.Count == 0) return audio;
        var defaultOutput = audio.Defaults?.GetValueOrDefault("output:1");
        var sessions = audio.Sessions
            .Where(s => s.Active || s.Pid == 0)
            .GroupBy(ApplicationKey, StringComparer.Ordinal)
            .Select(group =>
            {
                var representative = group.FirstOrDefault(s => s.DeviceId == defaultOutput) ?? group.First();
                return representative with
                {
                    Id = "application:" + group.Key,
                    Peak = group.Max(s => s.Peak),
                };
            })
            .ToArray();
        return audio with { Sessions = sessions };
    }
    private static string ApplicationKey(DeckSession session)
    {
        var name = session.Name.Trim();
        if (name.Length == 0 || name.Equals("Application", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(session.ProcessName))
            return "session:" + session.Id;
        return name.ToLowerInvariant();
    }
    private static bool MatchesApplication(DeckSession session, string value) =>
        ApplicationKey(session).Equals(value, StringComparison.OrdinalIgnoreCase)
        || session.Name.Equals(value, StringComparison.OrdinalIgnoreCase)
        || session.ProcessName?.Equals(value, StringComparison.OrdinalIgnoreCase) == true;
    private void Invalidate() { lock (_state) _audio = null; }

    private bool TryMute(string id)
    {
        try { return _native.Device(id, null, true); }
        catch (Exception ex) { _log.LogDebug(ex, "Muting {Id} failed", id); return false; }
        finally { Invalidate(); }
    }

    /// <summary>Retries the mutes panic could not apply (called with <see cref="_pttGate"/> held).</summary>
    private void RetryPanicMutes()
    {
        foreach (var id in _panicPending.ToArray())
            if (TryMute(id)) _panicPending.Remove(id);
    }

    /// <param name="levels">The phone's deck widgets ask for level meters; the desktop settings page reads the same state
    /// without them, so opening a control's options on the computer starts no on-demand meter (parec on Linux).</param>
    /// <summary>
    /// GET /api/controls/state. Only the phone's widgets that draw level meters send <c>?levels=true</c>: the settings
    /// page and the other deck widgets read the same state and must start no meter. The value is read leniently (a
    /// typed <c>bool?</c> would answer 400 to <c>levels=1</c>, and the whole deck with it): "true" or "1" asks for
    /// levels, anything else does not.
    /// </summary>
    internal static void MapState(IEndpointRouteBuilder app) =>
        app.MapGet("/api/controls/state", async (string? levels, ControlDeck deck, CancellationToken ct) =>
            Results.Json(await deck.Snapshot(ct, WantsLevels(levels))));

    /// <summary>
    /// GET /api/controls/levels: only the ids and peaks the controls state already sends (no names, no paths), for the
    /// phone's meters to move between state requests. One reading serves every phone for <see cref="LevelsCacheMs"/>, and
    /// a single reading runs at a time; on Linux it only reads the meters already running (started by the state request
    /// with "Show sound levels on Linux" on), so asking here starts nothing.
    /// </summary>
    internal static void MapLevels(IEndpointRouteBuilder app) =>
        app.MapGet("/api/controls/levels", (ControlDeck deck) => Results.Json(deck.Levels()));

    internal const int LevelsCacheMs = 100;
    private readonly Lock _levelsGate = new();
    private (long At, MeterLevels Value)? _levels;

    public sealed record MeterLevel(string Id, double Peak);
    public sealed record MeterLevels(IReadOnlyList<MeterLevel> Devices, IReadOnlyList<MeterLevel> Sessions);

    public MeterLevels Levels()
    {
        lock (_levelsGate) // a second phone waits for the reading in progress instead of starting its own
        {
            var now = _now();
            if (_levels is { } kept && now - kept.At >= 0 && now - kept.At < LevelsCacheMs) return kept.Value;
            MeterLevels value;
            try
            {
                var audio = _native.Levels();
                value = audio is { Available: true }
                    ? new([.. audio.Devices.Select(d => new MeterLevel(d.Id, Math.Round(d.Peak, 4)))],
                        [.. ByApplication(audio).Sessions.Select(x => new MeterLevel(x.Id, Math.Round(x.Peak, 4)))])
                    : new([], []);
            }
            catch (Exception ex) { _log.LogDebug(ex, "Control Deck levels failed"); value = new([], []); }
            // timed from the end of the reading: the phones that waited for a slow one share it instead of each reading again
            _levels = (_now(), value);
            return value;
        }
    }

    internal static bool WantsLevels(string? levels) =>
        levels is "1" || string.Equals(levels, "true", StringComparison.OrdinalIgnoreCase);

    public async Task<object> Snapshot(CancellationToken ct, bool levels = false)
    {
        RefreshHardware();
        var c = _config.Get();
        IReadOnlyList<DeckMedia> media = [];
        string? mediaError = null;
        try { media = await _native.Media(ct); } catch { mediaError = "Media sessions are unavailable"; }
        object[] sleep;
        lock (_state) sleep = _sleep.Select(p => (object)new { id = p.Key, at = p.Value }).ToArray();
        return new
        {
            platform = AppPaths.Os, audio = AudioForPhone(wantLevels: levels && LevelsAllowed()), media, mediaError,
            // a level read while a brightness widget was shown is not passed on once none is (the settings as they are
            // now, not as they were before the media await above)
            monitors = BrightnessShown(_config.Get()) ? _monitors : _monitors.Select(m => m with { Brightness = null }).ToArray(),
            powerPlans = _plans, midi = _midi, hardwareLoading = _hardwareJob?.IsCompleted == false,
            actions = c.Controls.Actions.Where(a => a.Enabled).Select(Describe).ToArray(),
            shortcuts = c.Shortcuts.Select(DescribeShortcut),
            profiles = c.Controls.Profiles.Select(p => new DeckItem(p.Id, p.Label, "profile")),
            allowListening = ListeningAllowed(c), allowPower = c.Controls.AllowPower,
            ducking = _duckPercent is not null,
            micsToUnmute = MicsToUnmute(),
            sleep,
        };
    }

    private void RefreshHardware()
    {
        lock (_state)
        {
            var brightness = BrightnessShown(_config.Get());
            // a brightness widget that has just been added does not wait for the next read to get its levels
            if (_hardwareJob?.IsCompleted == false
                || (Environment.TickCount64 - _hardwareAt < 30_000 && (_hardwareBrightness || !brightness))) return;
            _hardwareAt = Environment.TickCount64;
            _hardwareBrightness = brightness;
            _brightnessSet.Clear(); // the read below starts after every set so far, so it sees them
            var plansGeneration = _plansGeneration;
            _hardwareJob = Task.Run(() =>
            {
                try
                {
                    // asked again as the read starts: a widget removed in between must not start DDC/CI traffic
                    var monitors = _native.Monitors(brightness && BrightnessShown(_config.Get()));
                    lock (_state) _monitors = WithBrightnessSet(monitors);
                    var plans = _native.PowerPlans();
                    lock (_state) if (_plansGeneration == plansGeneration) _plans = plans;
                    _midi = _native.MidiPorts();
                }
                catch (Exception ex) { _log.LogDebug(ex, "Control hardware discovery failed"); }
            });
        }
    }

    /// <summary>The monitors with the brightness levels set since the running read began. Call under <c>_state</c>.</summary>
    private IReadOnlyList<DeckMonitor> WithBrightnessSet(IReadOnlyList<DeckMonitor> monitors) =>
        _brightnessSet.Count == 0 ? monitors
            : monitors.Select(m => _brightnessSet.TryGetValue(m.Id, out var level) ? m with { Brightness = level } : m).ToArray();

    /// <summary>Returns a draft for the desktop editor; saving still uses the ordinary config version check.</summary>
    public DeckProfile CaptureProfile()
    {
        var audio = _native.Audio();
        if (!audio.Available) throw new InvalidOperationException("Audio is unavailable");
        return new DeckProfile { Id = "profile-" + Guid.NewGuid().ToString("N")[..12], Label = "Audio profile",
            Defaults = audio.Defaults?.ToDictionary(p => p.Key, p => p.Value) ?? [],
            Levels = audio.Devices.Where(d => d.CanControl).Select(d => new DeckLevel("device", d.Id, d.Volume, d.Muted))
                .Concat(audio.Sessions.GroupBy(ApplicationKey, StringComparer.Ordinal).Select(g => new DeckLevel("application", g.Key, g.First().Volume, g.First().Muted))).ToList() };
    }

    public string TaskOutput(string id) => _tasks.Output(id);

    public async Task<DeckResult> Act(string kind, string? id, string? op, int? value, bool? muted, string? lease, CancellationToken ct)
    {
        id ??= ""; op ??= "";
        if (id.Length > 2048 || op.Length > 64 || lease?.Length > 64) return new(false, "Invalid control request");
        try
        {
            bool ok;
            switch (kind)
            {
                case "device":
                    if (value is null && muted is null) return new(false, "Choose a volume or mute state");
                    if (!Audio().Devices.Any(d => d.Id == id && d.CanControl) || value is < 0 or > 100) return new(false, "Audio device is unavailable");
                    if (muted is not null)
                    {
                        // the user's own mute choice replaces a pending panic mute, but only once it took effect: a
                        // failed request must leave the panic mute pending (retried, and push-to-talk refused)
                        lock (_pttGate)
                        {
                            ok = _native.Device(id, value, muted, op is "left" ? 0 : op is "right" ? 1 : null);
                            // the user's own choice also ends what "Unmute microphones" would do for this microphone
                            if (ok) { _panicPending.Remove(id); _micsToReopen.Remove(id); }
                        }
                        break;
                    }
                    ok = _native.Device(id, value, muted, op is "left" ? 0 : op is "right" ? 1 : null); break;
                case "session":
                    if (value is null && muted is null) return new(false, "Choose a volume or mute state");
                    if (value is < 0 or > 100) return new(false, "Choose a valid volume");
                    if (id.StartsWith("application:", StringComparison.Ordinal))
                    {
                        var applicationName = id["application:".Length..];
                        var sessions = Audio().Sessions
                            .Where(s => MatchesApplication(s, applicationName)).ToArray();
                        if (sessions.Length == 0) return new(false, "Application audio session ended");
                        ok = true;
                        foreach (var session in sessions)
                            ok = _native.Session(session.Id, value, muted) && ok;
                        break;
                    }
                    if (!Audio().Sessions.Any(s => s.Id == id)) return new(false, "Application audio session ended");
                    ok = _native.Session(id, value, muted); break;
                case "default":
                    if (op is not ("" or "all" or "media" or "communications" or "console")) return new(false, "Unknown audio role");
                    ok = _native.DefaultDevice(id, op switch { "media" => 1, "communications" => 2, "console" => 0, _ => null }); break;
                case "media":
                    if (op is "next" or "prev" or "playpause")
                    {
                        ok = await RunWithMediaFocusAsync(async token =>
                        {
                            var (mediaOk, wasPlayingMedia) = await _native.MediaActionWithState(id, op, value ?? 0, token);
                            if (mediaOk && (op is "next" or "prev" || (op == "playpause" && !wasPlayingMedia)))
                                StopAllRadios(clearLast: true);
                            return mediaOk;
                        }, ct);
                    }
                    else ok = await _native.MediaAction(id, op, value ?? 0, ct);
                    break;
                case "ptt":
                    lock (_pttGate)
                    {
                        RetryPanicMutes();
                        if (op == "begin")
                        {
                            // a microphone panic could not mute stays closed to push-to-talk until the mute lands
                            var token = _panicPending.Contains(id) ? null : _ptt.Begin(id);
                            return new(token is not null, token is null ? "Microphone is unavailable" : null, token);
                        }
                        ok = lease is not null && (op == "renew" ? _ptt.Renew(lease) : op == "end" && _ptt.End(lease));
                    }
                    break;
                case "profile": return await Profile(id, ct);
                case "duck":
                    lock (_state) { _duckPercent = op == "off" ? null : Math.Clamp(value ?? 25, 0, 100); }
                    ok = true; break;
                case "sleep":
                    if (value is > 0 && !(await _native.Media(ct)).Any(p => p.Id == id)) return new(false, "Select an active media player");
                    lock (_state) { RestoreFade(id); if (value is null or <= 0) _sleep.Remove(id); else _sleep[id] = _now() + Math.Clamp(value.Value, 1, 360) * 60_000L; }
                    ok = true; break;
                case "panic":
                    var panicAudio = _native.Audio();
                    var controllable = panicAudio.Devices.Where(d => d.CanControl).ToArray();
                    if (!panicAudio.Available || controllable.Length == 0) return new(false, "Audio is unavailable");
                    lock (_pttGate)
                    {
                        // Held across the mutes: a hold that began in between would save the still-open state as
                        // its original and reopen the microphone when it ends.
                        var held = _ptt.AbandonAll();
                        var atRest = MicMutes();
                        _micsRecorded++;
                        ok = true;
                        foreach (var d in controllable)
                        {
                            if (d.Direction == "input" && OpenAtRest(d.Id, held, atRest)) _micsToReopen.Add(d.Id);
                            var mutedNow = TryMute(d.Id);
                            // the leases no longer restore anything, so a microphone left open keeps a pending mute
                            if (mutedNow) _panicPending.Remove(d.Id);
                            else if (d.Direction == "input") _panicPending.Add(d.Id);
                            ok &= mutedNow;
                        }
                    }
                    break;
                case "mics-camera-off": return await MicsCameraOff(ct);
                case "mics-on": return MicsOn();
                case "sound-stop":
                    if (string.IsNullOrEmpty(id)) { StopAllRadios(clearLast: true); _native.StopSound(null); }
                    else { StopRadio(id, clearLast: true); }
                    ok = true; break;
                case "action": return await Action(id, op, value, ct);
                case "brightness":
                    // one set at a time, so the level shown is the one the monitor got last when a drag sends sets at once
                    lock (_brightnessGate)
                    {
                        ok = value is >= 0 and <= 100 && _native.Brightness(id, value.Value);
                        // shown at once: the next monitor read can be up to 30 s away (#360)
                        if (ok) lock (_state) { _brightnessSet[id] = value!.Value; _monitors = WithBrightnessSet(_monitors); }
                    }
                    break;
                case "desktop": ok = value is -1 or 1 && await _native.PlatformAction("desktop", "", null, value.Value, ct); break;
                case "power-plan":
                    var known = _native.PowerPlans();
                    if (!known.Any(p => p.Id == id)) { ok = false; break; }
                    await _planGate.WaitAsync(ct);
                    try
                    {
                        ok = await _native.PlatformAction("power-plan", id, null, 0, ct);
                        // shown at once: the next read of the plans can be up to a minute away (#821)
                        if (ok) lock (_state) { _plansGeneration++; _plans = known.Select(p => p with { State = p.Id == id ? "Active" : "Available" }).ToArray(); }
                    }
                    finally { _planGate.Release(); }
                    break;
                case "power-arm":
                    if (!_config.Get().Controls.AllowPower || id is not ("sleep" or "restart" or "shutdown")) return new(false, "Enable power controls in desktop settings");
                    return new(true, Lease: _power.Arm(id));
                case "power":
                    if (!_config.Get().Controls.AllowPower || lease is null || !_power.Consume(lease, id)) return new(false, "Hold the power button to confirm");
                    ok = await _native.PlatformAction("power", id, null, 0, ct); break;
                case "lock": case "monitor-off":
                    ok = Shortcuts.Execute(new Shortcut { Cmd = "builtin:" + kind, Label = kind }, _log, _config.Get()) is null; break;
                default: return new(false, "Unknown control action");
            }
            Invalidate();
            return new(ok, ok ? null : "This control is unavailable on the selected device");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _log.LogDebug(ex, "Control {Kind} failed", kind); return new(false, "Control failed; check the computer's integration settings"); }
    }

    /// <summary>
    /// "Mics off, camera off" (#387): mutes every controllable microphone the way panic does, but leaves the outputs
    /// alone, then stops the OBS virtual camera. Never reports a camera as off unless OBS stopped it or it was off.
    /// </summary>
    private async Task<DeckResult> MicsCameraOff(CancellationToken ct)
    {
        var audio = _native.Audio();
        var mics = audio.Available ? audio.Devices.Where(d => d.CanControl && d.Direction == "input").ToArray() : [];
        string micState;
        if (mics.Length == 0) micState = "unavailable";
        else
        {
            var all = true;
            // the same gate as panic: no push-to-talk hold can begin, or reopen a microphone, between the mutes
            lock (_pttGate)
            {
                var held = _ptt.AbandonAll();
                var atRest = MicMutes();
                _micsRecorded++;
                foreach (var mic in mics)
                {
                    if (OpenAtRest(mic.Id, held, atRest)) _micsToReopen.Add(mic.Id);
                    var mutedNow = TryMute(mic.Id);
                    if (mutedNow) _panicPending.Remove(mic.Id);
                    else _panicPending.Add(mic.Id); // retried, and push-to-talk refused, until the mute lands
                    all &= mutedNow;
                }
            }
            micState = all ? "muted" : "pending";
        }
        // the camera step runs even when no microphone could be muted
        VirtualCameraStop camera;
        try { camera = _camera is null ? VirtualCameraStop.NotConnected : await _camera.StopVirtualCamAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _log.LogDebug(ex, "Stopping the OBS virtual camera failed"); camera = VirtualCameraStop.Failed; }
        var cameraState = camera switch
        {
            VirtualCameraStop.Stopped => "stopped", VirtualCameraStop.AlreadyOff => "off",
            VirtualCameraStop.NotConnected => "not-connected", _ => "failed",
        };
        var ok = micState == "muted" && camera is VirtualCameraStop.Stopped or VirtualCameraStop.AlreadyOff;
        var micText = micState switch
        {
            "muted" => "Microphones muted",
            "pending" => "A microphone could not be muted; retrying",
            _ => "No microphone could be muted",
        };
        var cameraText = cameraState switch
        {
            "stopped" => "OBS virtual camera stopped",
            "off" => "OBS virtual camera was already off",
            "not-connected" => "Camera not turned off: OBS is not connected",
            _ => "Camera not turned off: OBS did not stop the virtual camera",
        };
        _log.LogInformation("Mics off, camera off: {Mics}; {Camera}", micText, cameraText);
        return new(ok, ok ? null : micText + " · " + cameraText, Mics: micState, Camera: cameraState);
    }

    /// <summary>
    /// Whether a microphone was open before a hold opened it: a push-to-talk hold's own opening is not the user's state
    /// (<paramref name="held"/> is what <see cref="MicrophoneLeases.AbandonAll"/> returned). <paramref name="atRest"/> is
    /// read after the holds were dropped, under the gate: a hold that expired just before has restored its microphone by
    /// then, so an earlier reading would still show it open. A microphone missing from it counts as muted.
    /// </summary>
    private static bool OpenAtRest(string id, IReadOnlyDictionary<string, bool> held, IReadOnlyDictionary<string, bool> atRest) =>
        held.TryGetValue(id, out var mutedBeforeHold) ? !mutedBeforeHold : atRest.TryGetValue(id, out var muted) && !muted;

    /// <summary>Each microphone's mute state now (empty when the devices cannot be read).</summary>
    private Dictionary<string, bool> MicMutes()
    {
        try
        {
            var audio = _native.Audio();
            return audio.Available
                ? audio.Devices.Where(d => d.Direction == "input").DistinctBy(d => d.Id).ToDictionary(d => d.Id, d => d.Muted) : [];
        }
        catch (Exception ex) { _log.LogDebug(ex, "Reading the microphones failed"); return []; }
    }

    /// <summary>How many microphones "Unmute microphones" would open: the ones panic or "Mics off" closed, still present.</summary>
    private int MicsToUnmute()
    {
        // the set is copied under the gate, and the devices read outside it: panic holds the gate across slow mutes
        string[] ids;
        int recorded;
        lock (_pttGate) { ids = [.. _micsToReopen]; recorded = _micsRecorded; }
        if (ids.Length == 0) return 0;
        var audio = Audio();
        if (!audio.Available) return 0; // nothing can be opened now, but the list is kept for when the devices are back
        var present = audio.Devices.Where(d => d.CanControl && d.Direction == "input" && ids.Contains(d.Id)).Select(d => d.Id).ToHashSet();
        // a microphone that is gone is forgotten, so it is not opened if it comes back later
        // (only if nothing was recorded since the copy: a microphone plugged back in and closed again meanwhile is newer)
        if (present.Count < ids.Length)
            lock (_pttGate) if (recorded == _micsRecorded) _micsToReopen.RemoveWhere(id => ids.Contains(id) && !present.Contains(id));
        return present.Count;
    }

    /// <summary>
    /// "Unmute microphones" (#645): opens the microphones panic or "Mics off, camera off" closed while they were open,
    /// and no other; a pending mute for them is dropped first so the retry cannot close them again.
    /// </summary>
    private DeckResult MicsOn()
    {
        lock (_pttGate)
        {
            // read under the gate, like panic: a microphone panic records meanwhile is in this reading, so the
            // reconciliation below cannot drop it
            var audio = _native.Audio();
            // the list is kept when the devices cannot be read, so a later tap can still open them
            if (!audio.Available) return new(false, "Audio is unavailable", Mics: "failed");
            var mics = audio.Devices.Where(d => d.CanControl && d.Direction == "input" && _micsToReopen.Contains(d.Id)).ToArray();
            // microphones that are gone are forgotten, so they are not opened if they come back later
            _micsToReopen.IntersectWith(mics.Select(m => m.Id));
            if (mics.Length == 0) return new(false, "No microphone muted by PhoneBox to unmute", Mics: "none");
            var all = true;
            foreach (var mic in mics)
            {
                _panicPending.Remove(mic.Id);
                bool opened;
                try { opened = _native.Device(mic.Id, null, false); }
                catch (Exception ex) { _log.LogDebug(ex, "Unmuting {Id} failed", mic.Id); opened = false; }
                // a talk key held right now would otherwise close it again when released
                if (opened) { _micsToReopen.Remove(mic.Id); _ptt.Reopened(mic.Id); }
                all &= opened;
            }
            Invalidate();
            _log.LogInformation("Unmute microphones: {Count} opened again{Failed}", mics.Length - _micsToReopen.Count, all ? "" : ", some failed");
            return new(all, all ? null : "A microphone could not be unmuted", Mics: all ? "unmuted" : "failed");
        }
    }

    private async Task<DeckResult> Profile(string id, CancellationToken ct)
    {
        var profile = _config.Get().Controls.Profiles.FirstOrDefault(p => p.Id == id);
        if (profile is null) return new(false, "No such profile");
        await _profiles.WaitAsync(ct);
        try
        {
            var before = Audio();
            foreach (var level in profile.Levels)
                if (level.Kind is not ("device" or "session" or "application") || (level.Kind == "device" ? !before.Devices.Any(d => d.Id == level.Id && d.CanControl) : level.Kind == "session" && !before.Sessions.Any(s => s.Id == level.Id)) || level.Volume is < 0 or > 100)
                    return new(false, "A profile's audio target is unavailable; refresh the profile in desktop settings");
            if (profile.Output is { Length: > 0 } selectedOutput && !before.Devices.Any(d => d.Id == selectedOutput && d.Direction == "output")
                || profile.Input is { Length: > 0 } selectedInput && !before.Devices.Any(d => d.Id == selectedInput && d.Direction == "input"))
                return new(false, "A profile's selected device is unavailable");
            foreach (var pair in profile.Defaults)
                if (!audioRole(pair.Key, out _) || !before.Devices.Any(d => d.Id == pair.Value && pair.Key.StartsWith(d.Direction + ":", StringComparison.Ordinal)))
                    return new(false, "A profile's default device is unavailable");
            foreach (var level in profile.Levels)
            {
                if (level.Kind == "application")
                {
                    foreach (var session in before.Sessions.Where(s => MatchesApplication(s, level.Id)))
                        if (!_native.Session(session.Id, level.Volume, level.Muted)) return new(false, "An application level could not be restored");
                    continue;
                }
                var ok = level.Kind == "device" ? _native.Device(level.Id, level.Volume, level.Muted) : _native.Session(level.Id, level.Volume, level.Muted);
                if (!ok) return new(false, "Profile could not be applied completely");
            }
            foreach (var pair in profile.Defaults) { audioRole(pair.Key, out var role); if (!_native.DefaultDevice(pair.Value, role)) return new(false, "A profile's audio role could not be restored"); }
            if (profile.Output is { Length: > 0 } output && !_native.DefaultDevice(output)) return new(false, "Profile output is unavailable");
            if (profile.Input is { Length: > 0 } input && !_native.DefaultDevice(input)) return new(false, "Profile microphone is unavailable");
            var configuredActions = _config.Get().Controls.Actions;
            foreach (var action in profile.Actions)
            {
                if (!action.StartsWith("shortcut:", StringComparison.Ordinal)
                    && configuredActions.FirstOrDefault(a => a.Id == action) is { Enabled: false })
                    continue;
                var result = await Action(action, "", null, ct);
                if (!result.Ok) return result;
            }
            Invalidate(); return new(true);
        }
        finally { _profiles.Release(); }
        static bool audioRole(string text, out int role)
        {
            var pieces = text.Split(':'); role = -1;
            return pieces.Length == 2 && pieces[0] is "input" or "output" && int.TryParse(pieces[1], out role) && role is >= 0 and <= 2;
        }
    }

    /// <summary>Stops any active radio, sound, task, or server controls that have been disabled.</summary>
    public void StopDisabledControls()
    {
        foreach (var a in _config.Get().Controls.Actions.Where(a => !a.Enabled))
        {
            if (a.Kind == "radio") StopRadio(a.Id, clearLast: true);
            else if (a.Kind == "sound") _native.StopSound(a.Id);
            else if (a.Kind is "task" or "server") _tasks.StopIfRunning(a.Id);
        }
        Invalidate();
    }

    private async Task<DeckResult> Action(string id, string op, int? value, CancellationToken ct)
    {
        var c = _config.Get();
        if (id.StartsWith("shortcut:", StringComparison.Ordinal))
            return await ShortcutAction(c, id[9..], op, ct);
        var action = c.Controls.Actions.FirstOrDefault(a => a.Id == id);
        if (action is null) return new(false, "Choose a configured control in desktop settings");
        if (!action.Enabled && !(op == "stop" && action.Kind is "task" or "server" or "sound" or "radio"))
            return new(false, "Control is disabled");
        switch (action.Kind)
        {
            case "task": case "server": return _tasks.Start(action, op == "stop");
            case "shortcut": case "macro": case "snippet": case "meeting": case "discord": case "project": case "app": case "focus":
                return await ShortcutAction(c, action.Target, op, ct);
            case "keys": KeySender.SendKeys(action.Target); return new(true);
            case "text": KeySender.TypeText(action.Target); return new(true);
            case "sound":
                if (op == "stop") _native.StopSound(action.Id);
                else _native.Play(action.Id, action.Target, action.Device, Math.Clamp(action.Value, 0, 100));
                return new(true);
            case "radio":
                return await RunWithMediaFocusAsync(async token =>
                {
                    // a tap on a playing station card stops it ("toggle"); a profile ("") always starts it
                    if (op == "stop" || (op == "toggle" && IsRadioPlaying(action)))
                    {
                        StopRadio(action.Id, clearLast: true);
                        return new DeckResult(true);
                    }
                    var current = _config.Get().Controls.Actions.FirstOrDefault(a => a.Kind == "radio" && a.Id == action.Id);
                    if (current is null) return new DeckResult(false, "Choose a configured control in desktop settings");
                    if (!current.Enabled) return new DeckResult(false, "Control is disabled");
                    var started = await StartRadioAndPauseMediaCoreAsync(current, token);
                    return new DeckResult(started, started ? null : "Radio stream is unavailable");
                }, ct);
            case "midi":
                if (!int.TryParse(action.Device, out var port)) return new(false, "Choose a MIDI output port");
                _native.Midi(port, action.Target, value ?? action.Value); return new(true);
            case "osc":
                await SendOsc(action.Device ?? "", action.Target, value ?? action.Value, ct); return new(true);
            case "workflow": return await Workflow(action, ct);
            case "playlist":
                if (_spotify is null) return new(false, "Spotify is unavailable");
                return await RunWithMediaFocusAsync(async token =>
                {
                    var res = await _spotify.Act("playlist", action.Id, token);
                    if (res.Ok) StopAllRadios(clearLast: true);
                    return res;
                }, ct);
            case "plex-playlist":
                if (_plex is null) return new(false, "Plex is unavailable");
                return await RunWithMediaFocusAsync(async token =>
                {
                    var res = await _plex.Act("playlist", action.Id, token);
                    if (res.Ok) StopAllRadios(clearLast: true);
                    return res;
                }, ct);
            case "audio-route": return await RouteAudio(action, ct);
            case "mixer": case "mixer-mute": return MixerAction(action, value);
            default:
                var ok = await _native.PlatformAction(action.Kind, action.Target, action.Argument, value ?? action.Value, ct);
                return new(ok, ok ? null : "Integration is unavailable or requires setup on the computer");
        }
    }

    private static bool ShortcutRunning(Shortcut shortcut)
    {
        if (shortcut.Cmd.StartsWith("builtin:", StringComparison.Ordinal) || Uri.TryCreate(shortcut.Cmd, UriKind.Absolute, out var uri) && !uri.IsFile) return false;
        try
        {
            var name = Path.GetFileNameWithoutExtension(shortcut.Cmd);
            if (name.Length == 0) return false; // a folder: an empty name would match every process
            var processes = Process.GetProcessesByName(name);
            try { return processes.Any(p => p.MainWindowHandle != 0); }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        catch { return false; }
    }
    private static DeckItem DescribeShortcut(Shortcut s) => new(s.Id, s.Label, s.Cmd switch
    { "builtin:keys" => "keys", "builtin:text" => "text", "builtin:macro" => "macro", _ when s.Cmd.StartsWith("builtin:", StringComparison.Ordinal) => "shortcut", _ => "app" }, ShortcutRunning(s) ? "Running" : null);
    private async Task<DeckResult> ShortcutAction(AgentConfig config, string id, string op, CancellationToken ct)
    {
        var shortcut = config.Shortcuts.FirstOrDefault(s => s.Id == id);
        if (shortcut is null) return new(false, "Configured shortcut is missing");
        if (op == "focus" && ShortcutRunning(shortcut))
        {
            var focused = await _native.PlatformAction("focus", shortcut.Cmd, null, 0, ct);
            return new(focused, focused ? null : "Windows could not focus the running application");
        }
        var error = Shortcuts.Run(config, id, _log, _push, _master);
        return new(error is null, error is null ? null : "Configured shortcut failed");
    }

    internal static byte[] OscPacket(string address, float value)
    {
        if (!address.StartsWith('/') || address.Length > 256 || address.Any(c => c < 33 || c > 126)) throw new ArgumentException("Invalid OSC address");
        static byte[] Text(string s) { var raw = Encoding.UTF8.GetBytes(s); var padded = new byte[(raw.Length + 4) / 4 * 4]; raw.CopyTo(padded, 0); return padded; }
        var data = new List<byte>(Text(address)); data.AddRange(Text(",f"));
        var number = BitConverter.GetBytes(value); if (BitConverter.IsLittleEndian) Array.Reverse(number); data.AddRange(number); return data.ToArray();
    }
    private static async Task SendOsc(string endpoint, string address, int value, CancellationToken ct)
    {
        if (!Uri.TryCreate("udp://" + endpoint, UriKind.Absolute, out var uri) || uri.Port is <= 0 or > 65535) throw new ArgumentException("Configure an OSC host and port");
        using var client = new UdpClient();
        var packet = OscPacket(address, value);
        await client.SendAsync(packet, uri.Host, uri.Port, ct);
    }

    /// <summary>The desktop opt-in for listening: Linux has its own key (<see cref="ControlDeckConfig.LinuxListening"/>).</summary>
    internal static bool ListeningAllowed(AgentConfig c) =>
        OperatingSystem.IsLinux() ? c.Controls.LinuxListening : OperatingSystem.IsWindows() && c.Controls.AllowListening;

    /// <summary>
    /// Whether this phone may listen now: the opt-in is on and the phone shows a "Listen to PC audio" widget, named as
    /// "pageId/widgetId", on an enabled page (as Spectrum bars need their widget). Without it no capture starts, so the
    /// phone token alone does not open the computer's audio.
    /// </summary>
    internal static bool MayListen(AgentConfig c, string? deviceId, string? widget) =>
        ListeningAllowed(c) && PanelWidgets.Find(c, deviceId, widget, ListenWidgetType) is not null;

    internal const string ListenWidgetType = "pc-listen";

    public async Task Listen(string? deviceId, string? widget, HttpResponse response, CancellationToken ct)
    {
        // Windows (loopback) and Linux (the default output's monitor, PipeWire only); off until the desktop opt-in
        if (!MayListen(_config.Get(), deviceId, widget)) { response.StatusCode = 403; return; }
        if (!await _listeners.WaitAsync(0, ct)) { response.StatusCode = 429; return; }
        // turning the opt-in off or removing the widget ends the capture within a second, also while no packet arrives (a
        // capture that stalls)
        using var listening = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watch = Task.Run(async () =>
        {
            try
            {
                while (!listening.IsCancellationRequested)
                {
                    await Task.Delay(ListenCheckMs, listening.Token);
                    if (!MayListen(_config.Get(), deviceId, widget)) { listening.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            response.ContentType = "application/x-ndjson";
            await foreach (var packet in _native.Listen(listening.Token).WithCancellation(listening.Token))
            {
                if (!MayListen(_config.Get(), deviceId, widget)) break;
                // the listening token, not only the request's: a phone that stops reading must not keep the capture
                // waiting on a blocked write once the opt-in is off
                await response.WriteAsync(JsonSerializer.Serialize(packet, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }) + "\n", listening.Token);
                await response.Body.FlushAsync(listening.Token);
            }
        }
        catch (OperationCanceledException) when (listening.IsCancellationRequested && !ct.IsCancellationRequested) { } // turned off
        finally
        {
            listening.Cancel();
            try { await watch; } catch { }
            _listeners.Release();
        }
    }

    /// <summary>How often a listening stream checks that the opt-in is still on and the widget still shown.</summary>
    internal int ListenCheckMs { get; init; } = 1000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                lock (_pttGate) RetryPanicMutes();
                _ptt.Sweep();
                try { await Tick(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { _log.LogDebug(ex, "Control Deck polling failed; retrying"); }
                await Task.Delay(250, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { _native.SoundStopped -= OnNativeSoundStopped; _ptt.Sweep(all: true); RestoreDucking(); lock (_state) foreach (var player in _fades.Keys.ToArray()) RestoreFade(player); await _tasks.StopAsync(); DisposeMixer(); _native.Dispose(); }
    }
    /// <summary>Fetches or generates the cached logo for the specified radio action.</summary>
    internal async Task<RadioLogo?> RadioLogoAsync(string id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128) return null;
        var c = _config.Get().Controls;
        var action = c.Actions.FirstOrDefault(a => a.Id == id && a.Kind == "radio");
        return action is null ? null : await _logos.GetAsync(action, c.AllowOnlineRadioLogos, ct);
    }

    public override void Dispose()
    {
        _native.SoundStopped -= OnNativeSoundStopped;
        base.Dispose();
        _ptt.Sweep(all: true);
        RestoreDucking();
        lock (_state) foreach (var player in _fades.Keys.ToArray()) RestoreFade(player);
        _tasks.Dispose();
        DisposeMixer();
        _native.Dispose();
        _logos.Dispose();
    }
    private async Task Tick(CancellationToken ct)
    {
        ReconcileRadios();
        await TickSleep(ct);
        lock (_state)
        {
            if (_duckPercent is null) { RestoreDucking(); return; }
            var audio = Audio();
            if (!audio.Devices.Any(d => d.Direction == "input" && !d.Muted && d.Peak > 0.035)) { RestoreDucking(); return; }
            foreach (var s in audio.Sessions.Where(s => s.Pid != Environment.ProcessId))
            {
                if (_fades.Values.Any(levels => levels.ContainsKey(s.Id))) continue;
                if (_duck.ContainsKey(s.Id)) continue;
                var applied = (int)Math.Round(s.Volume * _duckPercent.Value / 100.0);
                if (_native.Session(s.Id, applied, null)) _duck[s.Id] = (s.Volume, applied);
            }
        }
    }
    private void RestoreDucking()
    {
        lock (_state)
        {
            if (_duck.Count == 0) return;
            var audio = _native.Audio();
            foreach (var (id, saved) in _duck.ToArray())
            {
                var session = audio.Sessions.FirstOrDefault(s => s.Id == id);
                if (session is not null && session.Volume == saved.Applied) _native.Session(id, saved.Original, null);
                _duck.Remove(id);
            }
            Invalidate();
        }
    }

    private void OnNativeSoundStopped(string id)
    {
        lock (_radioGate)
        {
            if (_native.ActionState(new DeckAction { Id = id, Kind = "radio" }) == "Playing")
                return;
            OnNativeSoundStoppedCore(id);
        }
    }

    private void OnNativeSoundStoppedCore(string id)
    {
        var now = _now();
        var removed = false;
        lock (_radioState)
        {
            if (_activeRadios.Remove(id))
            {
                removed = true;
                if (_lastRadioId == id && _radioStartedAt > 0)
                {
                    _radioElapsedMs = Math.Max(0, now - _radioStartedAt);
                    _radioStartedAt = 0;
                }
            }
        }
        if (removed) Invalidate();
    }

    internal void ReconcileRadios(bool waitForGate = false)
    {
        if (!waitForGate)
        {
            lock (_radioState)
            {
                if (_activeRadios.Count == 0 && _lastRadioId is null) return;
            }
            if (!_radioGate.TryEnter()) return;
        }
        else _radioGate.Enter();
        try
        {
            string[] active;
            lock (_radioState)
            {
                if (_activeRadios.Count == 0 && _lastRadioId is null) return;
                active = [.. _activeRadios];
            }
            var actions = _config.Get().Controls.Actions;
            var removedAny = false;
            foreach (var id in active)
            {
                var configured = actions.FirstOrDefault(a => a.Kind == "radio" && a.Id == id && a.Enabled);
                if (configured is null)
                {
                    _native.StopSound(id);
                    lock (_radioState)
                    {
                        if (_activeRadios.Remove(id)) removedAny = true;
                        if (_lastRadioId == id)
                        {
                            _lastRadioId = null;
                            _radioStartedAt = 0;
                            _radioElapsedMs = 0;
                            removedAny = true;
                        }
                    }
                    continue;
                }
                var state = _native.ActionState(configured);
                if (state is null or "Playing") continue;
                var now = _now();
                lock (_radioState)
                {
                    if (_activeRadios.Remove(id))
                    {
                        removedAny = true;
                        if (_lastRadioId == id && _radioStartedAt > 0)
                        {
                            _radioElapsedMs = Math.Max(0, now - _radioStartedAt);
                            _radioStartedAt = 0;
                        }
                    }
                }
            }
            lock (_radioState)
            {
                if (_lastRadioId is not null && !actions.Any(a => a.Kind == "radio" && a.Id == _lastRadioId && a.Enabled))
                {
                    _lastRadioId = null;
                    _radioStartedAt = 0;
                    _radioElapsedMs = 0;
                    removedAny = true;
                }
            }
            if (removedAny) Invalidate();
        }
        finally { _radioGate.Exit(); }
    }

    public void StopAllRadios(string? exceptId = null, bool clearLast = true)
    {
        lock (_radioGate) StopAllRadiosCore(exceptId, clearLast);
    }

    private void StopAllRadiosCore(string? exceptId, bool clearLast)
    {
        var now = _now();
        string[] tracked;
        lock (_radioState)
        {
            tracked = _activeRadios.Where(id => id != exceptId).ToArray();
            if (exceptId is null) _activeRadios.Clear();
            else _activeRadios.RemoveWhere(id => id != exceptId);
            if (clearLast && exceptId is null) { _lastRadioId = null; _radioStartedAt = 0; _radioElapsedMs = 0; }
            else if (_lastRadioId != exceptId && _radioStartedAt > 0) { _radioElapsedMs = Math.Max(0, now - _radioStartedAt); _radioStartedAt = 0; }
        }
        var ids = _config.Get().Controls.Actions
            .Where(a => a.Kind == "radio" && a.Id != exceptId).Select(a => a.Id)
            .Concat(tracked).Distinct(StringComparer.Ordinal);
        foreach (var radioId in ids) _native.StopSound(radioId);
        Invalidate();
    }

    private void StopRadio(string id, bool clearLast = false)
    {
        lock (_radioGate)
        {
            var now = _now();
            lock (_radioState)
            {
                var wasActive = _activeRadios.Remove(id);
                if (clearLast)
                {
                    if (_lastRadioId == id || wasActive)
                    {
                        _lastRadioId = null;
                        _radioStartedAt = 0;
                        _radioElapsedMs = 0;
                    }
                }
                else if (_lastRadioId == id || wasActive)
                {
                    _lastRadioId = id;
                    if (_radioStartedAt > 0) { _radioElapsedMs = Math.Max(0, now - _radioStartedAt); _radioStartedAt = 0; }
                }
            }
            _native.StopSound(id);
            Invalidate();
        }
    }

    private bool StartRadio(DeckAction action)
    {
        lock (_radioGate)
        {
            if (!_config.Get().Controls.Actions.Any(a => a.Kind == "radio" && a.Id == action.Id && a.Enabled))
                return false;
            StopAllRadiosCore(action.Id, clearLast: false);
            try { _native.Play(action.Id, action.Target, action.Device, Math.Clamp(action.Value, 0, 100)); }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Radio stream {Id} failed to open", action.Id);
                lock (_radioState) _activeRadios.Remove(action.Id);
                Invalidate();
                return false;
            }
            if (!_config.Get().Controls.Actions.Any(a => a.Kind == "radio" && a.Id == action.Id && a.Enabled))
            {
                _native.StopSound(action.Id);
                lock (_radioState) _activeRadios.Remove(action.Id);
                Invalidate();
                return false;
            }
            var nativeState = _native.ActionState(action);
            var playing = nativeState is null || nativeState == "Playing";
            var now = _now();
            lock (_radioState)
            {
                if (playing) { _activeRadios.Add(action.Id); _lastRadioId = action.Id; _radioStartedAt = now; _radioElapsedMs = 0; }
                else _activeRadios.Remove(action.Id);
            }
            Invalidate();
            return playing;
        }
    }

    internal bool IsRadioPlaying(DeckAction action) { lock (_radioState) return _activeRadios.Contains(action.Id); }

    private DeckAction? GetPlayingRadioAction()
    {
        var radios = _config.Get().Controls.Actions.Where(a => a.Kind == "radio").ToArray();
        if (radios.Length == 0) return null;
        var now = _now();
        lock (_radioState)
        {
            if (_lastRadioId is not null && _activeRadios.Contains(_lastRadioId)
                && radios.FirstOrDefault(a => a.Id == _lastRadioId) is { } preferred) return preferred;
            foreach (var radio in radios)
                if (_activeRadios.Contains(radio.Id))
                {
                    _lastRadioId = radio.Id;
                    if (_radioStartedAt <= 0) _radioStartedAt = now;
                    return radio;
                }
        }
        return null;
    }

    public MediaSnapshot? EffectiveMedia(MediaSnapshot? systemMedia)
    {
        if (GetPlayingRadioAction() is { } playing)
        {
            var now = _now();
            long startedAt;
            lock (_radioState) { if (_radioStartedAt <= 0) _radioStartedAt = now; startedAt = _radioStartedAt; }
            return new("Internet Radio", string.IsNullOrWhiteSpace(playing.Label) ? playing.Id : playing.Label,
                "Live stream", "", true, Math.Max(0, now - startedAt), 0, 0, false);
        }
        if (systemMedia is { Playing: true })
        {
            lock (_radioState) { _lastRadioId = null; _radioStartedAt = 0; _radioElapsedMs = 0; }
            return systemMedia;
        }
        string? pausedId; long elapsedMs;
        lock (_radioState) { pausedId = _lastRadioId; elapsedMs = _radioElapsedMs; }
        if (pausedId is not null && _config.Get().Controls.Actions.FirstOrDefault(a => a.Kind == "radio" && a.Id == pausedId) is { } paused)
            return new("Internet Radio", string.IsNullOrWhiteSpace(paused.Label) ? paused.Id : paused.Label,
                "Paused", "", false, elapsedMs, 0, 0, false);
        return systemMedia;
    }

    internal async Task<T> RunWithMediaFocusAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        await _focusGate.WaitAsync(ct);
        try { return await work(ct); }
        finally { _focusGate.Release(); }
    }

    /// <summary>How long pausing the other media may take once a station plays (it has its own budget, see below).</summary>
    internal TimeSpan MediaPauseTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private async Task<bool> StartRadioAndPauseMediaCoreAsync(DeckAction action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!StartRadio(action)) return false;
        // The station plays now, and that is what was asked for. Pausing the other media is best effort with its own
        // time budget: a slow stream open can outlast the panel's request (2.5 s), and cancelling the request must not
        // stop the station that just started.
        using var pause = new CancellationTokenSource(MediaPauseTimeout);
        try { await PauseActiveSystemMediaAsync(pause.Token); }
        catch (OperationCanceledException) { _log.LogDebug("Pausing the other media timed out after radio {Id} started", action.Id); }
        return true;
    }

    public Task<bool?> TryControlRadioMediaAsync(string action, MediaSnapshot? systemMedia, CancellationToken ct) =>
        RunWithMediaFocusAsync(token => TryControlRadioMediaCoreAsync(action, systemMedia, token), ct);

    internal async Task<bool?> TryControlRadioMediaCoreAsync(string action, MediaSnapshot? systemMedia, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var radios = _config.Get().Controls.Actions.Where(a => a.Kind == "radio").ToArray();
        if (radios.Length == 0) return null;
        var playing = GetPlayingRadioAction();
        string? lastId; lock (_radioState) lastId = _lastRadioId;
        var current = playing ?? (lastId is not null && systemMedia?.Playing != true ? radios.FirstOrDefault(a => a.Id == lastId) : null);
        if (current is null) return null;
        var idx = Math.Max(0, Array.FindIndex(radios, a => a.Id == current.Id));
        switch (action)
        {
            case "next":
                for (var step = 1; step <= radios.Length; step++)
                {
                    ct.ThrowIfCancellationRequested();
                    var next = radios[(idx + step) % radios.Length];
                    if (next.Enabled && await StartRadioAndPauseMediaCoreAsync(next, ct)) return true;
                }
                return false;
            case "prev":
                for (var step = 1; step <= radios.Length; step++)
                {
                    ct.ThrowIfCancellationRequested();
                    var prev = radios[(idx - step + radios.Length * step) % radios.Length];
                    if (prev.Enabled && await StartRadioAndPauseMediaCoreAsync(prev, ct)) return true;
                }
                return false;
            case "playpause":
                if (playing is not null) { StopRadio(playing.Id, clearLast: false); return true; }
                return current.Enabled && await StartRadioAndPauseMediaCoreAsync(current, ct);
            default:
                return false;
        }
    }

    private async Task PauseActiveSystemMediaAsync(CancellationToken ct)
    {
        try { await _native.PauseCurrentMedia(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
    }
}
