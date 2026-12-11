using WinBackground;

namespace BackgroundTools.Outbound;

/// <summary>Which checks run. Chosen from the recipients (<see cref="OutboundGuard.Check"/>), never by the caller,
/// except <see cref="Kit"/>, which only <see cref="OutboundGuard.CheckKit"/> runs.</summary>
public enum Profile
{
    /// <summary>Every recipient is in the organisation's domains: need-to-know terms, personnel markers, secrets,
    /// drafts, and the personal data set to <c>all</c>.</summary>
    Internal,

    /// <summary>Anyone outside, or the recipients unknown: all of internal, plus the personal data set to
    /// <c>external</c> and the organisation's internal host names.</summary>
    External,

    /// <summary>A note for a kit's maintainer, or the kit's pre-push check: all of external, plus the kit's terms (names
    /// from the settings and the directory), email addresses, GUIDs and Teams ids.</summary>
    Kit,
}

/// <summary>How a message's body is written. HTML is read as its text (tags out, entities decoded, link targets and
/// alternative text kept); markdown and text as they are.</summary>
public enum TextFormat
{
    Markdown,
    Text,
    Html,
}

/// <summary>Which prompt a <see cref="OutboundGuard.PromptBlock"/> is for: it decides the block's last line.</summary>
public enum PromptUse
{
    /// <summary>meeting-summaries' draft: the record is the owner's, so the term may be written as said; the
    /// <c>data-sensitivity:</c> line names the alias.</summary>
    Summary,

    /// <summary>A version for others (meeting-summaries' shareable): never these words.</summary>
    Shareable,

    /// <summary>meeting-preps: the house rules say where a prep may name them.</summary>
    Prep,
}

/// <summary>What a finding is. The kinds are fixed; each tool's review items and logs name them as written here.</summary>
public static class FindingKind
{
    public const string NeedToKnow = "need-to-know";
    public const string Personnel = "personnel";
    public const string Secret = "secret";
    public const string Draft = "draft";
    public const string PersonalData = "personal-data";
    public const string InternalHost = "internal-host";
    public const string Kit = "kit";

    /// <summary>An attachment the guard can't read: an image, a zip, a PDF with no source given, a file that failed to open.</summary>
    public const string Unread = "unread";

    /// <summary>The guard itself failed on this message (a pattern that ran too long). Never overridable.</summary>
    public const string Guard = "guard";
}

/// <summary>A file sent or attached. Give its <see cref="Path"/>, its <see cref="Bytes"/> or its <see cref="Text"/>;
/// <see cref="Name"/> (with its extension) says how it's read. A PDF (or anything else made from markdown) is read
/// through <see cref="Source"/>, the file it was made from; without one it's held as unread.</summary>
public sealed record OutboundFile
{
    /// <summary>The name as sent ("pack.docx"): its extension says how it's read, and findings name it.</summary>
    public required string Name { get; init; }

    /// <summary>Where it is on disk (also checked against the owner's personnel folders).</summary>
    public string? Path { get; init; }

    /// <summary>Its bytes, when it isn't on disk (an attachment as Graph holds it).</summary>
    public byte[]? Bytes { get; init; }

    /// <summary>Its text, when the caller already has it.</summary>
    public string? Text { get; init; }

    /// <summary>The file it was made from (a summary's markdown for its PDF): read in its place, and checked against the
    /// personnel folders too.</summary>
    public string? Source { get; init; }
}

/// <summary>Exactly what's about to leave.</summary>
public sealed record OutboundMessage
{
    /// <summary>The sending tool's name, as its exe is called.</summary>
    public required string Tool { get; init; }

    /// <summary>What kind of send: "teams-chat", "email", "invite", "automatic-reply", "calendar-entry"... For records only.</summary>
    public string? Channel { get; init; }

    /// <summary>Where it's going, as the tool shows it (a chat's topic, an email's first recipient). For records only;
    /// redacted before it's journalled.</summary>
    public string? Destination { get; init; }

