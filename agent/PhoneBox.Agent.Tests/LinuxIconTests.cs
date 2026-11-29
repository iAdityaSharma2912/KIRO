using PhoneBox.Agent;
using Xunit;

/// <summary>Linux app icons from the icon themes: PNG first, then the SVG most KDE and GNOME apps ship alone.</summary>
public sealed class LinuxIconTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "phonebox-icons-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Put(string relative, string text = "x")
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string? Find(string icon, params string[] themes) =>
        UnixProc.FindIcon(icon, [Path.Combine(_root, "user"), Path.Combine(_root, "usr")], themes.Length > 0 ? themes : ["breeze-dark", "breeze", "hicolor"]);

    [Fact]
    public void AnAppWithOnlyAnSvgIconFindsIt()
    {
        if (OperatingSystem.IsWindows()) return; // Unix paths
        // Dolphin ships hicolor/scalable/apps/org.kde.dolphin.svg and no PNG; Konsole's utilities-terminal is Breeze's
        var dolphin = Put("usr/hicolor/scalable/apps/org.kde.dolphin.svg");
        var terminal = Put("usr/breeze-dark/apps/48/utilities-terminal.svg");
        Assert.Equal(dolphin, Find("org.kde.dolphin"));
        Assert.Equal(terminal, Find("utilities-terminal"));
    }

    [Fact]
    public void APngIsPreferredAndSixtyFourPixelsFirst()
    {
        if (OperatingSystem.IsWindows()) return; // Unix paths
        Put("usr/hicolor/scalable/apps/steam.svg"); // within one theme a PNG comes before the SVG
        Put("usr/hicolor/32x32/apps/steam.png");
        var png64 = Put("usr/hicolor/64x64/apps/steam.png");
        Assert.Equal(png64, Find("steam"));
    }

    [Fact]
    public void TheThemeInUseWinsOverAPngInAnotherTheme()
    {
        if (OperatingSystem.IsWindows()) return; // Unix paths
        // Ubuntu's Yaru has a 48 px utilities-terminal.png; on a Breeze desktop Konsole must look like Breeze's
        Put("usr/Yaru/48x48/apps/utilities-terminal.png");
        var breeze = Put("usr/breeze-dark/apps/48/utilities-terminal.svg");
        Assert.Equal(breeze, Find("utilities-terminal", "breeze-dark", "breeze", "Yaru", "hicolor"));
    }

    [Fact]
    public void TheChosenThemeAndTheUsersFolderComeFirst()
    {
        if (OperatingSystem.IsWindows()) return; // Unix paths
        Put("usr/breeze/apps/48/firefox.svg");
        var dark = Put("usr/breeze-dark/apps/48/firefox.svg");
        Assert.Equal(dark, Find("firefox"));
        var mine = Put("user/hicolor/64x64/apps/myapp.png");
        Put("usr/hicolor/64x64/apps/myapp.png");
        Assert.Equal(mine, Find("myapp"));
    }

    [Fact]
    public void AnAbsolutePathIsUsedAsItIsAndNoNameLeavesTheThemes()
    {
        if (OperatingSystem.IsWindows()) return; // Unix paths
        var snap = Put("snap/firefox/current/default256.png");
        Assert.Equal(snap, Find(snap));
        Assert.Null(Find(Put("snap/x/icon.xpm")));             // not a format the phone shows
        Assert.Null(Find("../../etc/passwd"));
        Assert.Null(Find("sub/dir"));
        Assert.Null(Find(""));
        Assert.Null(Find("not-installed-anywhere"));
    }

    [Fact]
    public void AnIconNameWithAnExtensionIsTolerated()
    {
        if (OperatingSystem.IsWindows()) return; // Unix paths
        var png = Put("usr/hicolor/48x48/apps/tool.png");
        Assert.Equal(png, Find("tool.png"));
    }

    [Fact]
    public void AFailedConversionIsTriedAgainAfterAWhileAndASuccessIsKept()
    {
        if (OperatingSystem.IsWindows()) return;
        var svg = Put("retry/" + Guid.NewGuid().ToString("N") + ".svg", Svg);
        var calls = 0;
        long clock = 0;
        byte[]? result = null;
        byte[]? Draw(string _) { calls++; return result; }
        Assert.Null(UnixProc.ReadIconFile(svg, Draw, () => clock));
        Assert.Null(UnixProc.ReadIconFile(svg, Draw, () => clock + UnixProc.SvgRetryMs - 1)); // remembered
        Assert.Equal(1, calls);
        result = [1, 2, 3];
        clock += UnixProc.SvgRetryMs;
        Assert.Equal([1, 2, 3], UnixProc.ReadIconFile(svg, Draw, () => clock)); // a timeout is not for good
        Assert.Equal([1, 2, 3], UnixProc.ReadIconFile(svg, Draw, () => clock + 10 * UnixProc.SvgRetryMs));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void AnUnreadableCandidateGivesWayToTheNext()
    {
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;
        var png = Put("unreadable.png", "x");
        File.SetUnixFileMode(png, UnixFileMode.None);
        try { Assert.Null(UnixProc.ReadIconFile(png)); }
        finally { File.SetUnixFileMode(png, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    [Fact]
    public void WithoutAConverterAnSvgGivesNoIcon() =>
        Assert.Null(UnixProc.RasterizeSvg(Put("a.svg", Svg), _ => null));

    [Fact]
    public void AnSvgThatCantBeDrawnFallsThroughToThePixmapsPng()
    {
        if (OperatingSystem.IsWindows()) return;
        var svg = Put("usr/hicolor/scalable/apps/tool.svg");
        var png = Put("usr/hicolor/32x32/apps/tool.png");
        // the 32 px PNG comes before the SVG within hicolor; a lone SVG is followed by what comes after it
        Assert.Equal([png, svg], UnixProc.FindIcons("tool", [Path.Combine(_root, "usr")], ["hicolor"]));
        var lone = Put("usr/breeze/apps/48/other.svg");
        var later = Put("usr/hicolor/48x48/apps/other.png");
        Assert.Equal([lone, later], UnixProc.FindIcons("other", [Path.Combine(_root, "usr")], ["breeze", "hicolor"]));
    }

    [Fact]
    public void AnSvgBecomesASixtyFourPixelPng()
    {
        if (OperatingSystem.IsWindows()) return; // Unix paths
        if (!OperatingSystem.IsLinux() || (Sh.Which("rsvg-convert") ?? Sh.Which("magick") ?? Sh.Which("convert")) is null) return; // no converter here
        var png = UnixProc.RasterizeSvg(Put("b.svg", Svg), Sh.Which);
        Assert.NotNull(png);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, png![..4]);
        Assert.Equal(64, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4))); // IHDR width
    }

    [Fact]
    public void KdesIconThemeIsReadFromKdeglobals()
    {
        var themes = UnixProc.IconThemes();
        Assert.Contains("hicolor", themes); // every app installs into hicolor (a kdeglobals may even pick it first)
        Assert.Contains("breeze", themes);
    }

    private const string Svg = """<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16"><rect width="16" height="16" fill="#3daee9"/></svg>""";
}
