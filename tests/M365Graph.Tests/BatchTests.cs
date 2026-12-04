using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace M365Graph.Tests;

/// <summary>BatchGetAsync (4 Dec 2026): GETs in Graph's /$batch, each Outlook request in it one of the shared slots.</summary>
public class BatchTests : Temp
{
    /// <summary>Graph's /$batch stood in for: each call's requests recorded, each answered by answer(url, try of that url).
    /// probe, when given, runs while a call is "on the wire" (for counting slots).</summary>
    private sealed class BatchGraph(Func<string, int, (int Status, string Body, string? RetryAfter)>? answer = null) : HttpMessageHandler
    {
        public List<List<(string Id, string Url, JsonObject? Headers)>> Calls { get; } = [];
        public List<HttpRequestMessage> Outer { get; } = [];
        public Queue<Func<HttpResponseMessage>> OuterAnswers { get; } = new();
        public Action? Probe { get; set; }
        private readonly Dictionary<string, int> tries = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Outer.Add(request);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://graph.microsoft.com/v1.0/$batch", request.RequestUri!.ToString());
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancel))!.AsObject();
            var call = body["requests"]!.AsArray()
                .Select(r => ((string)r!["id"]!, (string)r["url"]!, r["headers"] as JsonObject))
                .ToList();
            Assert.All(body["requests"]!.AsArray(), r => Assert.Equal("GET", (string?)r!["method"]));
            Calls.Add(call);
            Probe?.Invoke();
            if (OuterAnswers.Count > 0)
                return OuterAnswers.Dequeue()();
            var responses = new JsonArray();
            foreach (var (id, url, _) in call.AsEnumerable().Reverse())   // Graph answers in any order
            {
                var n = tries[url] = tries.GetValueOrDefault(url) + 1;
                var (status, text, retryAfter) = (answer ?? Ok)(url, n);
                var item = new JsonObject { ["id"] = id, ["status"] = status, ["body"] = JsonNode.Parse(text) };
                if (retryAfter is not null)
                    item["headers"] = new JsonObject { ["Retry-After"] = retryAfter };
                responses.Add((JsonNode)item);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject { ["responses"] = responses }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
        }

        private static (int, string, string?) Ok(string url, int _) => (200, $$"""{"url":"{{url}}"}""", null);
    }

    private string SlotsFolder => Path.Combine(Folder, "slots");

    private OutlookLimiter Limiter(int slots = 3) =>
        new(SlotsFolder, slots) { MaxWait = TimeSpan.FromSeconds(30), Poll = (TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(15)) };

    private static GraphClient Client(HttpMessageHandler handler, OutlookLimiter? limiter, List<TimeSpan>? waits = null, List<string>? log = null) =>
        new(new GraphClientOptions { Log = text => log?.Add(text), OutlookLimiter = limiter }, handler, token: (_, _) => Task.FromResult("t"),
            delay: (wait, _) => { waits?.Add(wait); return Task.CompletedTask; });

    private static List<string> Messages(int count) => [.. Enumerable.Range(1, count).Select(i => $"/me/messages/m{i}")];

    [Fact]
    public async Task Outlook_requests_go_three_a_call_with_the_shared_cap_and_come_back_in_order()
    {
        var graph = new BatchGraph();
        var answers = await Client(graph, Limiter()).BatchGetAsync(Messages(7));
        Assert.Equal([3, 3, 1], graph.Calls.Select(c => c.Count));
        Assert.Equal(Messages(7), answers.Select(a => a.Url));
        Assert.Equal(Messages(7), answers.Select(a => (string?)a.Json()["url"]));
        Assert.All(answers, a => Assert.True(a.IsSuccess));
        Assert.All(graph.Outer, r => Assert.Equal("Bearer t", r.Headers.Authorization?.ToString()));
    }

    [Fact]
    public async Task Each_Outlook_request_holds_a_slot_while_its_call_is_on_the_wire()
    {
        var probe = new OutlookLimiter(SlotsFolder, 3);
        var free = new List<int>();
        var graph = new BatchGraph
        {
            Probe = () =>
            {
                var taken = Enumerable.Range(0, 3).Select(_ => probe.TryEnter(null, out var _)).ToList();
                free.Add(taken.Count(slot => slot is not null));
                taken.ForEach(slot => slot?.Dispose());
            },
        };
        await Client(graph, Limiter()).BatchGetAsync([.. Messages(4), "/me/joinedTeams", "/sites/root"]);
        // 3 messages (none free), then the fourth with the two that aren't Outlook's in the first call
        Assert.Equal([5, 1], graph.Calls.Select(c => c.Count));
        Assert.Equal([0, 2], free);
        // and all given back afterwards
        var after = Enumerable.Range(0, 3).Select(_ => probe.TryEnter(null, out var _)).ToList();
        Assert.All(after, Assert.NotNull);
        after.ForEach(slot => slot!.Dispose());
    }

    [Fact]
    public async Task It_takes_only_the_slots_that_are_free()
    {
        var other = Limiter();
        var held = new[] { await other.EnterAsync("another tool"), await other.EnterAsync("another tool") };
        var graph = new BatchGraph();
        await Client(graph, Limiter()).BatchGetAsync(Messages(3));
        Assert.Equal([1, 1, 1], graph.Calls.Select(c => c.Count));
        foreach (var slot in held)
            slot!.Dispose();
    }

    [Fact]
    public async Task Requests_that_are_not_Outlook_s_and_an_uncapped_client_go_twenty_a_call()
    {
        var teams = new BatchGraph();
        await Client(teams, Limiter()).BatchGetAsync([.. Enumerable.Range(0, 25).Select(i => $"/chats/{i}/messages")]);
        Assert.Equal([20, 5], teams.Calls.Select(c => c.Count));

        var uncapped = new BatchGraph();
        await Client(uncapped, null).BatchGetAsync(Messages(21));
        Assert.Equal([20, 1], uncapped.Calls.Select(c => c.Count));

        var none = new BatchGraph();
        Assert.Empty(await Client(none, Limiter()).BatchGetAsync([]));
        Assert.Empty(none.Calls);
    }

    [Fact]
    public async Task Urls_are_sent_relative_and_headers_go_on_every_request()
    {
        var graph = new BatchGraph();
        var answers = await Client(graph, null).BatchGetAsync(
            ["https://graph.microsoft.com/v1.0/me/messages?$skip=10", "/v1.0/me/events/e1", "me/events/e2"],
            headers: new Dictionary<string, string> { ["Prefer"] = "outlook.timezone=\"UTC\"" });
        Assert.Equal(["/me/messages?$skip=10", "/me/events/e1", "/me/events/e2"], graph.Calls.Single().Select(r => r.Url));
        Assert.All(graph.Calls.Single(), r => Assert.Equal("outlook.timezone=\"UTC\"", (string?)r.Headers!["Prefer"]));
        Assert.Equal("https://graph.microsoft.com/v1.0/me/messages?$skip=10", answers[0].Url);
        await Assert.ThrowsAsync<ArgumentException>(() => Client(graph, null).BatchGetAsync(["https://graph.microsoft.com/beta/me/events"]));
        await Assert.ThrowsAsync<ArgumentException>(() => Client(graph, null).BatchGetAsync(["/beta/me/events"]));
        await Assert.ThrowsAsync<ArgumentException>(() => Client(graph, null).BatchGetAsync(["https://example.com/v1.0/me"]));
    }

    [Fact]
    public async Task A_throttled_request_is_sent_again_after_its_retry_after_with_every_slot_free_while_it_waits()
    {
        var probe = new OutlookLimiter(SlotsFolder, 3);
        var freeDuringWait = -1;
        var graph = new BatchGraph((url, n) => url == "/me/messages/m2" && n == 1
            ? (429, """{"error":{"code":"ApplicationThrottled"}}""", "7")
            : (200, $$"""{"url":"{{url}}","try":{{n}}}""", null));
        var log = new List<string>();
        var client = new GraphClient(new GraphClientOptions { Log = log.Add, OutlookLimiter = Limiter() }, graph, token: (_, _) => Task.FromResult("t"),
            delay: (wait, _) =>
            {
                Assert.Equal(TimeSpan.FromSeconds(7), wait);
                var taken = Enumerable.Range(0, 3).Select(_ => probe.TryEnter(null, out var _)).ToList();
                freeDuringWait = taken.Count(slot => slot is not null);
                taken.ForEach(slot => slot?.Dispose());
                return Task.CompletedTask;
            });
        var answers = await client.BatchGetAsync(Messages(3));
        Assert.Equal([3, 1], graph.Calls.Select(c => c.Count));
        Assert.Equal("/me/messages/m2", graph.Calls[1].Single().Url);
        Assert.Equal(2, (int?)answers[1].Json()["try"]);
        Assert.Equal(3, freeDuringWait);
        Assert.Contains(log, line => line.StartsWith("Graph retry 1 in 7s: 1 of a $batch, GET /me/messages/m2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_request_that_keeps_failing_gets_three_tries_and_its_answer_comes_back_as_it_came()
    {
        var waits = new List<TimeSpan>();
        var graph = new BatchGraph((url, _) => url == "/me/events/bad"
            ? (503, """{"error":{"code":"ServiceUnavailable"}}""", null)
            : (200, "{}", null));
        var answers = await Client(graph, null, waits).BatchGetAsync(["/me/events/ok", "/me/events/bad"]);
        Assert.Equal([2, 1, 1], graph.Calls.Select(c => c.Count));
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], waits);
        Assert.True(answers[0].IsSuccess);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, answers[1].Status);
        var error = Assert.Throws<GraphRequestException>(() => answers[1].Json());
        Assert.Equal("ServiceUnavailable", error.Code);
        Assert.False(error.Throttled);
    }

    [Fact]
    public async Task A_refusal_is_not_retried_and_a_429_to_the_end_is_a_throttle()
    {
        var graph = new BatchGraph((url, _) => url switch
        {
            "/me/events/gone" => (404, """{"error":{"code":"ErrorItemNotFound"}}""", null),
            _ => (429, """{"error":{"code":"ApplicationThrottled"}}""", "2"),
        });
        var answers = await Client(graph, null).BatchGetAsync(["/me/events/gone", "/me/events/busy"]);
        Assert.Equal(3, graph.Calls.Count);
        Assert.Single(graph.Calls[1]);
        Assert.Equal(HttpStatusCode.NotFound, answers[0].Status);
        Assert.Equal("ErrorItemNotFound", answers[0].Error!.Code);
        Assert.True(answers[1].Error!.Throttled);
        Assert.Equal(TimeSpan.FromSeconds(2), answers[1].RetryAfter);
    }

    [Fact]
    public async Task The_whole_call_failing_is_retried_and_thrown_once_its_tries_are_used()
    {
        var graph = new BatchGraph();
        graph.OuterAnswers.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("{}") });
        graph.OuterAnswers.Enqueue(() => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        var answers = await Client(graph, Limiter()).BatchGetAsync(Messages(2));
        Assert.Equal(3, graph.Calls.Count);
        Assert.All(answers, a => Assert.True(a.IsSuccess));

        var throttled = new BatchGraph();
        for (var i = 0; i < 3; i++)
            throttled.OuterAnswers.Enqueue(() =>
            {
                var reply = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
                reply.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
                return reply;
            });
        var waits = new List<TimeSpan>();
        var error = await Assert.ThrowsAsync<GraphRequestException>(() => Client(throttled, Limiter(), waits).BatchGetAsync(Messages(2)));
        Assert.True(error.Throttled);
        Assert.Equal(3, throttled.Calls.Count);
        Assert.Equal([TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3)], waits);

        var refused = new BatchGraph();
        refused.OuterAnswers.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"error":{"code":"Forbidden"}}""") });
        await Assert.ThrowsAsync<GraphRequestException>(() => Client(refused, Limiter()).BatchGetAsync(Messages(2)));
        Assert.Single(refused.Calls);
        // every slot given back
        var probe = new OutlookLimiter(SlotsFolder, 3);
        var after = Enumerable.Range(0, 3).Select(_ => probe.TryEnter(null, out var _)).ToList();
        Assert.All(after, Assert.NotNull);
        after.ForEach(slot => slot!.Dispose());
    }

    [Fact]
    public async Task A_body_that_is_not_an_object_and_an_empty_one()
    {
        var graph = new BatchGraph((url, _) => url == "/me/messages/m1/$value" ? (200, "\"aGVsbG8=\"", null) : (204, "null", null));
        var answers = await Client(graph, null).BatchGetAsync(["/me/messages/m1/$value", "/me/events/e1"]);
        Assert.Equal("aGVsbG8=", (string?)answers[0].Body);
        Assert.Throws<JsonException>(() => answers[0].Json());
        Assert.Empty(answers[1].Json());
    }

    [Fact]
    public async Task Several_slots_at_once_wait_for_the_first_and_take_only_what_is_free()
    {
        var limiter = Limiter();
        using (var three = await limiter.EnterManyAsync("x", 5))
        {
            Assert.Equal(3, three!.Count);
            Assert.Null(limiter.TryEnter(null, out _));
        }
        using (var two = await limiter.EnterManyAsync("x", 2))
            Assert.Equal(2, two!.Count);
        var held = await limiter.EnterAsync("another");
        using (var rest = await limiter.EnterManyAsync("x", 3))
            Assert.Equal(2, rest!.Count);
        held!.Dispose();
        Assert.Null(await OutlookLimiter.None.EnterManyAsync("x", 3));
        Assert.Null(await limiter.EnterManyAsync("x", 0));

        var all = await limiter.EnterManyAsync("x", 3);
        var waiting = limiter.EnterManyAsync("y", 3);
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);
        all!.Dispose();
        using var got = await waiting;
        Assert.InRange(got!.Count, 1, 3);
    }
}
