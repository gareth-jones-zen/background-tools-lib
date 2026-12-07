namespace WinBackground.Tests;

/// <summary>A run that slept partway through its retries isn't failed for it (4 Dec 2026): AwakeClock doesn't count
/// sleep, SettleOptions.ForRun's guard uses it, and Settle settles again from a wake during the retries. The case: a
/// run started in a battery-budget blip at 18:05:51 on 3 Dec, failed, slept 85 minutes in its 15-second wait, and on
/// waking got "no such host" and was notified as failed.</summary>
public class AwakeSettleTests
{
    private static readonly DateTime Blip = new(2026, 12, 3, 18, 5, 51, DateTimeKind.Utc);

    private sealed class Wakes : IWakeSource
    {
        public DateTime? Wake { get; set; }

        public DateTime? LastWakeUtc() => Wake;

        public DateTime? LogonUtc() => null;
    }

    private sealed class NoSuchHost() : Exception("No such host is known. (login.microsoftonline.com:443)"), ITransientFailure;

    /// <summary>The wall clock and the time awake: a wait moves both on, and a sleep (queued for a wait) only the wall
    /// clock, and may log a wake.</summary>
    private sealed class Machine(Wakes wakes)
    {
        public DateTime Now { get; set; } = Blip.AddSeconds(4);
        public TimeSpan Awake { get; private set; }
        public Queue<(TimeSpan Asleep, bool Logged)> Sleeps { get; } = new();

        public void Work(TimeSpan time)
        {
            Now += time;
            Awake += time;
        }

        public Task Delay(TimeSpan wait, CancellationToken cancel)
        {
            if (Sleeps.TryDequeue(out var sleep))
            {
                Now += sleep.Asleep;
                if (sleep.Logged)
                    wakes.Wake = Now;
            }
            Work(wait);
            return Task.CompletedTask;
        }
    }

    private static (Machine, Settling) Make()
    {
        var wakes = new Wakes { Wake = Blip };
        var machine = new Machine(wakes);
        return (machine, new Settling(wakes, () => machine.Now, TimeSpan.Zero));
    }

    private static SettleOptions Run(Machine machine, Settling settling, Func<TimeSpan>? elapsed = null, TimeSpan? retryEvery = null)
    {
        var run = SettleOptions.ForRun(TimeSpan.FromMinutes(5), "run", elapsed ?? (() => machine.Awake), settling, machine.Delay);
        return new SettleOptions
        {
            What = run.What, Settling = run.Settling, Delay = run.Delay, Classify = run.Classify, Window = TimeSpan.FromMinutes(5),
            RetryEvery = retryEvery ?? run.RetryEvery,
        };
    }

    [Fact]
    public void The_awake_clock_counts_each_step_but_not_a_sleep()
    {
        var now = TimeSpan.Zero;
        using var clock = new AwakeClock(() => now, tick: TimeSpan.Zero);
        for (var i = 0; i < 10; i++)
        {
            now += TimeSpan.FromSeconds(1);
            clock.Sample();
        }
        Assert.Equal(TimeSpan.FromSeconds(10), clock.Elapsed);
        now += TimeSpan.FromMinutes(85);
        Assert.Equal(TimeSpan.FromSeconds(25), clock.Elapsed);
        Assert.Equal(TimeSpan.FromMinutes(85) - AwakeClock.DefaultMaxStep, clock.Asleep);
        Assert.Equal(1, clock.Sleeps);
        now += TimeSpan.FromSeconds(3);
        Assert.Equal(TimeSpan.FromSeconds(28), clock.Elapsed);
        now -= TimeSpan.FromSeconds(1);   // never backwards
        Assert.Equal(TimeSpan.FromSeconds(28), clock.Elapsed);
    }

