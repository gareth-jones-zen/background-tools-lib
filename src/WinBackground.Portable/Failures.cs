namespace WinBackground;

/// <summary>Marks an exception as "a sign-in is needed": M365Graph's and PeopleFirstClient's SignInNeededException
/// carry it. <see cref="Transient.Is"/> counts it as transient, because just after waking or logging on the
/// network and Microsoft's single sign-on often aren't ready, and the same sign-in works a minute later. A tool's
/// own sign-in exception can carry it too.</summary>
public interface ISignInFailure
{
}

/// <summary>Marks an exception as "not ready yet, try again shortly": EdgeDevTools' EdgeLaunchException (Edge didn't
/// answer after starting, or its profile was still in use). <see cref="Transient.Is"/> counts it as transient.</summary>
public interface ITransientFailure
{
}

/// <summary>Marks an exception that may be "the service is throttling: slow down, nothing was done": M365Graph's
/// GraphRequestException carries it, with <see cref="Throttled"/> true for a 429 (Too Many Requests) and for a 503
/// with a Retry-After (Graph throttles with both). <see cref="Transient.Is"/> counts it as transient only when
/// <see cref="Throttled"/> is true, because every tool runs at once on a wake and Graph throttles the burst, and the
/// same call works a minute later. An interface with a property rather than a type, so WinBackground.Portable needs
/// no M365Graph and one exception type can say yes or no by its status.</summary>
public interface IThrottledFailure
{
    /// <summary>True when this failure is a throttle; false for any other failure of the same type.</summary>
    bool Throttled { get; }
}

/// <summary>Marks an exception as "a write that may have reached the other side": M365Graph's
/// GraphDeliveryUnknownException and PeopleFirstClient's PeopleFirstDeliveryUnknownException. <b>Never
/// transient</b>, whatever it wraps: a write that may have happened is never sent again.</summary>
public interface IDeliveryUnknown
{
}
