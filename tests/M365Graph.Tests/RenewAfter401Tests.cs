using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Identity.Client;

namespace M365Graph.Tests;

/// <summary>One fresh token after a 401 (7 Dec 2026). A token is checked for five minutes' life and then used; a
/// process suspended between the two (calendar-work-location, asleep for 35 hours mid-run on 5 Dec 2026) woke and
/// sent a token hours expired, and the run failed on "Invalid token lifetime". Now a 401 drops the held token, asks
/// MSAL once with force refresh and sends the same request once more, for every method: a 401 is a refusal before
/// any service sees the request. A 5xx or a lost answer is still never resent.</summary>
public class RenewAfter401Tests
{
    private const string Expired = "{\"error\":{\"code\":\"InvalidAuthenticationToken\",\"message\":\"Invalid token lifetime.\"}}";
    private static readonly JsonObject Body = new() { ["subject"] = "x" };

    /// <summary>MSAL with these silent answers in order: the first is the token every call starts with.</summary>
    private static FakeMsal Msal(params Func<AccessToken?>[] silent)
    {
        var msal = new FakeMsal { Interactive = () => Fake.Token("browser") };
        foreach (var answer in silent)
            msal.Silent.Enqueue(answer);
        return msal;
    }

    private static FakeMsal OldThenNew() => Msal(() => Fake.Token("old"), () => Fake.Token("new"));

    [Fact]
    public async Task A_401_then_a_success_renews_once_and_sends_again_with_the_new_token()
    {
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.Unauthorized, Expired);
        http.Reply(HttpStatusCode.OK, "{\"ok\": true}");
        var msal = OldThenNew();
        var (waits, log) = (new List<TimeSpan>(), new List<string>());

        var reply = await Fake.Client(http, msal, waits, log).GetAsync("/me/mailFolders");

