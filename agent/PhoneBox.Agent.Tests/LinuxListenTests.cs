using PhoneBox.Agent;
using Xunit;

/// <summary>"Listen to PC audio" on Linux: the default output's monitor through parec, PipeWire only.</summary>
public sealed class LinuxListenTests
{
    private const string Sink = "alsa_output.usb-Focusrite_Scarlett_2i2-00.Direct__sink";
    private static Func<IReadOnlyList<string>, string?> Pactl(bool pipeWire) => args => string.Join(' ', args) switch
    {
        "info" => $"Server Name: {(pipeWire ? "PulseAudio (on PipeWire 1.6.2)" : "pulseaudio")}\nDefault Sink: {Sink}\nDefault Source: mic\n",
        "list sources" => $"Source #1\n\tName: {Sink}.monitor.fake\n\tMonitor of Sink: n/a\n\nSource #2\n\tName: scarlett-monitor\n\tMonitor of Sink: {Sink}\n",
        _ => "",
    };

    private static PortableDeckNative Native(bool pipeWire, byte[] audio, List<string> started, Action? stopped = null, Func<long>? clock = null)
    {
        var media = new MediaMonitor(Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaMonitor>.Instance);
        return new PortableDeckNative(new AudioControl(), media, _ => null, new PulseDeckAudio(Pactl(pipeWire)),
            captureStarter: args => { started.Add(string.Join(' ', args)); return new(new MemoryStream(audio), stopped ?? (() => { })); })
        {
            ListenClock = clock ?? (() => Environment.TickCount64),
        };
    }

    [Fact]
    public async Task TheDefaultOutputsMonitorIsHeardAsSixteenBitPcm()
    {
        var sound = new byte[PortableDeckNative.ListenRate / 25 * 4 * 2];
        for (var i = 0; i < sound.Length; i += 2) sound[i + 1] = 0x10; // a quiet tone
        var started = new List<string>();
        var stopped = 0;
        using var native = Native(true, sound, started, () => stopped++);
        var packets = new List<DeckAudioPacket>();
        await foreach (var p in native.Listen(CancellationToken.None)) packets.Add(p);
        Assert.Equal(2, packets.Count);
        Assert.All(packets, p => Assert.Equal((48000, 2, 16, "Pcm"), (p.Rate, p.Channels, p.Bits, p.Encoding)));
        Assert.Equal(sound.Length / 2, Convert.FromBase64String(packets[0].Data!).Length);
        var args = Assert.Single(started);
        Assert.Contains("--device=scarlett-monitor", args); // the listed monitor, never the look-alike
        Assert.Contains("--property=node.dont-reconnect=true", args);
        Assert.Contains("--property=node.dont-fallback=true", args);
        Assert.Equal(1, stopped);
    }

    [Fact]
    public async Task SilenceIsNotSent()
    {
        using var native = Native(true, new byte[PortableDeckNative.ListenRate / 25 * 4 * 3], []);
        var packets = new List<DeckAudioPacket>();
        await foreach (var p in native.Listen(CancellationToken.None)) packets.Add(p);
        Assert.All(packets, p => Assert.Null(p.Data));
    }

    [Fact]
    public async Task UnderPulseAudioItselfNothingIsCaptured()
    {
        var started = new List<string>();
        using var native = Native(false, new byte[1000], started);
        await foreach (var _ in native.Listen(CancellationToken.None)) Assert.Fail("no packet");
        Assert.Empty(started);
    }

