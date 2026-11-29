using PhoneBox.Agent;
using Xunit;

/// <summary>Linux names a process after its .desktop launcher; Exec lines below are real ones (Ubuntu 26.04, KDE).</summary>
public sealed class LinuxDesktopNamesTests
{
    [Theory]
    [InlineData("/snap/bin/firefox %u", "firefox")]
    [InlineData("env BAMF_DESKTOP_FILE_HINT=/var/lib/snapd/desktop/applications/firefox_firefox.desktop /snap/bin/firefox %u", "firefox")]
    [InlineData("env -u QT_QPA_PLATFORM GDK_BACKEND=x11 code --new-window %F", "code")]
    [InlineData("/usr/bin/flatpak run --branch=stable --arch=x86_64 --command=zapzap --file-forwarding com.rtosta.zapzap @@u %u @@", "zapzap")]
    [InlineData("/usr/bin/flatpak run --branch=stable --arch=x86_64 --command=/app/bin/vlc --file-forwarding org.videolan.VLC @@ %F @@", "vlc")]
    [InlineData("/usr/bin/flatpak run --branch=stable --arch=x86_64 com.hypixel.HytaleLauncher", null)] // no --command: unknown
    [InlineData("sh -c 'pkexec slicksddm-customize -i'", null)]                // a shell's process is not the app
    [InlineData("pkexec env DISPLAY=$DISPLAY XAUTHORITY=$XAUTHORITY software-properties-qt", "software-properties-qt")]
    [InlineData("\"/opt/Epic Games/launcher\" --silent", "launcher")]         // a quoted path with a space
    [InlineData("python3 /usr/share/foo/foo.py", null)]
    [InlineData("konsole", "konsole")]
    [InlineData("pkexec --user root gparted", "gparted")]                    // an option's value is not the program
    [InlineData("pkexec --user=root gparted", "gparted")]
    [InlineData("sudo -u root -H gparted %f", "gparted")]
    [InlineData("sudo -uroot -- gparted", "gparted")]
    [InlineData("sudo --close-from=3 -n synaptic", "synaptic")]
    [InlineData("sudo --made-up root gparted", null)]                        // unknown option: no guess
    [InlineData("env -S \"FOO=1 bar\" prog", null)]                         // -S splits a string into more words
    [InlineData("env -i -u LANG LC_ALL=C prog", "prog")]
    [InlineData("flatpak run --command vlc org.videolan.VLC", "vlc")]
    [InlineData("  ", null)]
    public void TheLauncherNamesItsProgramNotItsWrapper(string exec, string? program) =>
        Assert.Equal(program, UnixProc.LauncherProgram(exec));

