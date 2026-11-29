using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// MQTT publish actions (#732): the topic, the payloads, the QoS and the retain flag are set on the computer; the phone
/// sends an action's id (and a slider's number), and only for an MQTT widget that lists the action with its control
/// option on. Retain is off and "ask first" on unless the settings say otherwise.
/// </summary>
public sealed class MqttActionTests : IDisposable
{
    private const string SecretTopic = "home/secret-door/set", SecretPayload = "OPEN-SESAME-42", User = "alice-mqtt-user", Password = "p4ss-Secret-Mqtt";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"phonebox-mqtt-actions-{Guid.NewGuid():N}");
    private readonly List<PushStore> _stores = [];

    public MqttActionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var s in _stores) s.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private PushStore NewPush()
    {
        var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, $"{Guid.NewGuid():N}.json"));
        _stores.Add(push);
        return push;
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static MqttAction Button(string id = "door", string topic = SecretTopic, string payload = SecretPayload) =>
        new() { Id = id, Name = "Door", Kind = MqttAction.Button, Topic = topic, Payload = payload };

    private static MqttAction Toggle(string id = "lamp") =>
        new() { Id = id, Name = "Lamp", Kind = MqttAction.Toggle, Topic = "home/lamp/set", Payload = "ON", PayloadOff = "OFF", StateKey = "lamp-state" };

    private static MqttAction Slider(string id = "dim", double min = 0, double max = 100, double step = 1) =>
        new() { Id = id, Name = "Dimmer", Kind = MqttAction.Slider, Topic = "home/dim/set", Payload = "{\"brightness\":{value}}", Range = new ShortcutValue { Min = min, Max = max, Step = step } };

    private static WidgetConfig Widget(string actions, bool? control = true)
    {
        var options = new Dictionary<string, JsonElement> { ["actions"] = Json(actions) };
        if (control is { } c) options["control"] = Json(c);
        return new WidgetConfig { Id = "mq", Type = "mqtt", Options = options };
    }

    private static AgentConfig Config(IEnumerable<MqttAction> actions, params WidgetConfig[] widgets)
    {
        var cfg = new AgentConfig { Mqtt = MqttConfig.Normalized(new MqttConfig { Enabled = true, Host = "127.0.0.1", Actions = [.. actions] }) };
        cfg.Pages = [new PageConfig { Id = "one", Widgets = [.. widgets] }];
        return cfg;
    }

    private sealed class Publisher
    {
        public List<(MqttAction Action, string Payload)> Sent { get; } = [];
        public MqttPublishResult Answer = MqttPublishResult.Sent;
        public Task<MqttPublishResult> Publish(MqttAction a, string payload, CancellationToken _) { Sent.Add((a, payload)); return Task.FromResult(Answer); }
    }

    private const string Asking = "one/mq"; // the widget the phone names: page "one", widget "mq"

    private static (int Status, string? Error) Status(MqttActions.Refusal? r) => r is null ? (200, null) : (r.Status, r.Error);

    private static async Task<(int Status, string? Error)> Run(AgentConfig cfg, string id, string? value = null, PushStore? push = null, Publisher? publisher = null) =>
        Status(await MqttActions.RunAsync(cfg, null, Asking, id, value, push, (publisher ?? new Publisher()).Publish, new ValueRateGate(), CancellationToken.None));

    // ---------------------------------------------------------------- the defaults the maintainer named

    [Fact]
    public void AskFirstIsOnAndRetainOffUnlessTheSettingsSayOtherwise()
    {
        var a = new MqttAction();
        Assert.True(a.AskFirst);
        Assert.False(a.Retain);
        Assert.Equal(0, a.Qos);
        Assert.Equal(MqttAction.Button, a.Kind);
        // a saved action that does not mention them gets the same
        var read = JsonSerializer.Deserialize<MqttConfig>("""{"actions":[{"id":"door","topic":"a/b","payload":"x"}]}""", ConfigStore.ReadOpts)!;
        var saved = MqttConfig.Normalized(read).Actions.Single();
        Assert.True(saved.AskFirst);
        Assert.False(saved.Retain);
        // and what the settings say is kept
        var off = MqttConfig.Normalized(new MqttConfig { Actions = [new MqttAction { Id = "x", Topic = "a/b", AskFirst = false, Retain = true, Qos = 7 }] }).Actions.Single();
        Assert.False(off.AskFirst);
        Assert.True(off.Retain);
        Assert.Equal(2, off.Qos);
    }

    [Theory]
    [InlineData("config.default.json")]
    [InlineData("config.default.linux.json")]
    [InlineData("config.default.macos.json")]
    public void TheDefaultSettingsFilesDefineNoAction(string name)
    {
        using var stream = typeof(AgentConfig).Assembly.GetManifestResourceStream(name)!;
        Assert.Empty(JsonSerializer.Deserialize<AgentConfig>(stream, ConfigStore.ReadOpts)!.Mqtt.Actions);
    }

    [Fact]
    public void OnlyUsableActionsAreKept()
    {
        var c = MqttConfig.Normalized(new MqttConfig
        {
            Actions =
            [
                Button(),
                Toggle(),
                Slider(),
                new() { Id = "bad id", Topic = "a/b" },                                      // a space is no part of an id
                new() { Id = "w1", Topic = "home/+/set" },                                    // a topic to publish to has no wildcard
                new() { Id = "w2", Topic = "home/#" },
                new() { Id = "sys", Topic = "$SYS/broker" },                                  // the broker's own topics
                new() { Id = "ctl", Topic = "a/b\nc" },
                new() { Id = "kind", Topic = "a/b", Kind = "dial" },                          // no such kind
                new() { Id = "t1", Topic = "a/b", Kind = "toggle", Payload = "ON", StateKey = "s" }, // a toggle needs its "off" message
                new() { Id = "t2", Topic = "a/b", Kind = "toggle", Payload = "ON", PayloadOff = "OFF" }, // and the key of its state
                new() { Id = "s1", Topic = "a/b", Kind = "slider", Payload = "42", Range = new ShortcutValue() }, // a slider needs {value}
                new() { Id = "s2", Topic = "a/b", Kind = "slider", Payload = "{value}" },     // and a range
                new() { Id = "k", Topic = "a/b", StateKey = "bad key" },
                Button(id: "door", topic: "other/topic"),                                       // the id is taken
                null!,
            ],
        });
        Assert.Equal(["door", "lamp", "dim"], c.Actions.Select(a => a.Id));
        Assert.Equal(SecretTopic, c.Actions[0].Topic); // the first one with that id
        Assert.Null(c.Actions[0].PayloadOff);
        Assert.Null(c.Actions[0].Range);
        Assert.Equal("OFF", c.Actions[1].PayloadOff);
        Assert.Equal(100, c.Actions[2].Range!.Max);
        Assert.Equal(" x\n", MqttConfig.Normalized(new MqttConfig { Actions = [Button(payload: " x\n")] }).Actions[0].Payload); // sent as it is
        Assert.Equal("q", MqttConfig.Normalized(new MqttConfig { Actions = [new() { Id = "q", Topic = "a/b" }] }).Actions[0].Name); // no name: the id
        var many = Enumerable.Range(0, 50).Select(i => Button(id: $"a{i}")).ToList();
        Assert.Equal(MqttConfig.MaxActions, MqttConfig.Normalized(new MqttConfig { Actions = many }).Actions.Count);
    }

    // ---------------------------------------------------------------- who may send one

    [Fact]
    public void OnlyAWidgetThatListsTheActionWithControlOnMaySendIt()
    {
        Assert.True(MqttActions.Allowed(Config([Button()], Widget("door")), null, Asking, "door"));
        Assert.True(MqttActions.Allowed(Config([Button()], Widget(" lamp , door ")), null, Asking, "door"));
        Assert.False(MqttActions.Allowed(Config([Button()], Widget("door", control: null)), null, Asking, "door"));  // control is off by default
        Assert.False(MqttActions.Allowed(Config([Button()], Widget("door", control: false)), null, Asking, "door"));
        Assert.False(MqttActions.Allowed(Config([Button()], Widget("lamp")), null, Asking, "door"));                 // not listed
        Assert.False(MqttActions.Allowed(Config([Button()]), null, Asking, "door"));                                 // no widget
        var hidden = Config([Button()], Widget("door"));
        hidden.Pages[0].Enabled = false;                                                               // a page that is off
        Assert.False(MqttActions.Allowed(hidden, null, Asking, "door"));
        var other = Config([Button()], new WidgetConfig { Type = "push", Options = new() { ["actions"] = Json("door"), ["control"] = Json(true) } });
        Assert.False(MqttActions.Allowed(other, null, Asking, "door"));                                              // another kind of widget
    }

    [Fact]
    public void OnlyTheAskingWidgetDecidesNotAnotherOneThatListsTheSameAction()
    {
        // two widgets list "door"; only the first may control it. A request from the second is refused
        var cfg = Config([Button()], Widget("door"), Widget("door", control: false));
        cfg.Pages[0].Widgets![1].Id = "mq2";
        Assert.True(MqttActions.Allowed(cfg, null, "one/mq", "door"));
        Assert.False(MqttActions.Allowed(cfg, null, "one/mq2", "door"));
        Assert.False(MqttActions.Allowed(cfg, null, null, "door"));          // no widget named
        Assert.False(MqttActions.Allowed(cfg, null, "one/nope", "door"));    // a widget that is not there
        Assert.False(MqttActions.Allowed(cfg, null, "two/mq", "door"));      // on a page that is not there
    }

    [Fact]
    public void APhoneCannotUseAWidgetOnAPageItDoesNotShow()
    {
        var cfg = Config([Button()], Widget("door"));
        cfg.Pages.Add(new PageConfig { Id = "two", Widgets = [] });
        cfg.Phones = [new PhoneConfig { Id = "tablet", Pages = ["two"] }]; // this phone shows only page "two"
        Assert.True(MqttActions.Allowed(cfg, null, Asking, "door"));         // the default phone shows page "one"
        Assert.False(MqttActions.Allowed(cfg, "tablet", Asking, "door"));
        // and what it gets matches: no action for that phone
        Assert.DoesNotContain("mqttActions", JsonSerializer.Serialize(cfg.ToPublic("tablet"), ConfigStore.WriteOpts));
    }

    [Fact]
    public void AMessageOverTheLimitDropsTheActionInsteadOfBeingCut()
    {
        var c = MqttConfig.Normalized(new MqttConfig
        {
            Actions =
            [
                Button(id: "long", payload: new string('x', MqttConfig.MaxMessage + 1)),
                new MqttAction { Id = "longoff", Kind = MqttAction.Toggle, Topic = "a/b", Payload = "ON", PayloadOff = new string('y', MqttConfig.MaxMessage + 1), StateKey = "s" },
                Button(id: "fits", payload: new string('z', MqttConfig.MaxMessage)),
            ],
        });
        Assert.Equal(["fits"], c.Actions.Select(a => a.Id));
        Assert.Equal(MqttConfig.MaxMessage, c.Actions[0].Payload!.Length);
    }

    [Fact]
    public async Task EachRefusalHasACodeThePhoneCanTranslate()
    {
        var push = NewPush();
        var codes = new List<string?>();
        async Task Add(AgentConfig cfg, string id, string? value = null, MqttPublishResult answer = MqttPublishResult.Sent, ValueRateGate? gate = null) =>
            codes.Add((await MqttActions.RunAsync(cfg, null, Asking, id, value, push, new Publisher { Answer = answer }.Publish, gate ?? new ValueRateGate(), CancellationToken.None))?.Code);
        await Add(Config([Button()], Widget("door", control: false)), "door");
        await Add(Config([Button()], Widget("door")), "door", "1");
        await Add(Config([Toggle()], Widget("lamp")), "lamp");
        await Add(Config([Button()], Widget("door")), "door", answer: MqttPublishResult.NotConnected);
        await Add(Config([Button()], Widget("door")), "door", answer: MqttPublishResult.Refused);
        var gate = new ValueRateGate();
        for (var i = 0; i <= ValueRateGate.PerSecond; i++) await Add(Config([Button()], Widget("door")), "door", gate: gate);
        Assert.Equal(["not-allowed", "value", "state-unknown", "not-connected", "refused"], codes.Take(5));
        Assert.Equal("rate", codes.Last());
    }

    [Fact]
    public async Task AnActionThatIsNotAllowedIsRefusedAndNothingIsPublished()
    {
        var publisher = new Publisher();
        Assert.Equal(403, (await Run(Config([Button()], Widget("door", control: false)), "door", publisher: publisher)).Status);
        Assert.Equal(403, (await Run(Config([Button()], Widget("door")), "nope", publisher: publisher)).Status); // listed nowhere and not defined
        Assert.Equal(403, (await Run(Config([], Widget("door")), "door", publisher: publisher)).Status);          // listed but not defined
        Assert.Empty(publisher.Sent);
    }

    // ---------------------------------------------------------------- what is published

    [Fact]
    public async Task AButtonPublishesItsPayloadAndTakesNoValue()
    {
        var cfg = Config([Button()], Widget("door"));
        var publisher = new Publisher();
        Assert.Equal((200, null), await Run(cfg, "door", publisher: publisher));
        Assert.Equal(SecretPayload, publisher.Sent.Single().Payload);
        Assert.Equal(SecretTopic, publisher.Sent.Single().Action.Topic);
        Assert.Equal((400, "This action takes no value."), await Run(cfg, "door", "1", publisher: publisher));
        Assert.Single(publisher.Sent);
    }

    [Fact]
    public async Task AToggleSendsTheOppositeOfItsStateAndNothingWhileTheStateIsUnknown()
    {
        var cfg = Config([Toggle()], Widget("lamp"));
        var push = NewPush();
        var publisher = new Publisher();
        // no state yet: refused, not taken for "off" (it could open a lock that is open already)
        var unknown = await Run(cfg, "lamp", push: push, publisher: publisher);
        Assert.Equal(409, unknown.Status);
        Assert.Empty(publisher.Sent);
        push.Set("lamp-state", Json("ON"), null);
        await Run(cfg, "lamp", push: push, publisher: publisher);
        push.Set("lamp-state", Json(new { value = "off", unit = "" }), null);
        await Run(cfg, "lamp", push: push, publisher: publisher);
        Assert.Equal(["OFF", "ON"], publisher.Sent.Select(s => s.Payload));
        Assert.Equal(400, (await Run(cfg, "lamp", "1", push, publisher)).Status);
    }

    [Theory]
    [InlineData("37", "{\"brightness\":37}")]
    [InlineData("150", "{\"brightness\":100}")]   // clamped to the range
    [InlineData("-5", "{\"brightness\":0}")]
    [InlineData("41.6", "{\"brightness\":42}")]   // to the nearest step
    public async Task ASliderSendsTheNumberCheckedClampedAndOnItsStep(string value, string payload)
    {
        var publisher = new Publisher();
        Assert.Equal(200, (await Run(Config([Slider()], Widget("dim")), "dim", value, publisher: publisher)).Status);
        Assert.Equal(payload, publisher.Sent.Single().Payload);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1e3")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("12 }")]
    [InlineData("0x10")]
    [InlineData("+5")]
    public async Task ASliderRefusesAnythingButAPlainNumber(string? value)
    {
        var publisher = new Publisher();
        Assert.Equal(400, (await Run(Config([Slider()], Widget("dim")), "dim", value, publisher: publisher)).Status);
        Assert.Empty(publisher.Sent);
    }

    [Fact]
    public void ASliderNumberIsWrittenWithoutFloatingPointNoise()
    {
        Assert.Null(ShortcutValues.Clamp(new ShortcutValue { Min = 0, Max = 1, Step = 0.1 }, "0.3", out var text));
        Assert.Equal("0.3", text);
        Assert.Null(ShortcutValues.Clamp(new ShortcutValue { Min = 0, Max = 10, Step = 3 }, "10", out text));
        Assert.Equal("9", text); // the last step that is still inside the range
    }

    [Fact]
    public async Task TooManyMessagesForOneActionAreRefused()
    {
        var cfg = Config([Button()], Widget("door"));
        var gate = new ValueRateGate();
        var publisher = new Publisher();
        var results = new List<int>();
        for (var i = 0; i < ValueRateGate.PerSecond + 2; i++)
            results.Add(Status(await MqttActions.RunAsync(cfg, null, Asking, "door", null, null, publisher.Publish, gate, CancellationToken.None)).Status);
        Assert.Equal(ValueRateGate.PerSecond, results.Count(s => s == 200));
        Assert.Contains(429, results);
        Assert.Equal(ValueRateGate.PerSecond, publisher.Sent.Count);
    }

    [Fact]
    public async Task TheBrokersAnswerBecomesAStatusWithoutTheTopicOrThePayload()
    {
        var cfg = Config([Button()], Widget("door"));
        foreach (var (answer, status) in new[] { (MqttPublishResult.NotConnected, 409), (MqttPublishResult.Refused, 502) })
        {
            var (s, error) = await Run(cfg, "door", publisher: new Publisher { Answer = answer });
            Assert.Equal(status, s);
            Assert.DoesNotContain("secret-door", error);
            Assert.DoesNotContain(SecretPayload, error);
        }
    }

    // ---------------------------------------------------------------- what the phone gets

    [Fact]
    public void ThePhoneGetsTheNamesOfItsWidgetsActionsButNeverATopicOrAPayload()
    {
        var cfg = Config([Button(), Toggle(), Slider(), Button(id: "unlisted")], Widget("door, lamp, dim"));
        cfg.Mqtt.Username = User;
        cfg.Mqtt.Password = Password;
        var phone = JsonSerializer.Serialize(cfg.ToPublic(), ConfigStore.WriteOpts);
        var actions = JsonDocument.Parse(phone).RootElement.GetProperty("mqttActions");
        Assert.Equal(["door", "lamp", "dim"], actions.EnumerateArray().Select(a => a.GetProperty("id").GetString()));
        Assert.True(actions[0].GetProperty("askFirst").GetBoolean());
        Assert.Equal("lamp-state", actions[1].GetProperty("stateKey").GetString());
        Assert.Equal(100, actions[2].GetProperty("range").GetProperty("max").GetDouble());
        // the messages and their settings, as values and as names in the JSON (letter case matters: "standby": "off" is not one)
        foreach (var secret in new[] { "secret-door", SecretPayload, "home/lamp/set", "{value}", "\"OFF\"", "\"retain\"", "\"qos\"", "\"topic\"", "\"payload\"", "\"payloadOff\"", User, Password, "unlisted" })
            Assert.DoesNotContain(secret, phone, StringComparison.Ordinal);
        Assert.DoesNotContain("\"mqtt\": {", phone); // no MQTT section (the widget's own type, "mqtt", is there)
    }

    [Fact]
    public void WithoutAControlOnWidgetThePhoneGetsNoAction()
    {
        var phone = JsonSerializer.Serialize(Config([Button()], Widget("door", control: false)).ToPublic(), ConfigStore.WriteOpts);
        Assert.DoesNotContain("mqttActions", phone);
        Assert.DoesNotContain("Door", phone);
    }

    [Fact]
    public void TheActionPathIsForThePhonesKeyOnly()
    {
        Assert.True(Lan.AllowedOverLan("/api/mqtt/action/door"));
        Assert.False(Lan.IsWebhook("/api/mqtt/action/door"));
        var lan = new LanConfig { Enabled = true, Token = "phone-key", WebhookToken = "hook-key" };
        Assert.Equal(Lan.LanAccess.Phone, Lan.AuthorizeRequest(lan, "POST", "/api/mqtt/action/door", "", "Bearer phone-key", null));
        Assert.Equal(Lan.LanAccess.Denied, Lan.AuthorizeRequest(lan, "POST", "/api/mqtt/action/door", "", "Bearer hook-key", null));
        Assert.Equal(Lan.LanAccess.Denied, Lan.AuthorizeRequest(lan, "POST", "/api/mqtt/action/door", "", null, "hook-key"));
        // a web page cannot send one either: not over Wi-Fi with an Origin, and not from the computer's own browser
        Assert.Equal(Lan.LanAccess.Denied, Lan.AuthorizeRequest(lan, "POST", "/api/mqtt/action/door", "https://evil.example", "Bearer phone-key", null));
        Assert.True(BrowserGuard.IsForeign("cross-site", "cors", "POST", "/api/mqtt/action/door"));
    }

    // ---------------------------------------------------------------- against a broker

    private ConfigStore Store(MqttConfig mqtt, params WidgetConfig[] widgets)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { mqtt, pages = new[] { new { id = "one", widgets } } }, ConfigStore.WriteOpts));
        return new ConfigStore(path);
    }

    private static async Task Until(Func<bool> done, string what, int seconds = 15)
    {
        for (var i = 0; i < seconds * 20; i++)
        {
            if (done()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("timed out waiting for " + what);
    }

    private static MqttConfig Mqtt(int port, params MqttAction[] actions) =>
        new() { Enabled = true, Host = "127.0.0.1", Port = port, ClientId = "phonebox-actions", Username = User, Password = Password, Actions = [.. actions] };

    [Fact]
    public async Task AnActionIsPublishedAsSetOnTheComputerWithRetainOffAndTheLoginStaysSecret()
    {
        using var broker = await MqttTestBroker.StartAsync(user: User, password: Password);
        var store = Store(Mqtt(broker.Port, Button(), new MqttAction { Id = "q1", Topic = "home/q1", Payload = "x", Qos = 1 }), Widget("door, q1"));
        var log = new ListLogger<MqttConnection>();
        var connection = new MqttConnection(store, log, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(60));
        await connection.StartAsync(CancellationToken.None);
        try
        {
            await Until(() => connection.Status.State == MqttConnection.Connected, "the connection");
            var cfg = store.Get();
            var replies = new List<(int, string?)>
            {
                Status(await MqttActions.RunAsync(cfg, null, Asking, "door", null, null, connection.PublishAsync, new ValueRateGate(), CancellationToken.None)),
                Status(await MqttActions.RunAsync(cfg, null, Asking, "q1", null, null, connection.PublishAsync, new ValueRateGate(), CancellationToken.None)),
            };
            Assert.All(replies, r => Assert.Equal(200, r.Item1));
            await Until(() => { lock (broker.Published) return broker.Published.Count >= 2; }, "the messages at the broker");
            List<(string ClientId, string Topic, string Payload, bool Retain, int Qos)> got;
            lock (broker.Published) got = [.. broker.Published];
            Assert.Equal((SecretTopic, SecretPayload, false, 0), (got[0].Topic, got[0].Payload, got[0].Retain, got[0].Qos));
            Assert.Equal(("home/q1", 1), (got[1].Topic, got[1].Qos));
            // none of it in the log, the replies or what the phone gets
            var phone = JsonSerializer.Serialize(cfg.ToPublic(), ConfigStore.WriteOpts);
            foreach (var text in log.Lines.Concat([phone, JsonSerializer.Serialize(connection.Status)]))
                foreach (var secret in new[] { User, Password, SecretTopic, SecretPayload })
                    Assert.DoesNotContain(secret, text);
        }
        finally { await connection.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task NothingIsPublishedWithoutAConnection()
    {
        var store = Store(Mqtt(MqttTestBroker.FreePort(), Button()), Widget("door")); // nothing listens there
        var connection = new MqttConnection(store, NullLogger<MqttConnection>.Instance, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
        await connection.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal((409, "MQTT is not connected."), Status(await MqttActions.RunAsync(store.Get(), null, Asking, "door", null, null, connection.PublishAsync, new ValueRateGate(), CancellationToken.None)));
        }
        finally { await connection.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task EditingTheActionsKeepsTheConnectionAndTheNewOneIsPublishedOnIt()
    {
        using var broker = await MqttTestBroker.StartAsync(user: User, password: Password);
        var store = Store(Mqtt(broker.Port, Button()), Widget("door, lamp2"));
        var connection = new MqttConnection(store, NullLogger<MqttConnection>.Instance, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(60));
        await connection.StartAsync(CancellationToken.None);
        try
        {
            await Until(() => connection.Status.State == MqttConnection.Connected, "the connection");
            // a new action: the subscriptions and the connection have nothing to do with it
            Assert.Null(store.Save(JsonSerializer.Serialize(new { mqtt = Mqtt(broker.Port, Button(), Button(id: "lamp2", topic: "home/lamp2")), pages = new[] { new { id = "one", widgets = new[] { Widget("door, lamp2") } } } }, ConfigStore.WriteOpts)));
            var (status, _) = Status(await MqttActions.RunAsync(store.Get(), null, Asking, "lamp2", null, null, connection.PublishAsync, new ValueRateGate(), CancellationToken.None));
            Assert.Equal(200, status);
            await Task.Delay(1500); // a reconnect would have logged in again by now
            lock (broker.Logins) Assert.Single(broker.Logins);
            lock (broker.Published) Assert.Contains(broker.Published, p => p.Topic == "home/lamp2");
        }
        finally { await connection.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task AConnectionStillClosingAfterASettingsChangeDoesNotPublish()
    {
        using var broker = await MqttTestBroker.StartAsync(user: User, password: Password);
        var store = Store(Mqtt(broker.Port, Button()), Widget("door"));
        var connection = new MqttConnection(store, NullLogger<MqttConnection>.Instance, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
        await connection.StartAsync(CancellationToken.None);
        try
        {
            await Until(() => connection.Status.State == MqttConnection.Connected, "the connection");
            // the broker changes (here: a port where nothing listens); until the loop notices, the old client is still up
            var moved = Mqtt(MqttTestBroker.FreePort(), Button());
            Assert.Null(store.Save(JsonSerializer.Serialize(new { mqtt = moved, pages = new[] { new { id = "one", widgets = new[] { Widget("door") } } } }, ConfigStore.WriteOpts)));
            Assert.Equal(MqttPublishResult.NotConnected, await connection.PublishAsync(store.Get().Mqtt.Actions[0], "x", CancellationToken.None));
            lock (broker.Published) Assert.Empty(broker.Published);
        }
        finally { await connection.StopAsync(CancellationToken.None); }
    }
}
