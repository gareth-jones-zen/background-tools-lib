using System.Net;

namespace M365Graph;

/// <summary>Whether a failure means "this person can't read that source": a folder, a channel or a notebook they
/// aren't (or are no longer) given access to. Such a source is skipped, not failed: ReviewQueue's
/// <c>AccessRefusals</c> logs it and raises one item for it.
/// <para>It's refused when Graph answered <b>403</b> with the permission held (<see cref="PermissionProblemKind.RefusedByGraph"/>),
/// or <b>404</b> (Graph says "not found" for something that isn't shared with you as well as for something moved or
/// deleted). A missing permission, a lapsed sign-in, an admin's approval, the network or a 5xx is never a refusal:
/// those stay real failures, with today's handling.</para></summary>
public static class AccessRefusal
{
    /// <summary>A short reason ("Graph refused it with 403 accessDenied: Access denied", "not found, or not shared
    /// with you (404 itemNotFound)"), or null when <paramref name="error"/> isn't a refusal of the source.
    /// <paramref name="explained"/> is the tool's <c>graph.Explain(error, ...)</c>, when it has one: a 401 or 403 it
    /// classifies as not consented, needing an admin or a sign-in is then not a refusal. Without it a 403 counts.</summary>
    public static string? Reason(Exception error, PermissionProblem? explained = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (explained is not null)
            return explained.Kind == PermissionProblemKind.RefusedByGraph ? Trim(explained.Detail) : null;
        return error switch
        {
            GraphRequestException { Status: HttpStatusCode.Forbidden } g => $"refused with 403{Code(g)}{Said(g)}",
            GraphRequestException { Status: HttpStatusCode.NotFound } g => $"not found, or not shared with you (404{Code(g)})",
            _ => null,
        };
    }

    /// <summary>True when <paramref name="error"/> is a refusal of the source (<see cref="Reason"/> isn't null).</summary>
    public static bool Is(Exception error, PermissionProblem? explained = null) => Reason(error, explained) is not null;

    private static string Code(GraphRequestException g) => g.Code is { Length: > 0 } code ? " " + code : "";

    private static string Said(GraphRequestException g) =>
        g.GraphMessage is { Length: > 0 } message ? ": " + Trim(message) : "";

    private static string Trim(string text)
    {
        text = text.ReplaceLineEndings(" ").Trim().TrimEnd('.');
        return text.Length <= 160 ? text : text[..160] + "...";
    }
}
