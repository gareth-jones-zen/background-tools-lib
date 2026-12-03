using System.Net;
using M365Graph;

namespace M365Graph.Tests;

public class AccessRefusalTests
{
    private static readonly PermissionContext Context = new("sharepoint-files");

    private static GraphRequestException Error(HttpStatusCode status, string code, string message) =>
        new(status, "GET", Graph.BaseUrl + "/shares/u!abc/driveItem", "{\"error\":{\"code\":\"" + code + "\",\"message\":\"" + message + "\"}}");

    [Fact]
    public void A_403_or_a_404_is_a_refusal_of_the_source()
    {
        Assert.Equal("refused with 403 accessDenied: Access denied", AccessRefusal.Reason(Error(HttpStatusCode.Forbidden, "accessDenied", "Access denied.")));
        Assert.Equal("not found, or not shared with you (404 itemNotFound)", AccessRefusal.Reason(Error(HttpStatusCode.NotFound, "itemNotFound", "The resource could not be found.")));
        Assert.True(AccessRefusal.Is(Error(HttpStatusCode.NotFound, "itemNotFound", "x")));
    }

    [Fact]
    public void A_403_with_the_permission_held_is_a_refusal_and_one_for_a_missing_permission_is_not()
    {
        var error = Error(HttpStatusCode.Forbidden, "accessDenied", "Access denied");
        var held = PermissionProblems.Classify(error, ["Files.ReadWrite.All"], Context);
        Assert.Equal(PermissionProblemKind.RefusedByGraph, held!.Kind);
        Assert.StartsWith("Graph refused /shares/u!abc/driveItem with 403 accessDenied", AccessRefusal.Reason(error, held));
        var missing = PermissionProblems.NotConsented(["Files.ReadWrite.All"], null, Context, mayNeedAdmin: false);
        Assert.Null(AccessRefusal.Reason(error, missing));
        var admin = PermissionProblems.NeedsAdmin(["ChannelMessage.Read.All"], "AADSTS90094", Context, null, "admin only");
        Assert.Null(AccessRefusal.Reason(error, admin));
    }

    [Fact]
    public void Anything_else_is_a_real_failure()
    {
        Assert.Null(AccessRefusal.Reason(Error(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable", "busy")));
        Assert.Null(AccessRefusal.Reason(Error(HttpStatusCode.BadRequest, "invalidRequest", "bad")));
        Assert.Null(AccessRefusal.Reason(new SignInNeededException("No cached sign-in")));
        Assert.Null(AccessRefusal.Reason(new HttpRequestException("no network")));
        Assert.False(AccessRefusal.Is(new IOException("disk")));
    }
}
