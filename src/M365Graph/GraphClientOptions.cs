namespace M365Graph;

/// <summary>The settings Python's Client takes, with the same defaults.</summary>
public sealed record GraphClientOptions
{
    /// <summary>The token cache file. Default %LOCALAPPDATA%\m365-graph\msal-cache.json.</summary>
    public string CachePath { get; init; } = Graph.DefaultCachePath;

    /// <summary>A tenant id or domain, or "organizations" for any work account.</summary>
    public string Tenant { get; init; } = "organizations";

    public string ClientId { get; init; } = Graph.CliClientId;

    /// <summary>The account a browser sign-in suggests.</summary>
    public string? LoginHint { get; init; }

    /// <summary>The scopes asked for when a call names none.</summary>
    public IReadOnlyList<string> Scopes { get; init; } = ["User.Read"];

    /// <summary>True may open a browser; false never does (SignInNeededException instead); null decides by whether
    /// anyone is at the console (<see cref="Unattended.Now"/>).</summary>
    public bool? Interactive { get; init; }

    /// <summary>Shown in SignInNeededException, so each tool can say how its own users sign in.</summary>
    public string SignInHint { get; init; } = "Sign in again at a console: python -m m365_graph sign-in";

    /// <summary>Receives slow-call and retry notices. Default: standard error.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>The consent rules <see cref="GraphClient.ExplainAsync"/> uses, when the caller has them (a test, or a
    /// program that has just read them): nothing is read from Graph or a file.</summary>
    public ConsentRules? ConsentRules { get; init; }

    /// <summary>Where <see cref="GraphClient.ExplainAsync"/> keeps the consent rules it reads from Graph, for a week, so
    /// a scheduled run doesn't read them every time. Default graph-consent-rules.json beside the token cache; "" keeps
    /// none.</summary>
    public string? ConsentRulesPath { get; init; }

    /// <summary>The cap on Outlook requests in flight (<see cref="M365Graph.OutlookLimiter"/>). Null: the machine-wide
    /// <see cref="OutlookLimiter.Machine"/> for a client made without a handler, none for one made with a handler (a
    /// tool's tests). <see cref="OutlookLimiter.None"/> turns it off.</summary>
    public OutlookLimiter? OutlookLimiter { get; init; }
}
