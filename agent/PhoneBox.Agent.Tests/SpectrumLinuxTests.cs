using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>The Spectrum bars on Linux: parec on the default output's monitor, behind "Show sound levels on Linux".</summary>
public sealed class SpectrumLinuxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-spectrum-" + Guid.NewGuid().ToString("N"));
    public SpectrumLinuxTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private const string Sink = "alsa_output.usb-Focusrite_Scarlett_2i2-00.Direct__sink";
    private static string Info(bool pipeWire) => $"Server Name: {(pipeWire ? "PulseAudio (on PipeWire 1.6.2)" : "pulseaudio")}\nDefault Sink: {Sink}\nDefault Source: mic\n";
    // a microphone named like a monitor, and the real monitor, listed by "Monitor of Sink"
    private const string Sources = $"""
        Source #1
        	Name: {Sink}.monitor.fake
        	Monitor of Sink: n/a

        Source #2
        	Name: scarlett-monitor
        	Monitor of Sink: {Sink}
        """;

    private static Func<IReadOnlyList<string>, string?> Pactl(bool pipeWire) => args => string.Join(' ', args) switch
    {
        "info" => Info(pipeWire), "list sources" => Sources, "get-default-sink" => Sink, _ => null,
    };

    private ConfigStore Config(bool linuxLevels, bool widget = true)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, $$$"""{"controls":{"linuxLevels":{{{(linuxLevels ? "true" : "false")}}}},"pages":[{"id":"p","enabled":true,"widgets":[{{{(widget ? "{\"id\":\"s\",\"type\":\"spectrum\"}" : "")}}}]}]}""");
        return new ConfigStore(path);
    }

    [Fact]
    public void TheMonitorIsTheDefaultOutputsListedOneOnPipeWireOnly()
    {
        Assert.Equal((Sink, "scarlett-monitor"), SpectrumAnalyzer.DefaultMonitor(Pactl(pipeWire: true)));
        Assert.Null(SpectrumAnalyzer.DefaultMonitor(Pactl(pipeWire: false))); // PulseAudio itself: nothing is captured
    }

    [Fact]
    public void TheCaptureIsNeverMovedOrFirstLinkedToAMicrophone()
    {
        var args = SpectrumAnalyzer.ParecArgs("scarlett-monitor");
        Assert.Contains("--property=node.dont-reconnect=true", args);
        Assert.Contains("--property=node.dont-fallback=true", args);
        Assert.Contains("--device=scarlett-monitor", args);
    }

    [Theory]
    [InlineData(false, true)]  // the switch is off: nothing starts, as with the meters
    [InlineData(true, false)]  // no Spectrum widget on an enabled page
    public void NothingStartsWithoutTheSwitchOrTheWidget(bool linuxLevels, bool widget)
    {
        if (!OperatingSystem.IsLinux()) return;
        var starts = 0;
        using var spectrum = new SpectrumAnalyzer(Config(linuxLevels, widget), NullLogger<SpectrumAnalyzer>.Instance)
        {
            Pactl = Pactl(pipeWire: true), StartParec = _ => { starts++; return null; },
        };
        spectrum.Want();
        Assert.Equal(0, starts);
        Assert.False(spectrum.Active);
    }

    [Fact]
    public void WithTheSwitchOnTheMonitorIsCaptured()
    {
        if (!OperatingSystem.IsLinux()) return;
        var started = new List<string>();
        using var spectrum = new SpectrumAnalyzer(Config(linuxLevels: true), NullLogger<SpectrumAnalyzer>.Instance)
        {
            Pactl = Pactl(pipeWire: true), StartParec = a => { started.Add(string.Join(' ', a)); return null; },
        };
        Assert.True(spectrum.Want());
        Assert.Contains(started, a => a.Contains("--device=scarlett-monitor"));
    }

    /// <summary>A stream that hands out its bytes in the given pieces, as a pipe may.</summary>
    private sealed class Pieces(byte[] data, params int[] sizes) : Stream
    {
        private int _at, _piece;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_at >= data.Length) return 0;
            var n = Math.Min(Math.Min(count, _piece < sizes.Length ? sizes[_piece++] : count), data.Length - _at);
            Array.Copy(data, _at, buffer, offset, n);
            _at += n;
            return n;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => data.Length; public override long Position { get => _at; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    [Fact]
    public void AFrameSplitAcrossReadsIsNotLost()
    {
        // two 16-bit stereo frames, +0.5 and -0.5, arriving as reads of 5 and 3 bytes
        var data = new byte[8];
        BitConverter.TryWriteBytes(data.AsSpan(0), (short)16384); BitConverter.TryWriteBytes(data.AsSpan(2), (short)16384);
        BitConverter.TryWriteBytes(data.AsSpan(4), (short)-16384); BitConverter.TryWriteBytes(data.AsSpan(6), (short)-16384);
        using var spectrum = new SpectrumAnalyzer(Config(linuxLevels: true), NullLogger<SpectrumAnalyzer>.Instance);
        spectrum.ReadFrames(new Pieces(data, 5, 3));
        Assert.Equal([0.5f, -0.5f], spectrum.RingSnapshot(2));
    }

    [Fact]
    public void ACaptureWhoseReaderCannotStartIsStopped()
    {
        if (!OperatingSystem.IsLinux()) return;
        System.Diagnostics.Process? started = null;
        var pid = 0;
        using var spectrum = new SpectrumAnalyzer(Config(linuxLevels: true), NullLogger<SpectrumAnalyzer>.Instance)
        {
            Pactl = Pactl(pipeWire: true),
            StartParec = _ =>
            {
                started = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sleep", "30")
                    { RedirectStandardOutput = true, RedirectStandardError = true });
                pid = started!.Id;
                return started;
            },
            StartReader = _ => throw new OutOfMemoryException("no thread"),
        };
        spectrum.Want();
        Assert.NotNull(started);
        // killed (and released), not left running unread
        Assert.True(SpinWait.SpinUntil(() => Gone(pid), 5000));
        Assert.False(spectrum.Active);
    }

    /// <summary>The process has exited: no longer listed, or a zombie (the race between the two reads counts as gone).</summary>
    private static bool Gone(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/stat").Split(' ')[2] == "Z"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    [Fact]
    public void TurningTheSwitchOffWhileTheMonitorIsLookedUpStartsNothing()
    {
        if (!OperatingSystem.IsLinux()) return;
        var path = Path.Combine(_dir, "switch.json");
        const string On = """{"controls":{"linuxLevels":true},"pages":[{"id":"p","enabled":true,"widgets":[{"id":"s","type":"spectrum"}]}]}""";
        File.WriteAllText(path, On);
        var store = new ConfigStore(path);
        var starts = 0;
        using var spectrum = new SpectrumAnalyzer(store, NullLogger<SpectrumAnalyzer>.Instance)
        {
            Pactl = args =>
            {
                // the user turns "Show sound levels on Linux" off while pactl answers
                if (args is ["list", "sources"]) store.Save(On.Replace("\"linuxLevels\":true", "\"linuxLevels\":false"));
                return Pactl(pipeWire: true)(args);
            },
            StartParec = _ => { starts++; return null; },
        };
        spectrum.Want();
        Assert.Equal(0, starts);
    }

    [Fact]
    public void ALeaseThatRunsOutWhileTheMonitorIsLookedUpStartsNothing()
    {
        if (!OperatingSystem.IsLinux()) return;
        var path = Path.Combine(_dir, "lease.json");
        File.WriteAllText(path, """{"controls":{"linuxLevels":true},"pages":[{"id":"p","enabled":true,"widgets":[{"id":"s","type":"spectrum"}]}]}""");
        var lease = typeof(SpectrumAnalyzer).GetField("_wantedUntil", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var starts = 0;
        SpectrumAnalyzer? spectrum = null;
        spectrum = new SpectrumAnalyzer(new ConfigStore(path), NullLogger<SpectrumAnalyzer>.Instance)
        {
            Pactl = args =>
            {
                // pactl answers slowly and nobody asks again meanwhile: the lease is over by the time it does
                if (args is ["list", "sources"]) lease.SetValue(spectrum, 0L);
                return Pactl(pipeWire: true)(args);
            },
            StartParec = _ => { starts++; return null; },
        };
        using (spectrum)
        {
            spectrum.Want();
            Assert.Equal(0, starts);
        }
    }

    [Fact]
    public void NothingStartsOnceDisposed()
    {
        if (!OperatingSystem.IsLinux()) return;
        var starts = 0;
        var spectrum = new SpectrumAnalyzer(Config(linuxLevels: true), NullLogger<SpectrumAnalyzer>.Instance)
        {
            Pactl = Pactl(pipeWire: true), StartParec = _ => { starts++; return null; },
        };
        spectrum.Dispose();
        spectrum.Want(); // a late ask (or a tick following a new output) after the agent stopped
        Assert.Equal(0, starts);
    }

    [Fact]
    public void NoOutputToReadIsNotLookedUpAgainOnEveryAsk()
    {
        if (!OperatingSystem.IsLinux()) return;
        var lookups = 0;
        using var spectrum = new SpectrumAnalyzer(Config(linuxLevels: true), NullLogger<SpectrumAnalyzer>.Instance)
        {
            // PulseAudio itself: no monitor is used; the panel's fallback asks every ~40 ms
            Pactl = args => { if (args is ["info"]) lookups++; return Pactl(pipeWire: false)(args); },
            StartParec = _ => null,
        };
        for (var i = 0; i < 25; i++) spectrum.Want();
        Assert.Equal(1, lookups);
    }

    [Fact]
    public void AParecThatCannotStartIsNotStartedAgainOnEveryAsk()
    {
        if (!OperatingSystem.IsLinux()) return;
        var starts = 0;
        using var spectrum = new SpectrumAnalyzer(Config(linuxLevels: true), NullLogger<SpectrumAnalyzer>.Instance)
        {
            Pactl = Pactl(pipeWire: true), StartParec = _ => { starts++; return null; },
        };
        for (var i = 0; i < 25; i++) spectrum.Want();
        Assert.Equal(1, starts);
    }

    [Fact]
    public void AParecThatEndsAtOnceIsNotRestartedOnEveryAsk()
    {
        if (!OperatingSystem.IsLinux()) return;
        var starts = 0;
        using var spectrum = new SpectrumAnalyzer(Config(linuxLevels: true), NullLogger<SpectrumAnalyzer>.Instance)
        {
            Pactl = Pactl(pipeWire: true),
            StartParec = _ =>
            {
                starts++;
                // a capture the server ends at once (the monitor went away)
                return System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("true")
                    { RedirectStandardOutput = true, RedirectStandardError = true });
            },
        };
        spectrum.Want();
        Assert.True(SpinWait.SpinUntil(() => !spectrum.Active, 5000)); // its reader saw the end and stopped it
        for (var i = 0; i < 25; i++) spectrum.Want();
        Assert.Equal(1, starts);
    }

    [Fact]
    public void ASlowPactlDoesNotHoldTheStreams()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var answer = new ManualResetEventSlim();
        using var asked = new ManualResetEventSlim();
        using var spectrum = new SpectrumAnalyzer(Config(linuxLevels: true), NullLogger<SpectrumAnalyzer>.Instance)
        {
            Pactl = args => { asked.Set(); answer.Wait(10_000); return Pactl(pipeWire: true)(args); },
            StartParec = _ => null,
        };
        var want = Task.Run(spectrum.Want);
        Assert.True(asked.Wait(5000));
        // every /api/stream frame reads Active, which takes the same lock as the start: it must not wait for pactl
        var read = Task.Run(() => spectrum.Active);
        Assert.True(read.Wait(1000), "Active waited for pactl");
        Assert.False(read.Result);
        answer.Set();
        Assert.True(want.Wait(5000));
    }

    /// <summary>Against this computer's PipeWire, only when asked: PHONEBOX_LIVE_SPECTRUM=1 (and optionally
    /// PHONEBOX_LIVE_SPECTRUM_SINK, an output that is playing, in place of the default one).</summary>
    [Fact]
    public async Task LiveOnThisComputer()
    {
        if (Environment.GetEnvironmentVariable("PHONEBOX_LIVE_SPECTRUM") != "1") return;
        var sink = Environment.GetEnvironmentVariable("PHONEBOX_LIVE_SPECTRUM_SINK");
        using var spectrum = new SpectrumAnalyzer(Config(linuxLevels: true), NullLogger<SpectrumAnalyzer>.Instance)
        {
            StartParec = sink is null ? null! : args => SpectrumAnalyzer.StartParecFor([.. args.Where(a => !a.StartsWith("--device=")), "--device=" + sink + ".monitor"]),
        };
        Assert.True(spectrum.Want());
        var loudest = 0;
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(250);
            if (spectrum.Frame() is { } f) loudest = Math.Max(loudest, f.Max());
        }
        Assert.True(spectrum.Active);
        Console.WriteLine("loudest band: " + loudest);
        if (sink is not null) Assert.True(loudest > 0, "an output that plays shows bars");
    }
}
