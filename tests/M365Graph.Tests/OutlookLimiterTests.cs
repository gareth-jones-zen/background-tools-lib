using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace M365Graph.Tests;

/// <summary>The shared Outlook cap (3 Dec 2026): at most three mailbox requests in flight across the tools, a slot held
/// only for the call itself, a wait that gives up and goes ahead, and nothing else capped. The cross-process cases
/// (other processes holding slots, one killed while holding) are in WinBackground.Tests, beside LockHelper.</summary>
public class OutlookLimiterTests : Temp
{
    // ---- Which requests are Outlook's ---------------------------------------------------------------------

    [Theory]
    [InlineData("/me/messages?$top=50")]
    [InlineData("/me/mailFolders('Inbox')/messages/delta")]
    [InlineData("/me/mailFolders/inbox/messages")]
    [InlineData("/me/sendMail")]
    [InlineData("/me/messages/AAMkAD=/forward")]
    [InlineData("/me/events")]
    [InlineData("/me/events/AAMkAGI2=/instances?startDateTime=2026-12-01")]
    [InlineData("/me/events('AAMk')")]
    [InlineData("/me/calendar/events")]
    [InlineData("/me/calendar/getSchedule")]
    [InlineData("/me/calendars/AAMk/calendarView")]
    [InlineData("/me/calendarGroups")]
    [InlineData("/me/calendarView?startDateTime=2026-12-01T00:00:00&endDateTime=2026-12-08T00:00:00")]
    [InlineData("/me/findMeetingTimes")]
    [InlineData("/me/mailboxSettings")]
    [InlineData("/me/mailboxSettings/automaticRepliesSetting")]
    [InlineData("/me/outlook/masterCategories")]
    [InlineData("/me/contacts")]
    [InlineData("/me/contactFolders/x/contacts")]
    [InlineData("/me/microsoft.graph.getMailTips")]
    [InlineData("/ME/CalendarView")]
    [InlineData("/users/someone@example.com/calendar/getSchedule")]
    [InlineData("/users/1c3e-guid/calendarView")]
    [InlineData("/users('someone%40example.com')/events")]
    [InlineData("/users/someone@example.com/mailboxSettings")]
    [InlineData("/groups/0a1b/calendar/events")]
    [InlineData("/groups/0a1b/conversations")]
    [InlineData("https://graph.microsoft.com/v1.0/me/calendarView?$skiptoken=abc")]
    [InlineData("https://graph.microsoft.com/beta/me/events/delta?$deltatoken=x")]
    [InlineData("https://graph.microsoft.com/v1.0/users/x@example.com/messages?$skip=10")]
    [InlineData("v1.0/me/events")]
    public void Mailbox_requests_are_Outlook(string url) => Assert.True(OutlookLimiter.IsOutlook(url));

    [Theory]
    [InlineData("/me")]
    [InlineData("/me?$select=displayName")]
    [InlineData("/me/chats")]
    [InlineData("/me/joinedTeams")]
    [InlineData("/me/drive/root/children")]
    [InlineData("/me/onenote/pages/1-abc/content")]
    [InlineData("/me/onlineMeetings?$filter=JoinWebUrl eq 'x'")]
    [InlineData("/me/presence")]
    [InlineData("/me/memberOf")]
    [InlineData("/me/manager")]
    [InlineData("/me/directReports")]
    [InlineData("/me/people")]
    [InlineData("/me/photo/$value")]
    [InlineData("/users")]
    [InlineData("/users/x@example.com")]
    [InlineData("/users/x@example.com/manager")]
    [InlineData("/users/x@example.com/onlineMeetings/abc/transcripts")]
    [InlineData("/teams/abc/channels/def/messages")]
    [InlineData("/chats/19:abc@thread.v2/messages")]
    [InlineData("/sites/zen.sharepoint.com:/sites/x")]
    [InlineData("/drives/b!abc/items/root/children")]
    [InlineData("/shares/u!abc/driveItem")]
    [InlineData("/groups/0a1b/members")]
    [InlineData("/groups/0a1b/drive")]
    [InlineData("/places/microsoft.graph.room")]
    [InlineData("/subscriptions")]
    [InlineData("/servicePrincipals?$filter=appId eq 'x'")]
    [InlineData("/organization")]
    [InlineData("/$batch")]
    [InlineData("https://graph.microsoft.com/v1.0/teams/abc/channels?$skiptoken=x")]
    [InlineData("https://login.microsoftonline.com/organizations/oauth2/v2.0/token")]
    [InlineData("https://graph.microsoft.com/me/events")]
    [InlineData("")]
    [InlineData("/")]
    public void Everything_else_is_not(string url) => Assert.False(OutlookLimiter.IsOutlook(url));

