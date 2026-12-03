using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using WinBackground;

namespace M365Graph.Tests;

/// <summary>Graph's throttling (3 Dec 2026): a 429, or a 503 with a Retry-After, is a throttle, which Transient counts as
/// passing (WinBackground's Settle holds it just after a wake), and a Retry-After is honoured up to a minute.</summary>
public class ThrottleTests
{
    private static readonly JsonObject Body = new() { ["subject"] = "x" };

    private static RetryConditionHeaderValue After(int seconds) => new(TimeSpan.FromSeconds(seconds));

    // ---- Which failures are throttles ------------------------------------------------------------------

    public static TheoryData<HttpStatusCode, int?, TransientKind> Statuses => new()
    {
        { HttpStatusCode.TooManyRequests, null, TransientKind.Throttled },
        { HttpStatusCode.TooManyRequests, 5, TransientKind.Throttled },
        { HttpStatusCode.ServiceUnavailable, 5, TransientKind.Throttled },
        { HttpStatusCode.ServiceUnavailable, 0, TransientKind.Throttled },
        { HttpStatusCode.ServiceUnavailable, null, TransientKind.None },
        { HttpStatusCode.BadRequest, null, TransientKind.None },
        { HttpStatusCode.Forbidden, null, TransientKind.None },
        { HttpStatusCode.NotFound, null, TransientKind.None },
        { HttpStatusCode.InternalServerError, null, TransientKind.None },
        { HttpStatusCode.InternalServerError, 5, TransientKind.None },
        { HttpStatusCode.BadGateway, null, TransientKind.None },
    };

    [Theory]
    [MemberData(nameof(Statuses))]
    public void A_429_or_a_503_with_a_retry_after_is_throttled_and_nothing_else_is(HttpStatusCode status, int? retryAfter, TransientKind kind)
    {
        var error = new GraphRequestException(status, "GET", "/me/calendarView", "{\"error\":{\"code\":\"ApplicationThrottled\"}}",
            retryAfter is { } s ? TimeSpan.FromSeconds(s) : null);
        Assert.Equal(kind == TransientKind.Throttled, error.Throttled);
        Assert.Equal(kind, Transient.Kind(error));
        Assert.Equal(kind == TransientKind.Throttled ? "throttled" : "", Transient.Describe(Transient.Kind(error)));
    }

    [Fact]
    public void A_throttle_inside_a_tool_s_own_exception_still_counts()
    {
        var throttle = new GraphRequestException(HttpStatusCode.TooManyRequests, "GET", "/me/calendarView", "{}");
        Assert.Equal(TransientKind.Throttled, Transient.Kind(new InvalidOperationException("bank holidays failed", throttle)));
    }

    [Fact]
    public void A_write_that_may_have_gone_is_never_transient_even_round_a_throttle()
    {
        var throttle = new GraphRequestException(HttpStatusCode.TooManyRequests, "POST", "/me/events", "{}");
        var unknown = new GraphDeliveryUnknownException("POST", "/me/events", throttle);
        Assert.Equal(TransientKind.None, Transient.Kind(unknown));
        Assert.Equal(TransientKind.None, Transient.Kind(new AggregateException(throttle, unknown)));
        var busy = new GraphDeliveryUnknownException("POST", "/me/events", HttpStatusCode.ServiceUnavailable, "busy");
        Assert.Equal(TransientKind.None, Transient.Kind(busy));
    }

    // ---- Retry-After ----------------------------------------------------------------------------------

    [Fact]
    public void Retry_after_reads_seconds_a_date_or_nothing()
    {
        var now = Fake.Now;
        Assert.Equal(TimeSpan.FromSeconds(7), GraphClient.RetryAfter(After(7), now));
        Assert.Equal(TimeSpan.FromSeconds(30), GraphClient.RetryAfter(new RetryConditionHeaderValue(now.AddSeconds(30)), now));
        Assert.Equal(TimeSpan.Zero, GraphClient.RetryAfter(new RetryConditionHeaderValue(now.AddSeconds(-30)), now));
        Assert.Null(GraphClient.RetryAfter(null, now));
        Assert.Equal(TimeSpan.FromHours(1), GraphClient.RetryAfter(After(3600), now));   // uncapped: it's what Graph asked
    }

    [Fact]
    public void A_header_that_does_not_read_is_no_retry_after()
    {
        using var reply = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        reply.Headers.TryAddWithoutValidation("Retry-After", "soon");
        Assert.Null(GraphClient.RetryAfter(reply.Headers.RetryAfter, Fake.Now));
    }

