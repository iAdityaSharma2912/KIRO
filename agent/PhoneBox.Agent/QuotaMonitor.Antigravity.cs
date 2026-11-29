using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

public sealed partial class QuotaMonitor
{
    private static readonly string[] AntigravityProcessNames =
    [
        "agy", "language_server", "language-server", "Antigravity", "Antigravity IDE",
        "language_server_macos", "language_server_macos_arm", "language_server_linux",
        "language_server_windows_x64", "language_server_linux_x64", "language_server_linux_arm"
    ];

    /// <summary>
    /// One loopback RPC candidate. Older servers answer plain HTTP on the port from their command line; newer ones serve
    /// HTTPS with a self-signed certificate, on a port that may be chosen at run time.
    /// </summary>
    /// <param name="Host">The loopback address in URL form: 127.0.0.1, or [::1] for a server that listens on IPv6 only.</param>
    internal readonly record struct AntigravityEndpoint(int Port, string CsrfToken, string Scheme = "http", string Host = "127.0.0.1")
    {
        /// <summary>Never includes the CSRF token, so a candidate can't leak it into a log line.</summary>
        public override string ToString() => $"{Scheme}://{Host}:{Port}";
    }

    private HttpClient? _loopbackTlsClient;

    /// <summary>Only for the Antigravity server's HTTPS port; the shared client keeps full certificate validation.</summary>
    private HttpClient LoopbackTlsHttp => _loopbackTlsClient ??= NewHttpClient(NewLoopbackTlsHandler());

    /// <summary>
    /// A handler that accepts a certificate which fails validation only for requests to this computer, where the
    /// Antigravity server's certificate is self-signed. Redirects are off, so a response can't move the request elsewhere.
    /// </summary>
    internal static HttpClientHandler NewLoopbackTlsHandler() => new()
    {
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (request, _, _, errors) => AcceptLoopbackCertificate(request.RequestUri, errors),
    };