    [Fact]
    public void A_batch_counts_when_any_request_in_it_would()
    {
        const string mixed = """{"requests":[{"id":"1","method":"GET","url":"/me/joinedTeams"},{"id":"2","method":"GET","url":"/me/calendarView?x=1"}]}""";
        const string teams = """{"requests":[{"id":"1","method":"GET","url":"/me/joinedTeams"},{"id":"2","method":"GET","url":"/teams/x/channels"}]}""";
        Assert.True(OutlookLimiter.IsOutlook("/$batch", mixed));
        Assert.True(OutlookLimiter.IsOutlook("https://graph.microsoft.com/v1.0/$batch", mixed));
        Assert.False(OutlookLimiter.IsOutlook("/$batch", teams));
        Assert.False(OutlookLimiter.IsOutlook("/$batch", "not json"));
        Assert.False(OutlookLimiter.IsOutlook("/me/joinedTeams", mixed));
        Assert.True(OutlookLimiter.IsBatch("/$batch") && !OutlookLimiter.IsBatch("/me/events"));
    }

    // ---- The slots -----------------------------------------------------------------------------------------

    private OutlookLimiter Limiter(TimeSpan? maxWait = null) =>
        new(Path.Combine(Folder, "slots"), 3) { MaxWait = maxWait ?? TimeSpan.FromSeconds(30), Poll = (TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(15)) };

