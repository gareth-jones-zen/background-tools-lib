using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace M365Graph;

/// <summary>A small Microsoft Graph client: sign in once, cache the token, make requests that don't hang.
/// <code>
/// var graph = new GraphClient(new() { CachePath = ..., LoginHint = "you@example.com" });
/// var me = await graph.GetAsync("/me");
/// await foreach (var message in graph.PagesAsync("/teams/{id}/channels/{id}/messages", ["ChannelMessage.Read.All"]))
///     ...
/// </code>
/// What it's for, from running several unattended tools against Graph:
/// - One sign-in per process and per cache file, shared with the Python tools that use the same file.
/// - No browser when nobody's there: unattended, a missing sign-in throws SignInNeededException, and the caller
///   can notify someone.
/// - Scopes per call. Ask only for what a call needs, so a new consent for one tool never breaks another.
/// - A timeout and retries for stalls, 429s and 5xx. A stalled connection once hung a run for 30 minutes.
/// - A write is never resent once it may have reached Microsoft: a POST or PATCH is sent once unless the caller
///   says it's safe to repeat (<see cref="GraphRetryPolicy"/>).
/// - IPv4 first (<see cref="Net"/>), which fixed sign-ins that took minutes.</summary>
public sealed partial class GraphClient
{
    private static readonly HttpClient SharedHttp = Net.CreateHttpClient();
    private static readonly HttpClient SharedRawHttp = Net.CreateHttpClient(Net.CreateHandler(decompress: false));

    private readonly HttpClient http;
    private readonly HttpClient rawHttp;
    private readonly SignIn? signIn;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<string>>? token;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Func<DateTimeOffset> clock;

    private readonly OutlookLimiter limiter;

    public GraphClient(GraphClientOptions? options = null)
        : this(options ?? new GraphClientOptions(), SharedHttp, null, null)
    {
        rawHttp = SharedRawHttp;
        limiter = Options.OutlookLimiter ?? OutlookLimiter.Machine;
    }