    [Fact]
    public void The_asleep_note_is_empty_with_no_sleep_and_says_how_long_with_one_or_two()
    {
        var now = TimeSpan.Zero;
        using var clock = new AwakeClock(() => now, tick: TimeSpan.Zero);
        now += TimeSpan.FromSeconds(12.4);
        Assert.Equal(TimeSpan.FromSeconds(12.4), clock.Elapsed);
        Assert.Equal("", clock.AsleepNote());   // no sleep: a done line reads as it always did

        now += new TimeSpan(35, 31, 40) + AwakeClock.DefaultMaxStep;   // one sleep
        Assert.Equal(", plus 35 h 31 min asleep", clock.AsleepNote());
        Assert.Equal(TimeSpan.FromSeconds(27.4), clock.Elapsed);        // 15 s of the sleep counted as awake

        now += TimeSpan.FromSeconds(3);
        clock.Sample();
        now += TimeSpan.FromMinutes(29) + AwakeClock.DefaultMaxStep;   // a second sleep adds to the first
        Assert.Equal(", plus 36 h 0 min asleep", clock.AsleepNote());
        Assert.Equal(2, clock.Sleeps);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(-5, "")]
    [InlineData(0.4, ", plus 1 s asleep")]
    [InlineData(40, ", plus 40 s asleep")]
    [InlineData(60, ", plus 1 min asleep")]
    [InlineData(31 * 60 + 59, ", plus 31 min asleep")]
    [InlineData(3600, ", plus 1 h 0 min asleep")]
    [InlineData(127908, ", plus 35 h 31 min asleep")]
    [InlineData(4 * 86400 + 7200 + 120, ", plus 98 h 2 min asleep")]
    public void The_asleep_note_for_a_time(double seconds, string note) =>
        Assert.Equal(note, AwakeClock.AsleepNote(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public async Task The_real_clock_ticks_by_itself()
    {
        using var clock = AwakeClock.StartNew();
        await Task.Delay(1300);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.Zero, clock.Asleep);
        Assert.Equal(0, clock.Sleeps);
    }

    [Fact]
    public async Task A_run_that_slept_85_minutes_mid_retry_is_settled_from_the_new_wake_not_failed()
    {
        var (machine, settling) = Make();
        machine.Sleeps.Enqueue((TimeSpan.FromMinutes(85), true));
        var log = new List<string>();
        var tries = 0;
        var result = await Settle.RunAsync(() =>
        {
            machine.Work(TimeSpan.FromSeconds(1));
            return ++tries <= 2 ? throw new NoSuchHost() : Task.FromResult("done");
        }, log.Add, Run(machine, settling));
        Assert.Equal("done", result);
        Assert.Equal(3, tries);
        Assert.Contains(log, line => line.StartsWith("settle: the machine slept during the retries and woke at", StringComparison.Ordinal));
        Assert.Contains(log, line => line.StartsWith("settle: run worked on try 3", StringComparison.Ordinal));
        Assert.DoesNotContain(log, line => line.Contains("notifying", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_old_guard_with_sleep_counted_as_run_time_failed_it()
    {
        // As the tools' RunSettle did with a Stopwatch: the 85 minutes count, so the try on waking isn't held.
        var (machine, settling) = Make();
        machine.Sleeps.Enqueue((TimeSpan.FromMinutes(85), true));
        var started = machine.Now;
        var tries = 0;
        await Assert.ThrowsAsync<NoSuchHost>(() => Settle.RunAsync<string>(() =>
        {
            machine.Work(TimeSpan.FromSeconds(1));
            tries++;
            throw new NoSuchHost();
        }, null, Run(machine, settling, () => machine.Now - started)));
        Assert.Equal(2, tries);
    }

    [Fact]
    public async Task A_wait_that_overran_by_minutes_counts_as_a_wake_when_the_log_has_none()
    {
        var (machine, settling) = Make();
        machine.Sleeps.Enqueue((TimeSpan.FromMinutes(85), false));
        var log = new List<string>();
        var tries = 0;
        var result = await Settle.RunAsync(() =>
        {
            machine.Work(TimeSpan.FromSeconds(1));
            return ++tries <= 3 ? throw new NoSuchHost() : Task.FromResult(1);
        }, log.Add, Run(machine, settling));
        Assert.Equal(1, result);
        Assert.Contains(log, line => line.StartsWith("settle: the machine slept during the retries", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Still_failing_after_the_new_wake_is_notified_as_usual_with_its_note()
    {
        var (machine, settling) = Make();
        machine.Sleeps.Enqueue((TimeSpan.FromMinutes(85), true));
        var log = new List<string>();
        var error = await Assert.ThrowsAsync<NoSuchHost>(() => Settle.RunAsync<int>(() =>
        {
            machine.Work(TimeSpan.FromSeconds(1));
            throw new NoSuchHost();
        }, log.Add, Run(machine, settling, retryEvery: TimeSpan.FromSeconds(20))));
        Assert.StartsWith(" (also failing since", Settle.Note(error), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wait_a_little_long_is_not_a_wake()
    {
        var (machine, settling) = Make();
        machine.Now = Blip.AddMinutes(4).AddSeconds(40);
        machine.Sleeps.Enqueue((TimeSpan.FromSeconds(90), false));
        var tries = 0;
        await Assert.ThrowsAsync<NoSuchHost>(() => Settle.RunAsync<int>(() =>
        {
            tries++;
            throw new NoSuchHost();
        }, null, Run(machine, settling)));
        Assert.Equal(2, tries);
    }

    [Fact]
    public async Task The_guard_still_stops_holding_near_the_task_limit_in_time_awake()
    {
        var (machine, settling) = Make();
        var tries = 0;
        await Assert.ThrowsAsync<NoSuchHost>(() => Settle.RunAsync<int>(() =>
        {
            tries++;
            throw new NoSuchHost();
        }, null, Run(machine, settling, () => TimeSpan.FromMinutes(2.6))));
        Assert.Equal(1, tries);
        Assert.Equal(TimeSpan.FromMinutes(2), SettleOptions.LastTryReserve);
    }
}
