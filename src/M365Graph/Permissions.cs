using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace M365Graph;

/// <summary>Why a permission isn't working, in the four kinds a person can act on.</summary>
public enum PermissionProblemKind
{
    /// <summary>Never consented to for this sign-in, and the person can consent themselves (a sign-in at a
    /// console asks).</summary>
    NotConsented,

    /// <summary>Only an administrator can approve it: an admin-only permission, or one users here can't consent
    /// to.</summary>
    NeedsAdmin,

    /// <summary>The sign-in itself has gone (expired, revoked, a password change, or no sign-in at all).</summary>
    SignInExpired,

    /// <summary>The token holds the permission, and Graph still refused the call (401 or 403): usually a setting on
    /// the other side, such as a mailbox's or a calendar's sharing, a room's settings, a policy or a licence.</summary>
    RefusedByGraph,
}

/// <summary>Who's asking, so a problem's fix names the right command and an IT request says what it's for.</summary>
public sealed record PermissionContext(string Tool)
{
    /// <summary>What the permission unlocks, in the tool's words ("free: Teams status"). Optional.</summary>
    public string? Feature { get; init; }

    /// <summary>The tool's sign-in at a console. Default "&lt;tool&gt; sign-in".</summary>
    public string? SignInCommand { get; init; }

    /// <summary>The command that asks for this permission, when it isn't the plain sign-in
    /// ("calendar-report sign-in --presence"). Default <see cref="SignInCommand"/>.</summary>
    public string? ConsentCommand { get; init; }

    /// <summary>The app the tools sign in through. Default Microsoft's Graph Command Line Tools.</summary>
    public string AppId { get; init; } = Graph.CliClientId;

    internal string SignIn => SignInCommand ?? $"{Tool} sign-in";
    internal string Consent => ConsentCommand ?? SignIn;
}

/// <summary>A failed token request or refused call, classified: which kind, the permissions involved, Microsoft's or
/// Graph's error code, what happened, and the fix to give the person.</summary>
public sealed record PermissionProblem(PermissionProblemKind Kind, IReadOnlyList<string> Permissions, string? Code, string Detail, string Fix)
{
    /// <summary>For <see cref="PermissionProblemKind.NotConsented"/>: whether this organisation may still need an
    /// admin to approve it (what users may consent to couldn't be read).</summary>
    public bool MayNeedAdmin { get; init; }

    /// <summary>For <see cref="PermissionProblemKind.NeedsAdmin"/> (and a possible one): the request for IT, word
    /// for word: the permission, the app's name and id, the tool and feature, and why.</summary>
    public string? ItRequest { get; init; }

    /// <summary>A short phrase: "Place.Read.All needs an admin's approval", "the sign-in has expired".</summary>
    public string Summary => Kind switch
    {
        PermissionProblemKind.NotConsented => $"{Names} not consented{(MayNeedAdmin ? " (it may need an admin)" : "")}",
        PermissionProblemKind.NeedsAdmin => $"{Names} needs an admin's approval",
        PermissionProblemKind.SignInExpired => Detail,
        _ => Detail,
    };

    /// <summary>The summary, the code, and the fix, as one line for a log or a message.</summary>
    public string Message => $"{Summary}{(Code is { Length: > 0 } && Kind != PermissionProblemKind.RefusedByGraph ? $" ({Code})" : "")}: {Fix}";

    private string Names => Permissions.Count == 0 ? "a permission" : string.Join(", ", Permissions);

    public override string ToString() => Message;
}

/// <summary>Classifies a failed silent token request or a refused Graph call (<see cref="PermissionProblem"/>), and
/// reads the scopes a token holds. Pure: <see cref="GraphClient.ExplainAsync"/> adds what Graph can say about which
/// permissions need an admin.</summary>
public static partial class PermissionProblems
{
    /// <summary>The name this app goes by in a consent prompt and an IT request.</summary>
    public static string AppName(string appId, string? directoryName = null)
    {
        var name = appId == Graph.CliClientId ? "Microsoft Graph Command Line Tools" : $"the app {appId}";
        return directoryName is { Length: > 0 } && !directoryName.Equals(name, StringComparison.OrdinalIgnoreCase)
            ? $"{name} (\"{directoryName}\" in Entra ID)"
            : name;
    }