    /// <summary>parec's output while it runs: a read blocks, whatever its token, until the capture is stopped.</summary>
    private sealed class BlockingOutput : Stream
    {
        public readonly ManualResetEventSlim Stopped = new();
        public override int Read(byte[] buffer, int offset, int count) { Stopped.Wait(); return 0; }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.Run(() => Read(buffer, offset, count), CancellationToken.None);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Task.Run(() => Read([], 0, 0), CancellationToken.None));
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    [Fact]
    public async Task TheCaptureStopsWhenThePhoneLeavesEvenWhileAReadBlocks()
    {
        var output = new BlockingOutput();
        var stops = 0;
        var media = new MediaMonitor(Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaMonitor>.Instance);
        using var native = new PortableDeckNative(new AudioControl(), media, _ => null, new PulseDeckAudio(Pactl(true)),
            captureStarter: _ => new(output, () => { Interlocked.Increment(ref stops); output.Stopped.Set(); }));
        using var leave = new CancellationTokenSource();
        var listening = Task.Run(async () =>
        {
            try { await foreach (var _ in native.Listen(leave.Token)) { } }
            catch (OperationCanceledException) { }
        });
        await Task.Delay(100);
        leave.Cancel(); // the phone leaves while parec has nothing to say (quiet output, a read that ignores the token)
        Assert.True(output.Stopped.Wait(2000), "parec was not stopped");
        await listening.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, stops); // stopped once, not again when the stream ends
    }

    /// <summary>parec's output: some sound, then nothing until the capture is stopped (a quiet output).</summary>
    private sealed class SoundThenQuiet(byte[] sound) : Stream
    {
        private readonly MemoryStream _sound = new(sound);
        public readonly ManualResetEventSlim Stopped = new();
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _sound.Read(buffer, offset, count);
            if (n > 0) return n;
            Stopped.Wait();
            return 0;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = _sound.Read(buffer.Span);
            return n > 0 ? new(n) : new(Task.Run(() => { Stopped.Wait(); return 0; }, CancellationToken.None));
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    [Fact]
    public async Task SoundQueuedBeforeAStallIsDroppedOnceItIsOld()
    {
        const int Packets = 3;
        var sound = new byte[PortableDeckNative.ListenRate / 25 * 4 * Packets];
        for (var i = 0; i < Packets; i++) sound[i * (sound.Length / Packets) + 1] = (byte)(i + 1);
        var output = new SoundThenQuiet(sound);
        long now = 0;
        var media = new MediaMonitor(Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaMonitor>.Instance);
        using var native = new PortableDeckNative(new AudioControl(), media, _ => null, new PulseDeckAudio(Pactl(true)),
            captureStarter: _ => new(output, () => output.Stopped.Set())) { ListenClock = () => Interlocked.Read(ref now) };
        using var leave = new CancellationTokenSource();
        var packets = native.Listen(leave.Token).GetAsyncEnumerator(leave.Token);
        try
        {
            Assert.True(await packets.MoveNextAsync());
            Assert.Equal(1, Convert.FromBase64String(packets.Current.Data!)[1]);
            await Task.Delay(300); // the other two are queued meanwhile, while the phone's write is stuck
            Interlocked.Exchange(ref now, PortableDeckNative.ListenMaxAgeMs + 1);
            leave.CancelAfter(500);
            var late = new List<DeckAudioPacket>();
            try { while (await packets.MoveNextAsync()) late.Add(packets.Current); }
            catch (OperationCanceledException) { }
            Assert.DoesNotContain(late, p => p.Data is not null); // nothing from before the stall reaches the phone
        }
        finally { await packets.DisposeAsync(); }
    }

    [Fact]
    public async Task ASlowPhoneGetsTheNewestAudioNotABuildUp()
    {
        const int Packets = 60; // 2.4 s of sound, arriving at once
        var sound = new byte[PortableDeckNative.ListenRate / 25 * 4 * Packets];
        for (var i = 0; i < Packets; i++) sound[i * (sound.Length / Packets) + 1] = (byte)(i + 1); // each packet marked
        // the clock stands still: this is about the queue's size, not the age limit (SoundQueuedBeforeAStallIsDroppedOnceItIsOld)
        using var native = Native(true, sound, [], clock: () => 0);
        var read = new List<DeckAudioPacket>();
        var first = true;
        await foreach (var p in native.Listen(CancellationToken.None))
        {
            read.Add(p);
            if (first) { first = false; await Task.Delay(500); } // the phone stalls while the capture runs ahead
        }
        Assert.True(read.Count <= PortableDeckNative.ListenQueue + 2, $"{read.Count} packets queued");
        // the last packet heard is the newest one, not one from before the stall
        Assert.Equal(Packets, Convert.FromBase64String(read[^1].Data!)[1]);
    }
}
