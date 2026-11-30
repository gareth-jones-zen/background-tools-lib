using System.Net;
using System.Text;

namespace M365Graph.Tests;

public class PermissionsTests : Temp
{
    private static readonly PermissionContext Context = new("calendar-report")
    {
        Feature = "free: Teams status",
        ConsentCommand = "calendar-report sign-in --presence",
    };

    /// <summary>A token-shaped string whose payload carries these scopes (never a real token).</summary>
    internal static string Jwt(string scp)
    {
        static string Part(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{Part("{\"alg\":\"none\"}")}.{Part($"{{\"scp\":\"{scp}\",\"name\":\"x\"}}")}.sig";
    }

    private static ConsentRules Rules(params string[] policies) => new()
    {
        Types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Place.Read.All"] = "Admin",
            ["Presence.Read.All"] = "User",
            ["User.Read"] = "User",
            ["Mail.Read"] = "User",
        },
        UserConsentPolicies = policies,
        LowRisk = new HashSet<string>(["User.Read"], StringComparer.OrdinalIgnoreCase),
        AppDisplayName = "Microsoft Graph PowerShell",
        ReadAt = Fake.Now,
    };

    [Fact]
    public void Consent_required_is_not_consented_and_may_need_an_admin()
    {
        var problem = PermissionProblems.FromMsal("invalid_grant", "ConsentRequired",
            "AADSTS65001: The user or administrator has not consented to use the application.", ["Presence.Read.All"], Context);
        Assert.Equal(PermissionProblemKind.NotConsented, problem.Kind);
        Assert.Equal("AADSTS65001", problem.Code);
        Assert.True(problem.MayNeedAdmin);
        Assert.Equal(["Presence.Read.All"], problem.Permissions);
        Assert.StartsWith("Presence.Read.All not consented (it may need an admin) (AADSTS65001): run `calendar-report sign-in --presence` at a console",
            problem.Message);
        Assert.Contains("ask IT to approve Presence.Read.All (delegated, Microsoft Graph) for Microsoft Graph Command Line Tools, app id "
                        + Graph.CliClientId, problem.Message);
    }

    [Fact]
    public void Admin_consent_required_is_needs_an_admin_with_the_it_request()
    {
        var problem = PermissionProblems.FromMsal("invalid_grant", "None", "AADSTS90094: Admin consent is required.", ["Place.Read.All"], Context);
        Assert.Equal(PermissionProblemKind.NeedsAdmin, problem.Kind);
        Assert.Equal("Place.Read.All needs an admin's approval (AADSTS90094): ask IT to approve Place.Read.All (delegated, Microsoft Graph) "
                     + $"for Microsoft Graph Command Line Tools, app id {Graph.CliClientId}", problem.Message);
        Assert.Contains("It's for calendar-report (free: Teams status)", problem.ItRequest);
        Assert.Contains("delegated Microsoft Graph permission Place.Read.All", problem.ItRequest);
    }

    [Theory]
    [InlineData("invalid_grant", "BasicAction", "AADSTS700082: The refresh token has expired due to inactivity.", "AADSTS700082")]
    [InlineData("invalid_grant", "AdditionalAction", "AADSTS50076: Due to a configuration change you must use MFA.", "AADSTS50076")]
    [InlineData("interaction_required", "None", "No AADSTS code here.", "interaction_required")]
    public void Anything_else_from_the_sign_in_is_an_expired_sign_in(string code, string classification, string message, string expected)
    {
        var problem = PermissionProblems.FromMsal(code, classification, message, ["Mail.Read"], Context);
        Assert.Equal(PermissionProblemKind.SignInExpired, problem.Kind);
        Assert.Equal(expected, problem.Code);
        Assert.Equal($"the sign-in has expired ({expected}): run `calendar-report sign-in` at a console", problem.Message);
    }