    /// <summary>A failure as a permission problem, or null when it's something else (a network failure, a 404). Knows
    /// <see cref="SignInNeededException"/> (with or without its <see cref="SignInNeededException.Problem"/>), MSAL's
    /// exceptions, and <see cref="GraphRequestException"/> with 401 or 403.</summary>
    public static PermissionProblem? Classify(Exception error, IEnumerable<string> scopes, PermissionContext context, string? what = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(context);
        var wanted = scopes.ToList();
        return error switch
        {
            SignInNeededException { Problem: { } problem } => Retarget(problem, wanted.Count > 0 ? wanted : problem.Permissions, context),
            SignInNeededException { InnerException: Microsoft.Identity.Client.MsalException msal } => FromMsal(msal.ErrorCode, null, msal.Message, wanted, context),
            SignInNeededException named when Aadsts().IsMatch(named.Message) => FromMsal(null, null, named.Message, wanted, context),
            SignInNeededException => SignInGone("not signed in", null, context),
            Microsoft.Identity.Client.MsalUiRequiredException ui => FromMsal(ui.ErrorCode, ui.Classification.ToString(), ui.Message, wanted, context),
            Microsoft.Identity.Client.MsalServiceException service => FromMsal(service.ErrorCode, null, service.Message, wanted, context),
            GraphRequestException { Status: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } graph =>
                Refused(graph, what ?? PathOf(graph.Url), wanted),
            _ => null,
        };
    }

    /// <summary>A silent (or browser) token request MSAL refused: its error code ("invalid_grant"), classification
    /// ("ConsentRequired") and message (which carries the AADSTS code).</summary>
    public static PermissionProblem FromMsal(string? errorCode, string? classification, string? message, IReadOnlyList<string> scopes,
        PermissionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var aadsts = message is null ? null : Aadsts().Match(message) is { Success: true } m ? m.Value : null;
        var code = aadsts ?? errorCode;
        switch (aadsts)
        {
            case "AADSTS90094" or "AADSTS90095" or "AADSTS90099":
                return NeedsAdmin(scopes, code, context, rules: null, why: "this organisation needs an admin to approve it");
            case "AADSTS65001" or "AADSTS65004":
                return NotConsented(scopes, code, context, mayNeedAdmin: true);
        }
        if (classification == "ConsentRequired")
            return NotConsented(scopes, code, context, mayNeedAdmin: true);
        if (errorCode is "access_denied" or "authentication_canceled")
            return NotConsented(scopes, code, context, mayNeedAdmin: true) with
            {
                Fix = $"the sign-in was {(errorCode == "access_denied" ? "refused" : "closed")} before it finished: run `{context.Consent}` at a console; "
                      + $"if Microsoft says \"Approval required\", {ItAsk(scopes, context, null)}",
            };
        return SignInGone("the sign-in has expired", code, context);
    }

    /// <summary>Graph refused a call (401 or 403). what names the call ("/places", "GET /me/presence").</summary>
    public static PermissionProblem Refused(GraphRequestException error, string what, IReadOnlyList<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(error);
        var detail = $"Graph refused {what} with {(int)error.Status}";
        if (error.Code is { Length: > 0 } code)
            detail += " " + code;
        if (error.GraphMessage is { Length: > 0 } message)
        {
            message = message.ReplaceLineEndings(" ").Trim().TrimEnd('.');
            detail += ": " + (message.Length <= 100 ? message : message[..100] + "...");
        }
        return new PermissionProblem(PermissionProblemKind.RefusedByGraph, scopes, error.Code, detail,
            scopes.Count == 0
                ? "often a setting on the other side (a mailbox's or calendar's sharing, a room's settings, a policy or a licence)"
                : $"the sign-in holds {string.Join(", ", scopes)}, so it's usually a setting on the other side "
                  + "(a mailbox's or calendar's sharing, a room's settings, a policy or a licence)");
    }

