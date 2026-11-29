using PhoneBox.Agent;
using Xunit;

/// <summary>An agent started by the user manager before the desktop session takes the session's display variables.</summary>
public sealed class SessionEnvironmentTests
{
    // systemctl --user show-environment on Plasma 6.6 (Wayland), once the session imported its variables
    private const string Shown = """
        DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/1000/bus
        DISPLAY=:1
        HOME=/home/miki
        KDE_FULL_SESSION=true
        LANG=es_ES.UTF-8
        PATH=/usr/local/bin:/usr/bin
        WAYLAND_DISPLAY=wayland-0
        XAUTHORITY=/run/user/1000/xauth_pLSjFH
        XDG_CURRENT_DESKTOP=KDE
        XDG_SESSION_TYPE=wayland
        ODD=$'a\nb'
        """;

    [Fact]
    public void TheMissingSessionVariablesAreTakenAndNothingElse()
    {
        var env = new Dictionary<string, string> { ["PATH"] = "/agent/path", ["LANG"] = "C" };
        var taken = SessionEnvironment.Adopt(Shown, k => env.GetValueOrDefault(k), (k, v) => env[k] = v);
        Assert.Equal(["DISPLAY", "KDE_FULL_SESSION", "WAYLAND_DISPLAY", "XAUTHORITY", "XDG_CURRENT_DESKTOP", "XDG_SESSION_TYPE"], taken);
        Assert.Equal("wayland-0", env["WAYLAND_DISPLAY"]);
        Assert.Equal("/agent/path", env["PATH"]); // not a session variable: never touched
        Assert.Equal("C", env["LANG"]);
        Assert.False(SessionEnvironment.NoDisplay(k => env.GetValueOrDefault(k)));
    }

    [Fact]
    public void AVariableTheAgentHasIsKept()
    {
        var env = new Dictionary<string, string> { ["DISPLAY"] = ":0" };
        SessionEnvironment.Adopt(Shown, k => env.GetValueOrDefault(k), (k, v) => env[k] = v);
        Assert.Equal(":0", env["DISPLAY"]);
    }

    [Theory]
    [InlineData("WAYLAND_DISPLAY=$'wayland\\x01'")] // systemd escaped it
    [InlineData("WAYLAND_DISPLAY=")]
    [InlineData("WAYLAND_DISPLAY")]
    [InlineData("")]
    public void AnOddOrEmptyValueIsLeftAlone(string shown)
    {
        var env = new Dictionary<string, string>();
        Assert.Empty(SessionEnvironment.Adopt(shown, k => env.GetValueOrDefault(k), (k, v) => env[k] = v));
        Assert.True(SessionEnvironment.NoDisplay(k => env.GetValueOrDefault(k)));
    }
}