    [Fact]
    public void A_403_is_refused_by_graph_with_its_code_and_message()
    {
        var error = new GraphRequestException(HttpStatusCode.Forbidden, "GET", Graph.BaseUrl + "/places/microsoft.graph.room?$top=100",
            "{\"error\":{\"code\":\"ErrorAccessDenied\",\"message\":\"Access is denied. Check credentials and try again.\"}}");
        Assert.Equal("ErrorAccessDenied", error.Code);
        var problem = PermissionProblems.Classify(error, ["Place.Read.All"], Context);
        Assert.Equal(PermissionProblemKind.RefusedByGraph, problem!.Kind);
        Assert.Equal("Graph refused /places/microsoft.graph.room with 403 ErrorAccessDenied: Access is denied. Check credentials and try again",
            problem.Detail);
        Assert.StartsWith("Graph refused /places/microsoft.graph.room with 403 ErrorAccessDenied: Access is denied. Check credentials and try again: "
                          + "the sign-in holds Place.Read.All", problem.Message);
    }

    [Fact]
    public void A_404_or_a_network_failure_is_not_a_permission_problem()
    {
        Assert.Null(PermissionProblems.Classify(new GraphRequestException(HttpStatusCode.NotFound, "GET", "/me", "{}"), ["User.Read"], Context));
        Assert.Null(PermissionProblems.Classify(new HttpRequestException("reset"), ["User.Read"], Context));
    }

    [Fact]
    public void No_sign_in_at_all_is_an_expired_sign_in_with_the_tools_sign_in()
    {
        var problem = PermissionProblems.Classify(new SignInNeededException("No cached sign-in"), ["Mail.Read"], Context);
        Assert.Equal(PermissionProblemKind.SignInExpired, problem!.Kind);
        Assert.Equal("not signed in: run `calendar-report sign-in` at a console", problem.Message);
    }

    [Fact]
    public async Task A_silent_refusal_keeps_what_microsoft_said()
    {
        var msal = new FakeMsal();
        msal.Silent.Enqueue(() => throw new SilentRefusedException("invalid_grant", "ConsentRequired", "AADSTS65001: not consented"));
        var error = await Assert.ThrowsAsync<SignInNeededException>(() => Fake.SignIn(msal)
            .TokenAsync(new GraphClientOptions { SignInHint = "Run calendar-report sign-in." }, ["Presence.Read.All"], false, _ => { }, CancellationToken.None));
        Assert.Equal("Presence.Read.All isn't consented for this sign-in (AADSTS65001). Run calendar-report sign-in.", error.Message);
        Assert.Equal(PermissionProblemKind.NotConsented, error.Problem!.Kind);
        var mine = PermissionProblems.Classify(error, ["Presence.Read.All"], Context)!;
        Assert.Contains("`calendar-report sign-in --presence`", mine.Fix);
    }

    [Fact]
    public async Task An_expired_refresh_says_so()
    {
        var msal = new FakeMsal();
        msal.Silent.Enqueue(() => throw new SilentRefusedException("invalid_grant", "BasicAction", "AADSTS700082: expired"));
        var error = await Assert.ThrowsAsync<SignInNeededException>(() => Fake.SignIn(msal)
            .TokenAsync(new GraphClientOptions { SignInHint = "Run it." }, ["Mail.Read"], false, _ => { }, CancellationToken.None));
        Assert.Equal("The sign-in has expired (AADSTS700082). Run it.", error.Message);
        Assert.Equal(PermissionProblemKind.SignInExpired, error.Problem!.Kind);
    }

    [Fact]
    public void Token_scopes_are_read_from_the_payload_and_anything_else_is_null()
    {
        Assert.Equal(["Mail.Read", "User.Read"], PermissionProblems.TokenScopes(Jwt("User.Read Mail.Read"))!.Order());
        Assert.True(PermissionProblems.TokenScopes(Jwt("Place.Read.All"))!.Contains("place.read.all"));
        Assert.Null(PermissionProblems.TokenScopes("tok"));
        Assert.Null(PermissionProblems.TokenScopes("a.!!!.c"));
    }