    /// <summary>Every recipient's address (a chat's members, to and cc). <b>Null or empty means unknown, which is
    /// external.</b> An address outside the organisation's domains makes it external.</summary>
    public IReadOnlyList<string>? Recipients { get; init; }

    public string? Subject { get; init; }

    public string? Body { get; init; }

    public TextFormat BodyFormat { get; init; } = TextFormat.Markdown;

    public IReadOnlyList<OutboundFile> Attachments { get; init; } = [];

    /// <summary>The files the body is the content of (a summary posted as it is): their frontmatter
    /// (<c>data-sensitivity:</c>, <c>status: draft</c>) and their place (the personnel folders) are checked. Leave out a
    /// file the body was only derived from (a shareable version made from a summary).</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];

    /// <summary>Who is sending: an override only ever counts by hand.</summary>
    public Actor By { get; init; } = Actor.Auto;
}

/// <summary>
/// One thing found. <b>Never carries a need-to-know term or a secret</b>: <see cref="Matched"/> is null for those, the
/// rule and the alias say what it is, and <see cref="Preview"/> masks every match on the line.
/// </summary>
public sealed record Finding
{
    /// <summary>A <see cref="FindingKind"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>The handle an override names: the alias for a need-to-know term (<c>--allow-term "code name A"</c>);
    /// <c>secret-2</c>, <c>personnel-1</c>, <c>personal-data-1</c>, <c>internal-host-1</c>, <c>kit-3</c> (numbered
    /// in the order found, so the same message gives the same numbers); <c>draft</c> for every draft finding;
    /// <c>unread:pack.pdf</c>; <c>guard-1</c> (never overridable).</summary>
    public required string Id { get; init; }

    /// <summary>The alias, for a need-to-know term; null otherwise.</summary>
    public string? Alias { get; init; }

    /// <summary>What matched, in words safe to print anywhere: "a GitHub token", "a personnel phrase",
    /// "data-sensitivity: names personnel", "[DRAFT] in the subject", the kit term's reason.</summary>
    public required string Rule { get; init; }

    /// <summary>"subject", "body", an attachment's name, or a source file's name.</summary>
    public required string Field { get; init; }

    /// <summary>The line in that field (1-based), or 0 when it's the whole field or file.</summary>
    public int Line { get; init; }

    /// <summary>The line with every match on it masked (<c>"... the ███ rollout ..."</c>), for the console preview
    /// only; never a log, the journal, a review item or a notification. Null for a whole-file finding.</summary>
    public string? Preview { get; init; }

    /// <summary>The matched text, for the kit profile's names and addresses (kit-candidates' <c>--show</c>, and its
    /// <c>accepted:</c> list) and for personnel phrases and drafts; <b>always null for a need-to-know term, a secret and
    /// personal data</b>.</summary>
    public string? Matched { get; init; }

    /// <summary>Where, as words: "body line 12", "subject", "pack.docx line 3", "pack.pdf".</summary>
    public string Where => Line > 0 ? $"{Field} line {Line}" : Field;

    /// <summary>Safe for a log, the journal, a review item or a notification: kind, alias or id, rule, where.
    /// "need-to-know code name A (body line 12)"; "secret-1: a GitHub token (body line 3)".</summary>
    public string Label => Kind == FindingKind.NeedToKnow
        ? $"need-to-know {Alias} ({Where})"
        : $"{Id}: {Rule} ({Where})";

    /// <summary>Whether an owner may override it by hand (everything but <see cref="FindingKind.Guard"/>).</summary>
    public bool Overridable => Kind != FindingKind.Guard;

    /// <summary>The flag that overrides it: <c>--allow-term "code name A"</c>, <c>--allow secret-1</c>; null when it
    /// can't be.</summary>
    public string? AllowFlag => !Overridable ? null
        : Kind == FindingKind.NeedToKnow ? $"--allow-term \"{Alias}\""
        : $"--allow {Id}";

    internal int Start { get; init; }

    internal int Length { get; init; }
}

