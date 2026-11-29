using PhoneBox.Agent;
using Xunit;

/// <summary>"An app is in front" on KDE Plasma under Wayland: a KWin script reports the active window's class, and
/// dbus-monitor's output (as Plasma 6.6 gives it) is read back.</summary>
public sealed class KWinFrontWindowTests
{
    private sealed class Fake
    {
        public readonly List<string> Calls = [];
        public Action<string>? Line;
        public Action? Ended;
        public int Watchers, Stopped;
        public bool Loaded;
        public bool CanWatch = true;
        public int StartFailures;
        public int UnloadFailures;
        public long Clock;

        public KWinFrontWindow Create() => new(args =>
        {
            var call = string.Join(' ', args);
            Calls.Add(call);
            if (call.Contains(" loadScript ")) { Loaded = true; return "i 0"; }
            if (call.Contains(" unloadScript ") && UnloadFailures > 0) { UnloadFailures--; return null; }
            if (call.Contains(" unloadScript ")) { var was = Loaded; Loaded = false; return was ? "b true" : "b false"; }
            if (call.Contains(" isScriptLoaded ")) return Loaded ? "b true" : "b false";
            if (call.EndsWith("org.kde.kwin.Scripting start") && StartFailures > 0) { StartFailures--; return null; }
            return "";
        }, (line, ended) =>
        {
            if (!CanWatch) return null;
            Watchers++;
            Line = line;
            Ended = ended;
            return new Stop(this);
        }, Path.Combine(Path.GetTempPath(), "pb-kwin-" + Guid.NewGuid().ToString("N") + ".js"), () => Clock);

        private sealed class Stop(Fake f) : IDisposable { public void Dispose() => f.Stopped++; }

        public void Report(string cls)
        {
            Line!("method call time=1795914144.936662 sender=:1.25 -> destination=net.oxog.PhoneBox.Front serial=5989 path=/Front; interface=net.oxog.PhoneBox.Front; member=Active");
            Line!($"   string \"{cls}\"");
        }
    }

    [Fact]
    public void TheFirstAskLoadsTheScriptAndTheReportsGiveTheClass()
    {
        var f = new Fake();
        using var kwin = f.Create();
        Assert.Null(kwin.Current()); // nothing reported yet
        Assert.Equal(1, f.Watchers);
        // a copy a crash left behind is unloaded before the load: never two
        var unload = f.Calls.FindIndex(c => c.Contains(" unloadScript s phonebox-front"));
        var load = f.Calls.FindIndex(c => c.Contains(" loadScript ss ") && c.EndsWith(" phonebox-front"));
        Assert.True(unload >= 0 && load > unload);
        Assert.Contains(f.Calls, c => c.EndsWith("org.kde.kwin.Scripting start"));
        f.Report("org.kde.konsole");
        Assert.Equal("org.kde.konsole", kwin.Current());
        f.Report("firefox");
        Assert.Equal("firefox", kwin.Current());
        f.Report(""); // the desktop itself: no window
        Assert.Null(kwin.Current());
        Assert.Equal(1, f.Watchers);
    }

    [Fact]
    public void TheScriptIsUnloadedWhenNoRuleAsksAndWhenTheAgentStops()
    {
        var f = new Fake();
        var kwin = f.Create();
        kwin.Current();
        f.Report("discord");
        f.Clock = KWinFrontWindow.IdleMs - 1;
        kwin.Idle();
        Assert.True(f.Loaded);
        f.Clock = KWinFrontWindow.IdleMs;
        kwin.Idle();
        Assert.False(f.Loaded);
        Assert.Equal(1, f.Stopped);
        f.Clock += 1000; // an idle stop is no failure: the next ask starts at once
        Assert.Null(kwin.Current()); // asked again: loaded again, and nothing stale
        Assert.True(f.Loaded);
        kwin.Dispose();
        Assert.False(f.Loaded);
        Assert.Equal(2, f.Stopped);
    }

    [Fact]
    public void AScriptKWinDroppedIsLoadedAgain()
    {
        var f = new Fake();
        using var kwin = f.Create();
        kwin.Current();
        f.Loaded = false; // KWin restarted
        f.Clock = KWinFrontWindow.CheckMs - 1;
        kwin.Current();
        Assert.False(f.Loaded);
        f.Clock = KWinFrontWindow.CheckMs;
        kwin.Current();
        Assert.True(f.Loaded);
    }

    [Fact]
    public void AWatcherThatEndsIsNotRestartedInALoop()
    {
        var f = new Fake();
        using var kwin = f.Create();
        kwin.Current();
        f.Report("firefox");
        f.Ended!(); // dbus-monitor exited
        Assert.Null(kwin.Current());
        Assert.Equal(1, f.Watchers);
        f.Clock = KWinFrontWindow.RetryMs;
        kwin.Current();
        Assert.Equal(2, f.Watchers);
    }

    [Fact]
    public void AScriptLeftByAWatcherThatEndedIsStillUnloaded()
    {
        var f = new Fake();
        var kwin = f.Create();
        kwin.Current();
        f.Ended!(); // dbus-monitor exited while KWin runs on
        Assert.Equal(1, f.Stopped); // its process is released
        Assert.True(f.Loaded);
        f.Clock = KWinFrontWindow.IdleMs;
        kwin.Idle();
        Assert.False(f.Loaded);
        kwin.Current();
        f.Ended!();
        kwin.Dispose();
        Assert.False(f.Loaded);
    }