    /// <summary>A valid certificate always passes; an invalid one only for HTTPS to a loopback address or localhost.</summary>
    internal static bool AcceptLoopbackCertificate(Uri? uri, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (uri is not { IsAbsoluteUri: true } || uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.Host.Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    internal enum AntigravityCliOutcome { Ok, AuthRequired, Unavailable }

    internal readonly record struct AntigravityCliRead(AntigravityCliOutcome Outcome, QuotaProvider? Provider);

    internal readonly record struct AntigravityUsageRun(bool AuthRequired, ToolProcess.Result? Result);

    private bool _antigravityNeedsSignIn;

    private void ResetAntigravityState()
    {
        _antigravity = null;
        _nextAntigravity = 0;
        _antigravityCliFailedAt = 0;
        _antigravityNeedsSignIn = false;
    }

    /// <summary>
    /// Lets a manual /api/refresh retry local endpoints right away and clear a 30-minute CLI backoff once at least
    /// <see cref="AntigravityCliRefreshCooldownMs"/> have passed since the last failed CLI run, so repeated refreshes
    /// cannot relaunch agy back to back (#861).
    /// </summary>
    internal void OnAntigravityManualRefresh(long now)
    {
        _nextAntigravity = 0;
        if (_antigravityCliFailedAt > 0 && now - _antigravityCliFailedAt >= AntigravityCliRefreshCooldownMs)
            _antigravityCliFailedAt = 0;
    }

    /// <summary>
    /// Refreshes Antigravity quota and plan data by discovering the local language server process and querying its RPC endpoints.
    /// </summary>
    /// <param name="ct">Cancellation token for async operations.</param>
    /// <returns><c>true</c> if quotas were successfully refreshed; otherwise, <c>false</c>.</returns>
    private Task<bool> RefreshAntigravity(CancellationToken ct) => RefreshAntigravityOnceAsync(
        () => FindAntigravityEndpoints(),
        (eps, token) => ReadAntigravityAsync(Http, eps, token, LoopbackTlsHttp),
        FindAntigravityCli,
        (cli, token) => ReadAntigravityCliOutcomeAsync(cli, token, signedIn: AntigravitySignedInHere()),
        static () => Environment.TickCount64,
        ct);

    internal async Task<bool> RefreshAntigravityOnceAsync(
        Func<IEnumerable<AntigravityEndpoint>> findEndpoints,
        Func<IEnumerable<AntigravityEndpoint>, CancellationToken, Task<QuotaProvider?>> readEndpoints,
        Func<string?> findCli,
        Func<string, CancellationToken, Task<AntigravityCliRead>> readCli,
        Func<long> clock,
        CancellationToken ct)
    {
        if (!IsAntigravityEnabled())
        {
            ResetAntigravityState();
            return false;
        }

        var endpoints = findEndpoints().Distinct().Take(8).ToArray();
        var provider = endpoints.Length > 0 ? await readEndpoints(endpoints, ct) : null;
        if (!IsAntigravityEnabled())
        {
            ResetAntigravityState();
            return false;
        }
        if (provider is not null)
        {
            _antigravity = provider;
            _antigravityCliFailedAt = 0;
            _antigravityNeedsSignIn = false;
            return true;
        }

        var cli = findCli();
        if (cli is null)
        {
            _antigravityCliFailedAt = 0;
            _antigravityNeedsSignIn = false;
        }
        else if (AntigravityCliDue(_antigravityCliFailedAt, clock()))
        {
            AntigravityCliRead cliRead;
            try
            {
                cliRead = await readCli(cli, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or TimeoutException or JsonException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                log.LogDebug("Antigravity CLI quota refresh failed ({Kind})", ex.GetType().Name);
                cliRead = new AntigravityCliRead(AntigravityCliOutcome.Unavailable, null);
            }

            if (!IsAntigravityEnabled())
            {
                ResetAntigravityState();
                return false;
            }

            if (cliRead.Outcome == AntigravityCliOutcome.Ok && cliRead.Provider is not null)
            {
                _antigravity = cliRead.Provider;
                _antigravityCliFailedAt = 0;
                _antigravityNeedsSignIn = false;
                return true;
            }

            // a CLI that is not signed in can open Antigravity's sign-in on each run (#861): after a failed read it is
            // asked again only after AntigravityCliRetryMs, while the app's own server is still read on every refresh
            _antigravityCliFailedAt = clock();
            _antigravityNeedsSignIn = cliRead.Outcome == AntigravityCliOutcome.AuthRequired;
            log.LogInformation(_antigravityNeedsSignIn
                ? "Antigravity CLI needs sign-in: asked again in 30 minutes"
                : "Antigravity CLI gave no quota (not signed in?): asked again in 30 minutes");
        }

        if (endpoints.Length == 0 && cli is null)
        {
            _antigravity = _antigravity is { Limits.Count: > 0 } prev
                ? prev with { Error = "Antigravity process not running" }
                : null;
            return false;
        }

        var error = _antigravityNeedsSignIn
            ? "Not signed in to Antigravity CLI"
            : "Could not read local Antigravity quotas";
        _antigravity = _antigravity is { Limits.Count: > 0 } cached
            ? cached with { Error = error } : Fail("antigravity", "Antigravity", error);
        return false;
    }

    /// <summary>When the last CLI read failed (Environment.TickCount64), or 0.</summary>
    private long _antigravityCliFailedAt;

    /// <summary>How long a failed CLI read waits before the CLI is run again.</summary>
    internal const long AntigravityCliRetryMs = 30 * 60_000;

    /// <summary>Minimum gap before a manual /api/refresh may retry a failed CLI read.</summary>
    internal const long AntigravityCliRefreshCooldownMs = 60_000;

    /// <summary>Whether the CLI may run now: never failed, or failed at least <see cref="AntigravityCliRetryMs"/> ago.</summary>
    internal static bool AntigravityCliDue(long failedAt, long now) => failedAt == 0 || now - failedAt >= AntigravityCliRetryMs;

    /// <summary>Finds the CLI on PATH or in a standard per-user installation.</summary>
    private static string? FindAntigravityCli() => ToolProcess.Find("agy") ?? AntigravityCliCandidates(
        OperatingSystem.IsWindows(),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)).FirstOrDefault(File.Exists);

    /// <summary>
    /// Where the installers put agy when its folder is not on PATH: the current installer and the CLI's in-place
    /// self-update use ~/.gemini/bin (#462), older Windows installers %LOCALAPPDATA%\agy\bin.
    /// </summary>
    internal static IEnumerable<string> AntigravityCliCandidates(bool windows, string home, string localAppData)
    {
        if (home.Length > 0) yield return Path.Combine(home, ".gemini", "bin", windows ? "agy.exe" : "agy");
        if (windows && localAppData.Length > 0) yield return Path.Combine(localAppData, "agy", "bin", "agy.exe");
    }

    /// <summary>True when agy printed an interactive sign-in prompt instead of structured JSON output.</summary>
    internal static bool IsAntigravityAuthPrompt(string? text, bool allowJson = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!allowJson && text.TrimStart().StartsWith('{')) return false;
        return text.Contains("Authentication required", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Please visit the URL to log in", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Waiting for authentication", StringComparison.OrdinalIgnoreCase)
            || text.Contains("paste the authorization code", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads the CLI's structured usage command; older versions must never interpret it as a model prompt.</summary>
    internal static async Task<QuotaProvider?> ReadAntigravityCliAsync(string path, CancellationToken ct,
        Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<ToolProcess.Result>>? run = null) =>
        (await ReadAntigravityCliOutcomeAsync(path, ct, run)).Provider;

    /// <summary>The Windows Credential Manager entry agy keeps its sign-in in (generic credential).</summary>
    internal const string AntigravityCredentialTarget = "gemini:antigravity";

    /// <summary>
    /// Whether agy is known to have a sign-in in the system keyring: on Windows, whether Credential Manager holds
    /// <see cref="AntigravityCredentialTarget"/> (only its presence is checked; the secret is freed unread). Null when
    /// that can't be told (elsewhere, or no such entry: agy may keep a sign-in in its own files instead), and the CLI
    /// is then run the cautious way.
    /// </summary>
    private static bool? AntigravitySignedInHere()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (!CredReadW(AntigravityCredentialTarget, 1 /* CRED_TYPE_GENERIC */, 0, out var credential)) return null;
            CredFree(credential);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);

    /// <summary>
    /// Reads the CLI's structured usage command and distinguishes an unsigned CLI from transient failures.
    /// <paramref name="signedIn"/>: whether agy is known to be signed in here (<see cref="AntigravitySignedInHere"/>).
    /// <list type="bullet">
    /// <item>false: agy is not run at all, since an unsigned agy opens a browser sign-in on Windows and macOS, whatever
    /// <c>BROWSER</c> says (#861).</item>
    /// <item>true: agy runs as it is, with its stored sign-in. Marking the run as a remote SSH session would make it skip
    /// the system keyring, where that sign-in lives, and ask to sign in again.</item>
    /// <item>null (unknown): the run is marked as a remote SSH session alongside <c>BROWSER=false</c>, so an unsigned
    /// agy prints its sign-in prompt instead of opening a browser.</item>
    /// </list>
    /// </summary>
    internal static async Task<AntigravityCliRead> ReadAntigravityCliOutcomeAsync(string path, CancellationToken ct,
        Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<ToolProcess.Result>>? run = null, bool? signedIn = null)
    {
        if (signedIn == false) return new AntigravityCliRead(AntigravityCliOutcome.AuthRequired, null);
        ProcessStartInfo Start(params string[] args)
        {
            var start = new ProcessStartInfo(path);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
            start.Environment["BROWSER"] = "false";
            if (signedIn is null)
            {
                start.Environment["SSH_CONNECTION"] = "127.0.0.1 1 127.0.0.1 22";
                start.Environment["SSH_CLIENT"] = "127.0.0.1 1 22";
            }
            else
            {
                // an agent started from an SSH session would pass its own markers on
                start.Environment.Remove("SSH_CONNECTION");
                start.Environment.Remove("SSH_CLIENT");
                start.Environment.Remove("SSH_TTY");
            }
            return start;
        }
        var version = run is null
            ? await ToolProcess.RunAsync(Start("--version"), TimeSpan.FromSeconds(3), ct, stdin: "")
            : await run(Start("--version"), TimeSpan.FromSeconds(3), ct);
        if (IsAntigravityAuthPrompt(version.Output) || IsAntigravityAuthPrompt(version.Error, allowJson: true))
            return new AntigravityCliRead(AntigravityCliOutcome.AuthRequired, null);
        if (version.ExitCode != 0 || !Version.TryParse(version.Output.Trim().TrimStart('v'), out var parsed)
            || parsed < new Version(1, 1, 11))
            return new AntigravityCliRead(AntigravityCliOutcome.Unavailable, null);

        var usageStart = Start("-p", "/usage", "--output-format", "json", "--print-timeout", "15s");
        ToolProcess.Result result;
        if (run is null)
        {
            var usageRun = await RunAntigravityUsageProcessAsync(usageStart, TimeSpan.FromSeconds(20), ct);
            if (usageRun.AuthRequired || usageRun.Result is null)
                return new AntigravityCliRead(AntigravityCliOutcome.AuthRequired, null);
            result = usageRun.Result;
        }
        else
        {
            result = await run(usageStart, TimeSpan.FromSeconds(20), ct);
            if (IsAntigravityAuthPrompt(result.Output) || IsAntigravityAuthPrompt(result.Error, allowJson: true))
                return new AntigravityCliRead(AntigravityCliOutcome.AuthRequired, null);
        }

        if (result.ExitCode != 0)
            return new AntigravityCliRead(
                IsAntigravityAuthPrompt(result.Output, allowJson: true) || IsAntigravityAuthPrompt(result.Error, allowJson: true)
                    ? AntigravityCliOutcome.AuthRequired
                    : AntigravityCliOutcome.Unavailable,
                null);
        if (result.Output.Length > 1 << 20)
            return new AntigravityCliRead(AntigravityCliOutcome.Unavailable, null);
        using var doc = JsonDocument.Parse(result.Output);
        if (Str(doc.RootElement, "status") != "SUCCESS" || Str(AntigravityProp(doc.RootElement, "command"), "name") != "usage")
            return new AntigravityCliRead(
                Str(doc.RootElement, "status") != "SUCCESS" && IsAntigravityAuthPrompt(result.Output, allowJson: true)
                    ? AntigravityCliOutcome.AuthRequired
                    : AntigravityCliOutcome.Unavailable,
                null);
        var limits = ParseAntigravityLimits(doc.RootElement);
        return limits.Count == 0
            ? new AntigravityCliRead(AntigravityCliOutcome.Unavailable, null)
            : new AntigravityCliRead(AntigravityCliOutcome.Ok, new QuotaProvider("antigravity", "Antigravity", "Antigravity", limits,
                null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null));
    }

    /// <summary>
    /// Runs the Antigravity usage command and terminates it immediately if it prints an interactive sign-in prompt,
    /// instead of stalling the quota loop for the full 20 s timeout while agy waits for a pasted OAuth code.
    /// </summary>
    internal static async Task<AntigravityUsageRun> RunAntigravityUsageProcessAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.WorkingDirectory = AppPaths.NeutralCwd;
        using var process = Process.Start(start) ?? throw new IOException("Could not start " + start.FileName);
        try { process.StandardInput.Close(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var runToken = runCts.Token;
        var authDetected = 0;

        var outTask = ReadStreamAsync(process.StandardOutput, maxChars: (1 << 20) + 1, allowJson: false, runToken);
        var errTask = ReadStreamAsync(process.StandardError, maxChars: 64 * 1024, allowJson: true, runToken);
        try
        {
            await process.WaitForExitAsync(runToken);
            await Task.WhenAll(outTask, errTask).WaitAsync(runToken);
            var outText = await outTask;
            var errText = await errTask;
            if (Volatile.Read(ref authDetected) != 0
                || IsAntigravityAuthPrompt(outText)
                || IsAntigravityAuthPrompt(errText, allowJson: true))
                return new AntigravityUsageRun(AuthRequired: true, Result: null);
            return new AntigravityUsageRun(AuthRequired: false, new ToolProcess.Result(process.ExitCode, outText, errText));
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException) { }
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or ObjectDisposedException) { }
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref authDetected) != 0
                || (outTask.IsCompletedSuccessfully && IsAntigravityAuthPrompt(outTask.Result))
                || (errTask.IsCompletedSuccessfully && IsAntigravityAuthPrompt(errTask.Result, allowJson: true)))
                return new AntigravityUsageRun(AuthRequired: true, Result: null);
            throw new TimeoutException(Path.GetFileName(start.FileName) + " timed out");
        }

