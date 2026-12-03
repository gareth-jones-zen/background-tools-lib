using System.Net.Http;
using System.Net.Sockets;

using Tomlyn.Model;

namespace WinBackground.Tests;

/// <summary>Quieter notifications (Dec 2026): Settling with a fake event source (no event-log dependency), Transient
/// over the failures seen in the tools' logs, Settle's retries on a fake clock, AtomicFile, FailureText and the
/// notification record.</summary>
public class QuietTests : IDisposable
{
    private static readonly DateTime Wake = new(2026, 12, 2, 8, 44, 0, DateTimeKind.Utc);
    private readonly string folder = Path.Combine(Path.GetTempPath(), "wb-quiet-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    private sealed class FakeWakes : IWakeSource
    {
        public DateTime? Wake { get; set; }
        public DateTime? Logon { get; set; }
        public Exception? Unreadable { get; set; }
        public int Reads { get; private set; }

        public DateTime? LastWakeUtc()
        {
            Reads++;
            if (Unreadable is not null)
                throw Unreadable;
            return Wake;
        }

        public DateTime? LogonUtc() => Logon;
    }

    private sealed class SignInFailed(string message) : Exception(message), ISignInFailure;

    private sealed class NotReady(string message) : Exception(message), ITransientFailure;

    private sealed class MayHaveGone(string message, Exception inner) : Exception(message, inner), IDeliveryUnknown;

    private sealed class Throttle(bool throttled) : Exception("throttled? " + throttled), IThrottledFailure
    {
        public bool Throttled { get; } = throttled;
    }

    private static M365Graph.GraphRequestException Graph429() =>
        new(System.Net.HttpStatusCode.TooManyRequests, "GET", "https://graph.microsoft.com/v1.0/me/calendarView",
            "{\"error\":{\"code\":\"ApplicationThrottled\"}}");

    /// <summary>A clock that moves on by each wait Settle asks for, and records the waits.</summary>
    private sealed class Clock(DateTime start)
    {
        public DateTime Now { get; set; } = start;
        public List<TimeSpan> Waits { get; } = [];

        public Task Delay(TimeSpan wait, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            Waits.Add(wait);
            Now += wait;
            return Task.CompletedTask;
        }
    }

    private static (Settling, FakeWakes) Make(Clock clock, DateTime? wake, DateTime? logon = null)
    {
        var source = new FakeWakes { Wake = wake, Logon = logon };
        return (new Settling(source, () => clock.Now, TimeSpan.Zero), source);
    }

    private static SettleOptions Options(Settling settling, Clock clock) => new()
    {
        Settling = settling,
        Window = TimeSpan.FromMinutes(5),
        Delay = clock.Delay,
        What = "sync",
    };

    // ---- Settling -------------------------------------------------------------------------------------

    [Fact]
    public void No_wake_and_no_logon_is_never_settling()
    {
        var clock = new Clock(Wake);
        var (settling, _) = Make(clock, null);
        Assert.Null(settling.Since());
        Assert.False(settling.Within(TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void A_wake_two_minutes_ago_is_settling_and_twenty_minutes_ago_is_not()
    {
        var clock = new Clock(Wake.AddMinutes(2));
        var (settling, _) = Make(clock, Wake);
        Assert.Equal(Wake, settling.Since());
        Assert.Equal(SettleCause.Wake, settling.Last()!.Cause);
        Assert.True(settling.Within(TimeSpan.FromMinutes(5)));
        Assert.Equal(Wake.AddMinutes(5), settling.Ends(TimeSpan.FromMinutes(5)));
        clock.Now = Wake.AddMinutes(20);
        Assert.False(settling.Within(TimeSpan.FromMinutes(5)));
        Assert.Null(settling.Ends(TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void A_logon_after_the_wake_starts_the_window()
    {
        var clock = new Clock(Wake.AddMinutes(21));
        var (settling, _) = Make(clock, Wake, logon: Wake.AddMinutes(20));
        Assert.Equal(new SettleStart(Wake.AddMinutes(20), SettleCause.Logon), settling.Last());
        Assert.Equal("logging on", settling.Last()!.Words);
        Assert.True(settling.Within(TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void A_zero_window_is_never_settling()
    {
        var clock = new Clock(Wake.AddSeconds(10));
        var (settling, _) = Make(clock, Wake);
        Assert.False(settling.Within(TimeSpan.Zero));
    }

    [Fact]
    public void An_unreadable_event_log_is_no_window_and_said_once()
    {
        var clock = new Clock(Wake.AddSeconds(10));
        var source = new FakeWakes { Wake = Wake, Logon = Wake, Unreadable = new UnauthorizedAccessException("no") };
        var settling = new Settling(source, () => clock.Now, TimeSpan.Zero);
        var log = new List<string>();
        Assert.Null(settling.Since(log.Add));
        Assert.False(settling.Within(TimeSpan.FromMinutes(5), log.Add));
        Assert.Single(log);
        Assert.Contains("can't be read", log[0]);
    }

    [Fact]
    public void Answers_are_kept_thirty_seconds()
    {
        var clock = new Clock(Wake.AddSeconds(10));
        var source = new FakeWakes { Wake = Wake };
        var settling = new Settling(source, () => clock.Now);
        settling.Since();
        clock.Now += TimeSpan.FromSeconds(20);
        settling.Since();
        Assert.Equal(1, source.Reads);
        clock.Now += TimeSpan.FromSeconds(15);
        settling.Since();
        Assert.Equal(2, source.Reads);
    }

    [Theory]
    [InlineData("", 5)]
    [InlineData("settle_minutes = 10", 10)]
    [InlineData("settle_minutes = 0", 0)]
    public void Settle_minutes_is_read_from_the_settings(string toml, int minutes) =>
        Assert.Equal(minutes, Settling.MinutesFrom(PyCompat.PyToml.Read(toml, "test.toml")));

    [Theory]
    [InlineData("settle_minutes = -1")]
    [InlineData("settle_minutes = 61")]
    [InlineData("settle_minutes = \"5\"")]
    public void A_bad_settle_minutes_is_a_settings_error(string toml)
    {
        var error = Assert.Throws<FormatException>(() => Settling.MinutesFrom(PyCompat.PyToml.Read(toml, "test.toml"), "tool.toml"));
        Assert.StartsWith("tool.toml: settle_minutes", error.Message);
    }

    [Fact]
    public void No_settings_is_the_default() => Assert.Equal(5, Settling.MinutesFrom((TomlTable?)null));

    /// <summary>The real source, read-only: whatever this machine says is in the past and after 2020 (on a build
    /// machine either may be unknown, and an unreadable log is allowed to throw).</summary>
    [Fact]
    public void The_machine_says_when_it_last_woke_and_when_this_session_logged_on()
    {
        var source = new SystemWakeSource();
        var now = DateTime.UtcNow.AddMinutes(1);
        try
        {
            if (source.LastWakeUtc() is { } wake)
                Assert.InRange(wake, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), now);
        }
        catch (IOException)
        {
            // an event log this account can't read: Settling treats that as no window
        }
        if (source.LogonUtc() is { } logon)
            Assert.InRange(logon, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), now);
    }

    // ---- Transient ------------------------------------------------------------------------------------

    public static TheoryData<Exception, TransientKind> Failures => new()
    {
        // 1 Dec 19:20: mail-triage couldn't find login.microsoftonline.com
        { new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known. (login.microsoftonline.com:443)"), TransientKind.Network },
        { new HttpRequestException(HttpRequestError.ConnectionError, "A connection attempt failed"), TransientKind.Network },
        { new SocketException(10051), TransientKind.Network },
        { new InvalidOperationException("Edge couldn't load the page: net::ERR_INTERNET_DISCONNECTED"), TransientKind.Network },
        { new InvalidOperationException("Edge couldn't load the page: net::ERR_NAME_NOT_RESOLVED"), TransientKind.Network },
        // a tool's own wrapper round a network failure
        { new InvalidOperationException("fetch failed", new HttpRequestException(HttpRequestError.NameResolutionError, "x")), TransientKind.Network },
        { new AggregateException(new FormatException("x"), new SocketException(10060)), TransientKind.Network },
        // 29 Nov 14:42: "Edge didn't answer after starting"
        { new NotReady("Edge didn't answer after starting (is another Edge using its profile?)"), TransientKind.NotReady },
        // 2 Dec 08:44:35: mail-triage's state file
        { new UnauthorizedAccessException("Access to the path is denied."), TransientKind.FileLock },
        { new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020)), TransientKind.FileLock },
        // 30 Nov 09:08, 1 Dec 07:15, 2 Dec 08:44: People First's sign-in; 30 Nov 12:35: no cached sign-in
        { new SignInFailed("People First didn't finish signing in within 3 minutes."), TransientKind.SignIn },
        { new SignInFailed("No cached sign-in for Mail.ReadWrite, or it has expired."), TransientKind.SignIn },
        // 3 Dec: calendar-bank-holidays, Graph's 429 ApplicationThrottled on /me/calendarView just after waking
        { Graph429(), TransientKind.Throttled },
        { new Throttle(true), TransientKind.Throttled },
        { new InvalidOperationException("bank holidays failed", Graph429()), TransientKind.Throttled },
        // never
        { new Throttle(false), TransientKind.None },
        { new M365Graph.GraphRequestException(System.Net.HttpStatusCode.ServiceUnavailable, "GET", "/me", "busy"), TransientKind.None },
        { new M365Graph.GraphRequestException(System.Net.HttpStatusCode.InternalServerError, "GET", "/me", "{}"), TransientKind.None },
        { new M365Graph.GraphRequestException(System.Net.HttpStatusCode.Forbidden, "GET", "/me", "{}"), TransientKind.None },
        { new MayHaveGone("No answer to POST /me/events", Graph429()), TransientKind.None },
        { new MayHaveGone("No answer to POST /me/events", new HttpRequestException(HttpRequestError.ConnectionError, "reset")), TransientKind.None },
        { new HttpRequestException("403 Forbidden", null, System.Net.HttpStatusCode.Forbidden), TransientKind.None },
        { new FormatException("tool.toml: unknown setting"), TransientKind.None },
        { new IOException("Disk full", unchecked((int)0x80070070)), TransientKind.None },
        { new FileNotFoundException("gone"), TransientKind.None },
        { new OperationCanceledException(), TransientKind.None },
        { new TaskCanceledException("timeout", new TimeoutException()), TransientKind.None },
        { new InvalidOperationException("Safety stop: 40 deletions planned"), TransientKind.None },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void Transient_failures_are_recognised(Exception error, TransientKind kind)
    {
        Assert.Equal(kind, Transient.Kind(error));
        Assert.Equal(kind != TransientKind.None, Transient.Is(error));
    }

    [Fact]
    public void Nothing_is_not_transient() => Assert.False(Transient.Is(null));

    // ---- Settle.Run ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_failure_just_after_waking_is_held_then_fine_without_a_notification()
    {
        var clock = new Clock(Wake.AddSeconds(40));
        var (settling, _) = Make(clock, Wake);
        var log = new List<string>();
        var tries = 0;
        var result = await Settle.RunAsync(() =>
        {
            if (++tries == 1)
                throw new SignInFailed("People First didn't finish signing in within 45 seconds.");
            return Task.FromResult("done");
        }, log.Add, Options(settling, clock));
        Assert.Equal("done", result);
        Assert.Equal([TimeSpan.FromSeconds(15)], clock.Waits);
        Assert.Equal(2, log.Count);
        Assert.Contains("settle: held, not notified: sync failed 40 s after waking (sign-in: SignInFailed:", log[0]);
        Assert.Contains("worked on try 2, 55 s after waking", log[1]);
    }

    [Fact]
    public async Task Graph_throttling_just_after_waking_is_held_and_retried_then_fine()
    {
        // 3 Dec: calendar-bank-holidays a few seconds after the wake; Graph's own three tries (about 15 s) still got
        // 429, and the run failed. Its next run worked.
        var clock = new Clock(Wake.AddSeconds(20));
        var (settling, _) = Make(clock, Wake);
        var log = new List<string>();
        var tries = 0;
        var options = new SettleOptions { Settling = settling, Window = TimeSpan.FromMinutes(5), Delay = clock.Delay, What = "bank holidays" };
        var result = await Settle.RunAsync(() => ++tries <= 2 ? throw Graph429() : Task.FromResult("synced"), log.Add, options);
        Assert.Equal("synced", result);
        Assert.Equal(3, tries);
        Assert.Equal([TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)], clock.Waits);
        Assert.Contains("settle: held, not notified: bank holidays failed 20 s after waking (throttled: GraphRequestException: Graph 429", log[0]);
        Assert.Contains("worked on try 3", log[^1]);
    }

    [Fact]
    public async Task Graph_throttling_outside_the_window_fails_at_once_as_before()
    {
        var clock = new Clock(Wake.AddMinutes(20));
        var (settling, _) = Make(clock, Wake);
        var log = new List<string>();
        var error = await Assert.ThrowsAsync<M365Graph.GraphRequestException>(() =>
            Settle.RunAsync<int>(() => throw Graph429(), log.Add, Options(settling, clock)));
        Assert.True(error.Throttled);
        Assert.Empty(clock.Waits);
        Assert.Empty(log);
        Assert.Equal("", Settle.Note(error));
    }

    [Fact]
    public void Hold_holds_a_throttle_inside_the_window_only()
    {
        var clock = new Clock(Wake.AddSeconds(30));
        var (settling, _) = Make(clock, Wake);
        var options = Options(settling, clock);
        Assert.True(Settle.Hold(Graph429(), null, options));
        Assert.False(Settle.Hold(new Throttle(false), null, options));
        clock.Now = Wake.AddMinutes(20);
        Assert.False(Settle.Hold(Graph429(), null, options));
    }

    [Fact]
    public async Task Retries_are_after_15_seconds_then_every_30_until_the_window_has_passed_then_it_surfaces_with_its_note()
    {
        var clock = new Clock(Wake.AddSeconds(40));
        var (settling, _) = Make(clock, Wake);
        var log = new List<string>();
        var tries = 0;
        var error = await Assert.ThrowsAsync<SignInFailed>(() => Settle.RunAsync(() =>
        {
            tries++;
            throw new SignInFailed("sign-in");
        }, log.Add, Options(settling, clock)));
        Assert.Equal(TimeSpan.FromSeconds(15), clock.Waits[0]);
        Assert.All(clock.Waits.Skip(1), w => Assert.Equal(TimeSpan.FromSeconds(30), w));
        // 40 s, then 55, 85 ... 295 s after waking: all inside; the try at 325 s is the last.
        Assert.Equal(11, tries);
        Assert.Equal(Wake.AddSeconds(325), clock.Now);
        Assert.StartsWith(" (also failing since ", Settle.Note(error));
        Assert.EndsWith(", just after waking)", Settle.Note(error));
        Assert.Contains("still failing after the first 5 minutes after waking; notifying as usual", log[^1]);
        Assert.Equal(10, log.Count(l => l.Contains("held, not notified", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Outside_the_window_a_failure_surfaces_at_once()
    {
        var clock = new Clock(Wake.AddMinutes(20));
        var (settling, _) = Make(clock, Wake);
        var log = new List<string>();
        var error = await Assert.ThrowsAsync<SignInFailed>(() =>
            Settle.RunAsync<int>(() => throw new SignInFailed("sign-in"), log.Add, Options(settling, clock)));
        Assert.Empty(clock.Waits);
        Assert.Empty(log);
        Assert.Equal("", Settle.Note(error));
    }

    [Fact]
    public async Task A_failure_that_is_not_transient_surfaces_at_once_even_inside_the_window()
    {
        var clock = new Clock(Wake.AddSeconds(10));
        var (settling, _) = Make(clock, Wake);
        await Assert.ThrowsAsync<FormatException>(() =>
            Settle.RunAsync<int>(() => throw new FormatException("bad setting"), null, Options(settling, clock)));
        await Assert.ThrowsAsync<MayHaveGone>(() =>
            Settle.RunAsync<int>(() => throw new MayHaveGone("POST", new SocketException(10054)), null, Options(settling, clock)));
        Assert.Empty(clock.Waits);
    }

    [Fact]
    public async Task With_no_event_log_a_failure_surfaces_at_once()
    {
        var clock = new Clock(Wake.AddSeconds(10));
        var settling = new Settling(new FakeWakes { Unreadable = new IOException("no log") }, () => clock.Now, TimeSpan.Zero);
        var log = new List<string>();
        await Assert.ThrowsAsync<SignInFailed>(() =>
            Settle.RunAsync<int>(() => throw new SignInFailed("x"), log.Add, Options(settling, clock)));
        Assert.Empty(clock.Waits);
        Assert.Contains("can't be read", Assert.Single(log));
    }

    [Fact]
    public async Task A_held_failure_then_a_different_one_surfaces_with_the_note()
    {
        var clock = new Clock(Wake.AddSeconds(10));
        var (settling, _) = Make(clock, Wake);
        var tries = 0;
        var error = await Assert.ThrowsAsync<FormatException>(() => Settle.RunAsync<int>(() =>
            ++tries == 1 ? throw new SocketException(10051) : throw new FormatException("bad"), null, Options(settling, clock)));
        Assert.Contains("also failing since", Settle.Note(error));
    }

    [Fact]
    public void The_synchronous_forms_retry_the_same_way()
    {
        var clock = new Clock(Wake.AddSeconds(5));
        var (settling, _) = Make(clock, Wake);
        var tries = 0;
        Settle.Run(() =>
        {
            if (++tries < 3)
                throw new UnauthorizedAccessException("Access to the path is denied.");
        }, null, Options(settling, clock));
        Assert.Equal(3, tries);
        Assert.Equal([TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)], clock.Waits);
        Assert.Equal(7, Settle.Run(() => 7, null, Options(settling, clock)));
    }

    [Fact]
    public async Task Cancelling_stops_the_retries()
    {
        var clock = new Clock(Wake.AddSeconds(5));
        var (settling, _) = Make(clock, Wake);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Settle.RunAsync<int>(
            () => throw new SocketException(10051), null, Options(settling, clock), cancel.Token));
    }

    [Fact]
    public void Hold_holds_a_transient_failure_inside_the_window_only()
    {
        var clock = new Clock(Wake.AddSeconds(30));
        var (settling, _) = Make(clock, Wake);
        var log = new List<string>();
        var options = Options(settling, clock);
        Assert.True(Settle.Hold(new SignInFailed("No cached sign-in"), log.Add, options));
        Assert.Contains("held, not notified: sync failed 30 s after waking (sign-in", Assert.Single(log));
        Assert.False(Settle.Hold(new FormatException("x"), log.Add, options));
        clock.Now = Wake.AddMinutes(6);
        Assert.False(Settle.Hold(new SignInFailed("No cached sign-in"), log.Add, options));
        Assert.Single(log);
    }

    // ---- AtomicFile and FailureText -----------------------------------------------------------------------

    [Fact]
    public void A_replace_onto_a_file_held_open_is_retried_then_names_the_file()
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "kept.json");
        var temp = path + ".tmp";
        File.WriteAllText(path, "old");
        File.WriteAllText(temp, "new");
        var waits = new List<TimeSpan>();
        Exception error;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            error = Assert.ThrowsAny<Exception>(() => AtomicFile.Replace(temp, path, "mail-triage's record of kept mail", waits.Add));
        Assert.True(Transient.IsFileLock(error));
        Assert.Contains($"Couldn't replace {path} (mail-triage's record of kept mail): ", error.Message);
        Assert.Contains("another program (antivirus, OneDrive, another tool) had it open", error.Message);
        Assert.NotNull(error.InnerException);
        Assert.Equal(error.InnerException!.GetType(), error.GetType());
        Assert.Equal(AtomicFile.Tries - 1, waits.Count);
        Assert.Equal(5.5 - 1.0, waits.Sum(w => w.TotalSeconds), 3);   // 0.1 + 0.2 + ... + 0.9
        Assert.Equal("old", File.ReadAllText(path));
    }

    [Fact]
    public void A_replace_that_is_let_go_mid_retry_succeeds()
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "queue.json");
        File.WriteAllText(path, "old");
        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var waits = 0;
        AtomicFile.Write(path, "new"u8.ToArray(), "the queue", _ =>
        {
            if (++waits == 3)
                held.Dispose();
        });
        held.Dispose();
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Equal(3, waits);
        Assert.Equal(["queue.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Fact]
    public void An_access_denied_that_names_no_file_says_where_it_came_from()
    {
        var error = Catch(new UnauthorizedAccessException("Access to the path is denied."));
        Assert.Equal($"UnauthorizedAccessException: Access to the path is denied. (in {typeof(QuietTests).FullName}.Thrower)", FailureText.Line(error));
        var named = Catch(new UnauthorizedAccessException(@"Access to the path 'C:\x\y.json' is denied."));
        Assert.Equal(@"UnauthorizedAccessException: Access to the path 'C:\x\y.json' is denied.", FailureText.Line(named));
        var other = Catch(new FormatException("bad"));
        Assert.Equal("FormatException: bad", FailureText.Line(other));
    }

    private static Exception Catch(Exception thrown)
    {
        try
        {
            Thrower(thrown);
        }
        catch (Exception error)
        {
            return error;
        }
        throw new InvalidOperationException("didn't throw");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Thrower(Exception error) => throw error;

    // ---- the notification record ---------------------------------------------------------------------------

    [Fact]
    public void Each_notification_is_one_line_read_back_by_time()
    {
        var path = Path.Combine(folder, "sub", "notifications.jsonl");
        var at = new DateTimeOffset(2026, 12, 2, 8, 44, 29, 123, TimeSpan.Zero);
        Assert.True(NotificationRecord.TryAppend(path, "calendar-team-leave-sync", "Needs a sign-in", at));
        Assert.True(NotificationRecord.TryAppend(path, "mail-triage", "Two\nlines", at.AddMinutes(1)));
        var lines = NotificationRecord.Read(path);
        Assert.Equal(2, lines.Count);
        Assert.Equal(new NotificationLine(at, "calendar-team-leave-sync", "Needs a sign-in"), lines[0]);
        Assert.Equal("Two lines", lines[1].Title);
        Assert.Single(NotificationRecord.Read(path, at.AddSeconds(30)));
        Assert.Equal(2, File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Empty(NotificationRecord.Read(Path.Combine(folder, "none.jsonl")));
    }

    [Fact]
    public void Lines_older_than_90_days_are_dropped()
    {
        var path = Path.Combine(folder, "notifications.jsonl");
        var now = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        NotificationRecord.TryAppend(path, "old", "a", now.AddDays(-100));
        NotificationRecord.TryAppend(path, "kept", "b", now.AddDays(-10));
        NotificationRecord.TryAppend(path, "new", "c", now);
        Assert.Equal(["kept", "new"], NotificationRecord.Read(path).Select(l => l.Tool));
    }

    [Fact]
    public void A_record_that_cannot_be_written_never_throws()
    {
        var problems = new List<string>();
        Assert.False(NotificationRecord.TryAppend(Path.Combine(folder, "bad\0name.jsonl"), "t", "x", problem: problems.Add));
        Assert.Single(problems);
    }
}
