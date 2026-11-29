using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// Reply from the phone: the Stop hook puts a card with a text field on the phone, and a typed reply goes back to
/// Claude Code as {"decision":"block","reason":…}, its next instruction. No reply keeps the turn ending as usual.
/// </summary>
[Collection("Approval request expiry")] // shares the static PhoneLastSeen with ApprovalExpiryTests
public sealed class ClaudeStopReplyTests : IDisposable
{
    private readonly long _phone = Interlocked.Read(ref ApprovalStore.PhoneLastSeen);
    private readonly string _dir = Directory.CreateTempSubdirectory("pb-claude-stop-").FullName;
    private readonly PushStore _events;
    private readonly ApprovalStore _store;

    public ClaudeStopReplyTests()
    {
        _events = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "events.json"));
        _store = new ApprovalStore(_events, NullLogger<ApprovalStore>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, long.MaxValue);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, _phone);
        _events.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static JsonElement Event(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static readonly JsonElement StopInput = Event("""
        {"hook_event_name":"Stop","session_id":"s1","cwd":"/work/shop","stop_hook_active":false,
         "last_assistant_message":"Done. Should I also update the tests?"}
        """);

    private ConfigStore Config(bool replyOnStop, bool shareConversation = false)
    {
        var path = Path.Combine(_dir, "config.json");
        static string B(bool b) => b ? "true" : "false";
        File.WriteAllText(path, "{\"claude\":{\"replyOnStop\":" + B(replyOnStop) + ",\"shareConversation\":" + B(shareConversation) + ",\"timeoutSec\":30}}");
        return new ConfigStore(path);
    }

    private async Task<Approval> CardAsync()
    {
        for (var i = 0; i < 100; i++)
        {
            if (_store.Snapshot() is [var card]) return card;
            await Task.Delay(20);
        }
        throw new TimeoutException("no card reached the phone");
    }

    [Fact]
    public async Task ATypedReplyBlocksTheStopWithItAsTheReason()
    {
        var hook = ClaudeHook.HandleStopAsync(StopInput, Config(true), _store, null, CancellationToken.None);
        var card = await CardAsync();
        Assert.Equal("question", card.Kind);
        Assert.True(card.Custom);
        Assert.Equal("shop", card.Project);

        Assert.True(_store.Decide(card.Id, "answer", "  yes, and run them  "));

        var output = JsonSerializer.SerializeToElement(await hook.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("block", output.GetProperty("decision").GetString());
        Assert.Equal("yes, and run them", output.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task DoneEndsTheTurnAtOnceWithoutAReply()
    {
        var hook = ClaudeHook.HandleStopAsync(StopInput, Config(true), _store, null, CancellationToken.None);
        var card = await CardAsync();
        Assert.True(card.Reply);

        Assert.True(_store.Decide(card.Id, "skip"));

        Assert.Null(await hook.WaitAsync(TimeSpan.FromSeconds(5))); // well before the 30 s the card had
        Assert.Empty(_store.Snapshot());
    }

    [Fact]
    public async Task AReplyThatReadsSkipIsStillAReply()
    {
        var hook = ClaudeHook.HandleStopAsync(StopInput, Config(true), _store, null, CancellationToken.None);
        var card = await CardAsync();

        Assert.True(_store.Decide(card.Id, "answer", "skip"));

        var output = JsonSerializer.SerializeToElement(await hook.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("block", output.GetProperty("decision").GetString());
        Assert.Equal("skip", output.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task OnlyAReplyCardTakesDone()
    {
        using var abort = new CancellationTokenSource();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // an OpenCode-style question with a typed answer: no Done there, as before
        var question = _store.AskAsync(new Approval("q", "OpenCode", "s2", "p", "/work/p", "Question", "Which branch?", null,
            now, now + 60_000, "question", Custom: true), abort.Token);
        await CardAsync();
        Assert.False(_store.Decide("q", "skip"));
        abort.Cancel();
        Assert.Null(await question.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task TheReplyIsNeverLogged()
    {
        var log = new ListLogger();
        var store = new ApprovalStore(_events, log);
        var hook = ClaudeHook.HandleStopAsync(StopInput, Config(true, shareConversation: true), store, null, CancellationToken.None);
        Approval? card = null;
        for (var i = 0; i < 100 && card is null; i++) { card = store.Snapshot().FirstOrDefault(); if (card is null) await Task.Delay(20); }
        Assert.NotNull(card);
        Assert.False(store.Decide(card!.Id, "allow")); // a refused answer is logged at debug level too
        Assert.True(store.Decide(card.Id, "answer", "secret plan: drop the staging database"));
        await hook.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotEmpty(log.Lines);
        Assert.DoesNotContain(log.Lines, l => l.Contains("secret plan") || l.Contains("update the tests"));
    }

    private sealed class ListLogger : ILogger<ApprovalStore>
    {
        public readonly List<string> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task OffByDefaultTheHookAnswersAtOnceWithNothing()
    {
        Assert.Null(await ClaudeHook.HandleStopAsync(StopInput, Config(false), _store, null, CancellationToken.None));
        Assert.Empty(_store.Snapshot());
    }

    [Fact]
    public async Task ClaudesLastReplyReachesThePhoneOnlyWithShowTheConversationOn()
    {
        using var abort = new CancellationTokenSource();
        var hidden = ClaudeHook.HandleStopAsync(StopInput, Config(true), _store, null, abort.Token);
        Assert.DoesNotContain("tests", (await CardAsync()).Detail);
        abort.Cancel();
        Assert.Null(await hidden.WaitAsync(TimeSpan.FromSeconds(5)));

        using var abort2 = new CancellationTokenSource();
        var shown = ClaudeHook.HandleStopAsync(StopInput, Config(true, shareConversation: true), _store, null, abort2.Token);
        Assert.Equal("Done. Should I also update the tests?", (await CardAsync()).Detail);
        abort2.Cancel();
        Assert.Null(await shown.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ABlankReplyIsNoReply()
    {
        using var abort = new CancellationTokenSource();
        var hook = ClaudeHook.HandleStopAsync(StopInput, Config(true), _store, null, abort.Token);
        var card = await CardAsync();
        Assert.False(_store.Decide(card.Id, "answer", "   "));
        abort.Cancel(); // the user pressed Esc in the terminal: the hook process went away
        Assert.Null(await hook.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(_store.Snapshot());
    }

    [Fact]
    public async Task TheWithdrawalHookOnStopLeavesTheReplyCardButAPromptInTheTerminalTakesItAway()
    {
        var hook = ClaudeHook.HandleStopAsync(StopInput, Config(true), _store, null, CancellationToken.None);
        await CardAsync();

        // Stop runs both hooks at once: the withdrawal one must not take the reply card down
        Assert.Equal(0, ClaudeHook.Continued(Event("""{"hook_event_name":"Stop","session_id":"s1"}"""), _store));
        Assert.Single(_store.Snapshot());

        // the user typed in the terminal instead: the card leaves the phone and the turn ends without a reply
        Assert.Equal(1, ClaudeHook.Continued(Event("""{"hook_event_name":"UserPromptSubmit","session_id":"s1"}"""), _store));
        Assert.Null(await hook.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void InstallAddsTheReplyHookWithTheAnswerTimeAndRemoveTakesItOut()
    {
        var path = Path.Combine(_dir, "settings.json");
        Assert.Null(ClaudeHook.Configure(true, 18765, 30, path));
        var stop = JsonNode.Parse(File.ReadAllText(path))!["hooks"]!["Stop"]!.AsArray();
        var reply = stop.Select(g => g!["hooks"]![0]!).Single(h => ClaudeHook.IsOurs(h, ClaudeHook.StopEndpoint));
        Assert.Equal(45, (int)reply["timeout"]!); // the time to answer plus a margin, like the permission hook
        Assert.EndsWith(" || exit 0", (string?)reply["command"]); // with PhoneBox closed the turn just ends

        Assert.Null(ClaudeHook.Configure(false, 18765, 30, path));
        Assert.Null(JsonNode.Parse(File.ReadAllText(path))!["hooks"]);
    }

    [Fact]
    public void AnInstallFromBeforeTheReplyHookIsOfferedAgain()
    {
        var path = Path.Combine(_dir, "settings.json");
        Assert.Null(ClaudeHook.Configure(true, 18765, 30, path));
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var stop = root["hooks"]!["Stop"]!.AsArray();
        foreach (var g in stop.Where(g => ClaudeHook.IsOurs(g!["hooks"]![0], ClaudeHook.StopEndpoint)).ToList()) stop.Remove(g);
        File.WriteAllText(path, root.ToJsonString());

        Assert.False(ClaudeHook.Installed(path));
        Assert.Null(ClaudeHook.Configure(true, 18765, 30, path));
        Assert.True(ClaudeHook.Installed(path));
    }
}
