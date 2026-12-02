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

/// <summary>Marks an exception as "a write that may have reached the other side": M365Graph's
/// GraphDeliveryUnknownException and PeopleFirstClient's PeopleFirstDeliveryUnknownException. <b>Never
/// transient</b>, whatever it wraps: a write that may have happened is never sent again.</summary>
public interface IDeliveryUnknown
{
}
