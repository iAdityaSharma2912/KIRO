using PhoneBox.Agent;
using Xunit;

/// <summary>Which MPRIS player Now Playing shows and controls on Linux, from <c>playerctl --all-players metadata</c>.</summary>
public sealed class LinuxMediaPlayerTests
{
    private static string Line(string instance, string status, string title, string name) =>
        $"{instance}\t{status}\t{title}\tArtist\tAlbum\t1000000\t200000000\thttps://example.com/a.jpg\t{name}";

    [Fact]
    public void APlayingPlayerWinsOverAPausedOneListedFirst()
    {
        // without playerctld, playerctl's default player is the first one: a paused tab hid the music
        var lines = Line("chromium.instance42", "Paused", "Old tab", "chromium") + "\n" + Line("spotify", "Playing", "Song", "spotify") + "\n";
        var f = MediaMonitor.PickPlayer(lines, null)!;
        Assert.Equal("spotify", f[0]);
        Assert.Equal("Song", f[2]);
    }

    [Fact]
    public void TheShownPlayerStaysWhilePlayingAndAfterItPauses()
    {
        var both = Line("firefox.instance_1_9", "Playing", "Video", "firefox") + "\n" + Line("vlc", "Playing", "Film", "vlc");
        Assert.Equal("vlc", MediaMonitor.PickPlayer(both, "vlc")![0]);  // two playing: no flipping between them
        var paused = Line("firefox.instance_1_9", "Stopped", "Video", "firefox") + "\n" + Line("vlc", "Paused", "Film", "vlc");
        Assert.Equal("vlc", MediaMonitor.PickPlayer(paused, "vlc")![0]); // paused: still the one to resume
        Assert.Equal("firefox.instance_1_9", MediaMonitor.PickPlayer(paused, "gone")![0]); // gone: the first
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("No players found\n")]
    [InlineData("vlc\tPlaying\tonly three")]
    public void NoCompleteLineIsNothingPlaying(string? lines) => Assert.Null(MediaMonitor.PickPlayer(lines, null));

    [Fact]
    public void ATitleWithATabLeftAsIsStillParsesTheOtherPlayers()
    {
        var lines = "broken\n" + Line("mpv", "Playing", "Track", "mpv");
        Assert.Equal("mpv", MediaMonitor.PickPlayer(lines, null)![0]);
    }

    [Theory]
    [InlineData("firefox", "Firefox")]
    [InlineData("chromium", "Chromium")]
    [InlineData("vlc", "VLC")]
    [InlineData("plasma-browser-integration", "Browser")]
    [InlineData("kdeconnect", "KDE Connect")]
    [InlineData("spotify", "Spotify")]
    [InlineData("elisa", "Elisa")]
    [InlineData("", "Player")]
    public void ThePlayerNameReadsAsTheApp(string name, string app) => Assert.Equal(app, MediaMonitor.PlayerApp(name));

    [Fact]
    public void ControlsGoToTheShownPlayer()
    {
        Assert.Equal(["--player", "firefox.instance_1_9", "play-pause"], MediaMonitor.PlayerctlArgs("firefox.instance_1_9", "play-pause"));
        Assert.Equal(["next"], MediaMonitor.PlayerctlArgs(null, "next"));
    }

    [Fact]
    public void AFailingPlayerAfterACompleteLineKeepsTheOneThatAnswered()
    {
        if (OperatingSystem.IsWindows()) return;
        // playerctl --all-players prints the players it read, then exits 1 when another one fails (a player leaving the
        // bus): Now Playing keeps the one that answered, and a half-written line does not count
        var printed = Line("spotify", "Playing", "Song", "spotify") + "\nvlc\tPlay";
        string[] script = ["-c", "printf '%s' \"$1\"; echo 'Could not execute command: player vanished' >&2; exit 1", "sh", printed];
        Assert.Null(Sh.Run("/bin/sh", script)); // a control command still fails on a nonzero exit
        var kept = Sh.RunKeepingOutput("/bin/sh", script);
        Assert.Equal(printed, kept);
        var f = MediaMonitor.PickPlayer(kept, null)!;
        Assert.Equal("spotify", f[0]);
        Assert.Equal("Song", f[2]);
    }

    [Fact]
    public void AMissingToolKeepsNoOutput() => Assert.Null(Sh.RunKeepingOutput("/nonexistent/playerctl", "metadata"));
}