    /// <summary>Not consented: the fix is the tool's sign-in; mayNeedAdmin adds what to do if Microsoft asks for an
    /// approval.</summary>
    public static PermissionProblem NotConsented(IReadOnlyList<string> scopes, string? code, PermissionContext context, bool mayNeedAdmin)
    {
        ArgumentNullException.ThrowIfNull(context);
        var fix = $"run `{context.Consent}` at a console and accept the prompt";
        if (mayNeedAdmin)
            fix += $"; if Microsoft says \"Approval required\", {ItAsk(scopes, context, null)}";
        return new PermissionProblem(PermissionProblemKind.NotConsented, scopes, code, "not consented", fix)
        {
            MayNeedAdmin = mayNeedAdmin,
            ItRequest = mayNeedAdmin ? ItRequestText(scopes, context, null, null) : null,
        };
    }

    /// <summary>Needs an admin: the fix is the IT request.</summary>
    public static PermissionProblem NeedsAdmin(IReadOnlyList<string> scopes, string? code, PermissionContext context, ConsentRules? rules, string? why)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new PermissionProblem(PermissionProblemKind.NeedsAdmin, scopes, code, "needs an admin", ItAsk(scopes, context, rules?.AppDisplayName))
        {
            ItRequest = ItRequestText(scopes, context, rules?.AppDisplayName, why),
        };
    }

    private static PermissionProblem SignInGone(string detail, string? code, PermissionContext context) =>
        new(PermissionProblemKind.SignInExpired, [], code, detail, $"run `{context.SignIn}` at a console");

    /// <summary>The same problem for another tool and permissions (a problem made inside the sign-in knows neither).</summary>
    private static PermissionProblem Retarget(PermissionProblem problem, IReadOnlyList<string> scopes, PermissionContext context) =>
        problem.Kind switch
        {
            PermissionProblemKind.NotConsented => NotConsented(scopes, problem.Code, context, problem.MayNeedAdmin),
            PermissionProblemKind.NeedsAdmin => NeedsAdmin(scopes, problem.Code, context, null, null),
            PermissionProblemKind.SignInExpired => SignInGone(problem.Detail, problem.Code, context),
            _ => problem,
        };

    private static string ItAsk(IReadOnlyList<string> scopes, PermissionContext context, string? directoryName) =>
        $"ask IT to approve {(scopes.Count == 0 ? "the permission" : string.Join(", ", scopes))} (delegated, Microsoft Graph) for "
        + $"{AppName(context.AppId, directoryName)}, app id {context.AppId}";

    /// <summary>The IT request, word for word.</summary>
    public static string ItRequestText(IReadOnlyList<string> scopes, PermissionContext context, string? directoryName, string? why)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(context);
        var names = scopes.Count == 0 ? "the permission" : string.Join(", ", scopes);
        var text = new StringBuilder();
        text.Append($"Please grant admin consent for the delegated Microsoft Graph permission{(scopes.Count == 1 ? "" : "s")} {names} ");
        text.Append($"to the enterprise application {AppName(context.AppId, directoryName)} (app id {context.AppId}). ");
        text.Append($"It's for {context.Tool}{(context.Feature is { Length: > 0 } f ? $" ({f})" : "")}, which acts only as me, with my own access");
        text.Append(why is { Length: > 0 } ? $"; {why}." : ".");
        return text.ToString();
    }

    /// <summary>The delegated permissions an access token carries (its scp claim), or null when it isn't a JWT that
    /// can be read. Only the names are read; the token is never kept or shown.</summary>
    public static IReadOnlySet<string>? TokenScopes(string accessToken)
    {
        var parts = accessToken?.Split('.') ?? [];
        if (parts.Length < 2)
            return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            if (JsonNode.Parse(Convert.FromBase64String(payload)) is not JsonObject claims || claims["scp"] is not JsonValue scp
                || !scp.TryGetValue<string>(out var text))
                return null;
            return text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    internal static string PathOf(string url)
    {
        var path = url.StartsWith(Graph.BaseUrl, StringComparison.Ordinal) ? url[Graph.BaseUrl.Length..] : url;
        var query = path.IndexOf('?', StringComparison.Ordinal);
        return query >= 0 ? path[..query] : path;
    }

    [GeneratedRegex(@"AADSTS\d+")]
    private static partial Regex Aadsts();
}