    [Fact]
    public void The_wait_is_what_graph_asked_for_up_to_a_minute_else_5_seconds_a_try()
    {
        Assert.Equal(TimeSpan.FromSeconds(7), GraphClient.RetryWait(TimeSpan.FromSeconds(7), 1));
        Assert.Equal(TimeSpan.Zero, GraphClient.RetryWait(TimeSpan.Zero, 2));
        Assert.Equal(Graph.MaxRetryAfter, GraphClient.RetryWait(TimeSpan.FromSeconds(60), 1));
        Assert.Equal(TimeSpan.FromSeconds(60), GraphClient.RetryWait(TimeSpan.FromHours(1), 1));
        Assert.Equal(TimeSpan.FromSeconds(5), GraphClient.RetryWait(null, 1));
        Assert.Equal(TimeSpan.FromSeconds(10), GraphClient.RetryWait(null, 2));
    }

    [Fact]
    public async Task A_huge_retry_after_is_waited_a_minute_and_the_tries_stay_three()
    {
        var http = new FakeHandler();
        for (var i = 0; i < 3; i++)
            http.Reply(HttpStatusCode.TooManyRequests, "{\"error\":{\"code\":\"ApplicationThrottled\"}}", r => r.Headers.RetryAfter = After(3600));
        var waits = new List<TimeSpan>();
        var log = new List<string>();
        var error = await Assert.ThrowsAsync<GraphRequestException>(() => Fake.Client(http, waits: waits, log: log).GetAsync("/me/calendarView"));
        Assert.Equal(3, http.Seen.Count);
        Assert.Equal([Graph.MaxRetryAfter, Graph.MaxRetryAfter], waits);
        Assert.Equal("Graph retry 1 in 60s: GET https://graph.microsoft.com/v1.0/me/calendarView", log[0]);
        Assert.Equal(TimeSpan.FromHours(1), error.RetryAfter);
        Assert.True(error.Throttled);
        Assert.Equal("ApplicationThrottled", error.Code);
        Assert.Equal(TransientKind.Throttled, Transient.Kind(error));
    }

    [Fact]
    public async Task A_read_still_getting_503_with_a_retry_after_is_throttled_and_one_without_is_not()
    {
        var http = new FakeHandler();
        for (var i = 0; i < 3; i++)
            http.Reply(HttpStatusCode.ServiceUnavailable, "busy", r => r.Headers.RetryAfter = After(2));
        var waits = new List<TimeSpan>();
        var throttled = await Assert.ThrowsAsync<GraphRequestException>(() => Fake.Client(http, waits: waits).GetAsync("/me"));
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], waits);
        Assert.True(throttled.Throttled);

        var plain = new FakeHandler();
        for (var i = 0; i < 3; i++)
            plain.Reply(HttpStatusCode.ServiceUnavailable, "busy");
        var down = await Assert.ThrowsAsync<GraphRequestException>(() => Fake.Client(plain).GetAsync("/me"));
        Assert.Null(down.RetryAfter);
        Assert.False(down.Throttled);
        Assert.False(Transient.Is(down));
    }

    [Fact]
    public async Task A_write_throttled_after_its_tries_is_throttled_and_a_503_to_a_write_is_still_never_resent()
    {
        var http = new FakeHandler();
        for (var i = 0; i < 3; i++)
            http.Reply(HttpStatusCode.TooManyRequests, tweak: r => r.Headers.RetryAfter = After(90));
        var waits = new List<TimeSpan>();
        var error = await Assert.ThrowsAsync<GraphRequestException>(() => Fake.Client(http, waits: waits).RequestAsync("/me/events", HttpMethod.Post, Body));
        Assert.Equal(3, http.Seen.Count);
        Assert.Equal([Graph.MaxRetryAfter, Graph.MaxRetryAfter], waits);
        Assert.Equal(TransientKind.Throttled, Transient.Kind(error));

        var busy = new FakeHandler();
        busy.Reply(HttpStatusCode.ServiceUnavailable, "busy", r => r.Headers.RetryAfter = After(2));
        var unknown = await Assert.ThrowsAsync<GraphDeliveryUnknownException>(() => Fake.Client(busy).RequestAsync("/me/events", HttpMethod.Post, Body));
        Assert.Single(busy.Seen);
        Assert.False(Transient.Is(unknown));
    }

    [Fact]
    public async Task A_raw_reply_carries_its_retry_after()
    {
        var http = new FakeHandler();
        for (var i = 0; i < 3; i++)
            http.Reply(HttpStatusCode.TooManyRequests, tweak: r => r.Headers.RetryAfter = After(120));
        var waits = new List<TimeSpan>();
        var reply = await Fake.Client(http, waits: waits).SendRawAsync(HttpMethod.Get, "/p");
        Assert.Equal(HttpStatusCode.TooManyRequests, reply.Status);
        Assert.Equal(TimeSpan.FromSeconds(120), reply.RetryAfter);
        Assert.Equal([Graph.MaxRetryAfter, Graph.MaxRetryAfter], waits);

        var ok = new FakeHandler();
        ok.Reply(HttpStatusCode.OK, "{}");
        Assert.Null((await Fake.Client(ok).SendRawAsync(HttpMethod.Get, "/p")).RetryAfter);
    }
}
