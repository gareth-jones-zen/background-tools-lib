using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace M365Graph;

/// <summary>One answer from <see cref="GraphClient.BatchGetAsync"/>: the status and body Graph gave that request, as
/// its own call would have had them.</summary>
public sealed record GraphBatchResponse(string Url, HttpStatusCode Status, JsonNode? Body)
{
    public bool IsSuccess => (int)Status is >= 200 and <= 299;

    /// <summary>The wait the request's Retry-After asked for (uncapped), or null when it had none.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>A failure, as RequestAsync would have thrown it (Throttled for a 429, or a 503 with a Retry-After);
    /// null for a success.</summary>
    public GraphRequestException? Error =>
        IsSuccess ? null : new GraphRequestException(Status, "GET", Url, Body?.ToJsonString() ?? "", RetryAfter);

    /// <summary>The body as RequestAsync returns it: the JSON object, {} for none. A failure throws its
    /// <see cref="Error"/>; a body that isn't a JSON object throws JsonException.</summary>
    public JsonObject Json()
    {
        if (Error is { } error)
            throw error;
        return Body switch
        {
            null => [],
            JsonObject json => json,
            _ => throw new JsonException($"Graph didn't return a JSON object for {Url}."),
        };
    }
}

public sealed partial class GraphClient
{
    /// <summary>Graph's limit: requests in one /$batch.</summary>
    public const int MaxBatch = 20;

    /// <summary>The outer POST of a batch: tried once here, as BatchGetAsync counts each try against its requests.</summary>
    private static readonly GraphRetryPolicy BatchPost = new(1, GraphRetryPolicy.Read.Statuses, true);

    /// <summary>Several GETs in as few calls as the Outlook cap allows (4 Dec 2026): Graph's /$batch, with each Outlook
    /// request in it counting as one of the machine-wide slots (<see cref="OutlookLimiter"/>), as it would on its own.
    /// The answers come back in the order of urls, one each.
    /// <para>How: a call takes as many slots as it has Outlook requests, waiting for the first and taking whichever
    /// others are free (<see cref="OutlookLimiter.EnterManyAsync"/>), never more than three with the machine-wide cap;
    /// requests that aren't Outlook's (Teams, Drive, the directory) fill it up to <see cref="MaxBatch"/>. With no cap,
    /// up to 20 a call; when a slot can't be had (a folder it can't use, or none free for two minutes), one Outlook
    /// request a call. The slots are held for the call and the reading of its reply only, never across a wait.</para>
    /// <para>Retries, as a GET's: a request answered 429, 500, 502, 503 or 504 is sent again in a later call, up to
    /// <see cref="Graph.Retries"/> tries, after its Retry-After (at most <see cref="Graph.MaxRetryAfter"/>) or 5 s, 10 s;
    /// after its last try its answer is returned as it came. The whole call failing (one of those statuses, or a
    /// dropped connection) counts as a try for every request in it, and is thrown, as RequestAsync would throw it, once
    /// one of them has had its tries. Any other failure of the call (a 400 or 403, or a 401 a new token
    /// doesn't cure: the call is sent once more with one, as any call is) is thrown at once.</para>
    /// <para>GET only, so nothing in it can be applied twice. headers go on every request (Prefer:
    /// outlook.timezone, ConsistencyLevel). urls are relative to v1.0 ("/me/messages/AAMk...") or a full v1.0 url (an
    /// @odata.nextLink); a beta or foreign url is an ArgumentException, as a batch is v1.0's.</para></summary>
    public async Task<IReadOnlyList<GraphBatchResponse>> BatchGetAsync(IReadOnlyList<string> urls, IEnumerable<string>? scopes = null,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(urls);
        foreach (var url in urls)
            CheckAddress(url);
        var paths = urls.Select(BatchPath).ToList();
        var outlook = paths.Select(path => OutlookLimiter.IsOutlook(path)).ToArray();
        var results = new GraphBatchResponse?[paths.Count];
        var tries = new int[paths.Count];
        var pending = Enumerable.Range(0, paths.Count).ToList();
        var scopeList = scopes?.ToList();
        while (pending.Count > 0)
        {
            var outlookLeft = pending.Count(i => outlook[i]);
            var what = $"GET $batch of {pending.Count}: {GraphRequestException.Shorten(paths[pending[0]], 80)}";
            var slots = outlookLeft > 0 ? await limiter.EnterManyAsync(what, Math.Min(outlookLeft, MaxBatch), Log, cancel).ConfigureAwait(false) : null;
            var allowed = slots?.Count ?? (limiter.Slots <= 0 ? MaxBatch : 1);
            var call = new List<int>();
            var taken = 0;
            foreach (var i in pending)
            {
                if (call.Count == MaxBatch)
                    break;
                if (outlook[i])
                {
                    if (taken == allowed)
                        continue;
                    taken++;
                }
                call.Add(i);
            }

            byte[]? raw = null;
            Exception? failed = null;
            TimeSpan? asked = null;
            try
            {
                raw = await SendAsync("/$batch", HttpMethod.Post, BatchBody(call, paths, headers), scopeList, null, null, BatchPost, cancel, capped: false)
                    .ConfigureAwait(false);
            }
            catch (GraphRequestException error) when (GraphRetryPolicy.Read.Statuses.Contains((int)error.Status))
            {
                failed = error;
                asked = error.RetryAfter;
            }
            catch (Exception error) when (error is not GraphRequestException and not GraphDeliveryUnknownException && Net.IsNetworkError(error, cancel))
            {
                failed = error;
            }
            finally
            {
                slots?.Dispose();
            }

            var again = new List<int>();
            if (failed is not null)
            {
                foreach (var i in call)
                    tries[i]++;
                if (call.Any(i => tries[i] >= Graph.Retries))
                    ExceptionDispatchInfo.Throw(failed);
                again.AddRange(call);
            }
            else
            {
                var answers = Answers(raw!);
                foreach (var i in call)
                {
                    var answer = answers.GetValueOrDefault(i)
                                 ?? new GraphBatchResponse(urls[i], HttpStatusCode.BadGateway, JsonValue.Create("no answer to this request in the batch's reply"));
                    answer = answer with { Url = urls[i] };
                    if (!answer.IsSuccess && GraphRetryPolicy.Read.Statuses.Contains((int)answer.Status) && ++tries[i] < Graph.Retries)
                    {
                        again.Add(i);
                        if (answer.RetryAfter is { } wait && (asked is null || wait > asked))
                            asked = wait;
                        continue;
                    }
                    results[i] = answer;
                }
            }
            pending.RemoveAll(i => results[i] is not null);
            if (again.Count > 0)
            {
                var delayFor = RetryWait(asked, again.Max(i => tries[i]));
                Log($"Graph retry {again.Max(i => tries[i])} in {delayFor.TotalSeconds:0}s: {again.Count} of a $batch, GET "
                    + GraphRequestException.Shorten(paths[again[0]], 80) + (failed is null ? "" : $" ({failed.GetType().Name})"));
                await delay(delayFor, cancel).ConfigureAwait(false);
            }
        }
        return [.. results.Select(result => result!)];
    }