        Assert.True((bool?)reply["ok"]);
        Assert.Equal(["Bearer old", "Bearer new"], http.Seen.Select(s => s.Authorization));
        Assert.Equal([http.Seen[0].Url], http.Seen.Skip(1).Select(s => s.Url));
        Assert.Equal([false, true], msal.Forced);   // the second ask is the forced refresh
        Assert.Empty(waits);                        // no wait: it isn't one of the policy's tries
        Assert.Equal(["Graph 401 (InvalidAuthenticationToken: Invalid token lifetime.): token renewed, sending again"], log);
        Assert.Empty(msal.InteractiveCalls);
    }

    [Fact]
    public async Task The_new_token_is_the_held_one_afterwards()
    {
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.Unauthorized, Expired);
        http.Reply(HttpStatusCode.OK, "{}");
        http.Reply(HttpStatusCode.OK, "{}");
        var msal = OldThenNew();
        var client = Fake.Client(http, msal);
        await client.GetAsync("/me");
        await client.GetAsync("/me");
        Assert.Equal("Bearer new", http.Seen[2].Authorization);
        Assert.Equal(2, msal.SilentCalls);
    }

    [Fact]
    public async Task A_401_twice_throws_the_first_and_there_is_no_third_send()
    {
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.Unauthorized, "{\"error\":{\"code\":\"InvalidAuthenticationToken\",\"message\":\"first\"}}");
        http.Reply(HttpStatusCode.Unauthorized, "{\"error\":{\"code\":\"InvalidAuthenticationToken\",\"message\":\"second\"}}");
        for (var i = 0; i < 5; i++)
            http.Reply(HttpStatusCode.Unauthorized, Expired);   // it can't loop: these are never asked for
        var msal = Msal(() => Fake.Token("old"), () => Fake.Token("new"), () => Fake.Token("newer"), () => Fake.Token("newest"));
        var waits = new List<TimeSpan>();

        var error = await Assert.ThrowsAsync<GraphRequestException>(() => Fake.Client(http, msal, waits).GetAsync("/me"));

        Assert.Equal(HttpStatusCode.Unauthorized, error.Status);
        Assert.Equal("first", error.GraphMessage);
        Assert.Equal(2, http.Seen.Count);
        Assert.Equal(2, msal.SilentCalls);
        Assert.Equal([false, true], msal.Forced);
        Assert.Empty(waits);
    }

    public static TheoryData<string> RenewalFailures => ["refused", "no account", "network", "msal", "same token"];

    [Theory]
    [MemberData(nameof(RenewalFailures))]
    public async Task A_401_whose_renewal_fails_throws_the_401_and_never_opens_a_browser(string failure)
    {
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.Unauthorized, Expired);
        var msal = Msal(() => Fake.Token("old"));
        for (var i = 0; i < Graph.Retries; i++)
        {
            msal.Silent.Enqueue(failure switch
            {
                "refused" => () => throw new SilentRefusedException("invalid_grant", "PromptNeverFails", "AADSTS700082: The refresh token has expired."),
                "no account" => () => null,
                "network" => () => throw new HttpRequestException("reset", new IOException("forcibly closed")),
                "msal" => () => throw new MsalServiceException("temporarily_unavailable", "AADSTS90033: try later"),
                _ => () => Fake.Token("old"),
            });
        }
        // Someone at the console, and interactive sign-in allowed: still no browser for a renewal.
        var signIn = Fake.SignIn(msal, unattended: false);
        var client = new GraphClient(new GraphClientOptions { Log = _ => { }, Interactive = true }, new HttpClient(http), signIn,
            (_, _) => Task.CompletedTask);

        var error = await Assert.ThrowsAsync<GraphRequestException>(() => client.RequestAsync("/me/events", HttpMethod.Post, Body));

        Assert.Equal(HttpStatusCode.Unauthorized, error.Status);
        Assert.Equal("Invalid token lifetime.", error.GraphMessage);
        Assert.Single(http.Seen);
        Assert.Empty(msal.InteractiveCalls);
        Assert.All(msal.Forced.Skip(1), Assert.True);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    [InlineData("PUT")]
    public async Task A_write_after_a_401_is_sent_exactly_once_more(string method)
    {
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.Unauthorized, Expired);
        http.Reply(HttpStatusCode.Created, "{\"id\": \"1\"}");
        var reply = await Fake.Client(http, OldThenNew()).RequestAsync("/me/events", new HttpMethod(method), Body);
        Assert.Equal("1", (string?)reply["id"]);
        Assert.Equal(2, http.Seen.Count);
        Assert.Equal(http.Seen[0].Body, http.Seen[1].Body);
        Assert.Equal([method, method], http.Seen.Select(s => s.Method.Method));
    }

    [Fact]
    public async Task A_post_is_sent_at_most_twice_and_never_again_after_a_5xx_or_a_lost_answer()
    {
        // A 401 twice: two sends.
        var twice = new FakeHandler();
        twice.Reply(HttpStatusCode.Unauthorized, Expired);
        twice.Reply(HttpStatusCode.Unauthorized, Expired);
        twice.Reply(HttpStatusCode.Created, "{}");
        await Assert.ThrowsAsync<GraphRequestException>(() => Fake.Client(twice, OldThenNew()).RequestAsync("/me/sendMail", HttpMethod.Post, Body));
        Assert.Equal(2, twice.Seen.Count);

        // A 5xx to the send after the renewal: may have been applied, not sent a third time.
        var busy = new FakeHandler();
        busy.Reply(HttpStatusCode.Unauthorized, Expired);
        busy.Reply(HttpStatusCode.ServiceUnavailable, "{\"error\": \"busy\"}");
        busy.Reply(HttpStatusCode.Created, "{}");
        var unknown = await Assert.ThrowsAsync<GraphDeliveryUnknownException>(() =>
            Fake.Client(busy, OldThenNew()).RequestAsync("/me/sendMail", HttpMethod.Post, Body));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unknown.Status);
        Assert.Equal(2, busy.Seen.Count);

        // A lost answer to the send after the renewal: the same.
        var lost = new FakeHandler();
        lost.Reply(HttpStatusCode.Unauthorized, Expired);
        lost.Fail(new TaskCanceledException("timed out", new TimeoutException()));
        lost.Reply(HttpStatusCode.Created, "{}");
        await Assert.ThrowsAsync<GraphDeliveryUnknownException>(() => Fake.Client(lost, OldThenNew()).RequestAsync("/me/sendMail", HttpMethod.Post, Body));
        Assert.Equal(2, lost.Seen.Count);

        // A 5xx first: sent once, and no renewal is asked for.
        var first = new FakeHandler();
        first.Reply(HttpStatusCode.BadGateway);
        first.Reply(HttpStatusCode.Created, "{}");
        var msal = OldThenNew();
        await Assert.ThrowsAsync<GraphDeliveryUnknownException>(() => Fake.Client(first, msal).RequestAsync("/me/sendMail", HttpMethod.Post, Body));
        Assert.Single(first.Seen);
        Assert.Equal([false], msal.Forced);

        // A lost answer first: the same.
        var dropped = new FakeHandler();
        dropped.Fail(new HttpRequestException(HttpRequestError.ResponseEnded, "ended"));
        dropped.Reply(HttpStatusCode.Created, "{}");
        await Assert.ThrowsAsync<GraphDeliveryUnknownException>(() => Fake.Client(dropped, OldThenNew()).RequestAsync("/me/sendMail", HttpMethod.Post, Body));
        Assert.Single(dropped.Seen);
    }

    [Fact]
    public async Task The_renewal_is_not_one_of_the_tries_and_happens_once_a_call()
    {
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.ServiceUnavailable);
        http.Reply(HttpStatusCode.Unauthorized, Expired);
        http.Reply(HttpStatusCode.BadGateway);
        http.Reply(HttpStatusCode.OK, "{\"ok\": true}");
        var waits = new List<TimeSpan>();
        var msal = OldThenNew();
        Assert.True((bool?)(await Fake.Client(http, msal, waits).GetAsync("/me"))["ok"]);
        Assert.Equal(4, http.Seen.Count);   // three tries and the one resend
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], waits);
        Assert.Equal(2, msal.SilentCalls);
    }

    [Fact]
    public async Task A_403_a_400_and_a_404_are_thrown_as_before_with_no_renewal()
    {
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.BadRequest, HttpStatusCode.NotFound })
        {
            var http = new FakeHandler();
            http.Reply(status, "{}");
            var msal = OldThenNew();
            var error = await Assert.ThrowsAsync<GraphRequestException>(() => Fake.Client(http, msal).GetAsync("/me"));
            Assert.Equal(status, error.Status);
            Assert.Single(http.Seen);
            Assert.Equal([false], msal.Forced);
        }
    }

    [Fact]
    public async Task A_client_given_a_token_function_has_nothing_to_renew_so_its_401_is_thrown_at_once()
    {
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.Unauthorized, Expired);
        http.Reply(HttpStatusCode.OK, "{}");
        var asked = 0;
        var client = new GraphClient(new GraphClientOptions { Log = _ => { } }, http, token: (_, _) => { asked++; return Task.FromResult("t"); },
            delay: (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<GraphRequestException>(() => client.GetAsync("/me"));
        Assert.Single(http.Seen);
        Assert.Equal(1, asked);
    }

    /// <summary>Refuses the old token and accepts the new one, holding every request until two have arrived, so both
    /// calls are in flight on the old token before either is refused.</summary>
    private sealed class TwoAtOnce : HttpMessageHandler
    {
        private readonly TaskCompletionSource both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int old;
        public List<string?> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var bearer = request.Headers.Authorization?.ToString();
            lock (Seen)
                Seen.Add(bearer);
            if (bearer == "Bearer old")
            {
                if (Interlocked.Increment(ref old) == 2)
                    both.SetResult();
                await both.Task.WaitAsync(TimeSpan.FromSeconds(30), cancel);
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent(Expired, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\": true}", Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Two_calls_refused_on_the_same_token_ask_msal_once()
    {
        var http = new TwoAtOnce();
        var msal = OldThenNew();
        msal.Silent.Enqueue(() => Fake.Token("never asked for"));
        var log = new List<string>();
        var client = new GraphClient(new GraphClientOptions { Log = text => { lock (log) log.Add(text); } }, new HttpClient(http), Fake.SignIn(msal),
            (_, _) => Task.CompletedTask);

        var replies = await Task.WhenAll(client.GetAsync("/me"), client.GetAsync("/me/mailFolders"));

        Assert.All(replies, reply => Assert.True((bool?)reply["ok"]));
        Assert.Equal(2, http.Seen.Count(b => b == "Bearer old"));
        Assert.Equal(2, http.Seen.Count(b => b == "Bearer new"));
        Assert.Equal([false, true], msal.Forced);   // one renewal for the two of them
        Assert.Equal(2, log.Count(line => line.EndsWith("token renewed, sending again", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Renewing_a_token_another_call_already_replaced_returns_that_one()
    {
        var msal = OldThenNew();
        var signIn = Fake.SignIn(msal);
        var options = new GraphClientOptions();
        Assert.Equal("old", await signIn.TokenAsync(options, null, null, _ => { }, CancellationToken.None));
        Assert.Equal("new", await signIn.RenewAsync(options, null, "old", _ => { }, CancellationToken.None));
        Assert.Equal("new", await signIn.RenewAsync(options, null, "old", _ => { }, CancellationToken.None));
        Assert.Equal("new", await signIn.TokenAsync(options, null, null, _ => { }, CancellationToken.None));
        Assert.Equal([false, true], msal.Forced);
    }

    [Fact]
    public async Task A_renewal_is_for_the_scopes_of_the_call_and_leaves_other_tokens_alone()
    {
        var msal = Msal(() => Fake.Token("mail"), () => Fake.Token("calendar"), () => Fake.Token("mail again"));
        var signIn = Fake.SignIn(msal);
        var options = new GraphClientOptions();
        await signIn.TokenAsync(options, ["Mail.Read"], null, _ => { }, CancellationToken.None);
        await signIn.TokenAsync(options, ["Calendars.Read"], null, _ => { }, CancellationToken.None);
        Assert.Equal("mail again", await signIn.RenewAsync(options, ["Mail.Read"], "mail", _ => { }, CancellationToken.None));
        Assert.Equal("calendar", await signIn.TokenAsync(options, ["Calendars.Read"], null, _ => { }, CancellationToken.None));
        Assert.Equal(3, msal.SilentCalls);
    }

    [Fact]
    public async Task A_failed_renewal_leaves_no_token_held_so_the_next_call_asks_again()
    {
        var msal = Msal(() => Fake.Token("old"), () => null, () => Fake.Token("later"));
        var signIn = Fake.SignIn(msal, unattended: false);
        var options = new GraphClientOptions { Interactive = false };
        await signIn.TokenAsync(options, null, null, _ => { }, CancellationToken.None);
        Assert.Null(await signIn.RenewAsync(options, null, "old", _ => { }, CancellationToken.None));
        Assert.Equal("later", await signIn.TokenAsync(options, null, null, _ => { }, CancellationToken.None));
    }

    [Fact]
    public async Task A_raw_request_gets_the_same_one_renewal()
    {
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.Unauthorized, Expired);
        http.Reply(HttpStatusCode.Created, "<p/>");
        var log = new List<string>();
        var msal = OldThenNew();
        var reply = await Fake.Client(http, msal, log: log).SendRawAsync(HttpMethod.Post, "/me/onenote/pages", [1, 2], "text/html");
        Assert.Equal(HttpStatusCode.Created, reply.Status);
        Assert.Equal(["Bearer old", "Bearer new"], http.Seen.Select(s => s.Authorization));
        Assert.Equal(http.Seen[0].Body, http.Seen[1].Body);
        Assert.Equal([false, true], msal.Forced);
        Assert.Equal(["Graph 401 (InvalidAuthenticationToken: Invalid token lifetime.): token renewed, sending again"], log);
    }

    [Fact]
    public async Task A_raw_request_refused_twice_or_with_no_renewal_returns_the_first_401()
    {
        var twice = new FakeHandler();
        twice.Reply(HttpStatusCode.Unauthorized, "first");
        twice.Reply(HttpStatusCode.Unauthorized, "second");
        twice.Reply(HttpStatusCode.OK, "{}");
        var reply = await Fake.Client(twice, OldThenNew()).SendRawAsync(HttpMethod.Post, "/x", [1], "text/html");
        Assert.Equal(HttpStatusCode.Unauthorized, reply.Status);
        Assert.Equal("first", Encoding.UTF8.GetString(reply.Body));
        Assert.Equal(2, twice.Seen.Count);

        var none = new FakeHandler();
        none.Reply(HttpStatusCode.Unauthorized, "no");
        none.Reply(HttpStatusCode.OK, "{}");
        var refused = await Fake.Client(none, Msal(() => Fake.Token("old"), () => null)).SendRawAsync(HttpMethod.Post, "/x", [1], "text/html");
        Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
        Assert.Single(none.Seen);

        // A 5xx to a raw POST after the renewal is still "may have been applied", never a third send.
        var busy = new FakeHandler();
        busy.Reply(HttpStatusCode.Unauthorized, Expired);
        busy.Reply(HttpStatusCode.InternalServerError);
        busy.Reply(HttpStatusCode.OK, "{}");
        await Assert.ThrowsAsync<GraphDeliveryUnknownException>(() => Fake.Client(busy, OldThenNew()).SendRawAsync(HttpMethod.Post, "/x", [1], "text/html"));
        Assert.Equal(2, busy.Seen.Count);
    }

    [Fact]
    public async Task A_batch_whose_post_is_refused_is_posted_once_more_with_the_new_token()
    {
        const string answers = "{\"responses\":[{\"id\":\"0\",\"status\":200,\"body\":{\"subject\":\"a\"}},{\"id\":\"1\",\"status\":200,\"body\":{\"subject\":\"b\"}}]}";
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.Unauthorized, Expired);
        http.Reply(HttpStatusCode.OK, answers);
        var msal = OldThenNew();
        var (waits, log) = (new List<TimeSpan>(), new List<string>());

        var replies = await Fake.Client(http, msal, waits, log).BatchGetAsync(["/me/messages/a", "/me/messages/b"]);

        Assert.Equal(["a", "b"], replies.Select(r => (string?)r.Json()["subject"]));
        Assert.Equal(["Bearer old", "Bearer new"], http.Seen.Select(s => s.Authorization));
        Assert.All(http.Seen, s => Assert.EndsWith("/$batch", s.Url));
        Assert.Equal(http.Seen[0].Body, http.Seen[1].Body);
        Assert.Empty(waits);
        Assert.Equal([false, true], msal.Forced);
        Assert.Single(log, line => line.EndsWith("token renewed, sending again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_batch_refused_twice_throws_the_401_at_once()
    {
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.Unauthorized, Expired);
        http.Reply(HttpStatusCode.Unauthorized, Expired);
        var waits = new List<TimeSpan>();
        var error = await Assert.ThrowsAsync<GraphRequestException>(() => Fake.Client(http, OldThenNew(), waits).BatchGetAsync(["/me/messages/a"]));
        Assert.Equal(HttpStatusCode.Unauthorized, error.Status);
        Assert.Equal(2, http.Seen.Count);
        Assert.Empty(waits);
    }

    [Fact]
    public async Task A_401_with_no_json_body_still_reads_in_the_log()
    {
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.Unauthorized, "");
        http.Reply(HttpStatusCode.OK, "{}");
        var log = new List<string>();
        await Fake.Client(http, OldThenNew(), log: log).GetAsync("/me");
        Assert.Equal(["Graph 401 (no error code): token renewed, sending again"], log);
    }
}
