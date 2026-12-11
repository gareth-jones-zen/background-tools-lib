using System.Text.RegularExpressions;

namespace BackgroundTools.Outbound;

/// <summary>
/// The kit profile's literal terms, each with its reason: what a note for a kit's maintainer (or the kit's pre-push
/// check) mustn't carry. right-hand builds them as kit-candidates' <c>OutboundTerms</c> did (emails, names and ids in the
/// settings, the directory's names, the organisation's name and its layer's values) and hands them to
/// <see cref="OutboundGuard.CheckKit"/>. Matched whole (no letter or digit touching either end), case ignored, after the
/// <see cref="Allowed"/> text is blanked out; never printed by the guard except as a finding's <c>Matched</c>.
/// </summary>
public sealed class KitTerms
{
    /// <summary>Words too common to be a term: never added.</summary>
    public static readonly IReadOnlySet<string> CommonWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "admin", "info", "noreply", "no-reply", "support", "team", "mail", "notifications",
    };

    /// <summary>Never a finding in the kit profile: example.com addresses, the commit trailer's address, and the kit's
    /// fictional people and organisation, which a note is told to use for its examples.</summary>
    public static IReadOnlyList<Regex> DefaultAllowed { get; } =
    [
        new(@"[A-Za-z0-9._%+-]+@example\.(com|org|net)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Rules.Timeout),
        new(@"noreply@anthropic\.com", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Rules.Timeout),
        new(@"\b(Alex Morgan|Sam Rivers|Jo Reed|Chris Lee|Example Ltd)\b", RegexOptions.CultureInvariant, Rules.Timeout),
    ];

    private readonly Dictionary<string, string> terms = new(StringComparer.OrdinalIgnoreCase);
    private Regex? rx;

    /// <summary>Blanked out before the kit's checks run; starts as <see cref="DefaultAllowed"/>.</summary>
    public List<Regex> Allowed { get; } = [.. DefaultAllowed];

    public int Count => terms.Count;

    /// <summary>Adds a term with its reason ("a name from the directory"). Skipped: shorter than <paramref name="min"/>,
    /// a common word, or already there (the first reason stays). True when added.</summary>
    public bool Add(string term, string why, int min = 4)
    {
        ArgumentNullException.ThrowIfNull(term);
        term = term.Trim();
        if (term.Length < min || CommonWords.Contains(term) || terms.ContainsKey(term))
            return false;
        terms[term] = why;
        rx = null;
        return true;
    }

    public bool Contains(string term) => terms.ContainsKey(term.Trim());

    internal string Why(string matched) => terms.TryGetValue(matched, out var why) ? why : "a term from the settings";

    /// <summary>One pattern for every term, longest first, so a full name wins over its surname.</summary>
    internal Regex? Pattern => terms.Count == 0 ? null : rx ??= new Regex(
        "(?<![A-Za-z0-9])(" + string.Join("|", terms.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape)) + ")(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Rules.Timeout);
}
