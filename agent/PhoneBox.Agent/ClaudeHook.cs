using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneBox.Agent;

/// <summary>
/// Claude Code integration: a PermissionRequest hook in ~/.claude/settings.json posts each permission prompt to the
/// agent, which shows it on the phone and returns Allow / Deny as the hook's output. No answer means no output, and
/// Claude Code asks in the terminal as usual.
/// </summary>
public static class ClaudeHook
{
    public const string Endpoint = "/api/hooks/claude/permission";
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static readonly string SettingsPath = Path.Combine(Home, ".claude", "settings.json");

    /// <summary>
    /// When the user answers a permission prompt in Claude Code's own window, Claude Code does not end the
    /// PermissionRequest hook: the card stayed on the phone until it expired. PostToolUse, Stop and UserPromptSubmit
    /// show that Claude Code went on, so these hooks withdraw the card: PostToolUse only the card of the same request,
    /// the others every card of the session. (Denying in the terminal already ends the hook, which cancels the card.)
    /// </summary>
    public const string ContinuedEndpoint = "/api/hooks/claude/continued";
    internal static readonly string[] ContinuedEvents = ["PostToolUse", "Stop", "UserPromptSubmit"];

    public static int Continued(JsonElement input, ApprovalStore approvals)
    {
        if (input.ValueKind != JsonValueKind.Object) return 0;
        var session = Str(input, "session_id") ?? "";
        if (session.Length == 0) return 0;
        // Stop runs this hook and the reply hook side by side: the reply card the other one is putting up stays
        if (Str(input, "hook_event_name") == "Stop") return approvals.Withdraw("Claude Code", session, exceptTool: ReplyTitle);
        if (Str(input, "hook_event_name") != "PostToolUse") return approvals.Withdraw("Claude Code", session);
        var tool = Str(input, "tool_name") ?? "a tool";
        var ti = input.TryGetProperty("tool_input", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
        // the same title and detail DecideAsync put on the card. There is no request id to match: two identical
        // requests pending in one session (parallel identical Bash calls) are both withdrawn here, and the second one
        // is answered in the terminal as usual
        return approvals.Withdraw("Claude Code", session, ToolTitle(tool), tool == "AskUserQuestion" ? QuestionDetail(ti) : Detail(tool, ti));
    }

    /// <summary>
    /// Stop hook: with Reply from the phone on, the end of a Claude Code turn becomes a card with a text field on the
    /// phone. A typed reply goes back as {"decision":"block","reason":…}, which Claude Code takes as its next
    /// instruction instead of ending the turn. No reply (no phone, the time runs out, the user goes on in the terminal)
    /// prints nothing, and the turn ends as usual.
    /// </summary>
    public const string StopEndpoint = "/api/hooks/claude/stop";
    internal const string ReplyTitle = "Claude finished: reply";

    public static async Task<object?> HandleStopAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals, SessionMonitor? sessions, CancellationToken aborted)
    {
        var c = cfg.Get().Claude;
        if (!c.ReplyOnStop) return null;
        if (c.OnlyWhenAway && Idle.Seconds() < 60) { approvals.Skipped("Claude Code", "the computer is in use (Only when I am away)"); return null; }
        var reply = await AskReplyAsync(input, c, approvals, sessions, aborted);
        return reply is null ? null : new { decision = "block", reason = reply };
    }

