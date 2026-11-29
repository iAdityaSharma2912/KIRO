using System.Net.Sockets;
using PhoneBox.Agent;
using Xunit;

/// <summary>Where the agent looks for Discord's IPC socket on Linux and macOS, including a Flatpak or Snap Discord.</summary>
public sealed class DiscordIpcPathTests
{
    private static Func<string, string?> Env(params (string Key, string Value)[] vars) =>
        key => vars.FirstOrDefault(v => v.Key == key).Value;

    [Fact]
    public void WithARuntimeFolderOnlyItAndItsSandboxesAreTried()
    {
        if (OperatingSystem.IsWindows()) return; // Unix paths
        var paths = DiscordMonitor.IpcSockets(Env(("XDG_RUNTIME_DIR", "/run/user/1000"), ("TMPDIR", "/tmp/x"))).ToList();
        Assert.Equal(("/run/user/1000/discord-ipc-0", true), paths[0]);
        Assert.Equal(("/run/user/1000/discord-ipc-9", true), paths[9]);
        Assert.Contains(("/run/user/1000/app/com.discordapp.Discord/discord-ipc-0", true), paths); // Flatpak
        Assert.Contains(("/run/user/1000/snap.discord/discord-ipc-0", true), paths);                 // Snap
        Assert.Contains(("/run/user/1000/app/dev.vencord.Vesktop/discord-ipc-0", true), paths);
        // any account can create /tmp/discord-ipc-0: never tried while the user's own runtime folder exists
        Assert.All(paths, p => Assert.StartsWith("/run/user/1000/", p.Path));
        Assert.All(paths, p => Assert.True(p.Private));
    }

    [Fact]
    public void WithoutARuntimeFolderOneFolderAsBeforeAndOnlyTheUsersSocket()
    {
        if (OperatingSystem.IsWindows()) return;
        var mac = DiscordMonitor.IpcSockets(Env(("TMPDIR", "/var/folders/x/T"))).ToList();
        Assert.Equal(10, mac.Count);
        Assert.Equal(("/var/folders/x/T/discord-ipc-0", false), mac[0]);
        var bare = DiscordMonitor.IpcSockets(Env()).ToList();
        Assert.Equal(("/tmp/discord-ipc-0", false), bare[0]);
        Assert.Equal(10, bare.Count);
    }

    [Fact]
    public async Task AFlatpakDiscordsSocketIsReached()
    {
        if (OperatingSystem.IsWindows()) return;
        // /tmp, not the temp folder: on macOS that is /var/folders/…/T/, and with the Flatpak folders the socket path would
        // pass the 104-byte limit (Linux: 108)
        var root = Path.Combine("/tmp", "pb-ipc-" + Guid.NewGuid().ToString("N")[..8]);
        var path = Path.Combine(root, "app", "com.discordapp.Discord", "discord-ipc-0");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            using var listener = Listen(path);
            var accepted = listener.AcceptAsync();
            await using var stream = await DiscordMonitor.ConnectIpc(DiscordMonitor.IpcSockets(Env(("XDG_RUNTIME_DIR", root))), CancellationToken.None);
            using var server = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(server.Connected);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ASocketAnotherAccountMadeInASharedFolderIsNotUsed()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine("/tmp", "pb-ipc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "discord-ipc-0");
        try
        {
            using var listener = Listen(path);
            var shared = DiscordMonitor.IpcSockets(Env(("TMPDIR", root))).ToList();
            await Assert.ThrowsAsync<IOException>(() => DiscordMonitor.ConnectIpc(shared, CancellationToken.None,
                (_, _) => Task.FromResult<long?>((long)Sh.Uid + 1))); // another account, whatever this one is
            var accepted = listener.AcceptAsync();
            await using var stream = await DiscordMonitor.ConnectIpc(shared, CancellationToken.None); // ours: real stat
            using var server = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(server.Connected);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task NoSocketAnywhereSaysDiscordIsNotRunning()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "pb-ipc-" + Guid.NewGuid().ToString("N")[..8]);
        await Assert.ThrowsAsync<IOException>(() => DiscordMonitor.ConnectIpc(
            DiscordMonitor.IpcSockets(Env(("XDG_RUNTIME_DIR", root))), CancellationToken.None));
    }

    [Fact]
    public async Task ACancelledConnectIsCancelledNotSkipped()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine("/tmp", "pb-ipc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            using var listener = Listen(Path.Combine(root, "discord-ipc-0"));
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                DiscordMonitor.ConnectIpc(DiscordMonitor.IpcSockets(Env(("XDG_RUNTIME_DIR", root))), cts.Token));
        }
        finally { Directory.Delete(root, true); }
    }

    private static Socket Listen(string path)
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        return listener;
    }
}
