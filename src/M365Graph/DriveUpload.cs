using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace M365Graph;

/// <summary>An upload in parts that didn't finish: the session was cancelled, so nothing is left half-uploaded.</summary>
public sealed class UploadFailedException(string message) : Exception(message);

/// <summary>A request DriveUpload makes through Graph (the simple PUT, and creating an upload session): the reply's
/// JSON, or null for an empty one; a refusal is thrown. A tool passes its own to keep its own errors (teams-post's
/// GraphRefusedException and DeliveryUnknownException).</summary>
public delegate JsonNode? DriveSend(HttpMethod method, string url, byte[] body, string contentType, GraphRetryPolicy policy);

/// <summary>A local file uploaded to a drive path (the signed-in person's OneDrive, "/me/drive/root:/Folder/name.pptx",
/// each segment already escaped), replacing a file of that name, so a run that stopped part-way can simply be run
/// again. Up to <see cref="SimpleUploadBytes"/> it's one PUT: the same content changes nothing the second time, so it's
/// retried as M365Graph retries any PUT. A larger file goes through an upload session, in parts.
/// <para>Lifted from teams-post 0.10.2 (its `post --attach`) into the library on 11 Dec 2026, so claude-headless's
/// `pdf` step uploads the same way, with one implementation.</para></summary>
public sealed class DriveUpload
{
    /// <summary>The largest file sent in one request (Graph's simple upload takes up to 4 MB); a larger one goes
    /// through an upload session, in parts.</summary>
    public const long SimpleUploadBytes = 4 * 1024 * 1024;

    /// <summary>Each part of an upload session: 5 MiB, a multiple of the 320 KiB Graph requires, and within the 5-10
    /// MiB it recommends, so a part goes in well inside UploadTimeout on a slow line.</summary>
    public const int UploadPartBytes = 16 * 320 * 1024;

    /// <summary>How many times one part is sent before the upload is given up (and its session cancelled).</summary>
    public const int UploadPartTries = 4;

    /// <summary>How long one part may take.</summary>
    public static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(2);

    private static readonly Lazy<HttpClient> DefaultUploadHttp = new(() =>
    {
        var client = Net.CreateHttpClient();
        client.Timeout = UploadTimeout;
        return client;
    });

    private readonly GraphClient graph;
    private readonly IReadOnlyList<string> scopes;
    private readonly HttpClient uploadHttp;
    private readonly Action<TimeSpan> wait;
    private readonly DriveSend send;

    /// <summary>uploadHttp is for the upload session's own URL, which is pre-authenticated: no Authorization header is
    /// ever sent to it (Microsoft: sending one can make the upload fail), so not M365Graph's client, which always adds
    /// one. wait replaces the pause between a part's tries (tests record it); send replaces the Graph requests (default:
    /// SendRawAsync with these scopes, a failed reply thrown as GraphRequestException).</summary>
    public DriveUpload(GraphClient graph, IReadOnlyList<string> scopes, HttpClient? uploadHttp = null, Action<TimeSpan>? wait = null,
        DriveSend? send = null)
    {
        this.graph = graph ?? throw new ArgumentNullException(nameof(graph));
        this.scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        this.uploadHttp = uploadHttp ?? DefaultUploadHttp.Value;
        this.wait = wait ?? (span => Thread.Sleep(span));
        this.send = send ?? Send;
    }

