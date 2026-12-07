using System.Diagnostics;

namespace WinBackground;

/// <summary>How long this process has been running with the machine awake: a Stopwatch that doesn't count sleep
/// (4 Dec 2026). Task Scheduler's time limit doesn't count Modern Standby either, so this is the measure to set
/// against it; a Stopwatch kept counting while the laptop slept for 85 minutes in the middle of a run's retries, and
/// the run's guard then took it for a run about to be stopped and let a passing "no such host" fail it.
/// <para>How: a timer samples a monotonic clock every second and counts each step, but never more than
/// <see cref="MaxStep"/> of one: a longer step means the process wasn't running (the machine asleep, in standby or
/// hibernated), and the rest of it is counted as <see cref="Asleep"/>. Reading <see cref="Elapsed"/> takes a sample
/// too. It doesn't rely on which of Windows' clocks count which kind of sleep.</para>
/// <para>Off by at most <see cref="MaxStep"/> per sleep, counted as awake: the safe side for a time limit.</para></summary>
public sealed class AwakeClock : IDisposable
{
    /// <summary>The longest step counted as awake: a second's tick that took longer than this was asleep.</summary>
    public static readonly TimeSpan DefaultMaxStep = TimeSpan.FromSeconds(15);

    private readonly Func<TimeSpan> monotonic;
    private readonly Lock gate = new();
    private readonly Timer? timer;
    private TimeSpan last;
    private TimeSpan awake;
    private TimeSpan asleep;
    private int sleeps;

    /// <param name="monotonic">A clock that only moves forward (a Stopwatch's elapsed by default; tests give their own).</param>
    /// <param name="tick">How often a sample is taken; zero or less for none but those <see cref="Elapsed"/> takes (tests).</param>
    /// <param name="maxStep">The longest step counted as awake (<see cref="DefaultMaxStep"/>).</param>
    public AwakeClock(Func<TimeSpan>? monotonic = null, TimeSpan? tick = null, TimeSpan? maxStep = null)
    {
        if (monotonic is null)
        {
            var watch = Stopwatch.StartNew();
            monotonic = () => watch.Elapsed;
        }
        this.monotonic = monotonic;
        MaxStep = maxStep ?? DefaultMaxStep;
        last = monotonic();
        var every = tick ?? TimeSpan.FromSeconds(1);
        if (every > TimeSpan.Zero)
            timer = new Timer(static state => ((AwakeClock)state!).Sample(), this, every, every);
    }

    /// <summary>A clock started now, ticking every second.</summary>
    public static AwakeClock StartNew() => new();

    public TimeSpan MaxStep { get; }

    /// <summary>Time awake since the clock started.</summary>
    public TimeSpan Elapsed => Sample();

    /// <summary>Time asleep since the clock started (each long step less <see cref="MaxStep"/>).</summary>
    public TimeSpan Asleep
    {
        get
        {
            Sample();
            lock (gate)
                return asleep;
        }
    }

    /// <summary>How many times the clock has seen the machine asleep.</summary>
    public int Sleeps
    {
        get
        {
            Sample();
            lock (gate)
                return sleeps;
        }
    }

    /// <summary>For the end of a "took" line timed from <see cref="Elapsed"/> (7 Dec 2026): "" when the clock saw no
    /// sleep, else ", plus 35 h 31 min asleep" (", plus 31 min asleep" under an hour, ", plus 40 s asleep" under a
    /// minute; whole units, rounded down). A line with it is approximate: up to <see cref="MaxStep"/> of each sleep is
    /// counted as awake.</summary>
    public string AsleepNote() => AsleepNote(Asleep);

    /// <summary>The same note for a time asleep measured elsewhere (a tool's tests give their own).</summary>
    public static string AsleepNote(TimeSpan slept)
    {
        if (slept <= TimeSpan.Zero)
            return "";
        var hours = (long)slept.TotalHours;
        var text = hours > 0 ? $"{hours} h {slept.Minutes} min"
            : slept.Minutes > 0 ? $"{slept.Minutes} min"
            : $"{Math.Max(1, slept.Seconds)} s";
        return $", plus {text} asleep";
    }

    /// <summary>Count the step since the last sample; returns the time awake so far.</summary>
    internal TimeSpan Sample()
    {
        lock (gate)
        {
            var now = monotonic();
            var step = now - last;
            last = now;
            if (step <= TimeSpan.Zero)
                return awake;
            if (step > MaxStep)
            {
                awake += MaxStep;
                asleep += step - MaxStep;
                sleeps++;
            }
            else
            {
                awake += step;
            }
            return awake;
        }
    }

    public void Dispose() => timer?.Dispose();
}
