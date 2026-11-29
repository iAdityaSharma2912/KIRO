using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>Linux: the All apps widget lists the menu's launchers (.desktop files) and opens one by its file.</summary>
public sealed class AppCatalogLinuxTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pb-apps-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Dir(string name)
    {
        var d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private static void Put(string dir, string file, string text) => File.WriteAllText(Path.Combine(dir, file), text);

    [Fact]
    public void TheMenusApplicationsAreListedInTheSessionsLanguage()
    {
        var user = Dir("user");
        var system = Dir("system");
        Put(system, "org.kde.dolphin.desktop", "[Desktop Entry]\nType=Application\nName=Dolphin\nName[es]=Dolphin (es)\nExec=dolphin %u\nIcon=org.kde.dolphin\n");
        Put(system, "systemsettings.desktop", "[Desktop Entry]\nType=Application\nName=System Settings\nName[es_ES]=Preferencias del sistema\nName[es]=Ajustes\nExec=systemsettings\nIcon=preferences-system\n");
        Put(system, "kcm_about.desktop", "[Desktop Entry]\nType=Application\nName=About\nExec=systemsettings kcm_about\nNoDisplay=true\n");
        Put(system, "link.desktop", "[Desktop Entry]\nType=Link\nName=A link\nURL=https://example.com\n");
        Put(system, "gnome-only.desktop", "[Desktop Entry]\nType=Application\nName=GNOME Thing\nExec=thing\nOnlyShowIn=GNOME;\n");
        Put(system, "not-kde.desktop", "[Desktop Entry]\nType=Application\nName=Not on KDE\nExec=other\nNotShowIn=KDE;\n");
        Put(system, "firefox.desktop", "[Desktop Entry]\nType=Application\nName=Firefox\nExec=firefox %u\n");
        Put(user, "firefox.desktop", "[Desktop Entry]\nType=Application\nName=Firefox\nExec=firefox %u\nHidden=true\n"); // deleted by the user
        Put(system, "actions.desktop", "[Desktop Action new]\nName=New window\nExec=x\n[Desktop Entry]\nType=Application\nName=With actions\nExec=withactions\n");
        var list = AppCatalog.ReadLaunchers([user, system], "KDE", "es_ES.UTF-8");
        Assert.Equal(["With actions", "Dolphin (es)", "Preferencias del sistema"], list.Select(l => l.Name));
        Assert.Equal("preferences-system", list.Single(l => l.Name == "Preferencias del sistema").Icon);
        // another desktop sees the GNOME-only app and the one KDE hides
        var gnome = AppCatalog.ReadLaunchers([user, system], "ubuntu:GNOME", "C").Select(l => l.Name).ToList();
        Assert.Contains("GNOME Thing", gnome);
        Assert.Contains("Not on KDE", gnome);
        Assert.Contains("System Settings", gnome);
    }

    [Fact]
    public void TheCatalogKeepsTheLaunchersAndOpensOnlyByIdThroughGio()
    {
        var dir = Dir("apps");
        Put(dir, "org.kde.konsole.desktop", "[Desktop Entry]\nType=Application\nName=Konsole\nExec=konsole\nIcon=utilities-terminal\n");
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, """{"pages":[{"id":"p","enabled":true,"widgets":[{"id":"a","type":"apps"}]}]}""");
        var catalog = new AppCatalog(new ConfigStore(path), NullLogger<AppCatalog>.Instance) { LinuxDirs = [dir], Roots = [], WarmIcons = false };
        var app = Assert.Single(catalog.List());
        Assert.Equal("Konsole", app.Name);
        Assert.Equal(Path.Combine(dir, "org.kde.konsole.desktop"), app.Path);
        Assert.Same(app, catalog.Find(app.Id));
        Assert.Null(catalog.Find(app.Path)); // never by path
        Assert.Equal(["/usr/bin/gio", "launch", app.Path], AppCatalog.LinuxOpenCommand(app.Path, t => t == "gio" ? "/usr/bin/gio" : null)!);
        Assert.Equal(["/usr/bin/kioclient", "exec", app.Path], AppCatalog.LinuxOpenCommand(app.Path, t => t == "kioclient" ? "/usr/bin/kioclient" : null)!);
        Assert.Null(AppCatalog.LinuxOpenCommand(app.Path, _ => null));
    }

    [Theory]
    [InlineData("sr_RS.UTF-8@latin", "sr_RS@latin,sr_RS,sr@latin,sr")]
    [InlineData("es_ES.UTF-8", "es_ES,es")]
    [InlineData("de", "de")]
    [InlineData("C.UTF-8", "")]
    [InlineData(null, "")]
    public void TheNameKeysFollowTheSpecsOrder(string? locale, string keys) =>
        Assert.Equal(keys, string.Join(",", AppCatalog.NameKeys(locale)));

    [Fact]
    public void ALatinSerbianNameIsPickedOverTheCyrillicOne()
    {
        var dir = Dir("sr");
        Put(dir, "x.desktop", "[Desktop Entry]\nType=Application\nName=Files\nName[sr]=Датотеке\nName[sr@latin]=Datoteke\nExec=x\n");
        Assert.Equal("Datoteke", Assert.Single(AppCatalog.ReadLaunchers([dir], "KDE", "sr_RS.UTF-8@latin")).Name);
    }

    [Fact]
    public void ALauncherWhoseTryExecIsMissingIsNotListed()
    {
        var dir = Dir("tryexec");
        Put(dir, "gone.desktop", "[Desktop Entry]\nType=Application\nName=Gone\nExec=/usr/bin/true\nTryExec=/missing/tool\n");
        Put(dir, "here.desktop", "[Desktop Entry]\nType=Application\nName=Here\nExec=here\nTryExec=here\n");
        var names = AppCatalog.ReadLaunchers([dir], "KDE", "C", p => p == "here").Select(l => l.Name);
        Assert.Equal(["Here"], names);
    }

    [Fact]
    public void LaunchersInSubfoldersAreListedUnderTheirSpecId()
    {
        var user = Dir("user2");
        var system = Dir("system2");
        Directory.CreateDirectory(Path.Combine(system, "kde4"));
        Put(Path.Combine(system, "kde4"), "tool.desktop", "[Desktop Entry]\nType=Application\nName=Old KDE tool\nExec=tool\n");
        Put(system, "vendor.desktop", "[Desktop Entry]\nType=Application\nName=Vendor\nExec=vendor\n");
        // the user's kde4-tool.desktop is the same id as kde4/tool.desktop, and hides it
        Put(user, "kde4-tool.desktop", "[Desktop Entry]\nType=Application\nName=Tool\nExec=tool\nHidden=true\n");
        Assert.Equal(["Vendor"], AppCatalog.ReadLaunchers([user, system], "KDE", "C").Select(l => l.Name));
        Assert.Equal(["Old KDE tool", "Vendor"], AppCatalog.ReadLaunchers([system], "KDE", "C").Select(l => l.Name));
    }

    [Fact]
    public void OpeningWaitsForTheLauncherToolNotForTheApp()
    {
        if (!OperatingSystem.IsLinux()) return;
        // like gio launch: the tool exits at once, the app it started keeps the tool's output pipes open
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(AppCatalog.Launch(["/bin/sh", "-c", "sleep 4 & echo started"], 10_000));
        Assert.True(watch.ElapsedMilliseconds < 2000, $"waited {watch.ElapsedMilliseconds} ms for the app");
        Assert.False(AppCatalog.Launch(["/bin/sh", "-c", "exit 3"], 10_000));
    }

    [Fact]
    public void ALinkedLauncherIsListed()
    {
        if (OperatingSystem.IsWindows()) return;
        // Flatpak exports its launchers as links into the app's own folder
        var app = Dir("app-share");
        Put(app, "org.videolan.VLC.desktop", "[Desktop Entry]\nType=Application\nName=VLC media player\nExec=/usr/bin/flatpak run org.videolan.VLC\n");
        var exports = Dir("exports");
        File.CreateSymbolicLink(Path.Combine(exports, "org.videolan.VLC.desktop"), Path.Combine(app, "org.videolan.VLC.desktop"));
        Assert.Equal(["VLC media player"], AppCatalog.ReadLaunchers([exports], "KDE", "C").Select(l => l.Name));
    }
}
