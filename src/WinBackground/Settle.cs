using System.Globalization;

namespace WinBackground;

/// <summary>How <see cref="Settle"/> retries. Everything has a default.</summary>
public sealed class SettleOptions
{
    /// <summary>Where wakes and the logon come from; <see cref="Settling.Default"/> when null.</summary>
    public Settling? Settling { get; init; }

    /// <summary>The window after a wake or logon; <see cref="WinBackground.Settling.Window"/> (from settle_minutes)
    /// when null.</summary>
    public TimeSpan? Window { get; init; }

    /// <summary>The wait before the first retry.</summary>
    public TimeSpan FirstRetry { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>The wait before each later retry.</summary>
    public TimeSpan RetryEvery { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Which failures are held: <see cref="Transient.Kind"/> when null. Return <see cref="TransientKind.None"/>
    /// for one that isn't.</summary>
    public Func<Exception, TransientKind>? Classify { get; init; }

    /// <summary>What's being run, for the log ("sync", "People First read"); "run" when null.</summary>
    public string? What { get; init; }

    /// <summary>The wait between tries; Task.Delay when null (tests record it instead).</summary>
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }

    /// <summary>A wait that ran on this much past what was asked was spent asleep: the machine woke at its end, so a
    /// failure after it is settled from then, as after any wake. Default 2 minutes.</summary>
    public TimeSpan Overslept { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The time Task Scheduler's limit leaves the last try (and its notification): <see cref="ForRun"/> holds
    /// nothing once this little is left.</summary>
    public static readonly TimeSpan LastTryReserve = TimeSpan.FromMinutes(2);

    /// <summary>The options for a scheduled run that Task Scheduler stops after <paramref name="taskLimit"/> (4 Dec
    /// 2026; the tools' own RunSettle until then): no failure is held once the run has been going for
    /// <see cref="LastTryReserve"/> less than the limit (less the next wait), so the last try and its notification
    /// finish before the run is stopped. <b>Time asleep doesn't count</b> (<see cref="AwakeClock"/>, started here): a
    /// run that slept 85 minutes in the middle of its retries (3 Dec 2026) was taken for one about to be stopped, and a
    /// passing "no such host" on waking was notified and counted. Task Scheduler's own limit isn't reliable across
    /// sleep either way: on 4 Dec 2026 seven runs were stopped during standby, while on 5-6 Dec a frozen run was never
    /// stopped.</summary>
    /// <param name="elapsed">The run's time so far; an <see cref="AwakeClock"/> started now when null (tests give their own).</param>
    public static SettleOptions ForRun(TimeSpan taskLimit, string? what = "run", Func<TimeSpan>? elapsed = null, Settling? settling = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (elapsed is null)
        {
            var clock = AwakeClock.StartNew();
            elapsed = () => clock.Elapsed;
        }
        var budget = taskLimit - LastTryReserve;
        var retryEvery = new SettleOptions().RetryEvery;
        return new SettleOptions
        {
            What = what,
            Settling = settling,
            Delay = delay,
            Classify = error => elapsed() + retryEvery <= budget ? Transient.Kind(error) : TransientKind.None,
        };
    }
}

/// <summary>
/// A failure just after the machine wakes (or someone logs on) is retried quietly, and notified only if it's still
/// failing once the first minutes have passed. Five false alarms in a week (Dec 2026) came from runs that started as
/// a laptop woke, before the network and Microsoft's single sign-on were ready; every next run worked.
/// <para><b>A scheduled job</b> wraps its work in <see cref="RunAsync{T}"/> (or <see cref="Run{T}"/>): a transient
/// failure (<see cref="Transient"/>) inside the window (<see cref="Settling"/>, five minutes from the wake or logon)
/// is logged as held, not thrown, and tried again <b>after 15 seconds, then every 30 seconds</b>, until it works or
/// the window has passed. <b>The first try that fails after the window is the last</b>: its exception is thrown
/// unchanged (same type, same stack), so the tool notifies as it always did, and <see cref="Note"/> gives the words
/// to add: " (also failing since 08:44, just after waking)". Nothing is stored: the retry happens in the same run,
/// so it works for a daily job too. A failure that isn't transient, or comes outside the window, is thrown at once,
/// exactly as before.</para>
/// <para><b>A watcher</b> wraps each pass the same way (it then retries inside its loop while settling), or asks
/// <see cref="Hold"/> whether to hold one failure and leaves it to its next pass.</para>
/// <para><b>Worst case for a real failure</b>: about five minutes after a wake, plus the last try; at once at any
/// other time.</para>
/// </summary>
public static class Settle
{
    /// <summary>The key in <see cref="Exception.Data"/> that carries <see cref="Note"/>'s text.</summary>
    public const string NoteKey = "WinBackground.Settle.Note";

    /// <summary>Run <paramref name="run"/>, retrying a transient failure inside the settling window (see the class).
    /// Each held failure, and the try that worked, is one line in <paramref name="log"/>.</summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> run, Action<string>? log, SettleOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        options ??= new SettleOptions();
        var settling = options.Settling ?? Settling.Default;
        var window = options.Window ?? Settling.Window;
        var classify = options.Classify ?? Transient.Kind;
        var delay = options.Delay ?? Task.Delay;
        var what = string.IsNullOrWhiteSpace(options.What) ? "run" : options.What;
        SettleStart? start = null;
        DateTime? end = null, firstFailure = null, wokeAfterWait = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var result = await run().ConfigureAwait(false);
                if (attempt > 1 && start is not null)
                    log?.Invoke($"settle: {what} worked on try {attempt}, {Ago(settling.UtcNow - start.Utc)} after {start.Words}");
                return result;
            }
            catch (Exception error) when (!(error is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                var now = settling.UtcNow;
                var kind = classify(error);
                if (kind == TransientKind.None)
                {
                    Annotate(error, firstFailure, start);
                    throw;
                }
                if (firstFailure is null)
                {
                    start = settling.Last(log);
                    end = settling.Ends(window, log);
                }
                else if (end is not { } was || now >= was)
                {
                    // Asleep during the retries (4 Dec 2026): the machine woke again since this window began (the
                    // System log says so, or the last wait overran by minutes), so this failure comes just after a
                    // wake too, and is settled from that one.
                    SettleStart? newStart = null;
                    DateTime? ends = null;
                    var latest = settling.Last(log);
                    if (latest is not null && (start is null || latest.Utc > start.Utc) && settling.Ends(window, log) is { } logged)
                        (newStart, ends) = (latest, logged);
                    else if (wokeAfterWait is { } woke && window > TimeSpan.Zero && now < woke + window)
                        (newStart, ends) = (new SettleStart(woke, SettleCause.Wake), woke + window);
                    if (newStart is not null)
                    {
                        log?.Invoke($"settle: the machine slept during the retries and woke at {Local(newStart.Utc)}; " +
                                    $"settling {what} again from then");
                        start = newStart;
                        end = ends;
                    }
                }
                wokeAfterWait = null;
                if (start is null || end is not { } until || now >= until)
                {
                    if (firstFailure is not null)
                    {
                        Annotate(error, firstFailure, start);
                        log?.Invoke($"settle: {what} still failing after the first {Minutes(window)} after {start?.Words}; notifying as usual");
                    }
                    throw;
                }
                firstFailure ??= now;
                var wait = attempt == 1 ? options.FirstRetry : options.RetryEvery;
                log?.Invoke($"settle: held, not notified: {what} failed {Ago(now - start.Utc)} after {start.Words} " +
                            $"({Transient.Describe(kind)}: {Short(error)}); trying again at {Local(now + wait)}, " +
                            $"notified only if still failing after {Local(until)}");
                await delay(wait, cancellationToken).ConfigureAwait(false);
                var after = settling.UtcNow;
                if (after - now > wait + options.Overslept)
                    wokeAfterWait = after;
            }
        }
    }

