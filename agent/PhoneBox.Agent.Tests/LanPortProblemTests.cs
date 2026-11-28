using System.Net;
using System.Net.Sockets;
using PhoneBox.Agent;
using Xunit;

// #614: a Wi-Fi port the agent cannot open (another program's, or a range Windows reserves) used to stop the whole agent
// when Kestrel started listening. The agent now checks the port first and leaves Wi-Fi off, saying why.
public sealed class LanPortProblemTests
{
    [Fact]
    public void APortAnotherProgramListensOnIsReported()
    {
        var holder = new TcpListener(IPAddress.Any, 0);
        holder.Start();
        try
        {
            var port = ((IPEndPoint)holder.LocalEndpoint).Port;
            Assert.Contains(Lan.PortProblem(port), new[] { "in-use", "reserved" });
        }
        finally { holder.Stop(); }
    }

    // #710: the agent's own port, which it opens on 127.0.0.1 only, is checked on that address before the agent starts
    [Fact]
    public void ALoopbackPortAnotherProgramListensOnIsInUse()
    {
        var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        try { Assert.Equal("in-use", Lan.PortProblem(((IPEndPoint)holder.LocalEndpoint).Port, IPAddress.Loopback)); }
        finally { holder.Stop(); }
    }

    [Fact]
    public void AFreePortHasNoProblemAndIsLeftFree()
    {
        // The port comes from the ephemeral range, which the outgoing connections of tests running in parallel also draw
        // from: between two binds one of them can take it (seen once on macOS CI as "Address already in use"). A check
        // that kept the port would fail every attempt; that race fails one now and then, so a few fresh ports are tried.
        SocketException? last = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var probe = new TcpListener(IPAddress.Any, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            // the same race can take the port before the check, which then rightly says "in-use": try another port.
            // Any other answer is a real failure.
            if (Lan.PortProblem(port) is { } problem)
            {
                Assert.Equal("in-use", problem);
                continue;
            }
            // the check gives the port back: the agent can listen on it right after
            var again = new TcpListener(IPAddress.Any, port);
            try { again.Start(); again.Stop(); return; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse) { last = ex; }
        }
        Assert.Fail("no free port stayed free around the check in five attempts: " + last?.Message);
    }

    [Fact]
    public void AServiceIsToldFromAStartByHand()
    {
        string? None(string _) => null;
        Assert.False(Lan.RunsUnderSupervisor(None, () => "systemd"));
        if (OperatingSystem.IsWindows()) { Assert.False(Lan.RunsUnderSupervisor(k => "x", () => "systemd")); return; }
        if (OperatingSystem.IsMacOS())
        {
            Assert.True(Lan.RunsUnderSupervisor(k => k == "XPC_SERVICE_NAME" ? "net.oxog.phonebox.agent" : null, () => "launchd"));
            Assert.False(Lan.RunsUnderSupervisor(k => k == "XPC_SERVICE_NAME" ? "0" : null, () => "launchd")); // a Terminal shell
            Assert.False(Lan.RunsUnderSupervisor(k => k == "XPC_SERVICE_NAME" ? "net.oxog.phonebox.agent" : null, () => null));
            return;
        }
        Assert.True(Lan.RunsUnderSupervisor(k => k == "INVOCATION_ID" ? "5f2c" : null, () => "systemd"));
        Assert.False(Lan.RunsUnderSupervisor(k => k == "INVOCATION_ID" ? "5f2c" : null, () => "bash")); // a shell that inherited it
    }
}
