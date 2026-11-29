using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>A config that allows listening (the Linux key on Linux) with a "Listen to PC audio" widget on an enabled page.</summary>
internal static class ListenTestConfig
{
    public const string Widget = "p/l";
    public const string On = """{"controls":{"allowListening":true,"linuxListening":true},"pages":[{"id":"p","enabled":true,"widgets":[{"id":"l","type":"pc-listen"}]}]}""";
    public const string Off = """{"controls":{"allowListening":false,"linuxListening":false},"pages":[{"id":"p","enabled":true,"widgets":[{"id":"l","type":"pc-listen"}]}]}""";
    public const string NoWidget = """{"controls":{"allowListening":true,"linuxListening":true},"pages":[{"id":"p","enabled":true,"widgets":[{"id":"m","type":"media"}]}]}""";
    /// <summary>Only the old key, as a config from before Linux could listen.</summary>
    public const string OldKeyOnly = """{"controls":{"allowListening":true},"pages":[{"id":"p","enabled":true,"widgets":[{"id":"l","type":"pc-listen"}]}]}""";
}

/// <summary>Turning "Allow PC audio listening" off ends a listening stream, even one whose capture has gone quiet.</summary>
public sealed class ListenOptOutTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-listen-" + Guid.NewGuid().ToString("N"));
    public ListenOptOutTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class StalledCapture : IDeckNative
    {
        public readonly TaskCompletionSource Cancelled = new();
        public async IAsyncEnumerable<DeckAudioPacket> Listen([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { Cancelled.TrySetResult(); } // the capture is stopped (parec killed) here
            yield break;
        }
        public DeckAudio Audio() => new(true, null, [], []);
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
        public void Dispose() { }
    }

    [Fact]
    public async Task TurningListeningOffStopsAStalledCapture()
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux())) return;
        var path = Path.Combine(_dir, "config.json");
        const string On = ListenTestConfig.On;
        File.WriteAllText(path, On);
        var store = new ConfigStore(path);
        var native = new StalledCapture();
        using var deck = new ControlDeck(store, native, NullLogger<ControlDeck>.Instance) { ListenCheckMs = 50 };
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var listening = deck.Listen(null, ListenTestConfig.Widget, context.Response, CancellationToken.None);
        await Task.Delay(150);
        Assert.False(listening.IsCompleted);
        Assert.Null(store.Save(ListenTestConfig.Off)); // the user turns listening off
        await listening.WaitAsync(TimeSpan.FromSeconds(5));   // the request ends without any packet arriving
        Assert.True(native.Cancelled.Task.IsCompleted);       // and the capture was stopped
    }

    /// <summary>A response body whose writes block until cancelled: a phone that stopped reading.</summary>
    private sealed class StuckBody : MemoryStream
    {
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => await Task.Delay(Timeout.Infinite, ct);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => await Task.Delay(Timeout.Infinite, ct);
        public override async Task FlushAsync(CancellationToken ct) => await Task.Delay(Timeout.Infinite, ct);
    }

    private sealed class OnePacket : IDeckNative
    {
        public readonly TaskCompletionSource Ended = new();
        public async IAsyncEnumerable<DeckAudioPacket> Listen([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            try
            {
                yield return new(48000, 2, 16, "Pcm", "AAAA");
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally { Ended.TrySetResult(); }
        }
        public DeckAudio Audio() => new(true, null, [], []);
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
        public void Dispose() { }
    }

    [Fact]
    public async Task TurningListeningOffStopsACaptureBlockedOnAPhoneThatStoppedReading()
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux())) return;
        var path = Path.Combine(_dir, "stuck.json");
        const string On = ListenTestConfig.On;
        File.WriteAllText(path, On);
        var store = new ConfigStore(path);
        var native = new OnePacket();
        using var deck = new ControlDeck(store, native, NullLogger<ControlDeck>.Instance) { ListenCheckMs = 50 };
        var context = new DefaultHttpContext();
        context.Response.Body = new StuckBody();
        var listening = deck.Listen(null, ListenTestConfig.Widget, context.Response, CancellationToken.None);
        await Task.Delay(150);
        Assert.False(listening.IsCompleted); // blocked writing the first packet
        Assert.Null(store.Save(ListenTestConfig.Off));
        await listening.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(native.Ended.Task.IsCompleted); // the capture was released
    }
}

/// <summary>Listening needs the opt-in (on Linux its own key) and a "Listen to PC audio" widget this phone shows.</summary>
public sealed class ListenWidgetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-listen-widget-" + Guid.NewGuid().ToString("N"));
    public ListenWidgetTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class Counting : IDeckNative
    {
        public int Listens;
        public async IAsyncEnumerable<DeckAudioPacket> Listen([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Listens++;
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }
        public DeckAudio Audio() => new(true, null, [], []);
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
        public void Dispose() { }
    }

    private async Task<(int Status, int Listens)> Ask(string config, string? widget)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, config);
        var native = new Counting();
        using var deck = new ControlDeck(new ConfigStore(path), native, NullLogger<ControlDeck>.Instance) { ListenCheckMs = 50 };
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        using var stop = new CancellationTokenSource(300);
        try { await deck.Listen(null, widget, context.Response, stop.Token); } catch (OperationCanceledException) { }
        return (context.Response.StatusCode, native.Listens);
    }

    [Theory]
    [InlineData(null)]       // no widget named: the phone token alone opens nothing
    [InlineData("p/other")]  // a widget that is not on the page
    public async Task NoCaptureWithoutAShownListenWidget(string? widget)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux())) return;
        Assert.Equal((403, 0), await Ask(ListenTestConfig.On, widget));
        Assert.Equal((403, 0), await Ask(ListenTestConfig.NoWidget, "p/m")); // another widget type
    }

    [Fact]
    public async Task TheShownListenWidgetListens()
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux())) return;
        Assert.Equal(1, (await Ask(ListenTestConfig.On, ListenTestConfig.Widget)).Listens);
    }

    [Fact]
    public async Task AnOldWindowsOptInDoesNotStartCaptureOnLinux()
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux())) return;
        var (status, listens) = await Ask(ListenTestConfig.OldKeyOnly, ListenTestConfig.Widget);
        if (OperatingSystem.IsLinux()) Assert.Equal((403, 0), (status, listens)); // asked afresh: linuxListening
        else Assert.Equal(1, listens);                                           // Windows keeps its switch
    }

    [Fact]
    public async Task RemovingTheWidgetEndsTheStream()
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux())) return;
        var path = Path.Combine(_dir, "remove.json");
        File.WriteAllText(path, ListenTestConfig.On);
        var store = new ConfigStore(path);
        using var deck = new ControlDeck(store, new Counting(), NullLogger<ControlDeck>.Instance) { ListenCheckMs = 50 };
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var listening = deck.Listen(null, ListenTestConfig.Widget, context.Response, CancellationToken.None);
        await Task.Delay(150);
        Assert.False(listening.IsCompleted);
        Assert.Null(store.Save(ListenTestConfig.NoWidget));
        await listening.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