/// <summary>The owner's overrides for one send, from <c>--allow-term ALIAS</c> (repeatable) and <c>--allow ID</c>
/// (repeatable). <b>Only ever by hand</b>: a verdict ignores them for <see cref="Actor.Auto"/>. Never in settings.</summary>
public sealed record Allowances(IReadOnlyCollection<string> Terms, IReadOnlyCollection<string> Ids)
{
    public static Allowances None { get; } = new([], []);

    public bool IsEmpty => Terms.Count == 0 && Ids.Count == 0;

    /// <summary>From the two flags' values; blanks dropped, spaces at the ends trimmed.</summary>
    public static Allowances From(IEnumerable<string>? allowTerms, IEnumerable<string>? allow) => new(
        (allowTerms ?? []).Select(t => t.Trim()).Where(t => t.Length > 0).ToList(),
        (allow ?? []).Select(t => t.Trim()).Where(t => t.Length > 0).ToList());

    public bool Covers(Finding finding) => finding.Overridable && (finding.Kind == FindingKind.NeedToKnow
        ? Terms.Contains(finding.Alias!, StringComparer.OrdinalIgnoreCase)
        : Ids.Contains(finding.Id, StringComparer.OrdinalIgnoreCase));

    /// <summary>The flags back, for a preview ("--allow-term \"code name A\" --allow secret-1").</summary>
    public override string ToString() => string.Join(' ',
        Terms.Select(t => $"--allow-term \"{t}\"").Concat(Ids.Select(i => $"--allow {i}")));
}

/// <summary>An override to record after the send: one journal line each (<c>what = "override"</c>), and the tool's log.</summary>
/// <param name="Label">The finding's safe label (kind, alias or id, rule, where).</param>
/// <param name="Destination">Where it went, with any need-to-know term redacted to its alias.</param>
/// <param name="Sha256">The SHA-256 of what was sent (<see cref="Verdict.Sha256"/>).</param>
public sealed record OverrideRecord(string Kind, string Handle, string Label, string? Destination, string Sha256);

/// <summary>
/// The guard's answer for one message. <b>Everything found holds the send</b> unless the owner, by hand, overrides that
/// finding on this send.
/// </summary>
public sealed class Verdict
{
    internal Verdict(Profile profile, Actor by, IReadOnlyList<Finding> findings, string sha256, string? destination)
    {
        Profile = profile;
        By = by;
        Findings = findings;
        Sha256 = sha256;
        Destination = destination;
    }

    public Profile Profile { get; }

    public Actor By { get; }

    public IReadOnlyList<Finding> Findings { get; }

    /// <summary>The SHA-256 (lower-case hex) of what was checked: subject, body and each attachment, for the override's
    /// journal line.</summary>
    public string Sha256 { get; }

    /// <summary>The message's destination with any need-to-know term redacted to its alias.</summary>
    public string? Destination { get; }

    /// <summary>Nothing found at all.</summary>
    public bool IsClear => Findings.Count == 0;

    /// <summary>Whether it may go: every finding overridden by hand (none, for <see cref="Actor.Auto"/>).</summary>
    public bool Clear(Allowances? allowed = null) => Open(allowed).Count == 0;

    /// <summary>The findings that still hold it.</summary>
    public IReadOnlyList<Finding> Open(Allowances? allowed = null) =>
        Findings.Where(f => !Covered(f, allowed)).ToList();

    /// <summary>The findings the owner's overrides cover (none for <see cref="Actor.Auto"/>).</summary>
    public IReadOnlyList<Finding> Overridden(Allowances? allowed = null) =>
        Findings.Where(f => Covered(f, allowed)).ToList();

    /// <summary>Overrides that matched nothing ("--allow secret-3"): a preview says so, as it may be a typo.</summary>
    public IReadOnlyList<string> Unused(Allowances? allowed = null)
    {
        if (allowed is null || allowed.IsEmpty)
            return [];
        var unused = allowed.Terms.Where(t => !Findings.Any(f => f.Kind == FindingKind.NeedToKnow && string.Equals(f.Alias, t, StringComparison.OrdinalIgnoreCase)))
            .Select(t => $"--allow-term \"{t}\"").ToList();
        unused.AddRange(allowed.Ids.Where(i => !Findings.Any(f => f.Kind != FindingKind.NeedToKnow && string.Equals(f.Id, i, StringComparison.OrdinalIgnoreCase)))
            .Select(i => $"--allow {i}"));
        return unused;
    }

