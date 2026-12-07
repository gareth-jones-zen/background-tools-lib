namespace M365Graph;

/// <summary>Getting a token: the cached one while it has five minutes left, else silently from the cache file
/// (retried on a dropped connection), else a browser sign-in only if someone is there to complete it.
///
/// One per process for each cache file, client and tenant (<see cref="For"/>): every GraphClient on the same cache
/// shares its MSAL app and tokens, so a tool that makes fifty calls signs in once.</summary>
internal sealed class SignIn
{
    private static readonly Dictionary<(string, string, string), SignIn> Shared = [];
    private static readonly Lock SharedLock = new();

    private readonly Lazy<IMsalApp> app;
    private readonly Dictionary<string, AccessToken> tokens = [];
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Func<DateTimeOffset> clock;
    private readonly Func<bool> unattended;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    internal SignIn(Func<IMsalApp> app, Func<DateTimeOffset>? clock = null, Func<bool>? unattended = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.app = new Lazy<IMsalApp>(app);
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.unattended = unattended ?? Unattended.Now;
        this.delay = delay ?? Task.Delay;
    }

    /// <summary>The shared sign-in for these settings, made on first use.</summary>
    internal static SignIn For(GraphClientOptions options, HttpClient http)
    {
        var key = (Path.GetFullPath(options.CachePath).ToLowerInvariant(), options.ClientId, options.Tenant);
        lock (SharedLock)
        {
            if (!Shared.TryGetValue(key, out var signIn))
                Shared[key] = signIn = new SignIn(() => new MsalApp(options.CachePath, options.ClientId, options.Tenant, http));
            return signIn;
        }
    }

