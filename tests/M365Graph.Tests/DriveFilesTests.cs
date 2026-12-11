using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace M365Graph.Tests;

/// <summary>Safe Links unwrapped from an email's text, a file uploaded to OneDrive (one PUT, or an upload session in
/// parts), and an Office file made a PDF through OneDrive (11 Dec 2026, for claude-headless's prepare steps).</summary>
public sealed class DriveFilesTests : IDisposable
{
    private readonly string dir = TestTemp.NewFolder("drive-files");

    public void Dispose() => TestTemp.Delete(dir);

    // ---------------------------------------------------------------- Safe Links

    private const string Wrapped = "https://eur01.safelinks.protection.outlook.com/?url=https%3A%2F%2Fforms.office.com%2Fr%2Fab12%3Fx%3D1%26y%3D2&data=05%7C02&sdata=abc&reserved=0";

    [Fact]
    public void A_safe_link_is_unwrapped_and_an_ordinary_one_left_as_it_is()
    {
        Assert.Equal("https://forms.office.com/r/ab12?x=1&y=2", SafeLinks.Unwrap(Wrapped));
        Assert.Equal("https://example.com/a?url=b", SafeLinks.Unwrap("https://example.com/a?url=b"));
        Assert.Equal("https://forms.office.com/x", SafeLinks.Unwrap("HTTPS://NAM02.SafeLinks.Protection.Outlook.com/?data=1&url=https%3A%2F%2Fforms.office.com%2Fx"));
        Assert.True(SafeLinks.IsSafeLink("https://eur01.safelinks.protection.outlook.com/?data=1"));
        Assert.False(SafeLinks.IsSafeLink("https://forms.office.com/x"));
    }

    [Fact]
    public void Links_in_text_come_in_order_each_once_unwrapped_trimmed_and_unreadable_safe_links_left_out()
    {
        var text = "Please RSVP <" + Wrapped + "> by Friday.\n" +
                   "Details: https://intranet.example.com/party. Also https://intranet.example.com/party, again.\n" +
                   "The form again: " + Wrapped + "\n" +
                   "Broken: https://eur01.safelinks.protection.outlook.com/?data=only\n" +
                   "(see https://example.com/a) and 'https://example.com/b' and [https://example.com/c] and \"https://example.com/d\"!?";
        Assert.Equal(
        [
            new FoundLink("https://forms.office.com/r/ab12?x=1&y=2", true),
            new FoundLink("https://intranet.example.com/party", false),
            new FoundLink("https://example.com/a", false),
            new FoundLink("https://example.com/b", false),
            new FoundLink("https://example.com/c", false),
            new FoundLink("https://example.com/d", false),
        ], SafeLinks.In(text));
        Assert.Empty(SafeLinks.In(""));
        Assert.Empty(SafeLinks.In("no links, and HTTP://SHOUTED.example.com isn't one"));   // as the script's case-sensitive match
    }

    // ---------------------------------------------------------------- OneDrive, faked