    /// <summary>The records to journal once it has been sent with overrides, one per overridden finding handle.</summary>
    public IReadOnlyList<OverrideRecord> Overrides(Allowances? allowed = null) =>
        Overridden(allowed)
            .GroupBy(f => f.Kind == FindingKind.NeedToKnow ? "term:" + f.Alias : f.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => new OverrideRecord(g.First().Kind, g.First().Kind == FindingKind.NeedToKnow ? g.First().Alias! : g.First().Id,
                g.First().Label + (g.Count() > 1 ? $" and {g.Count() - 1} more" : ""), Destination, Sha256))
            .ToList();

    /// <summary>The console preview's lines, findings masked, at most <paramref name="max"/> of them: what holds it,
    /// how to override each (by hand), and what's overridden. Empty when nothing was found.</summary>
    public IReadOnlyList<string> PreviewLines(Allowances? allowed = null, int max = 20)
    {
        if (IsClear)
            return [];
        var lines = new List<string>();
        var open = Open(allowed);
        var over = Overridden(allowed);
        if (open.Count > 0)
            lines.Add($"outbound guard ({Profile.ToString().ToLowerInvariant()}): held, nothing sent: {Count(open.Count)}:");
        else
            lines.Add($"outbound guard ({Profile.ToString().ToLowerInvariant()}): {Count(over.Count)}, every one overridden by hand:");
        foreach (var f in open.Take(max))
            lines.Add($"  {Describe(f)}{(By == Actor.Hand && f.AllowFlag is { } flag ? $"   ({flag} to send it anyway)" : f.Overridable ? "" : "   (can't be overridden)")}");
        if (open.Count > max)
            lines.Add($"  ... and {open.Count - max} more");
        foreach (var f in over.Take(max))
            lines.Add($"  overridden by hand: {Describe(f)}");
        if (over.Count > max)
            lines.Add($"  ... and {over.Count - max} more overridden");
        foreach (var u in Unused(allowed))
            lines.Add($"  {u}: nothing found to allow");
        if (open.Count > 0 && By == Actor.Auto)
            lines.Add("  unattended: nothing sent, and an override is only ever by hand");
        return lines;
    }

    /// <summary>The log's lines: safe labels only, no text from the message.</summary>
    public IReadOnlyList<string> LogLines(Allowances? allowed = null)
    {
        if (IsClear)
            return [];
        var open = Open(allowed);
        var over = Overridden(allowed);
        var lines = new List<string>();
        if (open.Count > 0)
            lines.Add($"outbound guard: held ({Profile.ToString().ToLowerInvariant()}, by {By.Name()}): " + string.Join("; ", open.Take(20).Select(f => f.Label))
                      + (open.Count > 20 ? $"; and {open.Count - 20} more" : ""));
        if (over.Count > 0)
            lines.Add($"outbound guard: overridden by hand: " + string.Join("; ", over.Take(20).Select(f => f.Label))
                      + (over.Count > 20 ? $"; and {over.Count - 20} more" : ""));
        return lines;
    }

    private bool Covered(Finding f, Allowances? allowed) => By == Actor.Hand && allowed is not null && allowed.Covers(f);

    private static string Describe(Finding f)
    {
        var what = f.Kind == FindingKind.NeedToKnow ? $"need-to-know {f.Alias}" : $"{f.Id}: {f.Rule}";
        return f.Preview is { } p ? $"{what}: {f.Where}: \"{p}\"" : $"{what}: {f.Where}";
    }

    private static string Count(int n) => n == 1 ? "1 finding" : $"{n} findings";
}

/// <summary>The guard's settings couldn't be read: <b>nothing is sent until they can</b>. The message names the file and
/// line, never what's on it.</summary>
public sealed class OutboundGuardException(string message, Exception? inner = null) : Exception(message, inner);
