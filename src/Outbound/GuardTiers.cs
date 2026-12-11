using System.Text.RegularExpressions;
using PyCompat;
using Tomlyn;
using Tomlyn.Model;

namespace BackgroundTools.Outbound;

/// <summary>One tier of the guard's settings: <c>kit</c>, a layer's word, or <c>owner</c>, and its file.</summary>
public sealed record GuardTier(string Who, string Path)
{
    public bool IsKit => Who == GuardTiers.Kit;

    public bool IsOwner => Who == GuardTiers.Owner;
}

/// <summary>
/// The guard's three tiers, as the instruction files' are (TOML can't be stacked in one file):
/// <code>
/// config/outbound-guard-kit.toml   the kit's, replaced on update: lists and switches only, never a term (required)
/// config/outbound-guard-zen.toml   an organisation's layer (any lower-case word): its terms, if any, and internal hosts
/// config/outbound-guard.toml       the owner's: their terms with aliases, extra markers, which personal data checks run
/// </code>
/// </summary>
public static class GuardTiers
{
    public const string Kit = "kit";
    public const string Owner = "owner";
    public const string Stem = "outbound-guard";

    private static readonly HashSet<string> NotLayers = new(StringComparer.Ordinal) { "kit", "new", "local", "old", "bak", "pre-tiers" };

    /// <summary>The tiers in a config folder, in order: the kit's (listed even when missing, so loading fails closed),
    /// each layer's alphabetically, then the owner's if it's there.</summary>
    public static IReadOnlyList<GuardTier> Find(string configFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(configFolder);
        var tiers = new List<GuardTier> { new(Kit, System.IO.Path.Combine(configFolder, $"{Stem}-kit.toml")) };
        if (Directory.Exists(configFolder))
        {
            tiers.AddRange(Directory.EnumerateFiles(configFolder, $"{Stem}-*.toml")
                .Select(f => (Path: f, Word: System.IO.Path.GetFileNameWithoutExtension(f)[(Stem.Length + 1)..]))
                .Where(x => Regex.IsMatch(x.Word, "^[a-z0-9][a-z0-9-]*$") && !NotLayers.Contains(x.Word))
                .OrderBy(x => x.Word, StringComparer.Ordinal)
                .Select(x => new GuardTier(x.Word, x.Path)));
            var owner = System.IO.Path.Combine(configFolder, $"{Stem}.toml");
            if (File.Exists(owner))
                tiers.Add(new GuardTier(Owner, owner));
        }
        return tiers;
    }
}

/// <summary>A need-to-know term as the tiers hold it: words first (the term and how transcripts mis-hear it), the
/// patterns derived from them, plus any extra patterns. Internal: the words leave the guard only in a
/// <see cref="OutboundGuard.PromptBlock"/>.</summary>
internal sealed record NeedToKnowTerm(string Alias, string Term, IReadOnlyList<string> Heard, IReadOnlyList<string> Patterns, string? Why, string Tier)
{
    internal Regex Words { get; init; } = null!;

    internal IReadOnlyList<Regex> Extra { get; init; } = [];
}

/// <summary>The tiers read and merged.</summary>
internal sealed class GuardRules
{
    internal static readonly IReadOnlyList<string> TopKeys = ["term", "personnel", "drafts", "personal_data", "external"];
    internal static readonly IReadOnlyList<string> TermKeys = ["alias", "term", "heard", "patterns", "why"];
    internal static readonly IReadOnlyList<string> PersonnelKeys = ["phrases", "paths", "sensitivity", "remove_phrases"];
    internal static readonly IReadOnlyList<string> DraftKeys = ["markers", "patterns"];
    internal static readonly IReadOnlyList<string> ExternalKeys = ["hosts"];

    internal List<NeedToKnowTerm> Terms { get; } = [];
    internal List<string> Phrases { get; } = [];
    internal List<string> Paths { get; } = [];
    internal List<string> Sensitivity { get; } = [];
    internal List<string> DraftMarkers { get; } = [];
    internal List<Regex> DraftPatterns { get; } = [];
    internal List<Regex> Hosts { get; } = [];
    internal Dictionary<string, string> PersonalData { get; } = new(StringComparer.Ordinal)
    {
        ["ni"] = "all", ["bank"] = "all", ["card"] = "all", ["phone"] = "external", ["dob"] = "external",
    };
    internal List<(string Who, int Terms)> Counts { get; } = [];

