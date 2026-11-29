using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>Linux: the games Heroic (Epic, GOG) and Lutris installed, from their own records, started by their address.</summary>
public sealed class OtherGamesLinuxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-linux-games-" + Guid.NewGuid().ToString("N"));

    public OtherGamesLinuxTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Folder(string name)
    {
        var path = Path.Combine(_dir, "Games", name);
        Directory.CreateDirectory(path);
        return path;
    }

    private string Heroic(string? legendary = null, string? gog = null)
    {
        var heroic = Path.Combine(_dir, "heroic");
        if (legendary is not null)
        {
            Directory.CreateDirectory(Path.Combine(heroic, "legendaryConfig", "legendary"));
            File.WriteAllText(Path.Combine(heroic, "legendaryConfig", "legendary", "installed.json"), legendary);
        }
        if (gog is not null)
        {
            Directory.CreateDirectory(Path.Combine(heroic, "gog_store"));
            File.WriteAllText(Path.Combine(heroic, "gog_store", "installed.json"), gog);
        }
        return heroic;
    }

    private static string J(string path) => System.Text.Json.JsonSerializer.Serialize(path);

    [Fact]
    public void HeroicsEpicGamesComeFromLegendarysRecord()
    {
        if (OperatingSystem.IsWindows()) return;
        var quail = Folder("Fortnite");
        var dlcDir = Folder("DLC");
        // Legendary's installed.json: app name -> the installed game (fields as Legendary writes them)
        var heroic = Heroic(legendary: $$"""
            {
              "Quail": {"app_name": "Quail", "title": "Fortnite", "install_path": {{J(quail)}}, "executable": "FortniteLauncher.exe",
                        "platform": "Windows", "is_dlc": false, "version": "++Fortnite+Release-31.00"},
              "QuailDLC": {"app_name": "QuailDLC", "title": "Some DLC", "install_path": {{J(dlcDir)}}, "is_dlc": true},
              "Gone": {"app_name": "Gone", "title": "Removed since", "install_path": {{J(Path.Combine(_dir, "nope"))}}, "is_dlc": false},
              "Bad": {"app_name": "x&runner=evil", "title": "Bad", "install_path": {{J(quail)}}}
            }
            """);
        var g = Assert.Single(OtherGames.FromHeroic(heroic));
        Assert.Equal(new OtherGames.Found(OtherGames.IdOf(quail), "Fortnite", "heroic", quail, null,
            "heroic://launch?appName=Quail&runner=legendary"), g);
    }

    [Fact]
    public void HeroicsGogGamesAreNamedByTheirInfoFile()
    {
        if (OperatingSystem.IsWindows()) return;
        var witcher = Folder("The Witcher 3 Wild Hunt GOTY");
        File.WriteAllText(Path.Combine(witcher, "goggame-1495134320.info"), """{"gameId":"1495134320","name":"The Witcher 3: Wild Hunt - Game of the Year Edition"}""");
        var plain = Folder("Stardew Valley");
        var heroic = Heroic(gog: $$"""
            {"installed": [
              {"platform": "windows", "executable": "", "install_path": {{J(witcher)}}, "install_size": "50 GiB", "is_dlc": false, "version": "4.04", "appName": "1495134320"},
              {"platform": "linux", "install_path": {{J(plain)}}, "is_dlc": false, "appName": "1453375253"},
              {"platform": "windows", "install_path": {{J(plain)}}, "is_dlc": true, "appName": "2"}
            ]}
            """);
        var games = OtherGames.FromHeroic(heroic).ToList();
        Assert.Equal(2, games.Count);
        Assert.Equal("The Witcher 3: Wild Hunt - Game of the Year Edition", games[0].Name);
        Assert.Equal("heroic://launch?appName=1495134320&runner=gog", games[0].Url);
        Assert.Equal("Stardew Valley", games[1].Name); // no info file: the folder's name
    }

    [Fact]
    public void NoHeroicIsNoGamesAndABrokenRecordFailsTheLook()
    {
        Assert.Empty(OtherGames.FromHeroic(Path.Combine(_dir, "not-installed")));
        var broken = Heroic(legendary: "{ not json");
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => OtherGames.FromHeroic(broken).ToList());
    }

    [Theory]
    [InlineData("[]", null)]
    [InlineData(null, "[]")]
    [InlineData(null, """{"installed": {}}""")]
    public void ARecordOfTheWrongShapeFailsTheLook(string? legendary, string? gog)
    {
        var heroic = Heroic(legendary, gog);
        Assert.Throws<InvalidDataException>(() => OtherGames.FromHeroic(heroic).ToList());
    }

    [Fact]
    public void ANewGogStoreHasNoGamesYet() => Assert.Empty(OtherGames.FromHeroic(Heroic(gog: "{}")));

    [Fact]
    public void AGogInfoFileThatIsNotAnObjectFallsBackToTheFolder()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Folder("Hollow Knight");
        File.WriteAllText(Path.Combine(dir, "goggame-1308320804.info"), "[]");
        var heroic = Heroic(gog: "{\"installed\": [{\"install_path\": " + J(dir) + ", \"appName\": \"1308320804\"}]}");
        Assert.Equal("Hollow Knight", Assert.Single(OtherGames.FromHeroic(heroic)).Name);
    }

    [Fact]
    public void ARecordThatCantBeReachedFailsTheLookRatherThanLosingTheGames()
    {
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return; // root reads anything
        var heroic = Heroic(legendary: "{}");
        var store = Path.Combine(heroic, "legendaryConfig");
        File.SetUnixFileMode(store, UnixFileMode.None); // no search permission
        try { Assert.ThrowsAny<UnauthorizedAccessException>(() => OtherGames.FromHeroic(heroic).ToList()); }
        finally { File.SetUnixFileMode(store, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void TheCopyThatListedAGameStartsIt()
    {
        if (!OperatingSystem.IsLinux()) return;
        static string? Which(string tool) => tool switch { "flatpak" => "/usr/bin/flatpak", "lutris" => "/usr/bin/lutris", _ => null };
        var url = "lutris:rungameid/3";
        Assert.Equal(["/usr/bin/flatpak", "run", "net.lutris.Lutris", url], Line(OtherGames.UrlStart(url, "lutris-flatpak", Which)));
        Assert.Equal(["/usr/bin/lutris", url], Line(OtherGames.UrlStart(url, "lutris", Which)));
        var heroic = "heroic://launch?appName=Quail&runner=legendary";
        Assert.Equal(["/usr/bin/flatpak", "run", "com.heroicgameslauncher.hgl", heroic], Line(OtherGames.UrlStart(heroic, "heroic-flatpak", Which)));
        Assert.Equal(["xdg-open", heroic], Line(OtherGames.UrlStart(heroic, "heroic", Which)));
        Assert.Equal(["xdg-open", url], Line(OtherGames.UrlStart(url, "lutris", _ => null))); // the native one is gone
        Assert.All([OtherGames.UrlStart(url, "lutris-flatpak", Which), OtherGames.UrlStart(heroic, "heroic", Which)], p => Assert.False(p.UseShellExecute));
    }

    private static List<string> Line(ProcessStartInfo p) => [p.FileName, .. p.ArgumentList];

    [Fact]
    public void TheFlatpaksGamesAreMarkedAsItsOwn()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Folder("Celeste");
        var heroic = Heroic(legendary: "{\"Salt\": {\"app_name\": \"Salt\", \"title\": \"Celeste\", \"install_path\": " + J(dir) + "}}");
        Assert.Equal("heroic-flatpak", Assert.Single(OtherGames.FromHeroic(heroic, flatpak: true)).Source);
        var lutris = $$"""[{"id": 7, "name": "Celeste", "runner": "linux", "directory": {{J(dir)}}}]""";
        Assert.Equal("lutris-flatpak", Assert.Single(OtherGames.FromLutris(lutris, flatpak: true)).Source);
    }

    [Fact]
    public void LutrisListsItsGamesButNotTheOnesSteamRuns()
    {
        if (OperatingSystem.IsWindows()) return;
        var diablo = Folder("diablo-ii");
        var steamOne = Folder("portal");
        // lutris --list-games --installed --json (print_game_json), after a log line
        var json = $$"""
            2026-11-29 02:30:00,123: Startup complete
            [
              {"id": 3, "slug": "diablo-ii", "name": "Diablo II", "runner": "wine", "platform": "Windows", "year": 2000,
               "directory": {{J(diablo)}}, "playtime": "1:00:00", "playtimeSeconds": 3600.0, "lastplayed": null, "coverPath": null},
              {"id": 4, "slug": "portal", "name": "Portal", "runner": "steam", "platform": "Linux", "directory": {{J(steamOne)}}},
              {"id": 5, "slug": "web", "name": "A Web Game", "runner": "web", "directory": null},
              {"id": -1, "slug": "x", "name": "Bad id", "runner": "wine", "directory": {{J(diablo)}}}
            ]
            """;
        var g = Assert.Single(OtherGames.FromLutris(json));
        Assert.Equal(new OtherGames.Found(OtherGames.IdOf(diablo), "Diablo II", "lutris", diablo, null, "lutris:rungameid/3"), g);
        Assert.Empty(OtherGames.FromLutris(null)); // not installed
        Assert.ThrowsAny<Exception>(() => OtherGames.FromLutris("Traceback (most recent call last):").ToList());
    }

    [Fact]
    public void AFoundGameStartsThroughXdgOpenWithItsAddressAsOneArgument()
    {
        if (!OperatingSystem.IsLinux()) return;
        var psi = OtherGames.UrlStart("heroic://launch?appName=Quail&runner=legendary");
        Assert.Equal("xdg-open", psi.FileName);
        Assert.False(psi.UseShellExecute);
        Assert.Equal(["heroic://launch?appName=Quail&runner=legendary"], psi.ArgumentList);
        Assert.Equal("heroic://launch?appName=a%20b%26c&runner=gog", OtherGames.HeroicUrl("a b&c", "gog"));
    }

    [Fact]
    public void BehindBothSwitchesOnlyAListedGameStartsByItsAddress()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Folder("Diablo II");
        var game = new OtherGames.Found(OtherGames.IdOf(dir), "Diablo II", "lutris", dir, null, "lutris:rungameid/3");
        var started = new List<ProcessStartInfo>();
        OtherGames With(string options)
        {
            var path = Path.Combine(_dir, "config-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, $$$"""{"pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"w","type":"steam-library","x":0,"y":0,"w":6,"h":4,"options":{{{options}}}}]}]}""");
            return new OtherGames(new ConfigStore(path), NullLogger<OtherGames>.Instance) { Launchers = () => [game], Disks = () => [], StartProcess = started.Add };
        }
        Assert.Equal("othersoff", With("""{"allowLaunch":true}""").Launch(null, "p/w", game.Id)?.Code);
        Assert.Equal("off", With("""{"allowLaunchOthers":true}""").Launch(null, "p/w", game.Id)?.Code);
        var on = With("""{"allowLaunch":true,"allowLaunchOthers":true}""");
        Assert.Equal("notinstalled", on.Launch(null, "p/w", "x:0000000000000000")?.Code);
        Assert.Empty(started);
        Assert.Null(on.Launch(null, "p/w", game.Id));
        var psi = Assert.Single(started);
        // xdg-open, or the Lutris on this machine's PATH (TheCopyThatListedAGameStartsIt checks which, with Which injected)
        Assert.True(psi.FileName == "xdg-open" || Path.GetFileName(psi.FileName) == "lutris", psi.FileName);
        Assert.Equal("lutris:rungameid/3", psi.ArgumentList[^1]);
        Directory.Delete(dir); // removed since the list was read
        Assert.Equal("notinstalled", on.Launch(null, "p/w", game.Id)?.Code);
    }
}