    /// <summary>Puts the reply card up and waits for it: the typed reply, or null without one (Done, no phone, the time
    /// ran out). The reply itself is never logged.</summary>
    internal static async Task<string?> AskReplyAsync(JsonElement input, ClaudeConfig c, ApprovalStore approvals, SessionMonitor? sessions, CancellationToken aborted)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        var sessionId = Str(input, "session_id") ?? "";
        if (sessionId.Length == 0) return null;
        var cwd = (Str(input, "cwd") ?? "").Trim();
        var session = sessions?.Snapshot().FirstOrDefault(s => s.Id == "claude:" + sessionId);
        var project = session?.Name ?? ProjectName(cwd);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Claude's last reply is the text Show the conversation guards, so it goes to the phone only with that switch on.
        // It comes from the hook's own input when Claude Code sends it; no file is read for it.
        var last = c.ShareConversation ? Str(input, "last_assistant_message")?.Trim() : null;
        var detail = last is { Length: > 0 } ? (last.Length > 3000 ? last[..3000] + "…" : last)
            : "Claude Code finished its turn. Type what it should do next, or let this card go.";
        var a = new Approval(ApprovalStore.NewId(), "Claude Code", sessionId, project, cwd.Length <= 1000 ? cwd : "…" + cwd[^999..],
            ReplyTitle, detail, null, now, now + Math.Clamp(c.TimeoutSec, 10, 3600) * 1000L, "question", Custom: true, Reply: true);
        var answer = await approvals.AskAsync(a, aborted);
        // Done completes the card with no answer (see ApprovalStore.Decide), so any text here is a reply, even "skip"
        return answer is { Length: > 0 } ? answer : null;
    }

    /// <summary>Handles one hook call; returns the JSON for the hook to print, or null for "no decision".</summary>
    public static async Task<object?> HandleAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals, SessionMonitor sessions, CancellationToken aborted)
        => await HandlePermissionAsync(input, cfg, approvals, sessions, aborted, "Claude Code", "claude:", allowQuestions: true,
            answerQuestions: true);

    internal static async Task<object?> HandleWorkBuddyAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals,
        SessionMonitor sessions, CancellationToken aborted)
    {
        var settings = cfg.Get();
        if (!WorkBuddyHook.Allowed(settings))
        {
            approvals.Skipped("WorkBuddy", "No enabled AI sessions widget allows WorkBuddy phone approvals");
            return null;
        }

        var answer = await HandlePermissionAsync(input, cfg, approvals, sessions, aborted, "WorkBuddy", "workbuddy:",
            allowQuestions: true, workBuddy: settings.WorkBuddy);
        // A widget may be disabled while the phone is deciding.
        return answer is not null && WorkBuddyHook.Allowed(cfg.Get()) ? answer : null;
    }

    /// <summary>Shared PermissionRequest protocol used by Claude Code, Codex and compatible agents.</summary>
    internal static async Task<object?> HandlePermissionAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals,
        SessionMonitor sessions, CancellationToken aborted, string source, string? sessionPrefix, bool allowQuestions,
        WorkBuddyConfig? workBuddy = null, bool answerQuestions = false)
    {
        // Claude Code's and Codex's own switches (Ask on the phone, Only when I am away); Cursor checks its own
        var c = cfg.Get().Claude;
        if (!(workBuddy?.PhoneApprovals ?? c.PhoneApprovals)) { approvals.Skipped(source, "Ask on the phone is off"); return null; }
        if ((workBuddy?.OnlyWhenAway ?? c.OnlyWhenAway) && Idle.Seconds() < 60)
        { approvals.Skipped(source, "the computer is in use (Only when I am away)"); return null; }
        // Only Claude Code's hook asks for this (WorkBuddy shares this code), and only with "Answer Claude Code's questions
        // on the phone" on: a question with a clear shape is answered on the phone, and the answer goes back as
        // updatedInput.answers. It has its own path, so a typed answer such as "deny" is never read as a decision.
        if (answerQuestions && c.AnswerQuestions && input.ValueKind == JsonValueKind.Object && Str(input, "tool_name") == "AskUserQuestion"
            && input.TryGetProperty("tool_input", out var ti))
        {
            // the shape check is strict on purpose: say why the buttons are not offered (never the question itself), so a
            // field a newer Claude Code adds shows up in the log
            if (AnswerableQuestion(ti) is not { } question)
                approvals.Skipped(source, "the question is not one single-choice question of the known shape, so the phone shows it as text");
            else
            {
                var answer = await AskQuestionAsync(input, cfg, approvals, sessions, aborted, source, sessionPrefix, question.Options, c.TypedAnswers);
                // a switch may be turned off while the phone is deciding: the answer then counts only if still allowed
                var now = cfg.Get().Claude;
                if (answer is null) return null;
                if (!now.PhoneApprovals || !now.AnswerQuestions || (!now.TypedAnswers && question.Options.All(o => o.Value != answer)))
                {
                    approvals.Skipped(source, "a switch for answers on the phone was turned off while the card waited; the answer is dropped");
                    return null;
                }
                return new
                {
                    hookSpecificOutput = new
                    {
                        hookEventName = "PermissionRequest",
                        decision = new { behavior = "allow", updatedInput = AnsweredInput(ti, question.Question, answer) },
                    },
                };
            }
        }
        var decision = await DecideAsync(input, cfg, approvals, sessions, aborted, source, sessionPrefix, allowQuestions, workBuddy?.TimeoutSec);
        if (decision is null) return null;
        return new
        {
            hookSpecificOutput = new
            {
                hookEventName = "PermissionRequest",
                // "always" (Allow always, an OpenCode answer) has no Claude Code equivalent and allows once like "allow"
                decision = decision is "allow" or "always"
                    ? (object)new { behavior = "allow" }
                    : new { behavior = "deny", message = "Denied from the PhoneBox panel." },
            },
        };
    }

    /// <summary>
    /// Fail-closed whitelist: only the known read-only tools pass; everything
    /// else is high risk — unknown tools, tools Claude Code may add in the
    /// future, PowerShell on Windows, every MCP tool (their names alone do
    /// not say read from write, so they all count as writes) and the empty
    /// string. The safety policy is judged on the trusted side (the agent):
    /// the phone only presents what is decided here, and only this list may
    /// ever grow — it can only tighten, never loosen.
    /// </summary>
    internal static bool IsHighRisk(string tool) =>
        tool is not ("Read" or "Glob" or "Grep" or "LS" or "WebFetch" or "WebSearch"
            or "TodoWrite" or "AskUserQuestion");

    /// <summary>
    /// Shows one permission request (in the Claude Code PermissionRequest shape: tool_name, tool_input, cwd,
    /// session_id) on the phone and waits for it: "allow", "always" or "deny", or null when there is no answer (no
    /// phone, timed out, or an answer the agent has no use for). Each hook turns that into its own output, and checks
    /// its own on/off switch before calling this and may override the shared time to answer.
    /// </summary>
    internal static async Task<string?> DecideAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals,
        SessionMonitor sessions, CancellationToken aborted, string source, string? sessionPrefix, bool allowQuestions, int? timeoutSec = null)
    {
        if (Card(input, cfg, sessions, source, sessionPrefix, allowQuestions, timeoutSec) is not { } a) return null;
        var decision = await approvals.AskAsync(a, aborted);
        // "skip" and an OpenCode-style typed answer ("answer") have no hook equivalent: no decision here
        return decision is "allow" or "always" or "deny" ? decision : null;
    }

    /// <summary>
    /// Shows a Claude Code question with its choices (and a field for a typed answer when <paramref name="typed"/>),
    /// and waits for it: the answer, as <see cref="ApprovalStore.Decide"/> accepted it (one of the choices, or the
    /// typed text), or null without one. The result is only ever an answer: it is never compared with allow or deny.
    /// The answer is never logged.
    /// </summary>
    internal static async Task<string?> AskQuestionAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals,
        SessionMonitor sessions, CancellationToken aborted, string source, string? sessionPrefix, ApprovalOption[] choices, bool typed)
    {
        if (Card(input, cfg, sessions, source, sessionPrefix, allowQuestions: true, null, choices, typed) is not { } a) return null;
        var answer = await approvals.AskAsync(a, aborted);
        return answer is { Length: > 0 } ? answer : null;
    }

    /// <summary>
    /// The AskUserQuestion input the phone can answer, in the shape the hooks reference gives the tool: only
    /// "questions", with exactly one question that has a text, an optional header, multiSelect false or absent, and
    /// options that each have a label and an optional description. The choices are its labels, which Claude Code expects
    /// back in "answers". Null for anything else (an unknown field, two labels the same, a label or a description too
    /// long to show; a label cannot be cut, as it is the answer), which stays a text card answered on the computer.
    /// </summary>
    internal static (string Question, ApprovalOption[] Options)? AnswerableQuestion(JsonElement ti)
    {
        const int MaxOptions = 10, MaxLabel = 200, MaxDescription = 1000;
        if (ti.ValueKind != JsonValueKind.Object || !Only(ti, "questions") || !ti.TryGetProperty("questions", out var qs)
            || qs.ValueKind != JsonValueKind.Array || qs.GetArrayLength() != 1) return null;
        var q = qs[0];
        if (q.ValueKind != JsonValueKind.Object || !Only(q, "question", "header", "options", "multiSelect")
            || Str(q, "question") is not { Length: > 0 } text) return null;
        if (q.TryGetProperty("header", out var h) && h.ValueKind != JsonValueKind.String) return null;
        if (q.TryGetProperty("multiSelect", out var m) && m.ValueKind != JsonValueKind.False) return null;
        if (!q.TryGetProperty("options", out var os) || os.ValueKind != JsonValueKind.Array || os.GetArrayLength() is 0 or > MaxOptions) return null;
        var options = new List<ApprovalOption>();
        foreach (var o in os.EnumerateArray())
        {
            if (o.ValueKind != JsonValueKind.Object || !Only(o, "label", "description")
                || Str(o, "label") is not { Length: > 0 and <= MaxLabel } label || options.Any(x => x.Value == label)) return null;
            if (o.TryGetProperty("description", out var d) && (d.ValueKind != JsonValueKind.String || d.GetString()!.Length > MaxDescription)) return null;
            options.Add(new ApprovalOption(label, label, Str(o, "description") is { Length: > 0 } s ? s : null));
        }
        // the phone answers only a question whose whole card text it shows (QuestionDetail cuts a longer one)
        if (QuestionDetail(ti).Length > MaxQuestionDetail) return null;
        return (text, options.ToArray());
    }

    // only the given names, each at most once (a name twice is not a clear shape, and JsonNode.Parse refuses it)
    private static bool Only(JsonElement o, params string[] names)
    {
        var seen = new HashSet<string>();
        return o.EnumerateObject().All(p => names.Contains(p.Name) && seen.Add(p.Name));
    }

    /// <summary>
    /// The tool input as Claude Code sent it, plus "answers": { question text: answer }. Returned as
    /// decision.updatedInput with behavior "allow", it answers AskUserQuestion; updatedInput replaces the whole input,
    /// so the questions go back unchanged.
    /// </summary>
    internal static JsonObject AnsweredInput(JsonElement ti, string question, string answer)
    {
        var input = JsonNode.Parse(ti.GetRawText()) as JsonObject ?? new JsonObject();
        input["answers"] = new JsonObject { [question] = answer };
        return input;
    }

    /// <summary>
    /// The phone card for one request (null when the input is not an object). With <paramref name="choices"/> a
    /// question card offers them, and a field for a typed answer when <paramref name="typed"/>; its detail is the same
    /// text either way, so the PostToolUse withdrawal (<see cref="Continued"/>) still finds it.
    /// </summary>
    private static Approval? Card(JsonElement input, ConfigStore cfg, SessionMonitor sessions, string source, string? sessionPrefix,
        bool allowQuestions, int? timeoutSec, ApprovalOption[]? choices = null, bool typed = false)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        var c = cfg.Get().Claude;

        var tool = Str(input, "tool_name") ?? "a tool";
        var ti = input.TryGetProperty("tool_input", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
        var cwd = (Str(input, "cwd") ?? "").Trim();
        var sessionId = Str(input, "session_id") ?? "";
        var session = sessionPrefix is null ? null : sessions.Snapshot().FirstOrDefault(s => s.Id == sessionPrefix + sessionId);
        var project = session?.Name ?? ProjectName(cwd);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // AskUserQuestion is a question, not a permission: Allow would only open the same question in the terminal.
        var question = allowQuestions && tool == "AskUserQuestion";
        var shownCwd = cwd.Length <= 1000 ? cwd : "…" + cwd[^999..];
        return new Approval(ApprovalStore.NewId(), source, sessionId, project, shownCwd, ToolTitle(tool), question ? QuestionDetail(ti) : Detail(tool, ti),
            ti.ValueKind == JsonValueKind.Object ? Str(ti, "description") : null, now, now + Math.Clamp(timeoutSec ?? c.TimeoutSec, 10, 3600) * 1000L,
            question ? "question" : "permission", HighRisk: !question && IsHighRisk(tool),
            Options: question ? choices : null, Custom: question && choices is not null && typed);
    }

    /// <summary>
    /// What the panel shows as the project: the workspace name WorkBuddy remembers for a directory (its sessions are
    /// invisible to <see cref="SessionMonitor"/>), otherwise the folder name as before.
    /// </summary>
    internal static string ProjectName(string cwd, string? homeDir = null) =>
        WorkBuddyNames.For(cwd, homeDir) ?? Path.GetFileName(cwd.TrimEnd('\\', '/'));

    private static string ToolTitle(string tool) => tool switch
    {
        "Bash" => "Run a command",
        "Edit" or "MultiEdit" => "Edit a file",
        "Write" => "Write a file",
        "NotebookEdit" => "Edit a notebook",
        "WebFetch" => "Fetch a web page",
        "WebSearch" => "Search the web",
        "Read" => "Read a file",
        "AskUserQuestion" => "Claude has a question",
        _ when tool.StartsWith("mcp__") => "Use " + tool[5..].Replace("__", " › "),
        _ => "Use " + tool,
    };

    private static string Detail(string tool, JsonElement ti)
    {
        if (ti.ValueKind != JsonValueKind.Object) return "";
        string? s = tool switch
        {
            "Bash" => Str(ti, "command"),
            "Edit" or "MultiEdit" or "Read" or "NotebookEdit" => Str(ti, "file_path") ?? Str(ti, "notebook_path"),
            "Write" => Str(ti, "file_path") is { } f ? f + "\n\n" + Head(Str(ti, "content") ?? "", 12) : null,
            "WebFetch" => Str(ti, "url"),
            "WebSearch" => Str(ti, "query"),
            _ => null,
        };
        if (tool is "Edit" && s is not null && Str(ti, "new_string") is { } ns) s += "\n\n" + Head(ns, 12);
        s ??= JsonSerializer.Serialize(ti, new JsonSerializerOptions { WriteIndented = true });
        return s.Length > 3000 ? s[..3000] + "…" : s;
    }

    /// <summary>The longest question card text; a longer one is cut, and then the phone offers no answers.</summary>
    internal const int MaxQuestionDetail = 3000;

    /// <summary>The questions and their choices as plain text: "Header: Question" and one line per choice.</summary>
    internal static string QuestionDetail(JsonElement ti)
    {
        var sb = new System.Text.StringBuilder();
        if (ti.ValueKind == JsonValueKind.Object && ti.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Array)
            foreach (var q in qs.EnumerateArray())
            {
                if (q.ValueKind != JsonValueKind.Object) continue;
                if (sb.Length > 0) sb.Append("\n\n");
                var header = Str(q, "header");
                sb.Append(header is { Length: > 0 } ? header + ": " : "").Append(Str(q, "question") ?? "");
                if (q.TryGetProperty("multiSelect", out var m) && m.ValueKind == JsonValueKind.True) sb.Append("  (more than one can be picked)");
                if (q.TryGetProperty("options", out var os) && os.ValueKind == JsonValueKind.Array)
                    foreach (var o in os.EnumerateArray())
                    {
                        if (o.ValueKind != JsonValueKind.Object || Str(o, "label") is not { Length: > 0 } label) continue;
                        var d = Str(o, "description");
                        sb.Append("\n  • ").Append(label).Append(d is { Length: > 0 } ? " — " + d : "");
                    }
            }
        var s = sb.ToString();
        if (s.Length == 0) s = "Claude is asking something; answer it in the terminal on your PC.";
        return s.Length > MaxQuestionDetail ? s[..MaxQuestionDetail] + "…" : s;
    }

    private static string Head(string text, int lines)
    {
        var l = text.Split('\n');
        return string.Join('\n', l.Take(lines)) + (l.Length > lines ? $"\n… ({l.Length - lines} more lines)" : "");
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---------------------------------------------------------------- install / remove the hook in ~/.claude/settings.json

    // --noproxy: a proxy in the user's curl settings (or *_proxy variables) must never receive the request, which
    // carries the command and paths the agent asks about
    private static string HookCommand(int port, string endpoint) =>
        $"{(OperatingSystem.IsWindows() ? "curl.exe" : "curl")} -s --noproxy 127.0.0.1 --max-time 3600 -X POST http://127.0.0.1:{port}{endpoint} -H \"Content-Type: application/json\" --data-binary \"@-\"";

    // One event that withdraws a card: short (the agent answers at once) and never blocking Claude Code
    private static void ConfigureContinued(JsonObject hooks, string ev, bool install, int port) =>
        ConfigureEvent(hooks, ev, ContinuedEndpoint, install, new JsonObject
        {
            ["type"] = "command",
            // "|| exit 0": with PhoneBox closed curl fails (exit 7) after every tool call, and Claude Code would show
            // that as a hook error; a missed withdrawal only leaves the card until the request ends. The same text
            // works in sh, bash and cmd.
            ["command"] = HookCommand(port, ContinuedEndpoint).Replace("--max-time 3600", "--max-time 3") + " || exit 0",
            ["timeout"] = 10,
        });

    // The reply hook waits as long as a permission card does. It is installed whatever the switch says: with Reply from
    // the phone off the agent answers at once, so turning the switch on needs no new Install
    private static void ConfigureStop(JsonObject hooks, bool install, int port, int timeoutSec) =>
        ConfigureEvent(hooks, "Stop", StopEndpoint, install, new JsonObject
        {
            ["type"] = "command",
            ["command"] = HookCommand(port, StopEndpoint) + " || exit 0",
            ["timeout"] = Math.Clamp(timeoutSec, 10, 3600) + 15,
        });

    private static void ConfigureEvent(JsonObject hooks, string ev, string endpoint, bool install, JsonObject hook)
    {
        // a user's entry of another shape is theirs: keep it and leave that event out (Install and Remove still work)
        if (hooks[ev] is { } node && node is not JsonArray) return;
        var groups = hooks[ev] as JsonArray ?? new JsonArray();
        foreach (var g in groups.ToList())
        {
            if (g is not JsonObject go || go["hooks"] is not JsonArray hs) continue;
            foreach (var h in hs.Where(h => IsOurs(h, endpoint)).ToList()) hs.Remove(h);
            if (hs.Count == 0) groups.Remove(g);
        }
        if (install)
        {
            // Stop and UserPromptSubmit take no matcher
            groups.Add(ev == "PostToolUse"
                ? new JsonObject { ["matcher"] = "*", ["hooks"] = new JsonArray(hook) }
                : new JsonObject { ["hooks"] = new JsonArray(hook) });
        }
        if (groups.Count > 0) { if (!ReferenceEquals(hooks[ev], groups)) hooks[ev] = groups; }
        else hooks.Remove(ev);
    }

    internal static bool IsOurs(JsonNode? hook, string endpoint)
    {
        if (hook is not JsonObject obj || obj["command"] is not JsonValue v || !v.TryGetValue<string>(out var cmd))
            return false;
        const string hostPrefix = "127.0.0.1:";
        for (var pos = 0; (pos = cmd.IndexOf(hostPrefix, pos, StringComparison.Ordinal)) >= 0; pos += hostPrefix.Length)
        {
            var i = pos + hostPrefix.Length;
            var digitsStart = i;
            while (i < cmd.Length && char.IsAsciiDigit(cmd[i])) i++;
            // the endpoint must end there: /api/hooks/codex/permission-audit is someone else's hook
            if (i > digitsStart && cmd.AsSpan(i).StartsWith(endpoint.AsSpan(), StringComparison.Ordinal)
                && (i + endpoint.Length == cmd.Length || !IsPathChar(cmd[i + endpoint.Length])))
                return true;
        }
        return false;
    }

    private static bool IsPathChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '~' or '%';

    /// <summary>~/.claude/settings.json and the settings.json of each extra config folder that exists.</summary>
    internal static List<string> SettingsPaths(IEnumerable<ClaudeCredentialDir>? extra, string? defaultPath = null) =>
        Targets(extra, defaultPath).Where(t => t.Exists).Select(t => t.Path).ToList();

    /// <summary>A settings.json Install and Remove reach; Label is null for ~/.claude. Shown in the settings before writing.</summary>
    public sealed record HookTarget(string? Label, string Path, bool Exists, bool Installed);

    /// <summary>~/.claude first, then each extra folder once however it is spelled. A folder that doesn't exist is listed
    /// but never written: the hook doesn't create it.</summary>
    internal static List<HookTarget> Targets(IEnumerable<ClaudeCredentialDir>? extra, string? defaultPath = null)
    {
        var main = defaultPath ?? SettingsPath;
        var list = new List<HookTarget> { new(null, main, true, Installed(main)) };
        var seen = new HashSet<string> { ClaudeCredentialDir.KeyOf(Path.GetDirectoryName(main)!) };
        foreach (var d in extra ?? [])
        {
            if (d.TryKey() is not { } key || !seen.Add(key)) continue;
            var dir = Path.GetFullPath(d.FullPath());
            var path = Path.Combine(dir, "settings.json");
            var exists = Directory.Exists(dir);
            list.Add(new(d.Label, path, exists, exists && Installed(path)));
        }
        return list;
    }

    internal static bool Installed(string path)
        => Installed(path, Endpoint);

    internal static bool Installed(string path, string endpoint)
    {
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return root is JsonObject obj
                && obj["hooks"] is JsonObject hooks
                && Has(hooks, "PermissionRequest", endpoint)
                // Claude Code's hook from before the withdrawal hooks counts as not installed, so the settings offer
                // Install again, which adds them; an event the user's file has in another shape is skipped by Install
                && (endpoint != Endpoint || ContinuedEvents.All(ev => hooks[ev] is JsonObject or JsonValue || Has(hooks, ev, ContinuedEndpoint)))
                // likewise a hook from before the reply hook: Install again adds it
                && (endpoint != Endpoint || hooks["Stop"] is JsonObject or JsonValue || Has(hooks, "Stop", StopEndpoint));
        }
        catch { return false; }
    }

    private static bool Has(JsonObject hooks, string ev, string endpoint) =>
        hooks[ev] is JsonArray groups
        && groups.Any(g => g is JsonObject go && go["hooks"] is JsonArray hs && hs.Any(h => IsOurs(h, endpoint)));

    /// <summary>Adds (or, with install = false, removes) the PhoneBox hook, keeping everything else and a backup.</summary>
    public static string? Configure(bool install, int port, int timeoutSec, IEnumerable<ClaudeCredentialDir>? extra = null) =>
        // every file is tried, so one broken settings.json doesn't leave the others without the hook
        SettingsPaths(extra).Select(p => Configure(install, port, timeoutSec, p)).ToList().FirstOrDefault(e => e is not null);

    internal static string? Configure(bool install, int port, int timeoutSec, string path)
        => Configure(install, port, timeoutSec, path, Endpoint);

    internal static string? Configure(bool install, int port, int timeoutSec, string path, string endpoint)
    {
        try
        {
            JsonObject root;
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(text)) root = new JsonObject();
                else
                {
                    root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                           ?? throw new InvalidDataException("settings.json is not a JSON object");
                    // owner-only like the replacement below: the file can hold API keys (its "env" section)
                    AppPaths.WriteAllTextPrivate(path + ".phonebox.bak", text);
                }
            }
            else root = new JsonObject();

            // a value of another shape is the user's to fix: replacing or dropping it would lose what they wrote
            if (root["hooks"] is { } hooksNode && hooksNode is not JsonObject)
                throw new InvalidDataException("\"hooks\" in settings.json is not a JSON object");
            var hooks = root["hooks"] as JsonObject ?? new JsonObject();
            if (hooks["PermissionRequest"] is { } groupsNode && groupsNode is not JsonArray)
                throw new InvalidDataException("\"hooks.PermissionRequest\" in settings.json is not a list");
            var groups = hooks["PermissionRequest"] as JsonArray ?? new JsonArray();
            // drop our old entries (and groups that become empty)
            foreach (var g in groups.ToList())
            {
                if (g is not JsonObject go || go["hooks"] is not JsonArray hs) continue;
                foreach (var h in hs.Where(h => IsOurs(h, endpoint)).ToList()) hs.Remove(h);
                if (hs.Count == 0) groups.Remove(g);
            }
            if (install)
                groups.Add(new JsonObject
                {
                    ["matcher"] = "*",
                    ["hooks"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = HookCommand(port, endpoint),
                        ["timeout"] = Math.Clamp(timeoutSec, 10, 3600) + 15,
                    }),
                });
            if (groups.Count > 0)
            {
                if (!ReferenceEquals(hooks["PermissionRequest"], groups)) hooks["PermissionRequest"] = groups;
            }
            else hooks.Remove("PermissionRequest");
            // only Claude Code's own hook gets the events that withdraw a card answered on the computer
            if (endpoint == Endpoint)
            {
                foreach (var ev in ContinuedEvents) ConfigureContinued(hooks, ev, install, port);
                ConfigureStop(hooks, install, port, timeoutSec);
            }
            if (hooks.Count > 0)
            {
                if (!ReferenceEquals(root["hooks"], hooks)) root["hooks"] = hooks;
            }
            else root.Remove("hooks");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            // created owner-only: moving a 0644 file over the original would widen a private settings file
            AppPaths.WriteAllTextPrivate(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            File.Move(tmp, path, overwrite: true);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }
}

/// <summary>How long the PC's user has not touched the keyboard or mouse.</summary>
public static class Idle
{
    public static double Seconds()
    {
#if WINDOWS
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref info) ? (Environment.TickCount - (int)info.dwTime) / 1000.0 : 0;
#else
        if (OperatingSystem.IsMacOS())
        {
            // HIDIdleTime is in nanoseconds
            var io = Sh.Run("ioreg", "-c", "IOHIDSystem", "-d", "4") ?? "";
            var m = System.Text.RegularExpressions.Regex.Match(io, @"""HIDIdleTime"" = (\d+)");
            return m.Success ? long.Parse(m.Groups[1].Value) / 1e9 : 0;
        }
        // X11 only (xprintidle); on Wayland this reports 0, i.e. "at the PC"
        return double.TryParse(Sh.Run("xprintidle")?.Trim(), out var ms) ? ms / 1000 : 0;
#endif
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
}
