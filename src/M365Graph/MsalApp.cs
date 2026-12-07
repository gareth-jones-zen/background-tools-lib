using Microsoft.Identity.Client;

namespace M365Graph;

/// <summary>An access token and when it expires.</summary>
public sealed record AccessToken(string Token, DateTimeOffset ExpiresOn);

/// <summary>The three things sign-in needs from MSAL, so the rules around them can be tested without it.</summary>
internal interface IMsalApp
{
    /// <summary>From the cache, refreshing if needed. Null when there's no account; <see cref="SilentRefusedException"/>
    /// when Microsoft refused (a scope never consented to, an expired sign-in). Throws on a network failure, which the
    /// caller retries. forceRefresh asks Microsoft for a new access token even if the cached one looks good: for a token
    /// Graph has just refused with a 401 (7 Dec 2026).</summary>
    Task<AccessToken?> SilentAsync(IReadOnlyList<string> scopes, CancellationToken cancel, bool forceRefresh = false);

    /// <summary>A browser sign-in.</summary>
    Task<AccessToken> InteractiveAsync(IReadOnlyList<string> scopes, string? loginHint, CancellationToken cancel);

    /// <summary>Read the cache file again on the next use, whatever was read before: for a second look when it
    /// seemed to hold no account (another program may have been rewriting it).</summary>
    void Reload()
    {
    }

    /// <summary>What the cache file holds, for a log line (never a token); "" when there's no file to describe.</summary>
    string DescribeCache() => "";
}

/// <summary>A silent token request Microsoft refused: MSAL's error code, its classification ("ConsentRequired",
/// "BasicAction") and its message, which carries the AADSTS code.</summary>
internal sealed class SilentRefusedException(string errorCode, string classification, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string ErrorCode { get; } = errorCode;
    public string Classification { get; } = classification;
}

/// <summary>MSAL.NET's public client, bound to the shared cache file in MSAL's unified ("V3") format: the same JSON
/// MSAL Python reads and writes, so .NET and Python tools can share one file.</summary>
internal sealed class MsalApp : IMsalApp
{
    private readonly IPublicClientApplication app;
    private readonly CacheBinding binding;

    public MsalApp(string cachePath, string clientId, string tenant, HttpClient http)
    {
        app = PublicClientApplicationBuilder.Create(clientId)
            .WithAuthority($"https://login.microsoftonline.com/{tenant}")
            // Without this MSAL.NET files tokens under login.windows.net, its preferred alias from instance discovery,
            // while MSAL Python files them under login.microsoftonline.com. Each can read the other's, but the shared
            // file then holds two of everything and neither reuses the other's access tokens. Off, the cache uses the
            // authority's own host, as Python does, and there's one less call to login.microsoftonline.com.
            .WithInstanceDiscovery(false)
            .WithRedirectUri("http://localhost")          // the system browser, as MSAL Python does
            .WithHttpClientFactory(new Factory(http))     // IPv4 first and the 60-second timeout, for sign-in too
            .Build();
        binding = new CacheBinding(cachePath);
        binding.Bind(app.UserTokenCache);
    }

    public async Task<AccessToken?> SilentAsync(IReadOnlyList<string> scopes, CancellationToken cancel, bool forceRefresh = false)
    {
        var accounts = await app.GetAccountsAsync().ConfigureAwait(false);
        var account = accounts.FirstOrDefault();
        if (account is null)
            return null;
        try
        {
            var result = await app.AcquireTokenSilent(scopes, account).WithForceRefresh(forceRefresh).ExecuteAsync(cancel).ConfigureAwait(false);
            return new AccessToken(result.AccessToken, result.ExpiresOn);
        }
        catch (MsalUiRequiredException error)
        {
            // As Python's error dict: a scope never consented to, or an expired sign-in. What Microsoft said is kept,
            // so the message can say which (PermissionProblems).
            throw new SilentRefusedException(error.ErrorCode, error.Classification.ToString(), error.Message, error);
        }
    }

    public void Reload() => binding.Reload();

    public string DescribeCache() => TokenCacheFile.Describe(binding.Path);

    public async Task<AccessToken> InteractiveAsync(IReadOnlyList<string> scopes, string? loginHint, CancellationToken cancel)
    {
        var builder = app.AcquireTokenInteractive(scopes).WithUseEmbeddedWebView(false);
        if (!string.IsNullOrEmpty(loginHint))
            builder = builder.WithLoginHint(loginHint);
        var result = await builder.ExecuteAsync(cancel).ConfigureAwait(false);
        return new AccessToken(result.AccessToken, result.ExpiresOn);
    }

    private sealed class Factory(HttpClient http) : IMsalHttpClientFactory
    {
        public HttpClient GetHttpClient() => http;
    }
}

/// <summary>Keeps MSAL's in-memory cache and the file in step.
///
/// Python loads the file once per process and writes the whole cache back whenever it changed. This does the same,
/// with one difference: before each use it reloads the file if another program has replaced it since, so a
/// long-running .NET watcher picks up a refresh a Python tool made rather than writing back its older view.
///
/// A file that was there and has gone is waited for (up to 5 seconds), as a replace in flight, rather than read as
/// no sign-in (Dec 2026).</summary>
internal sealed class CacheBinding(string path, Action<TimeSpan>? sleep = null)
{
    /// <summary>How long a cache file that has vanished is waited for.</summary>
    internal static readonly TimeSpan VanishedWait = TimeSpan.FromSeconds(5);

    private (DateTime Written, long Length)? seen;
    private bool pending;   // a change not yet on disk because Windows held the file: written on the next change

    public string Path => path;

    /// <summary>Read the file again on the next use.</summary>
    public void Reload() => seen = null;

    public void Bind(ITokenCache cache)
    {
        cache.SetBeforeAccess(BeforeAccess);
        cache.SetAfterAccess(AfterAccess);
    }

    private void BeforeAccess(TokenCacheNotificationArgs args) => Load(args.TokenCache);

    /// <summary>The file into MSAL's cache, if it has changed since it was last seen.</summary>
    internal void Load(ITokenCacheSerializer cache)
    {
        var now = Stamp();
        var returned = false;
        if (now is null && seen is not null)
        {
            now = WaitForReturn();
            returned = now is not null;
        }
        // A file that vanished and came back was replaced, so it's read even if its time and length look the same:
        // a quick replace can keep both (the file system's clock ticks in milliseconds, and a cache's length rarely moves).
        if (now is null || (now == seen && !returned))
            return;
        var data = TokenCacheFile.Read(path);
        seen = now;
        if (data is not null)
            cache.DeserializeMsalV3(data, shouldClearExistingCache: !pending);
    }

    /// <summary>A file that was there and has gone: most likely mid-replace. Look again every quarter second for up to
    /// VanishedWait; null if it doesn't come back (what MSAL has in memory is kept, as before).</summary>
    private (DateTime, long)? WaitForReturn()
    {
        var wait = sleep ?? Thread.Sleep;
        var step = TimeSpan.FromMilliseconds(250);
        for (var waited = TimeSpan.Zero; waited < VanishedWait; waited += step)
        {
            wait(step);
            if (Stamp() is { } back)
                return back;
        }
        return null;
    }

    private void AfterAccess(TokenCacheNotificationArgs args)
    {
        if (!args.HasStateChanged && !pending)
            return;
        pending = !TokenCacheFile.Write(path, args.TokenCache.SerializeMsalV3());
        if (!pending)
            seen = Stamp();
    }

    private (DateTime, long)? Stamp()
    {
        var file = new FileInfo(path);
        return file.Exists ? (file.LastWriteTimeUtc, file.Length) : null;
    }
}