        async Task<string> ReadStreamAsync(StreamReader reader, int maxChars, bool allowJson, CancellationToken token)
        {
            var sb = new StringBuilder();
            var buf = new char[4096];
            var tail = "";
            bool? isJsonStdout = null;
            while (true)
            {
                int read;
                try { read = await reader.ReadAsync(buf.AsMemory(), token); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { break; }
                if (read <= 0) break;
                var chunk = new string(buf, 0, read);
                if (sb.Length < maxChars)
                    sb.Append(buf, 0, Math.Min(read, maxChars - sb.Length));
                if (!allowJson && isJsonStdout is null)
                {
                    var trimmed = chunk.TrimStart();
                    if (trimmed.Length > 0) isJsonStdout = trimmed[0] == '{';
                }
                if (Volatile.Read(ref authDetected) == 0 && (allowJson || isJsonStdout != true))
                {
                    var window = tail + chunk;
                    if (IsAntigravityAuthPrompt(window, allowJson: true))
                    {
                        Interlocked.Exchange(ref authDetected, 1);
                        try { runCts.Cancel(); } catch (ObjectDisposedException) { }
                        break;
                    }
                    tail = window.Length > 128 ? window[^128..] : window;
                }
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Tries bounded loopback candidates in order; an unavailable server must not hide a healthy one.
    /// HTTPS candidates go through <paramref name="https"/> (the loopback-only certificate check), the rest through
    /// <paramref name="http"/>; without <paramref name="https"/> both use <paramref name="http"/>.
    /// </summary>
    /// <param name="perEndpoint">For tests: how long one candidate may take (3 s), on a busy test runner.</param>
    internal static async Task<QuotaProvider?> ReadAntigravityAsync(HttpClient http,
        IEnumerable<AntigravityEndpoint> endpoints, CancellationToken ct, HttpClient? https = null, TimeSpan? perEndpoint = null)
    {
        var each = perEndpoint ?? TimeSpan.FromSeconds(3);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(each > TimeSpan.FromSeconds(3) ? each * 2 : TimeSpan.FromSeconds(10));
        foreach (var ep in endpoints.Distinct().Take(8))
        {
            ct.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested) break;
            if (ep.Scheme is not ("http" or "https")) continue;
            var client = ep.Scheme == "https" ? https ?? http : http;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            deadline.CancelAfter(each);
            using var summary = await Post("RetrieveUserQuotaSummary");
            var limits = summary is not null ? ParseAntigravityLimits(summary.RootElement) : [];
            using var status = await Post("GetUserStatus");
            var plan = status is not null ? ParseAntigravityPlan(status.RootElement) : null;
            if (status is not null && limits.Count == 0)
                limits = ParseAntigravityLegacyLimits(status.RootElement);
            if (limits.Count > 0)
                return new QuotaProvider("antigravity", "Antigravity", plan ?? "Antigravity", limits,
                    null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null);

            async Task<JsonDocument?> Post(string method)
            {
                ct.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested) return null;
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post,
                        $"{ep}/exa.language_server_pb.LanguageServerService/{method}");
                    req.Headers.Add("X-Codeium-Csrf-Token", ep.CsrfToken);
                    req.Headers.Add("Connect-Protocol-Version", "1");
                    req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                    using var response = await client.SendAsync(req, deadline.Token);
                    if (!response.IsSuccessStatusCode) return null;
                    return JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException) { return null; }
            }
        }
        return null;
    }

    /// <summary>
    /// Extracts the subscription plan name from a GetUserStatus response JSON.
    /// </summary>
    /// <param name="root">Root JSON element of the user status response.</param>
    /// <returns>The plan name, or <c>null</c> if not present.</returns>
    internal static string? ParseAntigravityPlan(JsonElement root)
    {
        var u = AntigravityProp(root, "userStatus") is { ValueKind: JsonValueKind.Object } us ? us : root;
        var planInfo = AntigravityProp(AntigravityProp(u, "planStatus"), "planInfo");
        var name = Str(planInfo, "planName");
        if (string.IsNullOrWhiteSpace(name))
            name = Str(AntigravityProp(u, "userTier"), "name");
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>
    /// Parses quota groups and bucket limits from a RetrieveUserQuotaSummary response JSON, converting remaining fractions to used percentages.
    /// </summary>
    /// <param name="root">Root JSON element of the quota summary response.</param>
    /// <returns>A list of parsed quota limits ordered by window duration.</returns>
    internal static List<QuotaLimit> ParseAntigravityLimits(JsonElement root)
    {
        var list = new List<QuotaLimit>();
        var resp = AntigravityProp(root, "response") is { ValueKind: JsonValueKind.Object } r ? r : root;
        if (AntigravityProp(root, "command") is { ValueKind: not JsonValueKind.Undefined } command)
        {
            if (Str(root, "status") != "SUCCESS" || Str(command, "name") != "usage") return list;
            resp = AntigravityProp(command, "data");
        }
        var groups = AntigravityProp(resp, "groups");
        if (groups.ValueKind != JsonValueKind.Array)
            return list;

        var groupCount = groups.GetArrayLength();
        foreach (var g in groups.EnumerateArray())
        {
            var groupName = Str(g, "displayName") ?? Str(g, "name") ?? "";
            var isGemini = groupName.Contains("Gemini", StringComparison.OrdinalIgnoreCase);
            var isClaudeOrGpt = groupName.Contains("Claude", StringComparison.OrdinalIgnoreCase)
                || groupName.Contains("GPT", StringComparison.OrdinalIgnoreCase);
            var groupPrefix = isGemini ? "Gemini" : isClaudeOrGpt ? "Claude/GPT" : groupName;

            var buckets = AntigravityProp(g, "buckets");
            if (buckets.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var b in buckets.EnumerateArray())
            {
                var bucketId = Str(b, "bucketId") ?? Str(b, "id") ?? "";
                var window = Str(b, "window") ?? "";
                var is5h = window == "5h" || bucketId.Contains("5h", StringComparison.OrdinalIgnoreCase);
                var isWeekly = window == "weekly" || bucketId.Contains("weekly", StringComparison.OrdinalIgnoreCase);

                string label;
                long? windowSec;
                if (is5h)
                {
                    label = groupCount > 1 ? $"5-hour ({groupPrefix})" : "5-hour session";
                    windowSec = 5 * 3600L;
                }
                else if (isWeekly)
                {
                    label = groupCount > 1 ? $"Weekly ({groupPrefix})" : "Weekly";
                    windowSec = 7 * 86400L;
                }
                else
                {
                    label = Str(b, "displayName") ?? Str(b, "name") ?? bucketId;
                    windowSec = null;
                }

                // Current servers nest the measured fraction; older servers put it on the bucket.
                // Unknown usage must not become a healthy, unused quota.
                var fraction = Num(AntigravityProp(b, "remaining"), "remainingFraction") ?? Num(b, "remainingFraction")
                    ?? Num(b, "remaining_fraction");
                if (fraction is not { } rem || rem < 0 || rem > 1) continue;
                var usedPct = Math.Round((1.0 - rem) * 100.0, 1);
                var resetsAt = Iso(Str(b, "resetTime") ?? Str(b, "reset_time"));
                var severity = usedPct >= 95 ? "critical" : usedPct >= 80 ? "warning" : "normal";

                list.Add(new QuotaLimit(label, usedPct, resetsAt, windowSec, severity));
            }
        }

        return list
            .OrderBy(l => l.Label.Contains("Claude", StringComparison.OrdinalIgnoreCase) || l.Label.Contains("GPT", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(l => l.WindowSec ?? long.MaxValue)
            .ToList();
    }

    /// <summary>Reads measured model quotas from older IDE servers without inventing weekly limits.</summary>
    internal static List<QuotaLimit> ParseAntigravityLegacyLimits(JsonElement root)
    {
        var status = AntigravityProp(root, "userStatus");
        var models = AntigravityProp(AntigravityProp(status, "cascadeModelConfigData"), "clientModelConfigs");
        var list = new List<QuotaLimit>();
        if (models.ValueKind != JsonValueKind.Array) return list;
        foreach (var model in models.EnumerateArray())
        {
            var quota = AntigravityProp(model, "quotaInfo");
            var label = Str(model, "label");
            if (string.IsNullOrWhiteSpace(label) || Num(quota, "remainingFraction") is not { } rem || rem < 0 || rem > 1) continue;
            var percent = Math.Round((1 - rem) * 100, 1);
            list.Add(new QuotaLimit(label, percent, Iso(Str(quota, "resetTime")), null,
                percent >= 95 ? "critical" : percent >= 80 ? "warning" : "normal"));
        }
        return list;
    }

    /// <summary>
    /// Extracts the loopback port and CSRF token flags from a process command line.
    /// </summary>
    /// <param name="cmd">The command line string.</param>
    /// <returns>A tuple containing the port and CSRF token, or <c>null</c> if not found.</returns>
    internal static (int Port, string CsrfToken)? ParseEndpointFromCommandLine(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        var hubPort = AntigravityFlag(cmd, "hub-port", "hub_port", "port");
        var csrf = hubPort is null
            ? AntigravityFlag(cmd, "extension_server_csrf_token", "csrf_token", "csrfToken")
            : AntigravityFlag(cmd, "csrf_token", "csrfToken");
        var portValue = hubPort ?? AntigravityFlag(cmd, "extension_server_port");
        if (int.TryParse(portValue, out var port) && port is > 0 and <= 65535 && !string.IsNullOrWhiteSpace(csrf))
            return (port, csrf);
        return null;
    }

    /// <summary>
    /// Extracts the language server's own HTTPS port and its CSRF token. Port 0 means the server picked a free port at
    /// start-up, which then has to be found among the ports the process listens on.
    /// </summary>
    /// <param name="cmd">The command line string.</param>
    /// <returns>The HTTPS port (0 when chosen at run time) and token, or <c>null</c> without a usable flag pair.</returns>
    internal static (int Port, string CsrfToken)? ParseHttpsServerFromCommandLine(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        // The server's own RPC checks --csrf_token; the extension token belongs to the IDE's extension server.
        var csrf = AntigravityFlag(cmd, "csrf_token", "csrfToken", "extension_server_csrf_token");
        if (int.TryParse(AntigravityFlag(cmd, "https_server_port", "https-server-port"), out var port)
            && port is >= 0 and <= 65535 && !string.IsNullOrWhiteSpace(csrf))
            return (port, csrf);
        return null;
    }

    /// <summary>The value of the last occurrence of the first flag name present, or <c>null</c>.</summary>
    private static string? AntigravityFlag(string cmd, params string[] names)
    {
        foreach (var name in names)
        {
            var match = AntigravityFlagRegex().Matches(cmd).Cast<Match>()
                .LastOrDefault(m => string.Equals(m.Groups["name"].Value, name, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match.Groups["double"].Success ? match.Groups["double"].Value
                    : match.Groups["single"].Success ? match.Groups["single"].Value : match.Groups["bare"].Value;
        }
        return null;
    }

    private static JsonElement AntigravityProp(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    /// <summary>
    /// Enumerates only Antigravity-marked candidates, including legacy server names. Ports named on a command line come
    /// first, from every process, so the bounded reader tries them before guessing among a process's listening ports;
    /// those are tried over HTTPS with the token of the same process.
    /// </summary>
    /// <param name="readCommands">For tests: the process id and command line of each process with the given name.</param>
    /// <param name="listeningPorts">For tests: the loopback TCP listeners of a process id.</param>
    internal static IEnumerable<AntigravityEndpoint> FindAntigravityEndpoints(
        Func<string, IEnumerable<(int Pid, string CommandLine)>>? readCommands = null,
        Func<int, IReadOnlyList<ListeningPorts.Listener>>? listeningPorts = null)
    {
        var named = new HashSet<(string Host, int Port)>(); // 127.0.0.1:62173 and [::1]:62173 are different sockets
        var dynamic = new List<(int Pid, string CsrfToken)>();
        foreach (var name in AntigravityProcessNames)
        foreach (var (pid, cmd) in (readCommands ?? ReadAntigravityCommands)(name))
        {
            if (name != "agy" && !cmd.Contains("antigravity", StringComparison.OrdinalIgnoreCase)) continue;
            if (ParseEndpointFromCommandLine(cmd) is { } ep)
            {
                named.Add(("127.0.0.1", ep.Port));
                yield return new AntigravityEndpoint(ep.Port, ep.CsrfToken);
            }
            if (ParseHttpsServerFromCommandLine(cmd) is not { } https) continue;
            if (https.Port > 0)
            {
                named.Add(("127.0.0.1", https.Port));
                yield return new AntigravityEndpoint(https.Port, https.CsrfToken, "https");
            }
            else if (pid > 0) dynamic.Add((pid, https.CsrfToken));
        }
        foreach (var (pid, csrf) in dynamic)
        foreach (var listener in (listeningPorts ?? (id => ListeningPorts.ForProcess(id)))(pid))
        {
            var host = ListeningPorts.UrlHost(listener.Address);
            if (!named.Contains((host, listener.Port))) yield return new AntigravityEndpoint(listener.Port, csrf, "https", host);
        }
    }

    private static IEnumerable<(int Pid, string CommandLine)> ReadAntigravityCommands(string name)
    {
        Process[] procs;
        try { procs = Process.GetProcessesByName(name); }
        catch { yield break; }
        try
        {
            foreach (var p in procs)
            {
                string? cmd = null;
                try { cmd = GetCommandLine(p.Id); } catch { }
                if (!string.IsNullOrEmpty(cmd)) yield return (p.Id, cmd);
            }
        }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    /// <summary>
    /// Retrieves the command-line arguments for a process across supported operating systems.
    /// </summary>
    /// <param name="pid">The process identifier.</param>
    /// <returns>The command-line string, or <c>null</c> if unreadable.</returns>
    private static string? GetCommandLine(int pid)
    {
        if (OperatingSystem.IsWindows())
            return GetWindowsCommandLine(pid);
        if (OperatingSystem.IsLinux())
        {
            try { return File.Exists($"/proc/{pid}/cmdline") ? File.ReadAllText($"/proc/{pid}/cmdline").Replace('\0', ' ').Trim() : null; }
            catch { return null; }
        }
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                return ToolProcess.RunAsync(new ProcessStartInfo("/bin/ps", $"-ww -p {pid} -o args="),
                    TimeSpan.FromSeconds(2), CancellationToken.None).GetAwaiter().GetResult().Output.Trim();
            }
            catch { return null; }
        }
        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, int pid);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint h, int infoClass, nint info, int length, out int returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint h);

    /// <summary>
    /// Reads the process command line on Windows using NtQueryInformationProcess.
    /// </summary>
    /// <param name="pid">The target process identifier.</param>
    /// <returns>The command line string, or <c>null</c> if query fails.</returns>
    private static string? GetWindowsCommandLine(int pid)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == 0) return null;
        try
        {
            NtQueryInformationProcess(h, 60 /* ProcessCommandLineInformation */, 0, 0, out var len);
            if (len <= 0 || len > 1 << 20) return null;
            var buf = Marshal.AllocHGlobal(len);
            try
            {
                if (NtQueryInformationProcess(h, 60, buf, len, out _) != 0) return null;
                var chars = (ushort)Marshal.ReadInt16(buf) / 2;
                return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buf, IntPtr.Size), chars);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return null; }
        finally { CloseHandle(h); }
    }

    /// <summary>
    /// Reads complete flag values, including quoted tokens, without accepting numeric prefixes.
    /// </summary>
    [GeneratedRegex("(?:^|\\s)--(?<name>[a-zA-Z_-]+)(?:=|\\s+)(?:\"(?<double>[^\"]*)\"|'(?<single>[^']*)'|(?<bare>(?!--)[^\\s\"']+))(?=\\s|$)")]
    private static partial Regex AntigravityFlagRegex();
}
