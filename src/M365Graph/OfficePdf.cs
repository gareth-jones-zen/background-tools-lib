using System.Net;
using System.Text;

namespace M365Graph;

/// <summary>A local Office file (a deck, a document, a workbook) as a PDF, made by Microsoft 365 rather than by an
/// Office app on the machine: uploaded to a folder of the signed-in person's OneDrive (<see cref="DriveUpload"/>),
/// fetched back with Graph's ?format=pdf, then deleted. For a background task, where driving PowerPoint over COM is
/// fragile (no desktop, a dialog, the person's own PowerPoint open). Needs Files.ReadWrite (or Files.ReadWrite.All).
/// <para>Added 11 Dec 2026 for claude-headless's `pdf` prepare step (sharepoint-files fetches Graph's PDF of a file
/// already in SharePoint the same way).</para></summary>
public sealed class OfficePdf
{
    /// <summary>The OneDrive folder a file is uploaded to while it's converted; it's empty between conversions.</summary>
    public const string DefaultFolder = "PDF conversions (temporary)";

    /// <summary>How many times the PDF is asked for while OneDrive isn't ready with it (a 404, 409 or 423 just after the
    /// upload), with a wait of 5 s, 10 s, then 20 s between; a 5xx or a throttle is retried by M365Graph as any read.</summary>
    public const int PdfTries = 4;

    private readonly GraphClient graph;
    private readonly IReadOnlyList<string> scopes;
    private readonly string folder;
    private readonly DriveUpload upload;
    private readonly Action<TimeSpan> wait;

    public OfficePdf(GraphClient graph, IReadOnlyList<string> scopes, string folder = DefaultFolder, HttpClient? uploadHttp = null,
        Action<TimeSpan>? wait = null)
    {
        this.graph = graph ?? throw new ArgumentNullException(nameof(graph));
        this.scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        this.folder = string.IsNullOrWhiteSpace(folder) ? DefaultFolder : folder.Trim('/', '\\');
        this.wait = wait ?? (span => Thread.Sleep(span));
        upload = new DriveUpload(graph, scopes, uploadHttp, this.wait);
    }

    /// <summary>The file's PDF, as bytes. The upload is named "&lt;8 hex&gt;-&lt;file name&gt;", so two conversions
    /// at once never meet, and is deleted afterwards whatever happened (a delete that fails is logged, not thrown: the
    /// file stays in the folder). Throws GraphRequestException for a refusal (406: Graph can't convert that kind of
    /// file), SignInNeededException when there's no sign-in to use, and InvalidDataException when what came back isn't
    /// a PDF.</summary>
    public byte[] Convert(string path)
    {
        var fileName = Path.GetFileName(path);
        var name = $"{Guid.NewGuid():N}"[..8] + "-" + fileName;
        var itemPath = $"/me/drive/root:/{string.Join('/', folder.Split('/', '\\').Select(Uri.EscapeDataString))}/{Uri.EscapeDataString(name)}";
        var id = upload.Upload(itemPath, path, fileName);
        try
        {
            return Pdf(id, fileName);
        }
        finally
        {
            Delete(id, name);
        }
    }

    private byte[] Pdf(string id, string fileName)
    {
        var url = $"/me/drive/items/{Uri.EscapeDataString(id)}/content?format=pdf";
        for (var attempt = 1; ; attempt++)
        {
            var reply = graph.SendRawAsync(HttpMethod.Get, url, policy: GraphRetryPolicy.Read, scopes: scopes).GetAwaiter().GetResult();
            if (reply.IsSuccess)
            {
                if (reply.Body.Length < 5 || Encoding.ASCII.GetString(reply.Body, 0, 5) != "%PDF-")
                    throw new InvalidDataException($"Microsoft 365 didn't return a PDF of {fileName} ({reply.Body.Length} bytes, {reply.ContentType ?? "no content type"}).");
                return reply.Body;
            }
            if (attempt >= PdfTries || reply.Status is not (HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.Locked))
                throw new GraphRequestException(reply.Status, "GET", Graph.BaseUrl + url, Encoding.UTF8.GetString(reply.Body), reply.RetryAfter);
            var pause = TimeSpan.FromSeconds(5 << (attempt - 1));
            graph.Options.Log?.Invoke($"PDF of {fileName}: not ready ({(int)reply.Status}); asking again in {pause.TotalSeconds:0}s");
            wait(pause);
        }
    }

    private void Delete(string id, string name)
    {
        try
        {
            var reply = graph.SendRawAsync(HttpMethod.Delete, $"/me/drive/items/{Uri.EscapeDataString(id)}", scopes: scopes).GetAwaiter().GetResult();
            if (!reply.IsSuccess)
                graph.Options.Log?.Invoke($"couldn't delete {name} from OneDrive's '{folder}' folder after converting it ({(int)reply.Status}); it's still there");
        }
        catch (Exception error) when (error is GraphRequestException or HttpRequestException or TaskCanceledException or SignInNeededException
                                      || Net.IsNetworkError(error))
        {
            graph.Options.Log?.Invoke($"couldn't delete {name} from OneDrive's '{folder}' folder after converting it ({error.Message}); it's still there");
        }
    }
}