/// <summary>What the organisation's directory says about consent: which Graph permissions are admin-only
/// (<c>type = Admin</c> on Microsoft Graph's service principal), what users may consent to themselves
/// (<c>/policies/authorizationPolicy</c>'s permission grant policies, and the permissions classified low risk), and
/// the app's name in the directory. Read with the sign-in's own <c>.default</c> token; any part that can't be read
/// is left unknown, which makes an answer "may need an admin" rather than wrong.</summary>
public sealed class ConsentRules
{
    /// <summary>Nothing known.</summary>
    public static ConsentRules Unknown { get; } = new();

    /// <summary>Microsoft Graph's delegated permissions by name, with their type ("Admin" or "User"); null when they
    /// couldn't be read.</summary>
    public IReadOnlyDictionary<string, string>? Types { get; init; }

    /// <summary>The permission grant policies users have (authorizationPolicy's permissionGrantPoliciesAssigned);
    /// null when the policy couldn't be read.</summary>
    public IReadOnlyList<string>? UserConsentPolicies { get; init; }

    /// <summary>The permissions classified low risk (users may consent to these under the "low" policy); null when
    /// they couldn't be read.</summary>
    public IReadOnlySet<string>? LowRisk { get; init; }

    /// <summary>The app's display name in this directory, which may differ from Microsoft's name for it.</summary>
    public string? AppDisplayName { get; init; }

    /// <summary>When these were read.</summary>
    public DateTimeOffset? ReadAt { get; init; }

    /// <summary>True: only an admin can grant it; false: the person can consent themselves; null: can't tell. why
    /// says which rule decided.</summary>
    public bool? NeedsAdmin(string permission, out string why)
    {
        if (Types is not null && Types.TryGetValue(permission, out var type) && type.Equals("Admin", StringComparison.OrdinalIgnoreCase))
        {
            why = $"{permission} is an admin-only permission";
            return true;
        }
        if (UserConsentPolicies is { } policies)
        {
            var self = policies.Where(p => p.StartsWith("ManagePermissionGrantsForSelf.", StringComparison.OrdinalIgnoreCase)).ToList();
            if (self.Count == 0)
            {
                why = "users here can't consent to apps themselves";
                return true;
            }
            if (Types is not null && !Types.ContainsKey(permission))
            {
                why = $"{permission} isn't one of Microsoft Graph's delegated permissions";
                return null;
            }
            if (self.Any(p => p.EndsWith(".microsoft-user-default-legacy", StringComparison.OrdinalIgnoreCase)))
            {
                why = "users here may consent to it";
                return false;
            }
            if (self.All(p => p.EndsWith(".microsoft-user-default-low", StringComparison.OrdinalIgnoreCase)) && LowRisk is { } low)
            {
                if (low.Contains(permission))
                {
                    why = $"{permission} is classified low risk, which users here may consent to";
                    return false;
                }
                why = "users here may consent only to permissions classified low risk";
                return true;
            }
        }
        why = "what users may consent to here couldn't be read";
        return null;
    }

