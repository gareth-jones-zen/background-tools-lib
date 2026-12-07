using System.Net;
using System.Text.Json.Nodes;

namespace M365Graph.Tests;

/// <summary>An address with a control character in it is refused before anything is sent (7 Dec 2026). mail-triage
/// was given ids from a CRLF file, each with a carriage return on the end: .NET trimmed it from
/// "/me/messages/{id}\r", so the PATCH went to an address nobody asked for and succeeded, and percent-encoded it in
/// "/me/messages/{id}\r/move", which was a 400. A mistyped address must never become a different, valid one.</summary>
public class AddressGuardTests
{
    private const string Id = "AAMkAGI2TG93AAA=";

    public static TheoryData<string, int, string> Bad => new()
    {
        { $"/me/messages/{Id}\r", 13 + Id.Length, "U+000D" },                // at the end: .NET would trim it
        { $"/me/messages/{Id}\r\n", 13 + Id.Length, "U+000D" },
        { $"/me/messages/{Id}\n", 13 + Id.Length, "U+000A" },
        { $"/me/messages/{Id}\r/move", 13 + Id.Length, "U+000D" },           // in the middle: .NET would encode it
        { $"/me/messages/{Id}\t/move", 13 + Id.Length, "U+0009" },
        { $"\r/me/messages/{Id}", 0, "U+000D" },
        { $"/me/messages/{Id}\u007f", 13 + Id.Length, "U+007F" },
        { $"/me/messages/{Id}\0", 13 + Id.Length, "U+0000" },
        { $"https://graph.microsoft.com/v1.0/me/messages/{Id}\r", 45 + Id.Length, "U+000D" },
        { $"/me/messages?$filter=subject eq 'x'\u001f", 35, "U+001F" },
    };

    private static (GraphClient Client, FakeHandler Http, FakeMsal Msal) Make()
    {
        var http = new FakeHandler();
        var msal = new FakeMsal();
        msal.Silent.Enqueue(() => Fake.Token("tok"));
        return (Fake.Client(http, msal), http, msal);
    }

    [Theory]
    [MemberData(nameof(Bad))]
    public async Task A_control_character_anywhere_in_an_address_is_refused_with_nothing_sent(string url, int position, string character)
    {
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post, HttpMethod.Patch, HttpMethod.Put, HttpMethod.Delete })
        {
            var (client, http, msal) = Make();
            var error = await Assert.ThrowsAsync<ArgumentException>(() => client.RequestAsync(url, method, method == HttpMethod.Get ? null : new JsonObject()));
            Assert.StartsWith($"The Graph address has a control character ({character}) at position {position}: nothing was sent.", error.Message);
            Assert.Empty(http.Seen);
            Assert.Equal(0, msal.SilentCalls);   // not even a token asked for
        }
    }

    [Theory]
    [MemberData(nameof(Bad))]
    public async Task A_raw_request_and_a_batch_refuse_it_too(string url, int position, string character)
    {
        var (client, http, _) = Make();
        var raw = await Assert.ThrowsAsync<ArgumentException>(() => client.SendRawAsync(HttpMethod.Patch, url, [1], "text/html"));
        Assert.Contains($"({character}) at position {position}", raw.Message);
        var batch = await Assert.ThrowsAsync<ArgumentException>(() => client.BatchGetAsync(["/me/messages/ok", url]));
        Assert.Contains($"({character}) at position {position}", batch.Message);
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await foreach (var _ in client.PagesAsync(url))
            {
            }
        });
        Assert.Empty(http.Seen);
    }

    [Fact]
    public async Task An_address_with_a_space_still_goes_and_so_does_a_clean_id()
    {
        var (client, http, _) = Make();
        http.Reply(HttpStatusCode.OK, "{}");
        http.Reply(HttpStatusCode.OK, "{}");
        http.Reply(HttpStatusCode.OK, "{}");
        await client.GetAsync("/me/messages?$filter=subject eq 'x'");
        await client.RequestAsync($"/me/messages/{Id}", HttpMethod.Patch, new JsonObject { ["isRead"] = true });
        await client.RequestAsync($"/me/messages/{Id}/move", HttpMethod.Post, new JsonObject { ["destinationId"] = "deleteditems" });
        Assert.Equal(3, http.Seen.Count);
        Assert.Equal($"https://graph.microsoft.com/v1.0/me/messages/{Id}", http.Seen[1].Url);
        Assert.Equal($"https://graph.microsoft.com/v1.0/me/messages/{Id}/move", http.Seen[2].Url);
    }
}