    /// <summary><see cref="RunAsync{T}"/> for work that returns nothing.</summary>
    public static Task RunAsync(Func<Task> run, Action<string>? log, SettleOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        return RunAsync(async () =>
        {
            await run().ConfigureAwait(false);
            return true;
        }, log, options, cancellationToken);
    }

    /// <summary><see cref="RunAsync{T}"/> for synchronous work (the waits block the thread).</summary>
    public static T Run<T>(Func<T> run, Action<string>? log, SettleOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        return RunAsync(() => Task.FromResult(run()), log, options).GetAwaiter().GetResult();
    }

    /// <summary><see cref="Run{T}"/> for synchronous work that returns nothing.</summary>
    public static void Run(Action run, Action<string>? log, SettleOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        Run(() =>
        {
            run();
            return true;
        }, log, options);
    }

    /// <summary>For a watcher that keeps its own loop: true when this failure is transient and inside the settling
    /// window, so it's logged as held (one line through <paramref name="log"/>) and not notified or counted; its next
    /// pass decides. False otherwise: handle it as before.</summary>
    public static bool Hold(Exception error, Action<string>? log = null, SettleOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        options ??= new SettleOptions();
        var settling = options.Settling ?? Settling.Default;
        var kind = (options.Classify ?? Transient.Kind)(error);
        if (kind == TransientKind.None)
            return false;
        var start = settling.Last(log);
        if (start is null || settling.Ends(options.Window ?? Settling.Window, log) is not { } until)
            return false;
        var what = string.IsNullOrWhiteSpace(options.What) ? "pass" : options.What;
        log?.Invoke($"settle: held, not notified: {what} failed {Ago(settling.UtcNow - start.Utc)} after {start.Words} " +
                    $"({Transient.Describe(kind)}: {Short(error)}); notified only if still failing after {Local(until)}");
        return true;
    }

    /// <summary>The words to add to a notification or log line for a failure that was held first: " (also failing
    /// since 08:44, just after waking)"; "" for any other failure.</summary>
    public static string Note(Exception? error) =>
        error?.Data[NoteKey] is string note ? note : "";

    private static void Annotate(Exception error, DateTime? firstFailure, SettleStart? start)
    {
        if (firstFailure is not { } first || start is null)
            return;
        try
        {
            error.Data[NoteKey] = $" (also failing since {first.ToLocalTime():HH:mm}, just after {start.Words})";
        }
        catch (Exception problem) when (problem is ArgumentException or NotSupportedException)
        {
            // An exception whose Data can't take it: the note is left out, nothing else changes.
        }
    }

    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Ago(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
            span = TimeSpan.Zero;
        return span.TotalSeconds < 90
            ? $"{span.TotalSeconds:0} s"
            : $"{(int)span.TotalMinutes} min {span.Seconds} s";
    }

    private static string Minutes(TimeSpan window) =>
        window.TotalMinutes == 1 ? "minute" : $"{window.TotalMinutes:0.#} minutes";

    private static string Short(Exception error)
    {
        var line = error.Message.Split('\n')[0].Trim();
        if (line.Length > 200)
            line = line[..200];
        return $"{error.GetType().Name}: {line}";
    }
}
