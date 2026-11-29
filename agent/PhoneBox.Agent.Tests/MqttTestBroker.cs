using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;

/// <summary>An MQTT broker inside the test process, on a free loopback port: tests never reach a broker outside.</summary>
internal sealed class MqttTestBroker : IDisposable
{
    private readonly MqttServer _server;
    public int Port { get; }
    public List<string> ClientIds { get; } = [];
    public List<(string? User, string? Password)> Logins { get; } = [];
    /// <summary>The topic filters clients asked to unsubscribe from.</summary>
    public List<string> Unsubscribed { get; } = [];
    /// <summary>Accepts every login and then disconnects the client at once (a duplicate client id, an access list that kicks).</summary>
    public volatile bool DropClients;
    /// <summary>Refuses every subscription (an access list), as a broker answers with the failure code of MQTT 3.1.1.</summary>
    public volatile bool DenySubscriptions;
    /// <summary>What clients published (not what the test itself injects), as the broker received it.</summary>
    public List<(string ClientId, string Topic, string Payload, bool Retain, int Qos)> Published { get; } = [];

    private MqttTestBroker(MqttServer server, int port) { _server = server; Port = port; }

    public static async Task<MqttTestBroker> StartAsync(X509Certificate2? cert = null, string? user = null, string? password = null, int? at = null, bool persistentSessions = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            var port = at ?? FreePort();
            var factory = new MqttServerFactory();
            var builder = factory.CreateServerOptionsBuilder();
            // a client that connects with Clean session off keeps its subscriptions between connections, as on a real broker
            builder.WithPersistentSessions(persistentSessions);
            // loopback IPv4 only: a broker on every interface would show up twice in what ListeningPortsTests counts for this process
            if (cert is null) builder.WithDefaultEndpoint().WithDefaultEndpointPort(port).WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.None);
            else builder.WithoutDefaultEndpoint().WithEncryptedEndpoint().WithEncryptedEndpointPort(port).WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback).WithEncryptedEndpointBoundIPV6Address(IPAddress.None).WithEncryptionCertificate(cert);
            var server = factory.CreateMqttServer(builder.Build());
            var broker = new MqttTestBroker(server, port);
            server.ValidatingConnectionAsync += e =>
            {
                lock (broker.Logins) { broker.ClientIds.Add(e.ClientId); broker.Logins.Add((e.UserName, e.Password)); }
                if (user is not null && (e.UserName != user || e.Password != password)) e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                return Task.CompletedTask;
            };
            server.InterceptingSubscriptionAsync += e =>
            {
                if (broker.DenySubscriptions)
                {
                    e.ProcessSubscription = false;
                    e.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized;
                }
                return Task.CompletedTask;
            };
            server.InterceptingUnsubscriptionAsync += e =>
            {
                lock (broker.Unsubscribed) broker.Unsubscribed.Add(e.Topic);
                return Task.CompletedTask;
            };
            server.InterceptingPublishAsync += e =>
            {
                var m = e.ApplicationMessage;
                if (!string.IsNullOrEmpty(e.ClientId))
                    lock (broker.Published) broker.Published.Add((e.ClientId, m.Topic, System.Text.EncodingExtensions.GetString(System.Text.Encoding.UTF8, m.Payload), m.Retain, (int)m.QualityOfServiceLevel));
                return Task.CompletedTask;
            };
            server.ClientConnectedAsync += async e =>
            {
                if (broker.DropClients) await server.DisconnectClientAsync(e.ClientId, MqttDisconnectReasonCode.AdministrativeAction);
            };
            try { await server.StartAsync(); return broker; }
            catch (Exception) when (attempt < 10) { server.Dispose(); } // the port was taken in between
        }
    }

    /// <summary>Publishes a message from the broker itself to every client subscribed to the topic (a retained one is kept for later subscribers).</summary>
    public Task Publish(string topic, byte[] payload, bool retain = false) => _server.InjectApplicationMessage(
        new InjectedMqttApplicationMessage(new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).WithRetainFlag(retain).Build()));

    public Task Publish(string topic, string payload, bool retain = false) => Publish(topic, System.Text.Encoding.UTF8.GetBytes(payload), retain);

    /// <summary>A port no other fixture of this run has been given (the HTTP fixtures share the same list).</summary>
    public static int FreePort() => TestPorts.Reserve();

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return; // a test may stop the broker itself and let "using" dispose it again
        _disposed = true;
        try { _server.StopAsync().GetAwaiter().GetResult(); } catch { }
        _server.Dispose();
    }

    /// <summary>A certificate for 127.0.0.1 / localhost (or another name), self-signed or signed by <paramref name="issuer"/>.</summary>
    public static X509Certificate2 Certificate(string name = "localhost", X509Certificate2? issuer = null, bool authority = false, string usage = "1.3.6.1.5.5.7.3.1")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(authority, false, 0, true));
        if (authority) request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.DigitalSignature, true));
        else
        {
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(name);
            if (name == "localhost") san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
        }
        var from = DateTimeOffset.UtcNow.AddDays(-1);
        // a certificate may not outlive the one that signed it (macOS refuses to create it)
        var to = issuer is null ? DateTimeOffset.UtcNow.AddDays(30) : new DateTimeOffset(issuer.NotAfter).AddHours(-1);
        using var made = issuer is null
            ? request.CreateSelfSigned(from, to)
            : request.Create(issuer, from, to, RandomNumberGenerator.GetBytes(16)).CopyWithPrivateKey(key);
        // exported and loaded again: Windows' TLS (SChannel) needs a key that was persisted, as the agent's own certificate does (Lan.Certificate)
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }

    public static string Fingerprint(X509Certificate2 cert) => Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();
}
