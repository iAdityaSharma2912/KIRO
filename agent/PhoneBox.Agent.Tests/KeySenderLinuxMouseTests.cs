#if !WINDOWS
using PhoneBox.Agent;
using Xunit;
using static PhoneBox.Agent.KeySender;

/// <summary>The Trackpad on Linux: xdotool on X11, ydotool on Wayland (xdotool reaches only XWayland windows there).</summary>
[Collection("KeySender tools")]
public sealed class KeySenderLinuxMouseTests : IDisposable
{
    private readonly Func<string, string?> _find = FindTool;
    private readonly Func<bool> _wayland = OnWayland;
    private readonly Func<string, string[], TimeSpan, CancellationToken, (ToolRun, string)> _run = RunTool;
    private readonly HashSet<string> _tools = [];
    private readonly List<string> _ran = [];
    private ToolRun _result = ToolRun.Ok;
    private bool _onWayland = true;

    public KeySenderLinuxMouseTests()
    {
        FindTool = t => _tools.Contains(t) ? "/usr/bin/" + t : null;
        OnWayland = () => _onWayland;
        YdotoolMouseOk = false;
        RunTool = (tool, args, _, _) =>
        {
            if (args is ["click", "--help"]) return (ToolRun.Ok, _help);
            _ran.Add(tool + " " + string.Join(" ", args));
            return (_result, _result == ToolRun.Ok ? "" : "failed to connect socket `/tmp/.ydotool_socket'");
        };
    }

    // ydotool 1.0.4's and 0.1.8's "click --help"
    private const string Help1x = "Usage: click [OPTION]... [BUTTONS]...\n  -r, --repeat=N\n  -D, --next-delay=N\n    0xC0: left button click (down then up)";
    private const string Help01 = "Usage: click [--delay <ms>] <button>\n  button                1: left 2: right 3: middle";
    private string _help = Help1x;

    public void Dispose() { (FindTool, OnWayland, RunTool) = (_find, _wayland, _run); YdotoolMouseOk = false; }

    [Theory]
    [InlineData(new[] { "mousemove_relative", "--", "-12", "7" }, "mousemove -- -12 7")]
    [InlineData(new[] { "click", "1" }, "click 0xC0")]
    [InlineData(new[] { "click", "3" }, "click 0xC1")]
    [InlineData(new[] { "mousedown", "1" }, "click 0x40")]
    [InlineData(new[] { "mouseup", "1" }, "click 0x80")]
    [InlineData(new[] { "click", "--repeat", "2", "4" }, "mousemove --wheel -- 0 2")]   // up
    [InlineData(new[] { "click", "--repeat", "3", "5" }, "mousemove --wheel -- 0 -3")]  // down
    [InlineData(new[] { "click", "--repeat", "1", "7" }, "mousemove --wheel -- 1 0")]   // right
    [InlineData(new[] { "click", "--repeat", "1", "6" }, "mousemove --wheel -- -1 0")]  // left
    public void XdotoolsMouseActionsInYdotoolsWords(string[] xdotool, string ydotool) =>
        Assert.Equal(ydotool, string.Join(" ", YdotoolMouse(xdotool)!));

    [Theory]
    [InlineData("click 2")]
    [InlineData("click --repeat 0 4")]
    [InlineData("key ctrl+c")]
    public void AnythingElseHasNoYdotoolForm(string xdotool) => Assert.Null(YdotoolMouse(xdotool.Split(' ')));

    [Fact]
    public void OnWaylandTheTrackpadGoesThroughYdotool()
    {
        if (OperatingSystem.IsMacOS()) return;
        _tools.UnionWith(["xdotool", "ydotool"]);
        MouseClick();
        MouseRightClick();
        MouseDown();
        MouseUp();
        MouseScroll(240);
        Assert.Equal(["ydotool click 0xC0", "ydotool click 0xC1", "ydotool click 0x40", "ydotool click 0x80", "ydotool mousemove --wheel -- 0 2"], _ran);
    }

    [Fact]
    public void OnX11XdotoolStaysAndYdotoolStandsInWithoutIt()
    {
        if (OperatingSystem.IsMacOS()) return;
        _onWayland = false;
        _tools.UnionWith(["xdotool", "ydotool"]);
        MouseClick();
        _tools.Remove("xdotool");
        MouseClick();
        Assert.Equal(["xdotool click 1", "ydotool click 0xC0"], _ran);
    }

    [Fact]
    public void WithoutYdotoolOnWaylandItSaysWhatIsMissing()
    {
        if (OperatingSystem.IsMacOS()) return;
        _tools.Add("xdotool"); // would only reach XWayland windows
        var ex = Assert.Throws<InvalidOperationException>(MouseClick);
        Assert.Contains("ydotool", ex.Message);
        Assert.Empty(_ran);
    }

    [Fact]
    public void Ydotool01CantDriveTheTrackpadAndSaysSo()
    {
        if (OperatingSystem.IsMacOS()) return;
        _tools.Add("ydotool");
        _help = Help01; // Ubuntu 24.04's: no button down/up, no wheel
        var ex = Assert.Throws<InvalidOperationException>(MouseClick);
        Assert.Contains("ydotool 1.x", ex.Message);
        Assert.Empty(_ran);
    }

    [Fact]
    public void AYdotoolWithoutItsServiceIsReported()
    {
        if (OperatingSystem.IsMacOS()) return;
        _tools.Add("ydotool");
        _result = ToolRun.Failed;
        var ex = Assert.Throws<InvalidOperationException>(MouseClick);
        Assert.Contains("ydotool failed: failed to connect socket", ex.Message);
    }
}
#endif
