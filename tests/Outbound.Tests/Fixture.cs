using BackgroundTools.Outbound;

namespace Outbound.Tests;

/// <summary>A config folder with the kit's tier as the library ships it and an owner's tier with made-up terms.
/// Every term, name and address here is fictional.</summary>
internal static class Fixture
{
    /// <summary>Two fictional code names, their mis-hearings, and one extra pattern.</summary>
    public const string OwnerTier = """
        [[term]]
        alias = "code name A"
        term = "Bluebell"
        heard = ["blue bell", "bluebel"]
        why = "Need-to-know (test, 2026-12-11)"

        [[term]]
        alias = "code name B"
        term = "Kestrel"
        patterns = ['\bkes-?trel-?\d+\b']

        [drafts]
        markers = ["[QQ]"]
        """;

    /// <summary>Every form of the fixture terms the guard must never print.</summary>
    public static readonly string[] Words = ["Bluebell", "blue bell", "bluebel", "Kestrel", "kestrel-42"];

    public static string Folder(string? owner = OwnerTier, string? kit = null, params (string Name, string Text)[] more)
    {
        var dir = TestTemp.NewFolder("guard");
        File.WriteAllText(Path.Combine(dir, "outbound-guard-kit.toml"), kit ?? OutboundGuard.KitTierText);
        if (owner is not null)
            File.WriteAllText(Path.Combine(dir, "outbound-guard.toml"), owner);
        foreach (var (name, text) in more)
            File.WriteAllText(Path.Combine(dir, name), text);
        return dir;
    }

    public static readonly GuardOptions Options = new() { OrgDomains = ["example.org"] };

    public static OutboundGuard Guard(string? owner = OwnerTier, GuardOptions? options = null) =>
        OutboundGuard.LoadFolder(Folder(owner), options ?? Options);

    public static readonly string[] Inside = ["ann@example.org", "bob@team.example.org"];
    public static readonly string[] Outside = ["ann@example.org", "someone@elsewhere.example.net"];

    public static Verdict Check(OutboundGuard guard, string body, string[]? to = null, WinBackground.Actor by = WinBackground.Actor.Auto, string? subject = null) =>
        guard.Check(new OutboundMessage { Tool = "test", Recipients = to ?? Inside, Body = body, Subject = subject, By = by, Destination = "a test chat" });

    /// <summary>Fails if any form of a fixture term is in the text.</summary>
    public static void NoTerm(string? text)
    {
        if (text is null)
            return;
        foreach (var w in Words)
            Assert.DoesNotContain(w, text, StringComparison.OrdinalIgnoreCase);
    }
}
