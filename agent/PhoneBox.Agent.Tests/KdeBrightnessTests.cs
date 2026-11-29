using PhoneBox.Agent;
using Xunit;

/// <summary>Display brightness on KDE Plasma through PowerDevil's org.kde.ScreenBrightness (busctl --json=short answers
/// as Plasma 6.6 gives them: two external monitors).</summary>
public sealed class KdeBrightnessTests
{
    private const string Names = """{"type":"as","data":["display0","display4"]}""";
    private static string Props(string label, int brightness, int max = 10000, bool internalPanel = false) =>
        "{\"type\":\"a{sv}\",\"data\":[{\"Brightness\":{\"type\":\"i\",\"data\":" + brightness + "},\"IsInternal\":{\"type\":\"b\",\"data\":"
        + (internalPanel ? "true" : "false") + "},\"Label\":{\"type\":\"s\",\"data\":\"" + label + "\"},\"MaxBrightness\":{\"type\":\"i\",\"data\":" + max + "}}]}";

    private static (KdeBrightness Backend, List<string> Calls) Fake(bool plasma = true)
    {
        var calls = new List<string>();
        var backend = new KdeBrightness(args =>
        {
            var line = string.Join(' ', args);
            calls.Add(line);
            if (!plasma) return null; // GNOME: no such service, busctl fails
            if (line.Contains("DisplaysDBusNames")) return Names;
            if (line.Contains("/display0 org.freedesktop.DBus.Properties GetAll")) return Props("Samsung Electric Company LS27DG30X", 10000);
            if (line.Contains("/display4 org.freedesktop.DBus.Properties GetAll")) return Props("eDP-1", 2500, 10000, internalPanel: true);
            if (line.Contains("SetBrightness")) return "";
            return null;
        });
        return (backend, calls);
    }

    [Fact]
    public void PlasmasDisplaysAreListedWithTheirLevelInPercent()
    {
        var (backend, _) = Fake();
        var list = backend.List();
        Assert.Equal(2, list.Count);
        Assert.Equal(new DeckMonitor("kde:display0", "Samsung Electric Company LS27DG30X", 100, 0, 0, 0), list[0]);
        Assert.Equal(new DeckMonitor("kde:display4", "eDP-1 (built-in)", 25, 0, 0, 0), list[1]);
    }

    [Fact]
    public void APercentBecomesTheDisplaysOwnLevelWithoutAnIndicator()
    {
        var (backend, calls) = Fake();
        Assert.True(backend.Set("kde:display4", 40));
        Assert.Contains("call org.kde.ScreenBrightness /org/kde/ScreenBrightness/display4 org.kde.ScreenBrightness.Display SetBrightness iu 4000 1", calls);
    }

    [Theory]
    [InlineData("kde:display9", 50)]        // not listed now
    [InlineData("kde:../../x", 50)]         // never part of an object path
    [InlineData("kde:display0 extra", 50)]
    [InlineData("\\\\.\\DISPLAY1", 50)]     // a Windows id
    [InlineData("kde:display0", 101)]
    [InlineData("kde:display0", -1)]
    public void OnlyAListedDisplayAndAPercentAreSet(string id, int percent)
    {
        var (backend, calls) = Fake();
        Assert.False(backend.Set(id, percent));
        Assert.DoesNotContain(calls, c => c.Contains("SetBrightness"));
    }

    [Fact]
    public void WithoutPlasmaNothingIsListedOrSet()
    {
        var (backend, _) = Fake(plasma: false);
        Assert.Empty(backend.List());
        Assert.False(backend.Set("kde:display0", 50));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"type":"as","data":"display0"}""")]
    public void AnUnexpectedAnswerListsNothing(string? json) => Assert.Empty(KdeBrightness.ParseNames(json));

    [Fact]
    public void ADisplayWithoutLevelsIsLeftOut()
    {
        Assert.Null(KdeBrightness.ParseDisplay("""{"type":"a{sv}","data":[{"Label":{"type":"s","data":"X"}}]}""", "display0"));
        Assert.Equal(("display0", 5, 10), KdeBrightness.ParseDisplay("""{"type":"a{sv}","data":[{"Brightness":{"type":"i","data":5},"MaxBrightness":{"type":"i","data":10}}]}""", "display0"));
        Assert.Null(KdeBrightness.Percent(5, 0));
        Assert.Equal(100, KdeBrightness.Percent(20, 10));
    }

    [Fact]
    public void TheLinuxDeckUsesIt()
    {
        var (backend, _) = Fake();
        using var media = new MediaMonitor(Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaMonitor>.Instance);
        using var native = new PortableDeckNative(new AudioControl(), media, _ => null, brightness: backend);
        Assert.Equal(2, native.Monitors().Count);
        Assert.True(native.Brightness("kde:display0", 70));
    }
}