    /// <summary>Graph and the upload session's own URL in one fake: a drive of items, PDFs made by "converting" (the
    /// item's bytes with a %PDF- header), and the requests seen.</summary>
    private sealed class Drive : HttpMessageHandler
    {
        public List<(string Method, string Url, string? Range, string? Authorization, int Length)> Requests { get; } = [];
        public Dictionary<string, (string Path, byte[] Content)> Items { get; } = [];
        public Func<string, int, HttpStatusCode?>? PdfAnswer { get; set; }   // (item id, try) -> a status instead of the PDF
        public Func<byte[], byte[]> Convert { get; set; } = content => [.. "%PDF-1.7\n"u8.ToArray(), .. content];
        public HttpStatusCode DeleteStatus { get; set; } = HttpStatusCode.NoContent;
        public HttpStatusCode? PartStatus { get; set; }
        private readonly List<byte> session = [];
        private string? sessionPath;
        private int pdfTries;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancel);
            var url = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath) + request.RequestUri.Query;
            Requests.Add((request.Method.Method, url, request.Content?.Headers.ContentRange?.ToString(), request.Headers.Authorization?.ToString(), body.Length));
            if (request.RequestUri.Host == "upload.example.com")
            {
                if (request.Method == HttpMethod.Delete)
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                if (PartStatus is { } refused)
                    return Json(refused, new JsonObject { ["error"] = new JsonObject { ["code"] = "nope" } });
                session.AddRange(body);
                if (request.Content!.Headers.ContentRange!.To + 1 < request.Content.Headers.ContentRange.Length)
                    return Json(HttpStatusCode.Accepted, new JsonObject { ["nextExpectedRanges"] = new JsonArray($"{session.Count}-") });
                return Json(HttpStatusCode.Created, Add(sessionPath!, [.. session]));
            }
            var path = url["/v1.0".Length..];
            if (request.Method == HttpMethod.Put && path.EndsWith(":/content", StringComparison.Ordinal))
                return Json(HttpStatusCode.Created, Add(path[..^":/content".Length], body));
            if (request.Method == HttpMethod.Post && path.EndsWith(":/createUploadSession", StringComparison.Ordinal))
            {
                sessionPath = path[..^":/createUploadSession".Length];
                return Json(HttpStatusCode.OK, new JsonObject { ["uploadUrl"] = "https://upload.example.com/session/1" });
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/me/drive/items/", StringComparison.Ordinal) && path.EndsWith("/content?format=pdf", StringComparison.Ordinal))
            {
                var id = path["/me/drive/items/".Length..^"/content?format=pdf".Length];
                if (PdfAnswer?.Invoke(id, ++pdfTries) is { } status)
                    return Json(status, new JsonObject { ["error"] = new JsonObject { ["code"] = status.ToString() } });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Convert(Items[id].Content)) };
            }
            if (request.Method == HttpMethod.Delete && path.StartsWith("/me/drive/items/", StringComparison.Ordinal))
            {
                if (DeleteStatus == HttpStatusCode.NoContent)
                    Items.Remove(path["/me/drive/items/".Length..]);
                return new HttpResponseMessage(DeleteStatus) { Content = new ByteArrayContent([]) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new ByteArrayContent([]) };
        }

        private JsonObject Add(string path, byte[] content)
        {
            var id = $"item-{Items.Count + 1}";
            Items[id] = (path, content);
            return new JsonObject { ["id"] = id, ["name"] = path.Split('/')[^1] };
        }

        private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body) =>
            new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    private (GraphClient Graph, Drive Drive, List<string> Log, List<TimeSpan> Waits) Make()
    {
        var drive = new Drive();
        var log = new List<string>();
        var graph = new GraphClient(new GraphClientOptions { Log = log.Add }, drive, token: (_, _) => Task.FromResult("token"),
            delay: (_, _) => Task.CompletedTask);
        return (graph, drive, log, []);
    }

    private string File(string name, int bytes)
    {
        var content = new byte[bytes];
        new Random(bytes).NextBytes(content);
        var path = Path.Combine(dir, name);
        System.IO.File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public void A_small_file_is_one_put_to_its_path()
    {
        var (graph, drive, _, _) = Make();
        var path = File("deck.pptx", 1000);
        var id = new DriveUpload(graph, ["Files.ReadWrite.All"]).Upload("/me/drive/root:/Some%20Folder/deck.pptx", path);
        Assert.Equal("item-1", id);
        Assert.Equal(("PUT", "/v1.0/me/drive/root:/Some Folder/deck.pptx:/content"), (drive.Requests.Single().Method, drive.Requests.Single().Url));
        Assert.Equal(System.IO.File.ReadAllBytes(path), drive.Items["item-1"].Content);
    }

    [Fact]
    public void A_large_file_goes_in_parts_to_the_session_url_without_the_token()
    {
        var (graph, drive, _, _) = Make();
        var path = File("big.pptx", DriveUpload.UploadPartBytes + 1000);
        var http = new HttpClient(drive);
        var id = new DriveUpload(graph, ["Files.ReadWrite.All"], http, _ => { }).Upload("/me/drive/root:/F/big.pptx", path);
        Assert.Equal(System.IO.File.ReadAllBytes(path), drive.Items[id].Content);
        var parts = drive.Requests.Where(r => r.Url.StartsWith("/session", StringComparison.Ordinal)).ToList();
        Assert.Equal([$"bytes 0-{DriveUpload.UploadPartBytes - 1}/{DriveUpload.UploadPartBytes + 1000}",
                      $"bytes {DriveUpload.UploadPartBytes}-{DriveUpload.UploadPartBytes + 999}/{DriveUpload.UploadPartBytes + 1000}"], parts.Select(p => p.Range));
        Assert.All(parts, p => Assert.Null(p.Authorization));
        Assert.Contains(drive.Requests, r => r is { Method: "POST", Url: "/v1.0/me/drive/root:/F/big.pptx:/createUploadSession" });
    }

    [Fact]
    public void A_refused_part_cancels_the_session_and_says_so()
    {
        var (graph, drive, _, _) = Make();
        drive.PartStatus = HttpStatusCode.Forbidden;
        var path = File("big.pptx", DriveUpload.UploadPartBytes + 1);
        var error = Assert.Throws<UploadFailedException>(() => new DriveUpload(graph, ["Files.ReadWrite.All"], new HttpClient(drive), _ => { }).Upload("/me/drive/root:/F/big.pptx", path));
        Assert.Contains("refused part 0-", error.Message);
        Assert.Contains(drive.Requests, r => r is { Method: "DELETE", Url: "/session/1" });
    }

    [Fact]
    public void An_office_file_becomes_a_pdf_and_the_upload_is_deleted()
    {
        var (graph, drive, _, _) = Make();
        var path = File("Monthly Report.pptx", 2000);
        var pdf = new OfficePdf(graph, ["Files.ReadWrite.All"]).Convert(path);
        Assert.Equal([.. "%PDF-1.7\n"u8.ToArray(), .. System.IO.File.ReadAllBytes(path)], pdf);
        var put = drive.Requests[0];
        Assert.Matches(@"^/v1\.0/me/drive/root:/PDF conversions \(temporary\)/[0-9a-f]{8}-Monthly Report\.pptx:/content$", put.Url);
        Assert.Equal(["PUT", "GET", "DELETE"], drive.Requests.Select(r => r.Method));
        Assert.Equal("/v1.0/me/drive/items/item-1/content?format=pdf", drive.Requests[1].Url);
        Assert.Empty(drive.Items);   // nothing left in OneDrive
    }

    [Fact]
    public void A_pdf_not_ready_yet_is_asked_for_again_and_one_never_ready_is_thrown_after_the_upload_is_deleted()
    {
        var (graph, drive, log, _) = Make();
        var waits = new List<TimeSpan>();
        drive.PdfAnswer = (_, n) => n < 3 ? HttpStatusCode.NotFound : null;
        var pdf = new OfficePdf(graph, ["Files.ReadWrite.All"], "Temp", wait: waits.Add).Convert(File("a.docx", 100));
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdf));
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], waits);
        Assert.Contains(log, l => l.StartsWith("PDF of a.docx: not ready (404); asking again in 5s", StringComparison.Ordinal));

        var (graph2, drive2, _, _) = Make();
        drive2.PdfAnswer = (_, _) => HttpStatusCode.NotFound;
        Assert.Equal(HttpStatusCode.NotFound, Assert.Throws<GraphRequestException>(() =>
            new OfficePdf(graph2, ["Files.ReadWrite.All"], wait: _ => { }).Convert(File("b.docx", 100))).Status);
        Assert.Equal(OfficePdf.PdfTries, drive2.Requests.Count(r => r.Method == "GET"));
        Assert.Empty(drive2.Items);
    }

    [Fact]
    public void A_kind_graph_cant_convert_is_thrown_at_once_and_a_reply_that_isnt_a_pdf_is_refused()
    {
        var (graph, drive, _, _) = Make();
        drive.PdfAnswer = (_, _) => HttpStatusCode.NotAcceptable;
        Assert.Equal(HttpStatusCode.NotAcceptable, Assert.Throws<GraphRequestException>(() =>
            new OfficePdf(graph, ["Files.ReadWrite.All"], wait: _ => throw new InvalidOperationException("no wait")).Convert(File("a.xyz", 10))).Status);
        Assert.Empty(drive.Items);

        var (graph2, drive2, _, _) = Make();
        drive2.Convert = _ => "<html>sign in</html>"u8.ToArray();
        Assert.Contains("didn't return a PDF of a.pptx", Assert.Throws<InvalidDataException>(() => new OfficePdf(graph2, ["Files.ReadWrite.All"]).Convert(File("a.pptx", 10))).Message);
        Assert.Empty(drive2.Items);
    }

    [Fact]
    public void A_delete_that_fails_is_logged_and_the_pdf_still_returned()
    {
        var (graph, drive, log, _) = Make();
        drive.DeleteStatus = HttpStatusCode.Forbidden;
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(new OfficePdf(graph, ["Files.ReadWrite.All"]).Convert(File("a.pptx", 10))));
        Assert.Contains(log, l => l.Contains("couldn't delete", StringComparison.Ordinal) && l.Contains("'PDF conversions (temporary)' folder", StringComparison.Ordinal));
        Assert.Single(drive.Items);
    }
}