    [Fact]
    public void AnUnloadThatFailedIsTriedAgain()
    {
        var f = new Fake();
        var kwin = f.Create();
        kwin.Current();
        f.UnloadFailures = 1;
        f.Clock = KWinFrontWindow.IdleMs;
        kwin.Idle();
        Assert.True(f.Loaded); // KWin didn't take it
        kwin.Idle();
        Assert.False(f.Loaded);
        kwin.Current();
        f.UnloadFailures = 1;
        kwin.Dispose(); // the agent stops: one try
        Assert.True(f.Loaded);
    }

    [Fact]
    public void AStartThatFailedIsTriedAgain()
    {
        var f = new Fake { StartFailures = 1 };
        using var kwin = f.Create();
        kwin.Current();
        var starts = () => f.Calls.Count(c => c.EndsWith("org.kde.kwin.Scripting start"));
        Assert.Equal(1, starts());
        f.Clock = KWinFrontWindow.PendingRetryMs - 1;
        kwin.Current();
        Assert.Equal(1, starts());
        f.Clock = KWinFrontWindow.PendingRetryMs;
        kwin.Current(); // registered but never run: started again, though isScriptLoaded says true
        Assert.Equal(2, starts());
        f.Clock = KWinFrontWindow.PendingRetryMs * 3;
        kwin.Current();
        Assert.Equal(2, starts()); // it ran: back to the slow check
    }

    [Fact]
    public void ALineFromAStoppedWatcherChangesNothing()
    {
        var f = new Fake();
        var kwin = f.Create();
        kwin.Current();
        var old = f.Line!;
        f.Clock = KWinFrontWindow.IdleMs;
        kwin.Idle();
        old("method call time=1 sender=:1.25 -> destination=net.oxog.PhoneBox.Front serial=9 path=/Front; interface=net.oxog.PhoneBox.Front; member=Active");
        old("   string \"org.kde.konsole\"");
        Assert.Null(kwin.Current()); // restarted by this ask; the late line was the stopped watcher's
        old("method call time=1 sender=:1.25 -> destination=net.oxog.PhoneBox.Front serial=9 path=/Front; interface=net.oxog.PhoneBox.Front; member=Active");
        old("   string \"org.kde.konsole\"");
        Assert.Null(kwin.Current());
        f.Report("firefox"); // the new watcher's
        Assert.Equal("firefox", kwin.Current());
        kwin.Dispose();
    }

    [Fact]
    public void WithoutAWatcherNoScriptIsLoaded()
    {
        var f = new Fake { CanWatch = false };
        using var kwin = f.Create();
        Assert.Null(kwin.Current());
        Assert.DoesNotContain(f.Calls, c => c.Contains("loadScript"));
    }

    [Theory]
    [InlineData("org.kde.dolphin", "org.kde.dolphin")]
    [InlineData("steam_app_1808500", "steam_app_1808500")]
    [InlineData("My Secret Document — Writer", null)] // anything that isn't an app id (a title) is dropped
    [InlineData("a\\\"b", null)]
    public void OnlyAnAppIdIsKept(string value, string? kept)
    {
        var f = new Fake();
        using var kwin = f.Create();
        kwin.Current();
        f.Report(value);
        Assert.Equal(kept, kwin.Current());
    }

    [Fact]
    public void AnotherCallsArgumentIsNotTaken()
    {
        var f = new Fake();
        using var kwin = f.Create();
        kwin.Current();
        f.Line!("method call time=1 sender=:1.9 -> destination=org.example serial=1 path=/x; interface=org.example.Other; member=Active");
        f.Line!("   string \"evil\"");
        Assert.Null(kwin.Current());
    }

    [Theory]
    [InlineData("wayland-0", "KDE", true)]
    [InlineData("wayland-0", "ubuntu:GNOME", false)]
    [InlineData(null, "KDE", false)]          // X11: xdotool answers
    [InlineData("wayland-0", null, false)]
    public void OnlyPlasmaUnderWayland(string? wayland, string? desktop, bool applies) =>
        Assert.Equal(applies, KWinFrontWindow.Applies(k => k == "WAYLAND_DISPLAY" ? wayland : k == "XDG_CURRENT_DESKTOP" ? desktop : null));

    [Fact]
    public void TheScriptReportsTheClassNeverTheTitle()
    {
        Assert.Contains("resourceClass", KWinFrontWindow.Script);
        // Plasma 6's names, and Plasma 5.27's
        Assert.Contains("workspace.windowActivated || workspace.clientActivated", KWinFrontWindow.Script);
        Assert.Contains("workspace.activeClient", KWinFrontWindow.Script);
        Assert.DoesNotContain("caption", KWinFrontWindow.Script);
        Assert.Contains("sender='org.kde.KWin'", KWinFrontWindow.Match);
        Assert.Contains("interface='net.oxog.PhoneBox.Front'", KWinFrontWindow.Match);
    }

    /// <summary>Against the real KWin (Plasma under Wayland), only when asked: PHONEBOX_LIVE_KWIN=1.</summary>
    [Fact]
    public async Task LiveOnThisDesktop()
    {
        if (Environment.GetEnvironmentVariable("PHONEBOX_LIVE_KWIN") != "1") return;
        using var kwin = KWinFrontWindow.TryCreate();
        Assert.NotNull(kwin);
        string? front = null;
        for (var i = 0; i < 30 && front is null; i++) { front = kwin!.Current(); await Task.Delay(100); }
        Assert.False(string.IsNullOrEmpty(front));
        Console.WriteLine("front: " + front);
    }
}