    /// <summary>A url as a batch request's: relative to v1.0, starting with a slash.</summary>
    internal static string BatchPath(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (url.StartsWith(Graph.BaseUrl + "/", StringComparison.OrdinalIgnoreCase))
            return url[Graph.BaseUrl.Length..];
        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"A batch takes Graph v1.0 urls only: {GraphRequestException.Shorten(url, 80)}", nameof(url));
        var path = url.StartsWith('/') ? url : "/" + url;
        if (path.StartsWith("/v1.0/", StringComparison.OrdinalIgnoreCase))
            return path["/v1.0".Length..];
        if (path.StartsWith("/beta/", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"A batch takes Graph v1.0 urls only: {GraphRequestException.Shorten(url, 80)}", nameof(url));
        return path;
    }

    private static string BatchBody(List<int> call, List<string> paths, IReadOnlyDictionary<string, string>? headers)
    {
        var requests = new JsonArray();
        foreach (var i in call)
        {
            var request = new JsonObject
            {
                ["id"] = i.ToString(CultureInfo.InvariantCulture),
                ["method"] = "GET",
                ["url"] = paths[i],
            };
            if (headers is { Count: > 0 })
            {
                var named = new JsonObject();
                foreach (var (name, value) in headers)
                    named[name] = value;
                request["headers"] = named;
            }
            requests.Add((JsonNode)request);
        }
        return new JsonObject { ["requests"] = requests }.ToJsonString();
    }

    /// <summary>The batch reply's answers by request (its id is the request's index).</summary>
    private Dictionary<int, GraphBatchResponse> Answers(byte[] raw)
    {
        var answers = new Dictionary<int, GraphBatchResponse>();
        if (JsonNode.Parse(Encoding.UTF8.GetString(raw)) is not JsonObject reply || reply["responses"] is not JsonArray responses)
            throw new JsonException("Graph's /$batch reply had no responses.");
        foreach (var node in responses)
        {
            if (node is not JsonObject response || response["id"] is not JsonValue id || !id.TryGetValue<string>(out var text)
                || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                || response["status"] is not JsonValue statusValue || !statusValue.TryGetValue<int>(out var status))
                continue;
            var body = response["body"];
            response.Remove("body");
            TimeSpan? retryAfter = null;
            if (response["headers"] is JsonObject named)
            {
                foreach (var (name, value) in named)
                {
                    if (name.Equals("Retry-After", StringComparison.OrdinalIgnoreCase) && value is JsonValue v && v.TryGetValue<string>(out var after)
                        && RetryConditionHeaderValue.TryParse(after, out var header))
                        retryAfter = RetryAfter(header, clock());
                }
            }
            answers[index] = new GraphBatchResponse("", (HttpStatusCode)status, body) { RetryAfter = retryAfter };
        }
        return answers;
    }
}
