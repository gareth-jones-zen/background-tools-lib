using System.Runtime.InteropServices;
using Tomlyn.Model;

namespace WinBackground;

/// <summary>What started the settling window: the machine waking, or this session's logon.</summary>
public enum SettleCause
{
    Wake,
    Logon,
}

/// <summary>When the settling window started (UTC) and why.</summary>
public sealed record SettleStart(DateTime Utc, SettleCause Cause)
{
    /// <summary>"waking" or "logging on", for a log line ("40 s after waking").</summary>
    public string Words => Cause == SettleCause.Wake ? "waking" : "logging on";
}

/// <summary>Where <see cref="Settling"/> learns of wakes and the logon. <see cref="SystemWakeSource"/> reads Windows;
/// tests give their own.</summary>
public interface IWakeSource
{
    /// <summary>The newest wake, in UTC; null when none is recorded. Throws when the record can't be read.</summary>
    DateTime? LastWakeUtc();

    /// <summary>This session's logon, in UTC; null when it isn't known.</summary>
    DateTime? LogonUtc();
}

/// <summary>
/// Whether the machine has only just woken (or someone has only just logged on), when the network, Edge and
/// Microsoft's single sign-on often aren't ready yet and a failure is likely to pass by itself.
/// <para><see cref="Since"/> is the later of <b>the last wake</b> (the newest System-log event among Kernel-Power 507
/// (leaving Modern Standby), Kernel-Power 107 (resume from sleep or hibernate) and Power-Troubleshooter 1) and
/// <b>this session's logon</b>. The System log is readable without admin rights and written for both Modern Standby
/// and ordinary sleep. An unlock isn't a separate signal: a wake is logged before the unlock, and a lock without
/// standby doesn't drop the network (a true unlock time is only in the Security log, which needs admin rights).</para>
/// <para><see cref="Within"/> is true while that was less than the window ago: <see cref="Window"/>, from a tool's
/// top-level <c>settle_minutes</c> setting (default 5; 0 turns it off). Answers are kept 30 seconds. <b>If the event
/// log can't be read</b>, <see cref="Since"/> is null, so a tool behaves exactly as it did before, and the log says
/// so once.</para>
/// </summary>
public sealed class Settling
{
    /// <summary>The window's default length, in minutes: every failure seen after a wake (Dec 2026) was within 90
    /// seconds of it, and the next run always worked.</summary>
    public const int DefaultMinutes = 5;

    /// <summary>The top-level setting a tool reads, usually from its base config.</summary>
    public const string SettingName = "settle_minutes";

    private static readonly Lazy<Settling> Machine = new(() => new Settling(new SystemWakeSource()));

    private readonly IWakeSource source;
    private readonly Func<DateTime> utcNow;
    private readonly TimeSpan cacheFor;
    private readonly Lock gate = new();
    private (DateTime At, SettleStart? Start)? cached;
    private bool unreadableLogged;

    /// <param name="source">Where wakes and the logon come from.</param>
    /// <param name="utcNow">"Now" in UTC; DateTime.UtcNow by default.</param>
    /// <param name="cacheFor">How long an answer is kept (30 seconds by default; zero for none).</param>
    public Settling(IWakeSource source, Func<DateTime>? utcNow = null, TimeSpan? cacheFor = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.source = source;
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        this.cacheFor = cacheFor ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>The machine's own: wakes from the System event log, the logon from Remote Desktop Services' session
    /// information. One per process.</summary>
    public static Settling Default => Machine.Value;

    /// <summary>The window for this process, used wherever none is given: set it once from the tool's settings
    /// (<see cref="Configure"/>). Five minutes until then; zero turns settling off.</summary>
    public static TimeSpan Window { get; set; } = TimeSpan.FromMinutes(DefaultMinutes);

    /// <summary><c>settle_minutes</c> from a tool's top-level settings (merged with its base): a whole number from 0
    /// to 60; <see cref="DefaultMinutes"/> when absent. Throws FormatException naming <paramref name="where"/>.</summary>
    public static int MinutesFrom(TomlTable? settings, string where = "settings")
    {
        if (settings is null || !settings.TryGetValue(SettingName, out var value))
            return DefaultMinutes;
        if (value is not long n || n < 0 || n > 60)
            throw new FormatException($"{where}: {SettingName} should be a whole number of minutes from 0 to 60 (0 turns it off).");
        return (int)n;
    }

    /// <summary>Set <see cref="Window"/> from a tool's top-level settings (<see cref="MinutesFrom"/>).</summary>
    public static void Configure(TomlTable? settings, string where = "settings") =>
        Window = TimeSpan.FromMinutes(MinutesFrom(settings, where));

    /// <summary>"Now", from this instance's clock.</summary>
    public DateTime UtcNow => utcNow();

    /// <summary>When the window started and why: the later of the last wake and the logon. Null when the event log
    /// can't be read (said once through <paramref name="log"/>), or nothing is known.</summary>
    public SettleStart? Last(Action<string>? log = null)
    {
        var now = utcNow();
        lock (gate)
        {
            if (cached is { } c && now - c.At < cacheFor && now >= c.At)
                return c.Start;
        }
        SettleStart? start;
        try
        {
            var wake = source.LastWakeUtc();
            DateTime? logon;
            try
            {
                logon = source.LogonUtc();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                logon = null;
            }
            start = (wake, logon) switch
            {
                ({ } w, { } l) => l > w ? new SettleStart(l, SettleCause.Logon) : new SettleStart(w, SettleCause.Wake),
                ({ } w, null) => new SettleStart(w, SettleCause.Wake),
                (null, { } l) => new SettleStart(l, SettleCause.Logon),
                _ => null,
            };
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            start = null;
            bool first;
            lock (gate)
            {
                first = !unreadableLogged;
                unreadableLogged = true;
            }
            if (first)
                log?.Invoke($"settle: the System event log can't be read ({error.GetType().Name}: {error.Message}), " +
                            "so a failure just after waking notifies at once, as before");
        }
        lock (gate)
            cached = (now, start);
        return start;
    }

    /// <summary>When the window started (UTC): the later of the last wake and the logon; null when unknown.</summary>
    public DateTime? Since(Action<string>? log = null) => Last(log)?.Utc;

    /// <summary>True while the last wake or the logon was less than <paramref name="window"/> ago
    /// (<see cref="Window"/> when null). False when it's unknown, or the window is zero.</summary>
    public bool Within(TimeSpan? window = null, Action<string>? log = null) => Ends(window, log) is { } end && utcNow() < end;

    /// <summary>When the current window ends (UTC), or null when there's no window now: none known, zero, or passed.</summary>
    public DateTime? Ends(TimeSpan? window = null, Action<string>? log = null)
    {
        var length = window ?? Window;
        if (length <= TimeSpan.Zero || Last(log) is not { } start)
            return null;
        var now = utcNow();
        var end = start.Utc + length;
        // A start in the future is a clock correction after hibernate: count it as just now, never as hours ahead.
        if (start.Utc > now + length)
            return null;
        return now < end ? end : null;
    }
}

/// <summary>Windows' own record of wakes (the System event log, newest first, one event) and of this session's
/// logon (WTSQuerySessionInformation, WTSSessionInfoEx). P/Invoke only, so Native AOT is fine; UTC throughout,
/// because the clock jumps after hibernate.</summary>
public sealed partial class SystemWakeSource : IWakeSource
{
    /// <summary>The events that mean "woke": leaving Modern Standby, resuming from sleep or hibernate.</summary>
    public const string Query =
        "*[System[(Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=507 or EventID=107))" +
        " or (Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1)]]";

