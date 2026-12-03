using System.Net.Http;
using System.Net.Sockets;

namespace WinBackground;

/// <summary>Which kind of transient failure an exception is.</summary>
public enum TransientKind
{
    /// <summary>Not transient: retrying won't help, or mustn't happen.</summary>
    None,

    /// <summary>The network: a name that didn't resolve, a connection that didn't open, Edge's net::ERR_ errors for
    /// no network.</summary>
    Network,

    /// <summary>Something not ready yet (<see cref="ITransientFailure"/>): Edge didn't answer after starting.</summary>
    NotReady,

    /// <summary>A file another program had open: a sharing or lock violation, or access denied.</summary>
    FileLock,

    /// <summary>A sign-in that didn't go through (<see cref="ISignInFailure"/>).</summary>
    SignIn,

    /// <summary>The service throttled the request (<see cref="IThrottledFailure"/> with Throttled true): Graph's 429,
    /// or a 503 with a Retry-After.</summary>
    Throttled,
}

/// <summary>
/// Whether a failure is the kind that goes away by itself a minute later, as so many do just after a laptop wakes or
/// someone logs on: the network, Edge, a file lock, a sign-in. Used by <c>Settle</c> to retry those quietly in the
/// first minutes after a wake. A throttle from Graph counts too: every tool runs at once on a wake.
/// <para>The exception and everything inside it (inner exceptions, an AggregateException's list) are looked at, so a
/// tool's own wrapper round a network error still counts. <b>Never transient</b>: anything marked
/// <see cref="IDeliveryUnknown"/> anywhere in the chain (a write that may have reached Microsoft or People First is
/// never sent again), a cancellation, and everything not listed (a refusal from Graph, a settings error, a safety
/// stop, a bug).</para>
/// </summary>
public static class Transient
{
    /// <summary>Edge's error texts for "no network", as they appear in a failed navigation's message.</summary>
    public static readonly IReadOnlyList<string> EdgeNetworkErrors =
    [
        "net::ERR_INTERNET_DISCONNECTED",
        "net::ERR_NAME_NOT_RESOLVED",
        "net::ERR_NETWORK_CHANGED",
        "net::ERR_NETWORK_IO_SUSPENDED",
    ];

    private const int SharingViolation = unchecked((int)0x80070020), LockViolation = unchecked((int)0x80070021);

    /// <summary>True when the failure is transient: worth trying again shortly.</summary>
    public static bool Is(Exception? error) => Kind(error) != TransientKind.None;

    /// <summary>Which kind of transient failure it is; <see cref="TransientKind.None"/> when it isn't one.</summary>
    public static TransientKind Kind(Exception? error)
    {
        if (error is null)
            return TransientKind.None;
        var chain = Chain(error).ToList();
        if (chain.Any(e => e is IDeliveryUnknown))
            return TransientKind.None;
        if (error is OperationCanceledException)
            return TransientKind.None;
        foreach (var e in chain)
        {
            var kind = Own(e);
            if (kind != TransientKind.None)
                return kind;
        }
        return TransientKind.None;
    }

    /// <summary>The kind in words for a log line: "network", "not ready", "file lock", "sign-in", "throttled", or "".</summary>
    public static string Describe(TransientKind kind) => kind switch
    {
        TransientKind.Network => "network",
        TransientKind.NotReady => "not ready",
        TransientKind.FileLock => "file lock",
        TransientKind.SignIn => "sign-in",
        TransientKind.Throttled => "throttled",
        _ => "",
    };

    /// <summary>Windows' "in use by another process" (a sharing or lock violation) and "access denied".</summary>
    public static bool IsFileLock(Exception error) =>
        error is UnauthorizedAccessException || error is IOException { HResult: SharingViolation or LockViolation };

    private static TransientKind Own(Exception e)
    {
        if (e is ISignInFailure)
            return TransientKind.SignIn;
        if (e is ITransientFailure)
            return TransientKind.NotReady;
        if (e is IThrottledFailure { Throttled: true })
            return TransientKind.Throttled;
        if (e is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError })
            return TransientKind.Network;
        if (e is SocketException)
            return TransientKind.Network;
        if (IsFileLock(e))
            return TransientKind.FileLock;
        foreach (var text in EdgeNetworkErrors)
            if (e.Message.Contains(text, StringComparison.Ordinal))
                return TransientKind.Network;
        return TransientKind.None;
    }

    /// <summary>The exception, then everything inside it, depth first; at most 20, in case of a loop.</summary>
    private static IEnumerable<Exception> Chain(Exception error)
    {
        var pending = new Stack<Exception>();
        pending.Push(error);
        for (var n = 0; n < 20 && pending.Count > 0; n++)
        {
            var e = pending.Pop();
            yield return e;
            if (e is AggregateException aggregate)
            {
                for (var i = aggregate.InnerExceptions.Count - 1; i >= 0; i--)
                    pending.Push(aggregate.InnerExceptions[i]);
            }
            else if (e.InnerException is { } inner)
            {
                pending.Push(inner);
            }
        }
    }
}