    /// <summary>Uploads the file at path to itemPath and returns the driveItem's id. name is what messages call it
    /// (default: the file's name).</summary>
    public string Upload(string itemPath, string path, string? name = null)
    {
        name ??= Path.GetFileName(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = stream.Length;
        if (length > SimpleUploadBytes)
            return UploadInParts(itemPath, name, stream, length);
        var content = new byte[length];
        stream.ReadExactly(content);
        var uploaded = send(HttpMethod.Put, $"{itemPath}:/content", content, "application/octet-stream", GraphRetryPolicy.For(HttpMethod.Put));
        return (string?)uploaded?["id"] is { Length: > 0 } id ? id
            : throw new InvalidOperationException("OneDrive didn't say what the uploaded file's id is.");
    }

    /// <summary>A file over SimpleUploadBytes, through a Graph upload session: createUploadSession at the same path,
    /// replacing a file of that name as the simple upload does, then the bytes in UploadPartBytes parts, each with its
    /// Content-Range, to the session's pre-authenticated URL (no Authorization header). OneDrive's nextExpectedRanges
    /// says where the next part starts. A part that fails (no answer, a 5xx, a 429, a 408 or a 416) is tried again
    /// after a wait (Retry-After up to a minute, else 5 s, 10 s, 20 s), first asking the session what it already has;
    /// after UploadPartTries, or at once for any other refusal, the session is cancelled (DELETE) and
    /// UploadFailedException thrown, so nothing is left half-uploaded. The last part's answer is the driveItem: its id
    /// is returned.
    /// <para>Creating the session is a POST but is safe to repeat (a session never used just expires, and nothing is
    /// in the OneDrive until the last part), so it's retried as a read is.</para></summary>
    private string UploadInParts(string itemPath, string name, Stream stream, long length)
    {
        var request = new JsonObject { ["item"] = new JsonObject { ["@microsoft.graph.conflictBehavior"] = "replace" } };
        var session = send(HttpMethod.Post, $"{itemPath}:/createUploadSession", Encoding.UTF8.GetBytes(request.ToJsonString()),
            "application/json", GraphRetryPolicy.Read);
        var uploadUrl = (string?)session?["uploadUrl"] is { Length: > 0 } given ? given
            : throw new InvalidOperationException("OneDrive didn't give an upload URL for the upload session.");
        try
        {
            var buffer = new byte[UploadPartBytes];
            long offset = 0;
            var stalled = 0;   // parts in a row after which OneDrive still wanted the same byte
            while (true)
            {
                var size = (int)Math.Min(UploadPartBytes, length - offset);
                stream.Position = offset;
                stream.ReadExactly(buffer, 0, size);
                var (done, next) = SendPart(name, uploadUrl, buffer, size, offset, length);
                if (done is not null)
                    return (string?)done["id"] is { Length: > 0 } id ? id
                        : throw new UploadFailedException($"OneDrive finished the upload of {name} but didn't say the file's id; the upload was cancelled.");
                if (next < 0 || next >= length)
                    throw new UploadFailedException($"OneDrive asked for {name} from byte {next} of {length}; the upload was cancelled.");
                stalled = next <= offset ? stalled + 1 : 0;
                if (stalled >= UploadPartTries)
                    throw new UploadFailedException($"OneDrive kept asking for {name} from byte {next}; the upload was cancelled.");
                offset = next;
            }
        }
        catch (Exception)
        {
            Cancel(uploadUrl);
            throw;
        }
    }

    /// <summary>One part, tried up to UploadPartTries times. Returns the driveItem when it was the last part, else
    /// where the next part starts (from nextExpectedRanges; offset + size when OneDrive didn't say).</summary>
    private (JsonNode? Done, long Next) SendPart(string name, string uploadUrl, byte[] buffer, int size, long offset, long length)
    {
        for (var attempt = 1; ; attempt++)
        {
            string why;
            TimeSpan? asked = null;
            try
            {
                using var part = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
                {
                    Content = new ByteArrayContent(buffer, 0, size),
                };
                part.Content.Headers.ContentLength = size;
                part.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + size - 1, length);
                using var response = uploadHttp.SendAsync(part).GetAwaiter().GetResult();
                var body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                var status = (int)response.StatusCode;
                if (status is 200 or 201)
                    return (Parse(body) ?? throw new UploadFailedException($"OneDrive finished the upload of {name} without describing the file."), length);
                if (status == 202)
                    return (null, NextExpected(body) ?? offset + size);
                why = $"{status}: {Shorten(body)}";
                if (status is not (408 or 416 or 429) && status < 500)
                    throw new UploadFailedException($"OneDrive refused part {offset}-{offset + size - 1} of {name} ({why}); the upload was cancelled.");
                asked = response.Headers.RetryAfter?.Delta;
            }
            catch (Exception error) when (error is not UploadFailedException && Net.IsNetworkError(error))
            {
                why = $"{error.GetType().Name}: {error.Message}";
            }
            if (attempt >= UploadPartTries)
                throw new UploadFailedException($"Part {offset}-{offset + size - 1} of {name} failed {attempt} times (last: {why}); the upload was cancelled.");
            var pause = asked is { } retryAfter && retryAfter > TimeSpan.Zero
                ? (retryAfter > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : retryAfter)
                : TimeSpan.FromSeconds(5 << (attempt - 1));
            graph.Options.Log?.Invoke($"upload of {name}: part {offset}-{offset + size - 1} failed ({why}); trying again in {pause.TotalSeconds:0}s");
            wait(pause);
            // The part may have arrived even though its answer didn't: the session says what it has.
            if (Status(uploadUrl) is { } expected && expected != offset)
                return (null, expected);
        }
    }

    /// <summary>Where the session expects the next byte, from a GET of its URL; null when it can't be read.</summary>
    private long? Status(string uploadUrl)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uploadUrl);
            using var response = uploadHttp.SendAsync(request).GetAwaiter().GetResult();
            return response.IsSuccessStatusCode ? NextExpected(response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()) : null;
        }
        catch (Exception error) when (Net.IsNetworkError(error))
        {
            return null;
        }
    }

    /// <summary>Cancels an upload session (DELETE its URL), so the parts already sent are discarded. Best effort: a
    /// session that can't be cancelled expires by itself.</summary>
    private void Cancel(string uploadUrl)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, uploadUrl);
            using var response = uploadHttp.SendAsync(request).GetAwaiter().GetResult();
        }
        catch (Exception error) when (Net.IsNetworkError(error))
        {
            graph.Options.Log?.Invoke($"cancelling an upload session failed ({error.Message}); it expires by itself");
        }
    }

    /// <summary>The default request: SendRawAsync with the scopes; a reply that isn't a success is thrown as
    /// GraphRequestException (with its Retry-After, so a throttle is known as one).</summary>
    private JsonNode? Send(HttpMethod method, string url, byte[] body, string contentType, GraphRetryPolicy policy)
    {
        var reply = graph.SendRawAsync(method, url, body, contentType, policy, scopes).GetAwaiter().GetResult();
        if (!reply.IsSuccess)
            throw new GraphRequestException(reply.Status, method.Method, Graph.BaseUrl + url, Encoding.UTF8.GetString(reply.Body), reply.RetryAfter);
        return Parse(reply.Body);
    }

    /// <summary>The start of the first of nextExpectedRanges ("26-" or "26-100"), or null.</summary>
    private static long? NextExpected(byte[] body) =>
        Parse(body)?["nextExpectedRanges"] is JsonArray { Count: > 0 } ranges && (string?)ranges[0] is { } first
        && long.TryParse(first.Split('-')[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var start)
            ? start : null;

    private static JsonNode? Parse(byte[] body)
    {
        try
        {
            return body.Length == 0 ? null : JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Shorten(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body);
        return text.Length > 300 ? text[..300] : text;
    }
}