    /// <summary>Reads the rules through this client with its <c>.default</c> token (never a browser). Each part that
    /// fails is left unknown.</summary>
    public static async Task<ConsentRules> ReadAsync(GraphClient graph, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        string[] scopes = [GraphClient.DefaultScope];
        async Task<JsonObject?> Get(string url)
        {
            try
            {
                return await graph.RequestAsync(url, HttpMethod.Get, null, scopes, null, interactive: false, cancel).ConfigureAwait(false);
            }
            catch (Exception error) when (error is GraphRequestException or SignInNeededException or HttpRequestException
                                          or TaskCanceledException or JsonException or InvalidOperationException
                                          && !cancel.IsCancellationRequested)
            {
                return null;
            }
        }

        Dictionary<string, string>? types = null;
        HashSet<string>? low = null;
        var resource = await Get($"/servicePrincipals(appId='{GraphClient.GraphResourceAppId}')?$select=id,oauth2PermissionScopes").ConfigureAwait(false);
        if (resource?["oauth2PermissionScopes"] is JsonArray list)
        {
            types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in list.OfType<JsonObject>())
                if (Text(s, "value") is { Length: > 0 } name)
                    types[name] = Text(s, "type") ?? "";
            if (Text(resource, "id") is { Length: > 0 } id
                && await Get($"/servicePrincipals/{Uri.EscapeDataString(id)}/delegatedPermissionClassifications").ConfigureAwait(false) is { } cls
                && cls["value"] is JsonArray classified)
                low = classified.OfType<JsonObject>().Where(c => Text(c, "classification") == "low")
                    .Select(c => Text(c, "permissionName")).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        List<string>? policies = null;
        if (await Get("/policies/authorizationPolicy?$select=defaultUserRolePermissions").ConfigureAwait(false) is { } policy
            && policy["defaultUserRolePermissions"]?["permissionGrantPoliciesAssigned"] is JsonArray assigned)
            policies = assigned.Select(a => a is JsonValue v && v.TryGetValue<string>(out var t) ? t : null).OfType<string>().ToList();
        var app = await Get($"/servicePrincipals(appId='{graph.Options.ClientId}')?$select=displayName").ConfigureAwait(false);
        return new ConsentRules
        {
            Types = types,
            UserConsentPolicies = policies,
            LowRisk = low,
            AppDisplayName = app is null ? null : Text(app, "displayName"),
            ReadAt = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>As JSON, for a file kept beside the token cache (names only: nothing personal or secret).</summary>
    public string ToJson()
    {
        var o = new JsonObject
        {
            ["read_at"] = ReadAt?.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            ["app_display_name"] = AppDisplayName,
            ["admin_only"] = Types is null ? null : new JsonArray(Types.Where(t => t.Value == "Admin").Select(t => t.Key).Order(StringComparer.Ordinal).Select(k => (JsonNode?)k).ToArray()),
            ["user_type"] = Types is null ? null : new JsonArray(Types.Where(t => t.Value != "Admin").Select(t => t.Key).Order(StringComparer.Ordinal).Select(k => (JsonNode?)k).ToArray()),
            ["user_consent_policies"] = UserConsentPolicies is null ? null : new JsonArray(UserConsentPolicies.Select(p => (JsonNode?)p).ToArray()),
            ["low_risk"] = LowRisk is null ? null : new JsonArray(LowRisk.Order(StringComparer.Ordinal).Select(p => (JsonNode?)p).ToArray()),
        };
        return o.ToJsonString();
    }

    /// <summary>From <see cref="ToJson"/>; null when the text isn't that.</summary>
    public static ConsentRules? FromJson(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject o)
                return null;
            Dictionary<string, string>? types = null;
            if (o["admin_only"] is JsonArray admin && o["user_type"] is JsonArray user)
            {
                types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var n in Names(user))
                    types[n] = "User";
                foreach (var n in Names(admin))
                    types[n] = "Admin";
            }
            return new ConsentRules
            {
                Types = types,
                UserConsentPolicies = o["user_consent_policies"] is JsonArray p ? Names(p).ToList() : null,
                LowRisk = o["low_risk"] is JsonArray l ? Names(l).ToHashSet(StringComparer.OrdinalIgnoreCase) : null,
                AppDisplayName = Text(o, "app_display_name"),
                ReadAt = Text(o, "read_at") is { } at && DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var when) ? when : null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Names(JsonArray a) =>
        a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>();

    private static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
