using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>GET /api/controls/levels (#793): only ids and peaks, one shared reading for every phone.</summary>
public sealed class ControlDeckLevelsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-levels-" + Guid.NewGuid().ToString("N"));

    public ControlDeckLevelsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class Native : IDeckNative
    {
        public int Reads;
        public int Delay;
        public DeckAudio Audio() => Levels()!;
        public DeckAudio? Levels()
        {
            Interlocked.Increment(ref Reads);
            if (Delay > 0) Thread.Sleep(Delay);
            return new(true, null,
                [new("speakers", "Speakers", "output", true, 50, false, 0.5, 2), new("mic", "Microphone", "input", true, 50, false, 0.2, 1)],
                [new("1", "Firefox", 100, "speakers", 80, false, 0.25, "firefox"), new("2", "Firefox", 100, "speakers", 80, false, 0.75, "firefox"),
                 new("3", "Spotify", 200, "speakers", 80, false, 0.1, "spotify")]);
        }
        public bool Device(string id, int? volume, bool? muted, int? channel = null) => true;
        public bool Session(string id, int? volume, bool? muted) => true;
        public bool DefaultDevice(string id, int? role = null) => true;
        public IReadOnlyList<DeckMonitor> Monitors() => [];
        public bool Brightness(string id, int value) => false;
        public IReadOnlyList<DeckItem> PowerPlans() => [];
        public Task<bool> PlatformAction(string kind, string target, string? argument, int value, CancellationToken ct) => Task.FromResult(false);
        public Task<IReadOnlyList<DeckMedia>> Media(CancellationToken ct) => Task.FromResult<IReadOnlyList<DeckMedia>>([]);
        public Task<bool> MediaAction(string id, string action, long value, CancellationToken ct) => Task.FromResult(false);
        public void Play(string id, string file, string? device, int volume) { }
        public void StopSound(string? id) { }
        public IReadOnlyList<DeckItem> MidiPorts() => [];
        public void Midi(int port, string message, int value) { }
        public async IAsyncEnumerable<DeckAudioPacket> Listen([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct) { await Task.CompletedTask; yield break; }
        public void Dispose() { }
    }

    private ControlDeck Deck(Native native, Func<long> now)
    {
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, "{}");
        return new ControlDeck(new ConfigStore(path), native, NullLogger<ControlDeck>.Instance, now);
    }

    [Fact]
    public void OnlyIdsAndPeaksWithTheStatesApplicationIds()
    {
        long clock = 0;
        using var deck = Deck(new Native(), () => clock);
        var levels = deck.Levels();
        Assert.Equal([new ControlDeck.MeterLevel("speakers", 0.5), new ControlDeck.MeterLevel("mic", 0.2)], levels.Devices);
        // the two Firefox streams are one application, with the louder stream's peak, as in the state
        Assert.Contains(new ControlDeck.MeterLevel("application:firefox", 0.75), levels.Sessions);
        Assert.Equal(2, levels.Sessions.Count);
        var json = System.Text.Json.JsonSerializer.Serialize(levels);
        Assert.DoesNotContain("Firefox", json); // no names
        Assert.DoesNotContain("Speakers", json);
    }

    [Fact]
    public async Task EveryPhoneSharesOneReadingForAHundredMilliseconds()
    {
        long clock = 0;
        var native = new Native { Delay = 50 };
        using var deck = Deck(native, () => Interlocked.Read(ref clock));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(deck.Levels))); // eight phones at once
        Assert.Equal(1, native.Reads);
        Interlocked.Exchange(ref clock, ControlDeck.LevelsCacheMs - 1);
        deck.Levels();
        Assert.Equal(1, native.Reads);
        Interlocked.Exchange(ref clock, ControlDeck.LevelsCacheMs);
        deck.Levels();
        Assert.Equal(2, native.Reads);
    }

    [Fact]
    public void LinuxLevelsReadOnlyRunningMetersAndStartNothing()
    {
        long clock = 0;
        var started = new List<string>();
        var feeds = new List<Action>();
        using var meters = new PulseMeters(args => { started.Add(string.Join(' ', args)); return null; }, () => clock);
        var calls = 0;
        using var pulse = new PulseDeckAudio(args => { calls++; return null; }, () => clock, meters);
        Assert.Null(pulse.LevelsNow()); // nothing listed yet: nothing is read for it
        Assert.Equal(0, calls);
        Assert.Empty(started);
    }

    [Fact]
    public async Task TheRouteAnswersWithIdsAndPeaksAndIsAllowedOverWifi()
    {
        Assert.True(Lan.AllowedOverLan("/api/controls/levels"));
        long clock = 0;
        using var deck = Deck(new Native(), () => clock);
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(builder.Services, deck);
        await using var app = builder.Build();
        ControlDeck.MapLevels(app);
        await app.StartAsync();
        using var http = new HttpClient();
        var body = await http.GetStringAsync(app.Urls.First() + "/api/controls/levels");
        Assert.Contains("\"devices\":[{\"id\":\"speakers\",\"peak\":0.5}", body);
        Assert.Contains("\"id\":\"application:firefox\",\"peak\":0.75", body);
        await app.StopAsync();
    }
}
