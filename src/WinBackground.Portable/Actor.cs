namespace WinBackground;

/// <summary>Who is behind a write: the tool on its own, or a person who ran one of its commands. The pause gate and the
/// outbound guard both decide by it: a soft pause lets a by-hand write go, and an override is only ever by hand.</summary>
public enum Actor
{
    /// <summary>The tool on its own: a rule, a watcher's pass, a scheduled run, an <c>auto</c> mode, or another tool
    /// calling it unattended (meeting-summaries calling teams-post with <c>--by auto</c>).</summary>
    Auto,

    /// <summary>A person, through one of the tool's commands with <c>--yes</c> (in a session, a console or a UI's button).</summary>
    Hand,
}

public static class ActorText
{
    /// <summary>"auto" or "hand", as the activity journal's <c>by</c> field writes it.</summary>
    public static string Name(this Actor actor) => actor == Actor.Hand ? "hand" : "auto";

    /// <summary>"auto" or "hand" (any case) as an Actor; anything else is a FormatException.</summary>
    public static Actor Parse(string text) => text?.Trim().ToLowerInvariant() switch
    {
        "auto" => Actor.Auto,
        "hand" => Actor.Hand,
        _ => throw new FormatException($"'{text}' isn't auto or hand"),
    };
}