    internal static GuardRules Read(IReadOnlyList<GuardTier> tiers)
    {
        var rules = new GuardRules();
        if (tiers.Count == 0 || !tiers[0].IsKit)
            throw new OutboundGuardException("the outbound guard has no kit tier (outbound-guard-kit.toml): nothing is sent until it has");
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tier in tiers)
        {
            var name = System.IO.Path.GetFileName(tier.Path);
            if (!File.Exists(tier.Path))
            {
                if (tier.IsKit)
                    throw new OutboundGuardException($"the outbound guard can't find {name} (the kit's tier): nothing is sent until it can (right-hand update puts it back)");
                continue;   // a missing owner or layer tier: no terms of theirs
            }
            TomlTable table;
            try
            {
                table = PyToml.Read(TextOf.Utf8(File.ReadAllBytes(tier.Path)), name);
            }
            catch (Exception error) when (error is TomlException or FormatException)
            {
                // The parser's message can quote the line it stopped on, which could be a term: only its line number.
                var line = Regex.Match(error.Message, @"\((\d+),\d+\)") is { Success: true } m ? $" (line {m.Groups[1].Value})" : "";
                throw new OutboundGuardException($"the outbound guard can't read {name}{line}: nothing is sent until it can");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new OutboundGuardException($"the outbound guard can't read {name} ({error.GetType().Name}): nothing is sent until it can");
            }
            rules.Merge(tier, name, table, removed);
        }
        rules.Phrases.RemoveAll(removed.Contains);
        rules.CheckAliases();
        return rules;
    }

    private void Merge(GuardTier tier, string name, TomlTable table, HashSet<string> removed)
    {
        Unknown(table, TopKeys, name, "the top level");
        var count = 0;
        if (table.TryGetValue("term", out var t))
        {
            if (tier.IsKit)
                throw new OutboundGuardException($"{name}: the kit's tier can't hold need-to-know terms (they belong in outbound-guard.toml): nothing is sent until it's fixed");
            if (t is not TomlTableArray terms)
                throw new OutboundGuardException($"{name}: term must be [[term]] tables: nothing is sent until it's fixed");
            var i = 0;
            foreach (var entry in terms)
            {
                i++;
                var where = $"{name}: [[term]] {i}";
                Unknown(entry, TermKeys, name, $"[[term]] {i}");
                var alias = Str(entry, "alias", where) ?? throw new OutboundGuardException($"{where} has no alias: nothing is sent until it has");
                var term = Str(entry, "term", where) ?? throw new OutboundGuardException($"{where} has no term: nothing is sent until it has");
                var heard = Strs(entry, "heard", where);
                var patterns = Strs(entry, "patterns", where);
                Regex words;
                List<Regex> extra = [];
                try
                {
                    words = Rules.WholeWordsRx([term, .. heard]);
                    foreach (var p in patterns)
                        extra.Add(Rules.Pattern(p));
                }
                catch (ArgumentException)
                {
                    throw new OutboundGuardException($"{where}: a pattern isn't a valid regex: nothing is sent until it is");
                }
                if (string.IsNullOrWhiteSpace(alias))
                    throw new OutboundGuardException($"{where}: its alias is empty: nothing is sent until it isn't");
                if (string.IsNullOrWhiteSpace(term))
                    throw new OutboundGuardException($"{where}: its term is empty: nothing is sent until it isn't");
                Terms.Add(new NeedToKnowTerm(alias.Trim(), term.Trim(), heard, patterns, Str(entry, "why", where), tier.Who) { Words = words, Extra = extra });
                count++;
            }
        }
        if (Table(table, "personnel", name) is { } personnel)
        {
            Unknown(personnel, PersonnelKeys, name, "[personnel]");
            Add(Phrases, Strs(personnel, "phrases", $"{name}: [personnel]"));
            Add(Paths, Strs(personnel, "paths", $"{name}: [personnel]").Select(p => p.Replace('\\', '/')));
            Add(Sensitivity, Strs(personnel, "sensitivity", $"{name}: [personnel]"));
            foreach (var r in Strs(personnel, "remove_phrases", $"{name}: [personnel]"))
                removed.Add(r.Trim());
        }
        if (Table(table, "drafts", name) is { } drafts)
        {
            Unknown(drafts, DraftKeys, name, "[drafts]");
            Add(DraftMarkers, Strs(drafts, "markers", $"{name}: [drafts]"));
            foreach (var p in Strs(drafts, "patterns", $"{name}: [drafts]"))
                DraftPatterns.Add(Compile(p, $"{name}: [drafts] patterns"));
        }
        if (Table(table, "personal_data", name) is { } personal)
        {
            Unknown(personal, Rules.PersonalDataKeys, name, "[personal_data]");
            foreach (var key in Rules.PersonalDataKeys)
                if (Str(personal, key, $"{name}: [personal_data]") is { } mode)
                {
                    if (!Rules.PersonalDataModes.Contains(mode))
                        throw new OutboundGuardException($"{name}: [personal_data] {key} must be all, external or off: nothing is sent until it is");
                    PersonalData[key] = mode;
                }
        }
        if (Table(table, "external", name) is { } external)
        {
            Unknown(external, ExternalKeys, name, "[external]");
            foreach (var p in Strs(external, "hosts", $"{name}: [external]"))
                Hosts.Add(Compile(p, $"{name}: [external] hosts"));
        }
        Counts.Add((tier.Who, count));
    }

    /// <summary>Aliases are what every tool prints in a term's place: each must be unique, and none may itself be a
    /// need-to-know term or one of its heard forms, or redaction would print the term.</summary>
    private void CheckAliases()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Terms.Count; i++)
        {
            var t = Terms[i];
            if (Terms.Any(other => other.Words.IsMatch(t.Alias) || other.Extra.Any(x => x.IsMatch(t.Alias))))
                throw new OutboundGuardException($"the outbound guard's term {i + 1} (from the {t.Tier} tier): its alias names a need-to-know term itself: nothing is sent until it doesn't");
            if (!seen.Add(t.Alias))
                throw new OutboundGuardException($"the outbound guard's alias \"{t.Alias}\" is given to two terms: nothing is sent until each has its own");
        }
    }

    private static void Add(List<string> list, IEnumerable<string> values)
    {
        foreach (var v in values.Select(v => v.Trim()).Where(v => v.Length > 0))
            if (!list.Contains(v, StringComparer.OrdinalIgnoreCase))
                list.Add(v);
    }

    private static Regex Compile(string pattern, string where)
    {
        try
        {
            return Rules.Pattern(pattern);
        }
        catch (ArgumentException)
        {
            throw new OutboundGuardException($"{where}: a pattern isn't a valid regex: nothing is sent until it is");
        }
    }

    /// <summary>A key the guard doesn't know is an error, but never named (it could be a term typed as a key).</summary>
    private static void Unknown(TomlTable table, IReadOnlyList<string> known, string name, string where)
    {
        if (table.Keys.Any(k => !known.Contains(k)))
            throw new OutboundGuardException($"{name}: {where} has a key the guard doesn't know (it knows {string.Join(", ", known)}): nothing is sent until it's fixed");
    }

    private static TomlTable? Table(TomlTable table, string key, string name) => table.TryGetValue(key, out var v)
        ? v as TomlTable ?? throw new OutboundGuardException($"{name}: {key} must be a [{key}] table: nothing is sent until it is")
        : null;

    private static string? Str(TomlTable table, string key, string where) => table.TryGetValue(key, out var v)
        ? v as string ?? throw new OutboundGuardException($"{where}: {key} must be text: nothing is sent until it is")
        : null;

    private static List<string> Strs(TomlTable table, string key, string where)
    {
        if (!table.TryGetValue(key, out var v))
            return [];
        if (v is not TomlArray array || array.Any(x => x is not string))
            throw new OutboundGuardException($"{where}: {key} must be a list of text: nothing is sent until it is");
        return array.Cast<string>().ToList();
    }
}