    [Theory]
    [InlineData("Place.Read.All", true, "ManagePermissionGrantsForSelf.microsoft-user-default-legacy")]
    [InlineData("Presence.Read.All", false, "ManagePermissionGrantsForSelf.microsoft-user-default-legacy")]
    [InlineData("Presence.Read.All", true, "ManagePermissionGrantsForSelf.microsoft-user-default-low")]
    [InlineData("User.Read", false, "ManagePermissionGrantsForSelf.microsoft-user-default-low")]
    [InlineData("Presence.Read.All", true, "ManagePermissionGrantsForOwnedResource.microsoft-dynamically-managed-permissions-for-team")]
    [InlineData("Presence.Read.All", null, "ManagePermissionGrantsForSelf.microsoft-user-default-recommended")]
    [InlineData("Unheard.Of", null, "ManagePermissionGrantsForSelf.microsoft-user-default-legacy")]
    public void Consent_rules_say_whether_an_admin_is_needed(string permission, bool? expected, string policy)
    {
        Assert.Equal(expected, Rules(policy).NeedsAdmin(permission, out var why));
        Assert.NotEmpty(why);
    }

    [Fact]
    public void Unknown_rules_can_tell_only_from_nothing()
    {
        Assert.Null(ConsentRules.Unknown.NeedsAdmin("Presence.Read.All", out var why));
        Assert.Equal("what users may consent to here couldn't be read", why);
    }

    [Fact]
    public void Consent_rules_survive_a_round_trip_through_json()
    {
        var back = ConsentRules.FromJson(Rules("ManagePermissionGrantsForSelf.microsoft-user-default-low").ToJson())!;
        Assert.Equal("Admin", back.Types!["Place.Read.All"]);
        Assert.Equal("User", back.Types["Mail.Read"]);
        Assert.Equal(["ManagePermissionGrantsForSelf.microsoft-user-default-low"], back.UserConsentPolicies);
        Assert.Contains("User.Read", back.LowRisk!);
        Assert.Equal("Microsoft Graph PowerShell", back.AppDisplayName);
        Assert.Equal(Fake.Now, back.ReadAt);
        Assert.Null(ConsentRules.FromJson("not json"));
    }

    private static GraphClient Client(FakeHandler http, FakeMsal msal, ConsentRules? rules, string? rulesPath = "") =>
        new(new GraphClientOptions { ConsentRules = rules, ConsentRulesPath = rulesPath, Log = _ => { } }, new HttpClient(http), Fake.SignIn(msal),
            (_, _) => Task.CompletedTask, () => Fake.Now);

    [Fact]
    public async Task Explain_names_only_the_missing_permission_and_whether_it_needs_an_admin()
    {
        var msal = new FakeMsal();
        msal.Silent.Enqueue(() => throw new SilentRefusedException("invalid_grant", "ConsentRequired", "AADSTS65001: not consented"));
        msal.Silent.Enqueue(() => new AccessToken(Jwt("User.Read Calendars.Read"), Fake.Now.AddHours(1)));
        var graph = Client(new FakeHandler(), msal, Rules("ManagePermissionGrantsForSelf.microsoft-user-default-low"));
        var error = await Assert.ThrowsAsync<SignInNeededException>(() => graph.TokenAsync(["Calendars.Read", "Presence.Read.All"], interactive: false));

        var problem = await graph.ExplainAsync(error, ["Calendars.Read", "Presence.Read.All"], Context);

        Assert.Equal(PermissionProblemKind.NeedsAdmin, problem!.Kind);
        Assert.Equal(["Presence.Read.All"], problem.Permissions);
        Assert.Equal("AADSTS65001", problem.Code);
        Assert.Contains("(\"Microsoft Graph PowerShell\" in Entra ID)", problem.Fix);
        Assert.EndsWith("users here may consent only to permissions classified low risk.", problem.ItRequest);
    }