    public async Task<string> TokenAsync(GraphClientOptions options, IEnumerable<string>? scopes, bool? interactive,
        Action<string> log, CancellationToken cancel)
    {
        var wanted = (scopes?.ToList() is { Count: > 0 } named ? named : options.Scopes.ToList())
            .Order(StringComparer.Ordinal).ToList();
        var key = string.Join(" ", wanted);
        await gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (tokens.TryGetValue(key, out var held) && held.ExpiresOn > clock().AddMinutes(5))
                return held.Token;
            var mayAsk = interactive ?? options.Interactive ?? !unattended();

            AccessToken? token;
            SilentRefusedException? refused = null;
            try
            {
                token = await SilentlyAsync(wanted, log, cancel).ConfigureAwait(false);
            }
            catch (SilentRefusedException error)
            {
                token = null;
                refused = error;
            }
            if (token is null && refused is null && !mayAsk)
            {
                try
                {
                    token = await LookAgainAsync(wanted, log, cancel).ConfigureAwait(false);
                }
                catch (SilentRefusedException error)
                {
                    refused = error;
                }
            }
            if (token is null)
            {
                if (!mayAsk)
                    throw Needed(options, wanted, refused);
                log("Opening a browser to sign in to Microsoft...");
                try
                {
                    token = await app.Value.InteractiveAsync(wanted, options.LoginHint, cancel).ConfigureAwait(false);
                }
                catch (Microsoft.Identity.Client.MsalException error) when (!Net.IsNetworkError(error, cancel))
                {
                    throw new SignInNeededException($"Sign-in failed: {error.ErrorCode}: {GraphRequestException.Shorten(error.Message, 300)}", error);
                }
            }
            tokens[key] = token;
            return token.Token;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A new token after Graph refused this one with a 401 (7 Dec 2026): the held token for these scopes is
    /// dropped and MSAL is asked once, silently, with force refresh. Null when there's none to be had (no account,
    /// a refused or failed refresh): the caller throws its 401. Never a browser, whoever is there. Under the same
    /// gate as <see cref="TokenAsync"/>, and if another call has already replaced the refused token, that one is
    /// returned and MSAL isn't asked again.
    /// <para>Why: a token is checked for five minutes' life and then used, and a process suspended between the two
    /// (a laptop asleep for 35 hours mid-run, 5 Dec 2026) wakes and sends a token hours expired.</para></summary>
    public async Task<string?> RenewAsync(GraphClientOptions options, IEnumerable<string>? scopes, string refusedToken,
        Action<string> log, CancellationToken cancel)
    {
        var wanted = (scopes?.ToList() is { Count: > 0 } named ? named : options.Scopes.ToList())
            .Order(StringComparer.Ordinal).ToList();
        var key = string.Join(" ", wanted);
        await gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (tokens.TryGetValue(key, out var held) && held.Token != refusedToken)
                return held.Token;
            tokens.Remove(key);
            AccessToken? token;
            try
            {
                token = await SilentlyAsync(wanted, log, cancel, forceRefresh: true).ConfigureAwait(false);
            }
            catch (SilentRefusedException)
            {
                return null;
            }
            catch (Exception error) when (error is Microsoft.Identity.Client.MsalException && !cancel.IsCancellationRequested
                                          || Net.IsNetworkError(error, cancel))
            {
                return null;
            }
            if (token is null || token.Token == refusedToken)
                return null;
            tokens[key] = token;
            return token.Token;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The exception for a silent request that can't become a browser sign-in: what Microsoft said,
    /// classified (<see cref="PermissionProblem"/>), with the tool's sign-in hint.</summary>
    internal static SignInNeededException Needed(GraphClientOptions options, IReadOnlyList<string> wanted, SilentRefusedException? refused)
    {
        var names = string.Join(", ", wanted);
        if (refused is null)
            return new SignInNeededException($"No cached sign-in for {names}, or it has expired. {options.SignInHint}");
        var problem = PermissionProblems.FromMsal(refused.ErrorCode, refused.Classification, refused.Message, wanted,
            new PermissionContext("this tool") { AppId = options.ClientId });
        var what = problem.Kind == PermissionProblemKind.SignInExpired
            ? $"The sign-in has expired ({problem.Code})."
            : $"{names} {(wanted.Count == 1 ? "isn't" : "aren't")} consented for this sign-in ({problem.Code}).";
        return new SignInNeededException($"{what} {options.SignInHint}", problem, refused);
    }

    /// <summary>The waits before each second look at a cache with no account: 2 seconds, then 5.</summary>
    internal static readonly TimeSpan[] LookAgainWaits = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

    /// <summary>No account in the cache and nobody to sign in: before saying so, read the file again after 2 and then
    /// 5 seconds, in case another program was rewriting it (30 Nov 2026: a watcher notified "no cached sign-in" while
    /// another tool was signing in, and its next run was fine). Each look is logged with what the file held, so the
    /// next one is diagnosed, not guessed. Null if there's still no account.</summary>
    private async Task<AccessToken?> LookAgainAsync(IReadOnlyList<string> scopes, Action<string> log, CancellationToken cancel)
    {
        var waited = TimeSpan.Zero;
        foreach (var wait in LookAgainWaits)
        {
            log($"sign-in: no account in the token cache{Found()}; reading it again in {wait.TotalSeconds:0} s");
            await delay(wait, cancel).ConfigureAwait(false);
            waited += wait;
            app.Value.Reload();
            if (await SilentlyAsync(scopes, log, cancel).ConfigureAwait(false) is { } token)
            {
                log($"sign-in: found the account on reading the token cache again, after {waited.TotalSeconds:0} s");
                return token;
            }
        }
        log($"sign-in: still no account in the token cache after {waited.TotalSeconds:0} s{Found()}");
        return null;

        string Found()
        {
            string what;
            try
            {
                what = app.Value.DescribeCache();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                what = $"unreadable ({error.GetType().Name})";
            }
            return what.Length > 0 ? $" ({what})" : "";
        }
    }

    /// <summary>Silent acquisition, retried on a dropped connection. MSAL refreshes over HTTP, and the odd connection
    /// reset from login.microsoftonline.com otherwise failed the whole run (m365-graph 0.1.2, 11 Nov 2026).</summary>
    private async Task<AccessToken?> SilentlyAsync(IReadOnlyList<string> scopes, Action<string> log, CancellationToken cancel,
        bool forceRefresh = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await app.Value.SilentAsync(scopes, cancel, forceRefresh).ConfigureAwait(false);
            }
            catch (Exception error) when (attempt < Graph.Retries && Net.IsNetworkError(error, cancel))
            {
                log($"sign-in refresh retry {attempt} in {5 * attempt}s: {error.GetType().Name}");
                await delay(TimeSpan.FromSeconds(5 * attempt), cancel).ConfigureAwait(false);
            }
        }
    }
}