    [Fact]
    public void AShellOrFlatpakProcessIsNotNamedAfterTheFirstLauncherThatUsesIt()
    {
        var dir = Desktop(
            ("a-hytale.desktop", "[Desktop Entry]\nName=Hytale Launcher\nExec=/usr/bin/flatpak run --branch=stable --arch=x86_64 com.hypixel.HytaleLauncher\nIcon=com.hypixel.HytaleLauncher\n"),
            ("b-sddm.desktop", "[Desktop Entry]\nName=SlickSDDM Customize\nExec=sh -c 'pkexec slicksddm-customize -i'\n"),
            ("c-vlc.desktop", "[Desktop Entry]\nName=VLC media player\nExec=/usr/bin/flatpak run --command=/app/bin/vlc org.videolan.VLC @@ %F @@\nIcon=org.videolan.VLC\n"));
        try
        {
            var map = UnixProc.ReadDesktopFiles([dir]);
            Assert.False(map.ContainsKey("flatpak"));
            Assert.False(map.ContainsKey("sh"));
            Assert.Equal(("VLC media player", "org.videolan.VLC"), map["vlc"]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void TheUsersLauncherWinsAndOnlyTheDesktopEntryCounts()
    {
        var user = Desktop(("firefox.desktop", "[Desktop Entry]\nName=My Firefox\nExec=firefox %u\nIcon=my-firefox\n"));
        var system = Desktop(
            ("firefox.desktop", "[Desktop Entry]\nName=Firefox\nExec=firefox %u\nIcon=firefox\n"),
            // a second group's Name/Exec (an action) is not the launcher's; a hidden launcher is a deleted one
            ("thunar.desktop", "[Desktop Action new]\nName=New window\nExec=wrong\n[Desktop Entry]\nName=Thunar\nExec=thunar\n"),
            ("gone.desktop", "[Desktop Entry]\nName=Gone\nExec=gone\nHidden=true\n"));
        try
        {
            var map = UnixProc.ReadDesktopFiles([user, system]);
            Assert.Equal("My Firefox", map["firefox"].Name);
            Assert.Equal("Thunar", map["thunar"].Name);
            Assert.False(map.ContainsKey("wrong"));
            Assert.False(map.ContainsKey("gone"));
        }
        finally { Directory.Delete(user, true); Directory.Delete(system, true); }
    }

    [Fact]
    public void TheLauncherNamedAfterItsProgramWinsOverAnotherStartingIt()
    {
        // KDE: each settings page has a launcher that starts System Settings on it, and kcm_about-distro sorts first
        var dir = Desktop(
            ("kcm_about-distro.desktop", "[Desktop Entry]\nName=About this System\nExec=systemsettings kcm_about-distro\nIcon=hwinfo\n"),
            ("systemsettings.desktop", "[Desktop Entry]\nName=System Settings\nExec=systemsettings\nIcon=preferences-system\n"),
            ("org.kde.dolphin.desktop", "[Desktop Entry]\nName=Dolphin\nExec=dolphin %u\nIcon=org.kde.dolphin\n"),
            ("a-open-folder.desktop", "[Desktop Entry]\nName=Open Folder\nExec=dolphin --select %u\n"));
        try
        {
            var map = UnixProc.ReadDesktopFiles([dir]);
            Assert.Equal(("System Settings", "preferences-system"), map["systemsettings"]);
            Assert.Equal("Dolphin", map["dolphin"].Name);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SteamsGameLaunchersInTheUsersFolderDoNotNameSteam()
    {
        var user = Desktop(("ARC Raiders.desktop", "[Desktop Entry]\nName=ARC Raiders\nExec=steam steam://rungameid/1808500\nIcon=steam_icon_1808500\n"));
        var system = Desktop(("steam.desktop", "[Desktop Entry]\nName=Steam\nExec=/usr/bin/steam %U\nIcon=steam\n"));
        var mine = Desktop(("steam.desktop", "[Desktop Entry]\nName=Steam (mine)\nExec=steam -silent %U\nIcon=steam\n"));
        try
        {
            Assert.Equal(("Steam", "steam"), UnixProc.ReadDesktopFiles([user, system])["steam"]);
            Assert.Equal("Steam (mine)", UnixProc.ReadDesktopFiles([mine, user, system])["steam"].Name); // the user's own still wins
        }
        finally { Directory.Delete(user, true); Directory.Delete(system, true); Directory.Delete(mine, true); }
    }

    [Fact]
    public void AHiddenUserLauncherAlsoHidesTheSystemOneOfTheSameName()
    {
        // ~/.local/share/applications/firefox.desktop with Hidden=true deletes the system firefox.desktop (same desktop-file ID)
        var user = Desktop(("firefox.desktop", "[Desktop Entry]\nName=Firefox\nExec=firefox\nHidden=true\n"));
        var system = Desktop(("firefox.desktop", "[Desktop Entry]\nName=Firefox\nExec=firefox %u\nIcon=firefox\n"),
            ("other.desktop", "[Desktop Entry]\nName=Other\nExec=other\n"));
        try
        {
            var map = UnixProc.ReadDesktopFiles([user, system]);
            Assert.False(map.ContainsKey("firefox"));
            Assert.True(map.ContainsKey("other"));
        }
        finally { Directory.Delete(user, true); Directory.Delete(system, true); }
    }

    [Fact]
    public void AnExactNameWinsOverAnotherProgramsFifteenCharacterAlias()
    {
        var user = Desktop(("long.desktop", "[Desktop Entry]\nName=Long One\nExec=abcdefghijklmnop\n"));
        var system = Desktop(("exact.desktop", "[Desktop Entry]\nName=Exact One\nExec=abcdefghijklmno\n"));
        try { Assert.Equal("Exact One", UnixProc.ReadDesktopFiles([user, system])["abcdefghijklmno"].Name); }
        finally { Directory.Delete(user, true); Directory.Delete(system, true); }
    }

    [Fact]
    public void ALongProgramNameIsAlsoFoundByItsFifteenCharacterProcessName()
    {
        var dir = Desktop(("x.desktop", "[Desktop Entry]\nName=System Settings\nExec=systemsettings-extra --x\n"));
        try
        {
            var map = UnixProc.ReadDesktopFiles([dir]);
            Assert.Equal("System Settings", map["systemsettings-extra"].Name);
            Assert.Equal("System Settings", map["systemsettings-"].Name); // /proc/PID/comm keeps 15 characters
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void TheUsersFlatpakLaunchersAreRead()
    {
        if (OperatingSystem.IsWindows()) return; // Unix paths
        var dirs = UnixProc.DesktopDirs().ToList();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Contains("/var/lib/flatpak/exports/share/applications", dirs);
        Assert.Contains("/var/lib/snapd/desktop/applications", dirs);
        Assert.Contains("/usr/share/applications", dirs);
        if (Environment.GetEnvironmentVariable("XDG_DATA_HOME") is not { Length: > 0 })
            Assert.Equal(Path.Combine(home, ".local", "share", "applications"), dirs[0]);
        // the user's Flatpak exports, under the user's data folder (wherever XDG_DATA_HOME puts it)
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } dh ? dh : Path.Combine(home, ".local", "share");
        Assert.Contains(Path.Combine(dataHome, "flatpak", "exports", "share", "applications"), dirs);
    }

    private static string Desktop(params (string Name, string Text)[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), "phonebox-desktop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        foreach (var (name, text) in files) File.WriteAllText(Path.Combine(dir, name), text);
        return dir;
    }
}
