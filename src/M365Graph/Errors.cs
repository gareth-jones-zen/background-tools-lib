using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace M365Graph;

/// <summary>No usable sign-in for these scopes, and none can be done now (nobody at the console, or interactive
/// sign-in switched off). The message says how to sign in again; a tool can notify someone with it.
/// <see cref="Problem"/> says which kind of problem it is, when Microsoft said (not consented, needs an admin, the
/// sign-in expired): <see cref="PermissionProblems.Classify"/> or <see cref="GraphClient.ExplainAsync"/> turn it into
/// a message naming the permission and the fix. A sign-in failure (<see cref="WinBackground.ISignInFailure"/>), so
/// WinBackground's Settle holds it just after waking.</summary>
public sealed class SignInNeededException : Exception, WinBackground.ISignInFailure
{
    public SignInNeededException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }

    public SignInNeededException(string message, PermissionProblem problem, Exception? inner = null)
        : base(message, inner)
    {
        Problem = problem;
    }

    /// <summary>What Microsoft said was wrong, classified; null when nothing was said (no sign-in in the cache).</summary>
    public PermissionProblem? Problem { get; }
}

/// <summary>Graph answered with an error status that wasn't worth retrying, or kept failing. A throttle (a 429, or a
/// 503 with a Retry-After) is <see cref="Throttled"/>, which WinBackground's Settle holds just after waking
/// (<see cref="WinBackground.IThrottledFailure"/>); any other status isn't.</summary>
public sealed class GraphRequestException(HttpStatusCode status, string method, string url, string body, TimeSpan? retryAfter = null)
    : Exception($"Graph {(int)status} {status} for {method} {Shorten(url)}: {Shorten(body, 300)}"), WinBackground.IThrottledFailure
{
    private JsonObject? error;
    private bool parsed;

    public HttpStatusCode Status { get; } = status;
    public string Body { get; } = body;

    /// <summary>The wait Graph's Retry-After asked for on the last answer (a date given as the time until it, never
    /// below zero), uncapped; null when it sent none.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;

    /// <summary>Graph was throttling: a 429 (Too Many Requests), or a 503 that came with a Retry-After. Nothing was
    /// done, and the same call usually works a minute later.</summary>
    public bool Throttled => IsThrottle(Status, RetryAfter);

    /// <summary>Whether an answer is a throttle: a 429, or a 503 with a Retry-After.</summary>
    public static bool IsThrottle(HttpStatusCode status, TimeSpan? retryAfter) =>
        status == HttpStatusCode.TooManyRequests || status == HttpStatusCode.ServiceUnavailable && retryAfter is not null;

    /// <summary>The method and the url as sent.</summary>
    public string Method { get; } = method;
    public string Url { get; } = url;

    /// <summary>Graph's error code from the body ("ErrorAccessDenied", "Authorization_RequestDenied"), if it has one.</summary>
    public string? Code => Text("code");

    /// <summary>Graph's error message from the body, if it has one.</summary>
    public string? GraphMessage => Text("message");

    internal static string Shorten(string text, int length = 120) => text.Length <= length ? text : text[..length];

    private string? Text(string key)
    {
        if (!parsed)
        {
            parsed = true;
            try
            {
                error = JsonNode.Parse(Body) is JsonObject o ? o["error"] as JsonObject : null;
            }
            catch (JsonException)
            {
            }
        }
        return error?[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
    }
}