    [Fact]
    public async Task Explain_says_not_consented_where_users_may_consent()
    {
        var msal = new FakeMsal();
        msal.Silent.Enqueue(() => new AccessToken(Jwt("User.Read"), Fake.Now.AddHours(1)));
        var graph = Client(new FakeHandler(), msal, Rules("ManagePermissionGrantsForSelf.microsoft-user-default-legacy"));
        var error = new SignInNeededException("x", PermissionProblems.NotConsented(["Mail.Read"], "AADSTS65001", new PermissionContext("t"), true));

        var problem = await graph.ExplainAsync(error, ["Mail.Read"], Context);

        Assert.Equal(PermissionProblemKind.NotConsented, problem!.Kind);
        Assert.False(problem.MayNeedAdmin);
        Assert.Equal("Mail.Read not consented (AADSTS65001): run `calendar-report sign-in --presence` at a console and accept the prompt", problem.Message);
    }

    [Fact]
    public async Task A_403_with_the_permission_held_stays_refused_and_without_it_becomes_a_consent_problem()
    {
        var refused = new GraphRequestException(HttpStatusCode.Forbidden, "GET", "/me/presence", "{\"error\":{\"code\":\"Forbidden\"}}");

        var msal = new FakeMsal();
        msal.Silent.Enqueue(() => new AccessToken(Jwt("Presence.Read.All"), Fake.Now.AddHours(1)));
        var held = await Client(new FakeHandler(), msal, Rules()).ExplainAsync(refused, ["Presence.Read.All"], Context, "GET /me/presence");
        Assert.Equal(PermissionProblemKind.RefusedByGraph, held!.Kind);
        Assert.Equal("Graph refused GET /me/presence with 403 Forbidden", held.Detail);

        msal = new FakeMsal();
        msal.Silent.Enqueue(() => new AccessToken(Jwt("User.Read"), Fake.Now.AddHours(1)));
        var missing = await Client(new FakeHandler(), msal, Rules()).ExplainAsync(refused, ["Place.Read.All"], Context);
        Assert.Equal(PermissionProblemKind.NeedsAdmin, missing!.Kind);
        Assert.Contains("Place.Read.All is an admin-only permission", missing.ItRequest);
    }

    [Fact]
    public async Task Rules_kept_beside_the_cache_are_used_for_a_week_without_reading_graph()
    {
        var path = Path.Combine(Folder, "graph-consent-rules.json");
        File.WriteAllText(path, Rules("ManagePermissionGrantsForSelf.microsoft-user-default-legacy").ToJson());
        var msal = new FakeMsal();
        msal.Silent.Enqueue(() => new AccessToken(Jwt("User.Read"), Fake.Now.AddHours(1)));
        var http = new FakeHandler();   // any request fails the test

        var problem = await Client(http, msal, null, path).ExplainAsync(
            new SignInNeededException("x", PermissionProblems.NotConsented(["Place.Read.All"], null, Context, true)), ["Place.Read.All"], Context);

        Assert.Equal(PermissionProblemKind.NeedsAdmin, problem!.Kind);
        Assert.Empty(http.Seen);
    }