    /// <summary>A client whose requests all go through this handler: for a tool's adapter tests (a fake handler),
    /// or a proxy. The handler is used as it is, so it decides about compression and connecting.
    /// <para>token, when given, stands in for the sign-in: it gets the scopes asked for and returns an access
    /// token, and MSAL is never used (tests need no cache file). Without it, the sign-in is the usual one through
    /// the options' cache file, with MSAL's calls going through the handler too, and isn't shared with other
    /// clients. delay replaces the waits between retries (tests record them rather than wait); clock is "now" for a
    /// Retry-After given as a date.</para></summary>
    public GraphClient(GraphClientOptions options, HttpMessageHandler handler,
        Func<IReadOnlyList<string>, CancellationToken, Task<string>>? token = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handler);
        Options = options;
        http = rawHttp = new HttpClient(handler, disposeHandler: false) { Timeout = Graph.Timeout };
        this.token = token;
        if (token is null)
        {
            var client = http;
            signIn = new SignIn(() => new MsalApp(options.CachePath, options.ClientId, options.Tenant, client));
        }
        this.delay = delay ?? Task.Delay;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        Log = options.Log ?? (text => { Console.Error.WriteLine(text); Console.Error.Flush(); });
        limiter = options.OutlookLimiter ?? OutlookLimiter.None;
    }

    /// <summary>For the library's own tests: a fake HTTP client, a fake sign-in, and no real waiting.</summary>
    internal GraphClient(GraphClientOptions options, HttpClient http, SignIn? signIn, Func<TimeSpan, CancellationToken, Task>? delay,
        Func<DateTimeOffset>? clock = null)
    {
        Options = options;
        this.http = rawHttp = http;
        this.signIn = signIn ?? SignIn.For(options, http);
        this.delay = delay ?? Task.Delay;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        Log = options.Log ?? (text => { Console.Error.WriteLine(text); Console.Error.Flush(); });
        limiter = options.OutlookLimiter ?? OutlookLimiter.None;
    }

    public GraphClientOptions Options { get; }

    private Action<string> Log { get; }

    /// <summary>An access token for these scopes (default: the options' scopes). interactive overrides the options:
    /// false never opens a browser and throws SignInNeededException instead.</summary>
    public Task<string> TokenAsync(IEnumerable<string>? scopes = null, bool? interactive = null, CancellationToken cancel = default)
    {
        if (token is not null)
            return token(scopes?.ToList() is { Count: > 0 } named ? named : Options.Scopes.ToList(), cancel);
        return signIn!.TokenAsync(Options, scopes, interactive, Log, cancel);
    }

    /// <summary>Every permission the sign-in holds for Graph, in one token (a silent request, never a browser).</summary>
    public const string DefaultScope = "https://graph.microsoft.com/.default";

    /// <summary>Microsoft Graph's own app id: its service principal lists its permissions and their types.</summary>
    public const string GraphResourceAppId = "00000003-0000-0000-c000-000000000000";

    private static readonly Dictionary<string, Task<ConsentRules>> RulesRead = [];
    private static readonly Lock RulesLock = new();

    /// <summary>The permissions the sign-in holds now: a silent <see cref="DefaultScope"/> token's scp claim (names
    /// only; the token is never shown or kept). Null when there's no silent token, or it can't be read.</summary>
    public async Task<IReadOnlySet<string>?> HeldScopesAsync(CancellationToken cancel = default)
    {
        try
        {
            return PermissionProblems.TokenScopes(await TokenAsync([DefaultScope], interactive: false, cancel).ConfigureAwait(false));
        }
        catch (Exception error) when (error is SignInNeededException or HttpRequestException or TaskCanceledException
                                      or InvalidOperationException && !cancel.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>A failed silent token request or a refused call, explained: which permissions are missing (scopes
    /// the sign-in doesn't hold, from its <see cref="DefaultScope"/> token), whether only an admin can grant them
    /// (<see cref="ConsentRules"/>, read from Graph at most once a week and kept beside the token cache), Microsoft's
    /// or Graph's error code, and the fix. Null when the failure isn't a sign-in or permission problem.
    /// <para>For a tool's quiet fallback and its log line. A 401 or 403 with every scope held stays "refused by
    /// Graph". Never opens a browser, and a test client (one given a token function) reads no rules unless its
    /// options carry some.</para></summary>
    public async Task<PermissionProblem?> ExplainAsync(Exception error, IEnumerable<string> scopes, PermissionContext context,
        string? what = null, CancellationToken cancel = default)
    {
        var wanted = scopes.ToList();
        var problem = PermissionProblems.Classify(error, wanted, context, what);
        if (problem is null || problem.Kind is not (PermissionProblemKind.NotConsented or PermissionProblemKind.RefusedByGraph))
            return problem;
        var held = await HeldScopesAsync(cancel).ConfigureAwait(false);
        var missing = held is null ? wanted : wanted.Where(s => !held.Contains(s)).ToList();
        if (problem.Kind == PermissionProblemKind.RefusedByGraph && (held is null || missing.Count == 0))
            return problem;
        if (missing.Count == 0)
            missing = wanted;
        return await MissingAsync(missing, problem.Code, context, cancel).ConfigureAwait(false);
    }

    /// <summary><see cref="ExplainAsync"/> for synchronous callers.</summary>
    public PermissionProblem? Explain(Exception error, IEnumerable<string> scopes, PermissionContext context, string? what = null) =>
        ExplainAsync(error, scopes, context, what).GetAwaiter().GetResult();

    /// <summary>Without a failure to go on (a sign-in's summary): null when the sign-in holds every one of these
    /// scopes, else the problem for the ones it doesn't (not consented or needs an admin, as
    /// <see cref="ExplainAsync"/>). A sign-in whose scopes can't be read at all is an expired one.</summary>
    public async Task<PermissionProblem?> ExplainMissingAsync(IEnumerable<string> scopes, PermissionContext context, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var held = await HeldScopesAsync(cancel).ConfigureAwait(false);
        if (held is null)
            return PermissionProblems.Classify(new SignInNeededException("not signed in"), [], context);
        var missing = scopes.Where(s => !held.Contains(s)).ToList();
        return missing.Count == 0 ? null : await MissingAsync(missing, null, context, cancel).ConfigureAwait(false);
    }

    /// <summary><see cref="ExplainMissingAsync"/> for synchronous callers.</summary>
    public PermissionProblem? ExplainMissing(IEnumerable<string> scopes, PermissionContext context) =>
        ExplainMissingAsync(scopes, context).GetAwaiter().GetResult();

    private async Task<PermissionProblem> MissingAsync(List<string> missing, string? code, PermissionContext context, CancellationToken cancel)
    {
        var rules = await RulesAsync(cancel).ConfigureAwait(false);
        bool? needsAdmin = false;
        string? why = null;
        foreach (var permission in missing)
        {
            var answer = rules.NeedsAdmin(permission, out var because);
            if (answer == true)
            {
                needsAdmin = true;
                why = because;
                break;
            }
            if (answer is null)
                needsAdmin = null;
        }
        return needsAdmin switch
        {
            true => PermissionProblems.NeedsAdmin(missing, code, context, rules, why),
            false => PermissionProblems.NotConsented(missing, code, context, mayNeedAdmin: false),
            null => PermissionProblems.NotConsented(missing, code, context, mayNeedAdmin: true),
        };
    }

    /// <summary>The consent rules: the options' own; none for a test client; else the file beside the token cache
    /// while it's under a week old; else read from Graph (once per process) and kept there.</summary>
    private Task<ConsentRules> RulesAsync(CancellationToken cancel)
    {
        if (Options.ConsentRules is { } given)
            return Task.FromResult(given);
        if (token is not null)
            return Task.FromResult(ConsentRules.Unknown);
        var path = Options.ConsentRulesPath
                   ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Options.CachePath)) ?? ".", "graph-consent-rules.json");
        var key = path.Length == 0 ? "" : Path.GetFullPath(path).ToLowerInvariant();
        lock (RulesLock)
        {
            if (!RulesRead.TryGetValue(key, out var task) || task.IsFaulted || task.IsCanceled)
                RulesRead[key] = task = LoadRulesAsync(path, cancel);
            return task;
        }
    }

    private async Task<ConsentRules> LoadRulesAsync(string path, CancellationToken cancel)
    {
        if (path.Length > 0)
        {
            try
            {
                if (File.Exists(path) && ConsentRules.FromJson(await File.ReadAllTextAsync(path, cancel).ConfigureAwait(false)) is { } kept
                    && kept.ReadAt is { } at && at > clock().AddDays(-7))
                    return kept;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        var rules = await ConsentRules.ReadAsync(this, cancel).ConfigureAwait(false);
        if (path.Length > 0 && (rules.Types is not null || rules.UserConsentPolicies is not null))
        {
            try
            {
                var temp = path + ".tmp";
                await File.WriteAllTextAsync(temp, rules.ToJson(), cancel).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        return rules;
    }

    /// <summary>One Graph request, as JSON (an empty object for an empty reply). url may be relative ("/me") or a
    /// full URL (such as an @odata.nextLink).
    /// <para>Retried as policy says, by default <see cref="GraphRetryPolicy.For"/> the method: a GET, PUT or DELETE
    /// is retried; a POST or PATCH is sent once, and a 5xx, a timeout or a dropped connection after sending throws
    /// <see cref="GraphDeliveryUnknownException"/> (it may have been applied). Pass <see cref="GraphRetryPolicy.Read"/>
    /// for a POST or PATCH that's safe to repeat.</para></summary>
    public async Task<JsonObject> RequestAsync(string url, HttpMethod? method = null, JsonNode? body = null,
        IEnumerable<string>? scopes = null, IReadOnlyDictionary<string, string>? headers = null, bool? interactive = null,
        CancellationToken cancel = default, GraphRetryPolicy? policy = null)
    {
        var raw = await SendAsync(url, method ?? HttpMethod.Get, body?.ToJsonString(), scopes, headers, interactive, policy, cancel).ConfigureAwait(false);
        if (raw.Length == 0)
            return [];
        return JsonNode.Parse(raw) as JsonObject ?? throw new JsonException($"Graph didn't return a JSON object for {url}.");
    }

    /// <summary>One Graph request, read into a type through System.Text.Json source generation (AOT-safe). Retried as
    /// the other RequestAsync.</summary>
    public async Task<T?> RequestAsync<T>(string url, JsonTypeInfo<T> type, HttpMethod? method = null, JsonNode? body = null,
        IEnumerable<string>? scopes = null, IReadOnlyDictionary<string, string>? headers = null, bool? interactive = null,
        CancellationToken cancel = default, GraphRetryPolicy? policy = null)
    {
        var raw = await SendAsync(url, method ?? HttpMethod.Get, body?.ToJsonString(), scopes, headers, interactive, policy, cancel).ConfigureAwait(false);
        return raw.Length == 0 ? default : JsonSerializer.Deserialize(raw, type);
    }

    public Task<JsonObject> GetAsync(string url, IEnumerable<string>? scopes = null, IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancel = default) =>
        RequestAsync(url, HttpMethod.Get, null, scopes, headers, null, cancel);

    public Task<T?> GetAsync<T>(string url, JsonTypeInfo<T> type, IEnumerable<string>? scopes = null,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancel = default) =>
        RequestAsync(url, type, HttpMethod.Get, null, scopes, headers, null, cancel);

    /// <summary>Every item across @odata.nextLink pages. stop(item) returning true ends after the current page.</summary>
    public async IAsyncEnumerable<JsonNode?> PagesAsync(string url, IEnumerable<string>? scopes = null,
        IReadOnlyDictionary<string, string>? headers = null, Func<JsonNode?, bool>? stop = null,
        [EnumeratorCancellation] CancellationToken cancel = default)
    {
        var scopeList = scopes?.ToList();
        string? next = url;
        while (!string.IsNullOrEmpty(next))
        {
            var page = await GetAsync(next, scopeList, headers, cancel).ConfigureAwait(false);
            var done = false;
            if (page["value"] is JsonArray items)
            {
                foreach (var item in items)
                {
                    if (stop is not null && stop(item))
                        done = true;
                    yield return item;
                }
            }
            next = done ? null : (string?)page["@odata.nextLink"];
        }
    }

    /// <summary>The request, with a timeout per try, retried as the policy says (by default, from the method). A
    /// Retry-After is honoured up to <see cref="Graph.MaxRetryAfter"/>; otherwise 5 s, then 10 s. capped false: the
    /// caller holds the Outlook slots itself (<see cref="BatchGetAsync"/>), so none is taken here.</summary>
    private async Task<byte[]> SendAsync(string url, HttpMethod method, string? body, IEnumerable<string>? scopes,
        IReadOnlyDictionary<string, string>? headers, bool? interactive, GraphRetryPolicy? policy, CancellationToken cancel, bool capped = true)
    {
        CheckAddress(url);
        policy ??= GraphRetryPolicy.For(method);
        var given = url;
        if (!url.StartsWith("http", StringComparison.Ordinal))
            url = Graph.BaseUrl + url;
        var scopeList = scopes?.ToList();
        var outlook = capped && OutlookLimiter.IsOutlook(url, body);
        string? renewed = null;                       // the token to send next, after a 401
        GraphRequestException? unauthorised = null;   // the first 401 of this call: at most one renewal follows it
        for (var attempt = 1; ; )
        {
            var token = renewed ?? await TokenAsync(scopeList, interactive, cancel).ConfigureAwait(false);
            renewed = null;
            var refused = false;
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            {
                if (!request.Headers.TryAddWithoutValidation(name, value))
                    (request.Content ??= new ByteArrayContent([])).Headers.TryAddWithoutValidation(name, value);
            }

            // An Outlook slot for the call and the reading of its reply only: released before any wait to retry.
            var slot = outlook ? await limiter.EnterAsync($"{method} {GraphRequestException.Shorten(url)}", Log, cancel).ConfigureAwait(false) : null;
            var started = Stopwatch.StartNew();
            TimeSpan wait;
            try
            {
                using var response = await http.SendAsync(request, cancel).ConfigureAwait(false);
                var raw = await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    if (started.Elapsed > Graph.Slow)
                        Log($"slow Graph call: {started.Elapsed.TotalSeconds:0}s {method} {GraphRequestException.Shorten(url)}");
                    return raw;
                }
                if (AlreadyDeleted(method, response.StatusCode, attempt, url))
                    return [];
                var status = (int)response.StatusCode;
                var asked = RetryAfter(response.Headers.RetryAfter, clock());
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    // A refusal before any service saw the request, so sending it again can't apply it twice. The
                    // second 401 of a call throws the first.
                    if (unauthorised is not null)
                        throw unauthorised;
                    unauthorised = new GraphRequestException(response.StatusCode, method.Method, url, Encoding.UTF8.GetString(raw), asked);
                    refused = true;
                    wait = TimeSpan.Zero;
                }
                else
                {
                    if (!policy.Statuses.Contains(status) || attempt >= policy.Tries)
                    {
                        if (!policy.ResendAfterDelivery && status >= 500)
                            throw new GraphDeliveryUnknownException(method.Method, given, response.StatusCode, Encoding.UTF8.GetString(raw));
                        throw new GraphRequestException(response.StatusCode, method.Method, url, Encoding.UTF8.GetString(raw), asked);
                    }
                    wait = RetryWait(asked, attempt);
                }
            }
            catch (Exception error) when (error is not GraphRequestException and not GraphDeliveryUnknownException
                                          && Net.IsNetworkError(error, cancel))
            {
                if (!policy.ResendAfterDelivery && !Net.NeverSent(error))
                    throw new GraphDeliveryUnknownException(method.Method, given, error);
                if (attempt >= policy.Tries)
                    throw;
                wait = TimeSpan.FromSeconds(5 * attempt);
            }
            finally
            {
                slot?.Dispose();
            }
            if (refused)
            {
                // Outside the Outlook slot. Not one of the policy's tries, and once per call.
                renewed = await RenewAsync(scopeList, token, cancel).ConfigureAwait(false);
                if (renewed is null)
                    throw unauthorised!;
                Log($"Graph 401 ({Refusal(unauthorised!.Code, unauthorised.GraphMessage)}): token renewed, sending again");
                continue;
            }
            Log($"Graph retry {attempt} in {wait.TotalSeconds:0}s: {method} {GraphRequestException.Shorten(url)}");
            await delay(wait, cancel).ConfigureAwait(false);
            attempt++;
        }
    }

    /// <summary>A new token after a 401 (7 Dec 2026), or null when there's none to be had: the sign-in's
    /// <see cref="SignIn.RenewAsync"/>, silent and forced, never a browser. A client given a token function has
    /// nothing to renew, so its 401 is thrown at once, as before.</summary>
    private Task<string?> RenewAsync(List<string>? scopes, string refusedToken, CancellationToken cancel) =>
        token is not null ? Task.FromResult<string?>(null) : signIn!.RenewAsync(Options, scopes, refusedToken, Log, cancel);

    /// <summary>Graph's code and message for the "token renewed" line; "no error code" when the body has neither.</summary>
    private static string Refusal(string? code, string? message) =>
        (code, message) switch
        {
            (null, null) => "no error code",
            (_, null) => code!,
            (null, _) => GraphRequestException.Shorten(message!),
            _ => $"{code}: {GraphRequestException.Shorten(message!)}",
        };

    /// <summary>Refuses an address with a control character in it (below U+0020, or U+007F) anywhere, the end
    /// included, before anything is sent (7 Dec 2026). .NET's Uri trims one at the end and percent-encodes one in
    /// the middle, so an id with a carriage return after it made "/me/messages/{id}" for a PATCH, which succeeded
    /// at an address nobody asked for, and a 400 for the POST to its "/move". Spaces are left alone (a $filter has
    /// them, and .NET encodes them). The position counts from 0.</summary>
    internal static void CheckAddress(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        for (var i = 0; i < url.Length; i++)
        {
            if (url[i] < ' ' || url[i] == '\u007f')
                throw new ArgumentException($"The Graph address has a control character (U+{(int)url[i]:X4}) at position {i}: nothing was sent.", nameof(url));
        }
    }

    /// <summary>One request with the body's bytes as they are, and the reply's bytes as served: no JSON, no
    /// "; charset" added to the Content-Type (it's sent exactly as given), and, on the default client, no
    /// compression asked for. For content that isn't JSON (a OneNote page's HTML) and for bodies that have to be
    /// byte for byte what the Python version sent.
    /// <para>The reply comes back whatever its status: a status the policy doesn't retry, or one that still failed
    /// after its tries, is returned for the caller to judge, not thrown, except that a 5xx to a request the policy
    /// won't resend throws <see cref="GraphDeliveryUnknownException"/>, as does a timeout or a dropped connection
    /// after sending one (it may have been applied). Network failures are otherwise retried as the policy says, and
    /// the last one is thrown. A Retry-After (seconds or a date) is honoured up to <see cref="Graph.MaxRetryAfter"/>,
    /// otherwise the waits are 5 s, 10 s, 15 s and so on; the reply's <see cref="GraphRawResponse.RetryAfter"/> is what
    /// it asked for. Retries are logged through the options' Log, as other calls' are.
    /// Default policy: <see cref="GraphRetryPolicy.For"/> the method (a POST or PATCH is sent once).</para></summary>
    public async Task<GraphRawResponse> SendRawAsync(HttpMethod method, string url, byte[]? body = null, string? contentType = null,
        GraphRetryPolicy? policy = null, IEnumerable<string>? scopes = null, IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken cancel = default)
    {
        CheckAddress(url);
        policy ??= GraphRetryPolicy.For(method);
        var full = url.StartsWith("http", StringComparison.Ordinal) ? url : Graph.BaseUrl + url;
        var scopeList = scopes?.ToList();
        var outlook = OutlookLimiter.IsOutlook(full, body is not null && OutlookLimiter.IsBatch(full) ? Encoding.UTF8.GetString(body) : null);
        string? renewed = null;                 // the token to send next, after a 401
        GraphRawResponse? unauthorised = null;  // the first 401 of this call: at most one renewal follows it
        for (var attempt = 1; ; )
        {
            var accessToken = renewed ?? await TokenAsync(scopeList, null, cancel).ConfigureAwait(false);
            renewed = null;
            var refused = false;
            using var request = new HttpRequestMessage(method, full);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                if (contentType is not null)
                    request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
            foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            {
                if (!request.Headers.TryAddWithoutValidation(name, value))
                    (request.Content ??= new ByteArrayContent([])).Headers.TryAddWithoutValidation(name, value);
            }

            var slot = outlook ? await limiter.EnterAsync($"{method} {GraphRequestException.Shorten(full)}", Log, cancel).ConfigureAwait(false) : null;
            TimeSpan wait;
            try
            {
                using var response = await rawHttp.SendAsync(request, cancel).ConfigureAwait(false);
                var raw = await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (AlreadyDeleted(method, response.StatusCode, attempt, full))
                    return new GraphRawResponse(HttpStatusCode.NoContent, [], null);
                var asked = RetryAfter(response.Headers.RetryAfter, clock());
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    // As SendAsync: one renewal and one more send; the second 401 of a call returns the first.
                    if (unauthorised is not null)
                        return unauthorised;
                    unauthorised = new GraphRawResponse(response.StatusCode, raw, ContentTypeOf(response)) { RetryAfter = asked };
                    refused = true;
                    wait = TimeSpan.Zero;
                }
                else
                {
                    if (response.IsSuccessStatusCode || !policy.Statuses.Contains(status) || attempt >= policy.Tries)
                    {
                        if (!response.IsSuccessStatusCode && !policy.ResendAfterDelivery && status >= 500)
                            throw new GraphDeliveryUnknownException(method.Method, url, response.StatusCode, Encoding.UTF8.GetString(raw));
                        return new GraphRawResponse(response.StatusCode, raw, ContentTypeOf(response)) { RetryAfter = asked };
                    }
                    wait = RetryWait(asked, attempt);
                }
            }
            catch (Exception error) when (error is not GraphDeliveryUnknownException && Net.IsNetworkError(error, cancel))
            {
                if (!policy.ResendAfterDelivery && !Net.NeverSent(error))
                    throw new GraphDeliveryUnknownException(method.Method, url, error);
                if (attempt >= policy.Tries)
                    throw;
                wait = TimeSpan.FromSeconds(5 * attempt);
            }
            finally
            {
                slot?.Dispose();
            }
            if (refused)
            {
                renewed = await RenewAsync(scopeList, accessToken, cancel).ConfigureAwait(false);
                if (renewed is null)
                    return unauthorised!;
                var said = new GraphRequestException(unauthorised!.Status, method.Method, full, Encoding.UTF8.GetString(unauthorised.Body));
                Log($"Graph 401 ({Refusal(said.Code, said.GraphMessage)}): token renewed, sending again");
                continue;
            }
            Log($"Graph retry {attempt} in {wait.TotalSeconds:0}s: {method} {GraphRequestException.Shorten(full)}");
            await delay(wait, cancel).ConfigureAwait(false);
            attempt++;
        }
    }

    /// <summary>A DELETE that was retried and now finds nothing there: the earlier try was applied (its answer was
    /// lost), so it counts as done.</summary>
    private bool AlreadyDeleted(HttpMethod method, HttpStatusCode status, int attempt, string url)
    {
        if (method != HttpMethod.Delete || attempt == 1 || status != HttpStatusCode.NotFound)
            return false;
        Log($"Graph: DELETE {GraphRequestException.Shorten(url)} found it gone on try {attempt}; the earlier try was applied");
        return true;
    }

    private static string? ContentTypeOf(HttpResponseMessage response) =>
        response.Content.Headers.TryGetValues("Content-Type", out var values) ? string.Join(", ", values) : null;

    /// <summary>The wait a Retry-After asks for, uncapped: its seconds, or the time from now until its date (zero
    /// for a date gone by). Null when there's none, or it didn't read.</summary>
    internal static TimeSpan? RetryAfter(RetryConditionHeaderValue? header, DateTimeOffset now)
    {
        if (header?.Delta is { } delta)
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        if (header?.Date is { } date)
        {
            var until = date - now;
            return until > TimeSpan.Zero ? until : TimeSpan.Zero;
        }
        return null;
    }

    /// <summary>The wait before the next try: what Graph asked for, at most <see cref="Graph.MaxRetryAfter"/>, or
    /// 5 s times the tries so far when it asked for nothing. The number of tries stays the policy's.</summary>
    internal static TimeSpan RetryWait(TimeSpan? asked, int attempt) =>
        asked is { } wait ? (wait > Graph.MaxRetryAfter ? Graph.MaxRetryAfter : wait) : TimeSpan.FromSeconds(5 * attempt);
}
