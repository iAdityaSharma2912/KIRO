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

    [Theory]
    [InlineData(@"My\sApp", "My App")]
    [InlineData(@"Back\\slash", @"Back\slash")]
    [InlineData(@"Two\nlines\tand\rmore", "Two\nlines\tand\rmore")]
    [InlineData(@"Unknown\q kept", @"Unknown\q kept")]
    [InlineData(@"Ends with\", @"Ends with\")]
    [InlineData("Plain", "Plain")]
    public void StringValuesHaveTheirEscapesRead(string raw, string read) => Assert.Equal(read, AppCatalog.Unescape(raw));

    [Fact]
    public void EscapedNamesIconsAndTryExecPathsAreRead()
    {
        if (OperatingSystem.IsWindows()) return;
        var apps = Dir("escaped");
        var bin = Dir("my bin");
        var tool = Path.Combine(bin, "tool");
        File.WriteAllText(tool, "#!/bin/sh\n");
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Put(apps, "spaced.desktop", "[Desktop Entry]\nType=Application\nName=My\\sTool\nName[es]=Mi\\sherramienta\nIcon=/opt/My\\sTool/icon.png\n"
            + "TryExec=" + tool.Replace(" ", "\\s") + "\nExec=tool\n");
        var l = Assert.Single(AppCatalog.ReadLaunchers([apps], "KDE", "es_ES.UTF-8"));
        Assert.Equal("Mi herramienta", l.Name);
        Assert.Equal("/opt/My Tool/icon.png", l.Icon);
    }

    [Fact]
    public void ADBusActivatedLauncherWithoutExecIsListed()
    {
        var apps = Dir("dbus");
        Put(apps, "org.example.Bus.desktop", "[Desktop Entry]\nType=Application\nName=Bus app\nDBusActivatable=true\n");
        Put(apps, "noexec.desktop", "[Desktop Entry]\nType=Application\nName=No exec\n"); // neither: nothing to start
        // GLib activates by the file's name, so one that isn't a bus name can't be opened without Exec
        Put(apps, "myapp.desktop", "[Desktop Entry]\nType=Application\nName=Not a bus name\nDBusActivatable=true\n");
        Assert.Equal(["Bus app"], AppCatalog.ReadLaunchers([apps], "KDE", "C", _ => true).Select(l => l.Name));
    }

    [Theory]
    [InlineData("org.example.App", true)]
    [InlineData("org.kde.dolphin", true)]
    [InlineData("_a.-b", true)]
    [InlineData("myapp", false)]          // one element
    [InlineData("org.1example", false)]   // an element starting with a digit
    [InlineData("org..example", false)]
    [InlineData("org.example.", false)]
    [InlineData("org.exa mple", false)]
    [InlineData("org.example.App\n", false)] // $ would match before a final newline
    public void TheFileNameMustBeAWellKnownBusName(string name, bool valid) => Assert.Equal(valid, AppCatalog.BusName(name));

    [Fact]
    public void ABusNameLongerThan255CharactersIsRefused()
    {
        Assert.True(AppCatalog.BusName("a." + new string('b', 253)));
        Assert.False(AppCatalog.BusName("a." + new string('b', 254)));
    }

    [Fact]
    public void ControlCharactersInANameBecomeSpaces()
    {
        var apps = Dir("control");
        Put(apps, "ctl.desktop", "[Desktop Entry]\nType=Application\nName=Two\\nlines\\tand tab\nExec=x\n");
        Assert.Equal("Two lines and tab", Assert.Single(AppCatalog.ReadLaunchers([apps], "KDE", "C", _ => true)).Name);
    }

    [Theory]
    [InlineData("KDE", "GNOME;", null, false)]
    [InlineData("KDE", null, "KDE;", false)]
    [InlineData("KDE", null, null, true)]
    // the session's first desktop that either list names decides
    [InlineData("ubuntu:GNOME", "GNOME;", "ubuntu;", false)]
    [InlineData("ubuntu:GNOME", "ubuntu;", "GNOME;", true)]
    [InlineData("Unity:GNOME", "GNOME;", null, true)]
    [InlineData("X-Cinnamon", "GNOME;", null, false)]
    // names compare exactly, as GLib's do: UBUNTU is not ubuntu, so GNOME decides
    [InlineData("ubuntu:GNOME", "UBUNTU;", "GNOME;", false)]
    public void OnlyShowInAndNotShowInFollowTheSessionsDesktopsInOrder(string session, string? only, string? not, bool shown) =>
        Assert.Equal(shown, AppCatalog.ShownOn(session.Split(':'), only, not));

    [Fact]
    public void ATryExecOnPathMustBeAnExecutableFile()
    {
        if (OperatingSystem.IsWindows()) return;
        var first = Dir("path-first");
        var second = Dir("path-second");
        File.WriteAllText(Path.Combine(first, "notes"), "plain text, not a program"); // a file of that name, not executable
        Directory.CreateDirectory(Path.Combine(first, "folder"));                     // a folder of that name
        var program = Path.Combine(second, "notes");
        File.WriteAllText(program, "#!/bin/sh\n");
        var path = first + ":" + second;
        Assert.False(AppCatalog.Runnable("folder", path));
        Assert.False(AppCatalog.Runnable("notes", first));     // only the plain file
        Assert.False(AppCatalog.Runnable("notes", path));      // nor the second until it can run
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.True(AppCatalog.Runnable("notes", path));
        Assert.False(AppCatalog.Runnable("path-second/notes", _root)); // a relative path is not looked up
        Assert.True(AppCatalog.Runnable(program, ""));
        // PATH unset: GLib's default /bin:/usr/bin, so sh is found there
        Assert.True(AppCatalog.Runnable("sh", null));
        Assert.False(AppCatalog.Runnable("sh", ""));
    }

    [Fact]
    public void OpeningStopsWaitingWhenThePhoneLeaves()
    {
        if (OperatingSystem.IsWindows()) return;
        using var leave = new CancellationTokenSource(200);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(AppCatalog.Launch(["/bin/sh", "-c", "sleep 30"], 10_000, leave.Token)); // a launcher tool that hangs
        Assert.True(watch.ElapsedMilliseconds < 5000, $"waited {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void ARequestThatWentAwayStartsNothing()
    {
        var marker = Path.Combine(Path.GetTempPath(), "phonebox-launch-" + Guid.NewGuid().ToString("N"));
        string[] touch = OperatingSystem.IsWindows() ? ["cmd.exe", "/c", "type nul > \"" + marker + "\""] : ["/bin/sh", "-c", "touch \"$0\"", marker];
        using var gone = new CancellationTokenSource();
        gone.Cancel();
        try
        {
            Assert.False(AppCatalog.Launch(touch, 10_000, gone.Token));
            Assert.False(File.Exists(marker));
        }
        finally { File.Delete(marker); }
    }
}