    [Fact]
    public async Task Many_threads_never_have_more_than_three_in_flight()
    {
        var limiter = Limiter();
        var inFlight = 0;
        var most = 0;
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            using var slot = await limiter.EnterAsync("GET /me/events");
            Assert.NotNull(slot);
            var now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref most, now);
            await Task.Delay(30);
            Interlocked.Decrement(ref inFlight);
        })));
        Assert.Equal(3, most);
        Assert.Equal(3, Directory.GetFiles(Path.Combine(Folder, "slots"), "slot-*.lock").Length);
    }

    [Fact]
    public async Task Two_limiters_on_the_same_folder_share_the_slots()
    {
        // As two tools' processes do: separate objects, one folder.
        var one = Limiter();
        var other = Limiter(TimeSpan.FromMilliseconds(200));
        var held = new List<IDisposable?> { await one.EnterAsync("a"), await one.EnterAsync("b"), await other.EnterAsync("c") };
        Assert.All(held, Assert.NotNull);
        Assert.Null(other.TryEnter(null, out var unusable));
        Assert.False(unusable);
        held[0]!.Dispose();
        using var fourth = other.TryEnter(null, out _);
        Assert.NotNull(fourth);
        foreach (var slot in held)
            slot?.Dispose();
    }

    [Fact]
    public async Task A_long_wait_is_logged_and_a_hopeless_one_goes_ahead_without_a_slot()
    {
        var log = new List<string>();
        var limiter = new OutlookLimiter(Path.Combine(Folder, "slots"), 3)
        {
            MaxWait = TimeSpan.FromMilliseconds(400),
            LogAfter = TimeSpan.FromMilliseconds(100),
            Poll = (TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20)),
        };
        var held = new[] { await limiter.EnterAsync("1"), await limiter.EnterAsync("2"), await limiter.EnterAsync("3") };

        var gaveUp = await limiter.EnterAsync("GET /me/calendarView", log.Add);
        Assert.Null(gaveUp);
        Assert.Contains(log, line => line.Contains("going ahead without one: GET /me/calendarView", StringComparison.Ordinal));

        log.Clear();
        var waiting = limiter.EnterAsync("GET /me/events", log.Add);
        await Task.Delay(200);
        held[0]!.Dispose();
        using var got = await waiting;
        Assert.NotNull(got);
        Assert.Contains(log, line => line.StartsWith("Graph: waited", StringComparison.Ordinal) && line.EndsWith("GET /me/events", StringComparison.Ordinal));
        held[1]!.Dispose();
        held[2]!.Dispose();
    }

    [Fact]
    public async Task A_quick_slot_logs_nothing()
    {
        var log = new List<string>();
        using var slot = await Limiter().EnterAsync("x", log.Add);
        Assert.NotNull(slot);
        Assert.Empty(log);
    }

    [Fact]
    public async Task Waiting_can_be_cancelled()
    {
        var limiter = Limiter();
        var held = new[] { await limiter.EnterAsync("1"), await limiter.EnterAsync("2"), await limiter.EnterAsync("3") };
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => limiter.EnterAsync("x", null, cancel.Token));
        foreach (var slot in held)
            slot!.Dispose();
    }

    [Fact]
    public async Task A_folder_it_cannot_use_turns_the_cap_off_and_says_so_once()
    {
        var file = Path.Combine(Folder, "a-file");
        await File.WriteAllTextAsync(file, "x");
        var log = new List<string>();
        var limiter = new OutlookLimiter(Path.Combine(file, "slots"));
        Assert.Null(await limiter.EnterAsync("GET /me/events", log.Add));
        Assert.Null(await limiter.EnterAsync("GET /me/events", log.Add));
        Assert.Single(log);
        Assert.Contains("aren't capped", log[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_cap_takes_nothing()
    {
        Assert.Null(await OutlookLimiter.None.EnterAsync("x"));
        Assert.Null(await new OutlookLimiter(Path.Combine(Folder, "zero"), 0).EnterAsync("x"));
        Assert.False(Directory.Exists(Path.Combine(Folder, "zero")));
    }

    [Fact]
    public void The_machine_wide_one_is_per_user_beside_the_token_cache()
    {
        Assert.Equal(Path.Combine(Path.GetDirectoryName(Graph.DefaultCachePath)!, "outlook-slots"), OutlookLimiter.DefaultFolder);
        Assert.Same(OutlookLimiter.Machine, OutlookLimiter.Machine);
    }

    // ---- Through GraphClient ---------------------------------------------------------------------------------

    /// <summary>Answers 200 after a short pause, counting how many requests are in its hands at once.</summary>
    private sealed class Counting : HttpMessageHandler
    {
        private int inFlight;
        private int most;

        public int Most => Volatile.Read(ref most);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            InterlockedMax(ref most, Interlocked.Increment(ref inFlight));
            await Task.Delay(40, cancel);
            Interlocked.Decrement(ref inFlight);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }

    private GraphClient Client(HttpMessageHandler handler, OutlookLimiter? limiter, Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(new GraphClientOptions { Log = _ => { }, OutlookLimiter = limiter }, handler, token: (_, _) => Task.FromResult("t"),
            delay: delay ?? ((_, _) => Task.CompletedTask));

    [Fact]
    public async Task Graph_calls_to_Outlook_are_capped_and_others_are_not()
    {
        var outlook = new Counting();
        var graph = Client(outlook, Limiter());
        await Task.WhenAll(Enumerable.Range(0, 10).Select(i => i % 2 == 0
            ? (Task)graph.GetAsync("/me/calendarView?startDateTime=x")
            : graph.SendRawAsync(HttpMethod.Get, "/me/events/AAMk")));
        Assert.Equal(3, outlook.Most);

        var teams = new Counting();
        var other = Client(teams, Limiter());
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => other.GetAsync("/teams/x/channels/y/messages")));
        Assert.True(teams.Most > 3, $"only {teams.Most} at once");
    }

    [Fact]
    public async Task A_client_made_with_a_handler_is_uncapped_unless_its_options_say()
    {
        var handler = new Counting();
        var graph = Client(handler, null);
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => graph.GetAsync("/me/events")));
        Assert.True(handler.Most > 3, $"only {handler.Most} at once");
    }

    [Fact]
    public async Task The_slot_is_free_while_a_retry_waits()
    {
        var folder = Path.Combine(Folder, "slots");
        var probe = new OutlookLimiter(folder, 3);
        var freeDuringWait = -1;
        var handler = new FakeHandler();
        handler.Reply(HttpStatusCode.TooManyRequests, "{}", r => r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2)));
        handler.Reply(HttpStatusCode.OK, """{"id":"1"}""");
        var graph = Client(handler, new OutlookLimiter(folder, 3), (_, _) =>
        {
            // All three slots can be had while the client waits to retry: it isn't holding one.
            var taken = Enumerable.Range(0, 3).Select(_ => probe.TryEnter(null, out var _)).ToList();
            freeDuringWait = taken.Count(slot => slot is not null);
            foreach (var slot in taken)
                slot?.Dispose();
            return Task.CompletedTask;
        });
        var reply = await graph.GetAsync("/me/events/1");
        Assert.Equal("1", (string?)reply["id"]);
        Assert.Equal(3, freeDuringWait);
        // And it's given back after the call: all three free again.
        var after = Enumerable.Range(0, 3).Select(_ => probe.TryEnter(null, out var _)).ToList();
        Assert.All(after, Assert.NotNull);
        after.ForEach(slot => slot!.Dispose());
    }

    [Fact]
    public async Task A_failed_call_gives_its_slot_back()
    {
        var folder = Path.Combine(Folder, "slots");
        var handler = new FakeHandler();
        handler.Reply(HttpStatusCode.BadRequest, """{"error":{"code":"x"}}""");
        handler.Fail(new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        var graph = Client(handler, new OutlookLimiter(folder, 1));
        await Assert.ThrowsAsync<GraphRequestException>(() => graph.GetAsync("/me/events"));
        var probe = new OutlookLimiter(folder, 1);
        using (var slot = probe.TryEnter(null, out _))
            Assert.NotNull(slot);
        handler.Reply(HttpStatusCode.OK, "{}");
        await graph.GetAsync("/me/events");   // the refused connect, then a retry that works
        using var again = probe.TryEnter(null, out _);
        Assert.NotNull(again);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