    [Fact]
    public async Task Rules_are_read_from_graph_with_the_default_token_and_kept()
    {
        var path = Path.Combine(Folder, "rules.json");
        var msal = new FakeMsal();
        for (var i = 0; i < 3; i++)
            msal.Silent.Enqueue(() => new AccessToken(Jwt("User.Read Application.Read.All Policy.Read.All"), Fake.Now.AddHours(1)));
        var http = new FakeHandler();
        http.Reply(HttpStatusCode.OK, "{\"id\":\"g1\",\"oauth2PermissionScopes\":[{\"value\":\"Place.Read.All\",\"type\":\"Admin\"},{\"value\":\"Mail.Read\",\"type\":\"User\"}]}");
        http.Reply(HttpStatusCode.OK, "{\"value\":[{\"permissionName\":\"User.Read\",\"classification\":\"low\"}]}");
        http.Reply(HttpStatusCode.Forbidden, "{\"error\":{\"code\":\"Authorization_RequestDenied\"}}");
        http.Reply(HttpStatusCode.OK, "{\"displayName\":\"Microsoft Graph PowerShell\"}");

        var problem = await Client(http, msal, null, path).ExplainAsync(
            new SignInNeededException("x", PermissionProblems.NotConsented(["Mail.Read"], null, Context, true)), ["Mail.Read"], Context);

        // The policy couldn't be read, so a user-type permission may or may not need an admin.
        Assert.Equal(PermissionProblemKind.NotConsented, problem!.Kind);
        Assert.True(problem.MayNeedAdmin);
        Assert.Equal(4, http.Seen.Count);
        Assert.All(http.Seen, s => Assert.Equal(HttpMethod.Get, s.Method));
        Assert.Contains("/policies/authorizationPolicy", http.Seen[2].Url);
        var kept = ConsentRules.FromJson(File.ReadAllText(path))!;
        Assert.Equal("Admin", kept.Types!["Place.Read.All"]);
        Assert.Null(kept.UserConsentPolicies);
    }
}

public class ExplainMissingTests
{
    [Fact]
    public async Task Missing_scopes_are_explained_and_held_ones_are_null()
    {
        var msal = new FakeMsal();
        msal.Silent.Enqueue(() => new AccessToken(PermissionsTests.Jwt("User.Read Presence.Read.All"), Fake.Now.AddHours(1)));
        var rules = new ConsentRules
        {
            Types = new Dictionary<string, string> { ["Place.Read.All"] = "Admin", ["Presence.Read.All"] = "User" },
            UserConsentPolicies = ["ManagePermissionGrantsForSelf.microsoft-user-default-legacy"],
        };
        var graph = new GraphClient(new GraphClientOptions { ConsentRules = rules, Log = _ => { } }, new HttpClient(new FakeHandler()),
            Fake.SignIn(msal), (_, _) => Task.CompletedTask, () => Fake.Now);
        var context = new PermissionContext("calendar-report");

        Assert.Null(await graph.ExplainMissingAsync(["Presence.Read.All"], context));
        var problem = await graph.ExplainMissingAsync(["Presence.Read.All", "Place.Read.All"], context);
        Assert.Equal(PermissionProblemKind.NeedsAdmin, problem!.Kind);
        Assert.Equal(["Place.Read.All"], problem.Permissions);
        Assert.Null(problem.Code);
        Assert.StartsWith("Place.Read.All needs an admin's approval: ask IT", problem.Message);
    }

    [Fact]
    public async Task No_readable_sign_in_is_an_expired_one()
    {
        var graph = new GraphClient(new GraphClientOptions { Log = _ => { } }, new FakeHandler(), token: (_, _) => Task.FromResult("not-a-jwt"));
        var problem = await graph.ExplainMissingAsync(["Mail.Read"], new PermissionContext("t"));
        Assert.Equal(PermissionProblemKind.SignInExpired, problem!.Kind);
        Assert.Equal("not signed in: run `t sign-in` at a console", problem.Message);
    }
}

public class ClassifyMessageTests
{
    [Fact]
    public void An_aadsts_code_in_the_message_is_read_when_nothing_else_says()
    {
        var problem = PermissionProblems.Classify(new SignInNeededException("Sign-in failed: AADSTS90094: admin approval required"),
            ["Presence.Read.All"], new PermissionContext("calendar-report"));
        Assert.Equal(PermissionProblemKind.NeedsAdmin, problem!.Kind);
        Assert.Equal("AADSTS90094", problem.Code);
    }
}
