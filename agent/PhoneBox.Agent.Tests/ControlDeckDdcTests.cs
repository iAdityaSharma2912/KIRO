using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// #902: some monitors and drivers blank the screen for a moment on DDC/CI traffic, so the monitors are asked for their
/// brightness only while a Display brightness widget is on an enabled page, not for every controls state request.
/// </summary>
public sealed class ControlDeckDdcTests
{
    private const string Display = @"\\.\DISPLAY1";

    private static AgentConfig Pages(string widgets, bool enabled = true) => JsonSerializer.Deserialize<AgentConfig>(
        $$"""{"pages":[{"id":"p","enabled":{{(enabled ? "true" : "false")}},"widgets":{{widgets}}}]}""",
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    [Theory]
    [InlineData("""[{"type":"brightness"}]""", true, true)]
    [InlineData("""[{"type":"stack","options":{"widgets":[{"type":"brightness"}]}}]""", true, true)]
    [InlineData("""[{"type":"stack","options":{"widgets":[{"type":"brightness","enabled":false}]}}]""", true, false)]
    [InlineData("""[{"type":"brightness"}]""", false, false)] // on a disabled page
    [InlineData("""[{"type":"device-volume"},{"type":"audio-mixer"},{"type":"system-keys"}]""", true, false)]
    [InlineData("[]", true, false)]
    public void BrightnessIsAskedForOnlyWithItsWidget(string widgets, bool pageEnabled, bool shown) =>
        Assert.Equal(shown, ControlDeck.BrightnessShown(Pages(widgets, pageEnabled)));

    private sealed class Native : IDeckNative
    {
        public readonly List<bool> Reads = [];
        public DeckAudio Audio() => new(true, null, [], [], null);
        public bool Device(string id, int? volume, bool? muted, int? channel = null) => true;
        public bool Session(string id, int? volume, bool? muted) => true;
        public bool DefaultDevice(string id, int? role = null) => true;
        public IReadOnlyList<DeckMonitor> Monitors() => Monitors(true);
        public IReadOnlyList<DeckMonitor> Monitors(bool brightness)
        {
            lock (Reads) Reads.Add(brightness);
            return [new DeckMonitor(Display, Display + " (primary)", brightness ? 40 : null, 1920, 1080, 60)];
        }
        public bool Brightness(string id, int value) => true;
        public IReadOnlyList<DeckItem> PowerPlans() => [];
        public Task<bool> PlatformAction(string kind, string target, string? argument, int value, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<DeckMedia>> Media(CancellationToken ct) => Task.FromResult<IReadOnlyList<DeckMedia>>([]);
        public Task<bool> MediaAction(string id, string action, long value, CancellationToken ct) => Task.FromResult(true);
        public void Play(string id, string file, string? device, int volume) { }
        public void StopSound(string? id) { }
        public IReadOnlyList<DeckItem> MidiPorts() => [];
        public void Midi(int port, string message, int value) { }
        public async IAsyncEnumerable<DeckAudioPacket> Listen([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct) { await Task.CompletedTask; yield break; }
        public void Dispose() { }
    }

    private const string Volume = """{"pages":[{"id":"p","enabled":true,"widgets":[{"id":"v","type":"device-volume"}]}]}""";
    private const string WithBrightness = """{"pages":[{"id":"p","enabled":true,"widgets":[{"id":"v","type":"device-volume"},{"id":"b","type":"brightness"}]}]}""";

    private static readonly FieldInfo Job = typeof(ControlDeck).GetField("_hardwareJob", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static async Task<int?> ShownLevel(ControlDeck deck)
    {
        await deck.Snapshot(default);
        await ((Task?)Job.GetValue(deck) ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
        var state = await deck.Snapshot(default);
        var monitors = (IReadOnlyList<DeckMonitor>)state.GetType().GetProperty("monitors")!.GetValue(state)!;
        return monitors.Single(m => m.Id == Display).Brightness;
    }

    [Fact]
    public async Task AVolumeWidgetAloneListsTheMonitorsWithoutAskingThemForBrightness()
    {
        var dir = Directory.CreateTempSubdirectory("phonebox-ddc-");
        try
        {
            var path = Path.Combine(dir.FullName, "config.json");
            File.WriteAllText(path, Volume);
            var native = new Native();
            using var deck = new ControlDeck(new ConfigStore(path), native, NullLogger<ControlDeck>.Instance);

            Assert.Null(await ShownLevel(deck));
            lock (native.Reads) Assert.Equal([false], native.Reads);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ABrightnessWidgetAddedLaterGetsItsLevelsWithoutWaitingForTheNextRead()
    {
        var dir = Directory.CreateTempSubdirectory("phonebox-ddc-");
        try
        {
            var path = Path.Combine(dir.FullName, "config.json");
            File.WriteAllText(path, Volume);
            var store = new ConfigStore(path);
            var native = new Native();
            using var deck = new ControlDeck(store, native, NullLogger<ControlDeck>.Instance);
            Assert.Null(await ShownLevel(deck));

            Assert.Null(store.Save(WithBrightness));

            Assert.Equal(40, await ShownLevel(deck));
            lock (native.Reads) Assert.Equal([false, true], native.Reads);
            // and with the levels read, the next request within 30 s reads nothing again
            Assert.Equal(40, await ShownLevel(deck));
            lock (native.Reads) Assert.Equal(2, native.Reads.Count);

            // the widget removed again: the level read a moment ago is no longer passed on
            Assert.Null(store.Save(Volume));
            Assert.Null(await ShownLevel(deck));
            lock (native.Reads) Assert.DoesNotContain(true, native.Reads.Skip(2));
        }
        finally { dir.Delete(true); }
    }
}