    private const int EvtQueryChannelPath = 0x1, EvtQueryReverseDirection = 0x200;
    private const int EvtRenderContextSystem = 1, EvtRenderEventValues = 0;
    private const int EvtSystemTimeCreated = 8, EvtVarTypeFileTime = 17, EvtVariantSize = 16;
    private const int ErrorNoMoreItems = 259, ErrorInsufficientBuffer = 122;
    private const int WtsCurrentSession = -1, WtsSessionInfoEx = 25;
    private const int LogonTimeOffset = 168;   // WTSINFOEXW: Level, then (8-aligned) WTSINFOEX_LEVEL1_W's LogonTime at 160

    public DateTime? LastWakeUtc()
    {
        var results = EvtQuery(0, "System", Query, EvtQueryChannelPath | EvtQueryReverseDirection);
        if (results == 0)
            throw new IOException($"Couldn't query the System event log (error {Marshal.GetLastPInvokeError()}).");
        try
        {
            if (!EvtNext(results, 1, out var evt, 1000, 0, out var returned))
            {
                var code = Marshal.GetLastPInvokeError();
                if (code == ErrorNoMoreItems)
                    return null;
                throw new IOException($"Couldn't read the System event log (error {code}).");
            }
            if (returned == 0)
                return null;
            try
            {
                return TimeCreated(evt);
            }
            finally
            {
                EvtClose(evt);
            }
        }
        finally
        {
            EvtClose(results);
        }
    }

    public DateTime? LogonUtc()
    {
        if (!WTSQuerySessionInformationW(0, WtsCurrentSession, WtsSessionInfoEx, out var buffer, out var bytes) || buffer == 0)
            return null;
        try
        {
            if (bytes < LogonTimeOffset + 8 || Marshal.ReadInt32(buffer) != 1)   // Level 1 is the only one Windows has
                return null;
            var ticks = Marshal.ReadInt64(buffer, LogonTimeOffset);
            return ticks > 0 ? DateTime.FromFileTimeUtc(ticks) : null;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private static DateTime? TimeCreated(nint evt)
    {
        var context = EvtCreateRenderContext(0, 0, EvtRenderContextSystem);
        if (context == 0)
            throw new IOException($"Couldn't read an event (error {Marshal.GetLastPInvokeError()}).");
        try
        {
            EvtRender(context, evt, EvtRenderEventValues, 0, 0, out var needed, out _);
            if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer || needed <= 0)
                throw new IOException($"Couldn't read an event (error {Marshal.GetLastPInvokeError()}).");
            var buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!EvtRender(context, evt, EvtRenderEventValues, needed, buffer, out _, out var count))
                    throw new IOException($"Couldn't read an event (error {Marshal.GetLastPInvokeError()}).");
                if (count <= EvtSystemTimeCreated)
                    return null;
                var at = EvtSystemTimeCreated * EvtVariantSize;
                if (Marshal.ReadInt32(buffer, at + 12) != EvtVarTypeFileTime)
                    return null;
                return DateTime.FromFileTimeUtc(Marshal.ReadInt64(buffer, at));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            EvtClose(context);
        }
    }

    [LibraryImport("wevtapi.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint EvtQuery(nint session, string path, string query, int flags);

    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtNext(nint resultSet, int eventsSize, out nint events, int timeout, int flags, out int returned);

    [LibraryImport("wevtapi.dll", SetLastError = true)]
    private static partial nint EvtCreateRenderContext(int valuePathsCount, nint valuePaths, int flags);

    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtRender(nint context, nint fragment, int flags, int bufferSize, nint buffer, out int bufferUsed, out int propertyCount);

    [LibraryImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtClose(nint handle);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformationW(nint server, int sessionId, int infoClass, out nint buffer, out int bytes);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(nint memory);
}
