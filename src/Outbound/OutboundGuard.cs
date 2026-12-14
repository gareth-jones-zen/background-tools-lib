using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using WinBackground;

namespace BackgroundTools.Outbound;

/// <summary>What the guard needs from the tool's own settings.</summary>
public sealed record GuardOptions
{
    /// <summary>The organisation's email domains (<c>org_domains</c>, one setting shared through the base config): a
    /// recipient in one of them, or a subdomain of one, is inside. None: everyone is outside.</summary>
    public IReadOnlyList<string> OrgDomains { get; init; } = [];

    /// <summary>The owner's folder, for the personnel folders (<c>team/</c>, <c>me/</c>, <c>reviews/</c>): a file under
    /// one is held. Null: only paths given relative to it are checked.</summary>
    public string? OwnerFolder { get; init; }
}

/// <summary>A need-to-know term found in some text, by its alias only.</summary>
public sealed record TermHit(string Alias, int Line);

/// <summary>
/// The outbound guard: <b>one check before anything leaves</b>, on the exact text and files about to be sent. It holds
/// back need-to-know terms, personnel markers, secrets, drafts and (by the tiers' switches) personal data, fails
/// closed, names what it found by an alias or a rule (never the term), and lets the owner override one finding on one
/// send, by hand, on the record.
/// <code>
/// var guard = OutboundGuard.LoadFolder(configFolder, new GuardOptions { OrgDomains = domains, OwnerFolder = folder });   // throws OutboundGuardException
/// var verdict = guard.Check(new OutboundMessage { Tool = "teams-post", Recipients = members, Body = markdown, By = Actor.Hand });
/// if (!verdict.Clear(allowed)) { /* hold: print verdict.PreviewLines(allowed), log verdict.LogLines(allowed), exit 2 */ }
/// </code>
/// Most tools call it through background-tools-lib's <c>WriteDoor</c>, which runs the pause gate first and records
/// the overrides.
/// </summary>
public sealed class OutboundGuard
{
    /// <summary>The capability a tool whose sends run the guard declares (the kit's manifest, by version).</summary>
    public const string Capability = "outbound-guard";

    /// <summary>The base config's setting for the organisation's email domains.</summary>
    public const string OrgDomainsSetting = "org_domains";

    private const string Mask = "█████";

    private static readonly Regex DataSensitivity = new(@"^[ \t>*_-]*data-sensitivity[ \t]*:[ \t]*(.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, Rules.Timeout);

    private readonly GuardRules rules;
    private readonly GuardOptions options;
    private readonly Regex? phrases;
    private readonly Regex? sensitivityWords;

    private OutboundGuard(GuardRules rules, GuardOptions options)
    {
        this.rules = rules;
        this.options = options;
        phrases = rules.Phrases.Count > 0 ? Rules.WholeWordsRx(rules.Phrases) : null;
        sensitivityWords = rules.Sensitivity.Count > 0 ? Rules.WholeWordsRx(rules.Sensitivity) : null;
    }

    /// <summary>The kit's tier as the library ships it, for the kit to write to <c>config/outbound-guard-kit.toml</c>.</summary>
    public static string KitTierText { get; } = ReadKitTier();

    private static string ReadKitTier()
    {
        using var stream = typeof(OutboundGuard).Assembly.GetManifestResourceStream("outbound-guard-kit.toml")
                           ?? throw new InvalidOperationException("The kit's tier isn't in the library");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Reads the tiers of a config folder (<see cref="GuardTiers.Find"/>).</summary>
    /// <exception cref="OutboundGuardException">A tier won't read, or its kit tier is missing: nothing may be sent.</exception>
    public static OutboundGuard LoadFolder(string configFolder, GuardOptions? options = null) => Load(GuardTiers.Find(configFolder), options);

    /// <summary>Reads the given tiers, the kit's first. <b>Fails closed</b>: a kit tier that's missing, or any tier that's
    /// there but won't read, has a key it doesn't know, a pattern that won't compile, a term with no alias, or an alias
    /// that names a term, is an <see cref="OutboundGuardException"/> naming the file (and line), never its content.
    /// A missing owner or layer tier is fine: no terms of theirs.</summary>
    public static OutboundGuard Load(IReadOnlyList<GuardTier> tiers, GuardOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(tiers);
        return new OutboundGuard(GuardRules.Read(tiers), options ?? new GuardOptions());
    }

    /// <summary>The aliases, in tier order: what <c>right-hand guard terms</c> may print.</summary>
    public IReadOnlyList<string> Aliases => rules.Terms.Select(t => t.Alias).ToList();

    public int TermCount => rules.Terms.Count;

    /// <summary>Counts only, safe anywhere: "2 need-to-know terms (owner 2); 5 personnel phrases; 3 personnel folders;
    /// 1 draft marker; personal data: ni all, bank all, card all, phone external, dob external".</summary>
    public string Summary
    {
        get
        {
            var byTier = string.Join(", ", rules.Counts.Where(c => c.Terms > 0).Select(c => $"{c.Who} {c.Terms}"));
            return $"{Plural(rules.Terms.Count, "need-to-know term")}{(byTier.Length > 0 ? $" ({byTier})" : "")}; "
                   + $"{Plural(rules.Phrases.Count, "personnel phrase")}; {Plural(rules.Paths.Count, "personnel folder")}; "
                   + $"{Plural(rules.DraftMarkers.Count + rules.DraftPatterns.Count, "draft marker")}; "
                   + $"{Plural(rules.Hosts.Count, "internal host pattern")}; personal data: "
                   + string.Join(", ", Rules.PersonalDataKeys.Select(k => $"{k} {rules.PersonalData[k]}"));
        }
    }

    // ---- the profile --------------------------------------------------------------------------------------------

    /// <summary>Internal when every recipient's address is in (or under) one of the organisation's domains; external
    /// when anyone's outside, an address has no domain, or there are no recipients (unknown).</summary>
    public Profile ProfileFor(IReadOnlyList<string>? recipients)
    {
        if (recipients is null || recipients.Count == 0 || options.OrgDomains.Count == 0)
            return Profile.External;
        foreach (var r in recipients)
        {
            var at = r.LastIndexOf('@');
            if (at < 0)
                return Profile.External;
            var domain = r[(at + 1)..].Trim().TrimEnd('>', '.').ToLowerInvariant();
            if (!options.OrgDomains.Any(d =>
                {
                    var own = d.Trim().TrimStart('@').ToLowerInvariant();
                    return own.Length > 0 && (domain == own || domain.EndsWith("." + own, StringComparison.Ordinal));
                }))
                return Profile.External;
        }
        return Profile.Internal;
    }

    // ---- the check ----------------------------------------------------------------------------------------------

    /// <summary>Checks a message under the profile its recipients give (internal or external).</summary>
    public Verdict Check(OutboundMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return Run(message, ProfileFor(message.Recipients), null);
    }

    /// <summary>Checks a note for a kit's maintainer (or the kit's pre-push check): everything the external profile
    /// checks, plus the kit's terms, email addresses, GUIDs, Teams ids and mobile numbers, after the allowed text
    /// (example.com addresses, the kit's fictional names) is blanked out.</summary>
    public Verdict CheckKit(OutboundMessage message, KitTerms kit)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(kit);
        return Run(message, Profile.Kit, kit);
    }

    private sealed record Hit(string Kind, string Rule, string? Alias, int Start, int Length, string? Matched, string? Handle = null);

    private sealed record Field(string Name, string Text);

    private Verdict Run(OutboundMessage m, Profile profile, KitTerms? kit)
    {
        var findings = new List<Finding>();
        var counters = new Dictionary<string, int>(StringComparer.Ordinal);
        var unread = new List<string>();
        var pathHits = new List<(string Name, string Rule)>();
        var fields = new List<Field>();
        if (!string.IsNullOrEmpty(m.Subject))
            fields.Add(new Field("subject", Normal(m.Subject)));
        if (!string.IsNullOrEmpty(m.Body))
            fields.Add(new Field("body", Normal(m.BodyFormat == TextFormat.Html ? TextOf.Html(m.Body) : m.Body)));
        foreach (var source in m.Sources)
        {
            var name = Path.GetFileName(source);
            if (PersonnelFolder(source) is { } folder)
                pathHits.Add((name, $"a file from the owner's {folder} folder"));
            try
            {
                fields.Add(new Field(name, Normal(Frontmatter(TextOf.Utf8(File.ReadAllBytes(source))))));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                unread.Add(name);
            }
        }
        foreach (var file in m.Attachments)
        {
            foreach (var p in new[] { file.Path, file.Source })
                if (p is not null && PersonnelFolder(p) is { } folder)
                    pathHits.Add((file.Name, $"a file from the owner's {folder} folder"));
            if (ReadAttachment(file) is { } text)
                fields.Add(new Field(file.Name, Normal(text)));
            else
                unread.Add(file.Name);
        }

        foreach (var (name, rule) in pathHits.Distinct())
            findings.Add(new Finding { Kind = FindingKind.Personnel, Id = Next(counters, FindingKind.Personnel), Rule = rule, Field = name });
        foreach (var name in unread.Distinct(StringComparer.OrdinalIgnoreCase))
            findings.Add(new Finding
            {
                Kind = FindingKind.Unread, Id = $"unread:{name}", Field = name,
                Rule = TextOf.CanRead(name) ? "it couldn't be read" : "the guard can't read this kind of file (a PDF is read through its source)",
            });

        foreach (var field in fields)
        {
            List<Hit> hits;
            try
            {
                hits = Scan(field, profile, kit);
            }
            catch (RegexMatchTimeoutException)
            {
                findings.Add(new Finding { Kind = FindingKind.Guard, Id = Next(counters, FindingKind.Guard), Rule = "a check took too long on this text", Field = field.Name });
                continue;
            }
            foreach (var hit in hits.OrderBy(h => h.Start))
            {
                var (line, preview) = Locate(field.Text, hit, hits);
                findings.Add(new Finding
                {
                    Kind = hit.Kind,
                    Id = hit.Handle ?? (hit.Kind == FindingKind.NeedToKnow ? hit.Alias! : hit.Kind == FindingKind.Draft ? "draft" : Next(counters, hit.Kind)),
                    Alias = hit.Alias,
                    Rule = hit.Rule,
                    Field = field.Name,
                    Line = field.Name == "subject" ? 0 : line,
                    Preview = preview,
                    Matched = hit.Matched,
                    Start = hit.Start,
                    Length = hit.Length,
                });
            }
        }
        return new Verdict(profile, m.By, findings, Hash(m), m.Destination is null ? null : Redact(m.Destination));
    }

    private static string Next(Dictionary<string, int> counters, string kind)
    {
        counters[kind] = counters.GetValueOrDefault(kind) + 1;
        return $"{kind}-{counters[kind]}";
    }

    private static string Normal(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string? ReadAttachment(OutboundFile file)
    {
        try
        {
            if (file.Text is not null)
                return TextOf.HtmlExtensions.Contains(Path.GetExtension(file.Name)) ? TextOf.Html(file.Text) : file.Text;
            if (file.Source is not null)
                return TextOf.Read(file.Source, File.ReadAllBytes(file.Source));
            var bytes = file.Bytes ?? (file.Path is not null ? File.ReadAllBytes(file.Path) : null);
            return bytes is null ? null : TextOf.Read(file.Name, bytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>A source file's frontmatter only (between the first two --- lines); empty when it has none.</summary>
    private static string Frontmatter(string text)
    {
        var lines = Normal(text).Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
            return "";
        var end = Array.FindIndex(lines, 1, l => l.Trim() == "---");
        return end > 0 ? string.Join('\n', lines[..(end + 1)]) : "";
    }

    /// <summary>Which personnel folder a path is in ("team/"), or null.</summary>
    private string? PersonnelFolder(string path)
    {
        string? relative = null;
        if (options.OwnerFolder is { } owner)
        {
            var root = Path.GetFullPath(owner).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(owner, path));
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                relative = full[root.Length..];
        }
        else if (!Path.IsPathRooted(path))
            relative = path;
        if (relative is null)
            return null;
        relative = relative.Replace('\\', '/').TrimStart('.', '/');
        return rules.Paths.FirstOrDefault(p =>
        {
            var prefix = p.Trim().TrimStart('/').TrimEnd('/') + "/";
            return relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        });
    }

    // ---- scanning -----------------------------------------------------------------------------------------------

    private List<Hit> Scan(Field field, Profile profile, KitTerms? kit)
    {
        var view = ScanView.Of(field.Text);
        var hits = new List<Hit>();
        void Add(string kind, string rule, string? alias, Match match, bool keep, string? handle = null)
        {
            var (start, length) = view.Original(match.Index, match.Length);
            hits.Add(new Hit(kind, rule, alias, start, length, keep ? field.Text.Substring(start, length) : null, handle));
        }

        // Need-to-know terms: their words and heard forms, whole words, then any extra patterns.
        foreach (var term in rules.Terms)
        {
            foreach (Match match in term.Words.Matches(view.Text))
                Add(FindingKind.NeedToKnow, "a need-to-know term", term.Alias, match, false);
            foreach (var extra in term.Extra)
                foreach (Match match in extra.Matches(view.Text))
                    Add(FindingKind.NeedToKnow, "a need-to-know term", term.Alias, match, false);
        }
        hits = Dedupe(hits);

        // Personnel: the phrases, and a data-sensitivity line naming a sensitive word.
        if (phrases is not null)
            foreach (Match match in phrases.Matches(view.Text))
                Add(FindingKind.Personnel, "a personnel phrase", null, match, true);
        if (sensitivityWords is not null)
            foreach (Match match in DataSensitivity.Matches(view.Text))
                if (sensitivityWords.Match(match.Groups[1].Value) is { Success: true } word)
                    Add(FindingKind.Personnel, $"data-sensitivity: names {word.Value.ToLowerInvariant()}", null, match, false);

        // Drafts.
        if (field.Name == "subject")
        {
            foreach (Match match in Rules.DraftTag.Matches(view.Text))
                Add(FindingKind.Draft, "[DRAFT] in the subject", null, match, true);
        }
        else
        {
            var front = FrontmatterEnd(view.Text);
            if (front > 0)
                foreach (Match match in Regex.Matches(view.Text[..front], @"^[ \t]*status[ \t]*:[ \t]*['""]?draft\b.*$",
                             RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, Rules.Timeout))
                    Add(FindingKind.Draft, "status: draft in the frontmatter", null, match, true);
            var heading = Regex.Match(view.Text[front..], @"^[ \t]{0,3}#{1,6}[ \t]+.*$", RegexOptions.Multiline | RegexOptions.CultureInvariant, Rules.Timeout);
            if (heading.Success)
            {
                var tag = Rules.DraftTag.Match(heading.Value);
                if (tag.Success)
                {
                    var (start, length) = view.Original(front + heading.Index + tag.Index, tag.Length);
                    hits.Add(new Hit(FindingKind.Draft, "[DRAFT] in the first heading", null, start, length, field.Text.Substring(start, length)));
                }
            }
        }
        foreach (var marker in rules.DraftMarkers)
            foreach (Match match in Regex.Matches(view.Text, Regex.Escape(marker), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Rules.Timeout))
                Add(FindingKind.Draft, "an unanswered question marker", null, match, true);
        foreach (var pattern in rules.DraftPatterns)
            foreach (Match match in pattern.Matches(view.Text))
                Add(FindingKind.Draft, "a draft marker", null, match, true);

        // Secrets: where two overlap, the first rule's is kept.
        var secrets = new List<Hit>();
        foreach (var (rule, rx) in Rules.Secrets)
            foreach (Match match in rx.Matches(view.Text))
            {
                var (start, length) = view.Original(match.Index, match.Length);
                if (!secrets.Any(s => Overlaps(s, start, length)))
                    secrets.Add(new Hit(FindingKind.Secret, rule, null, start, length, null));
            }
        hits.AddRange(secrets);

        // Personal data, by the tiers' switches and the profile.
        foreach (var (key, rule, rx, valid) in Rules.PersonalData)
        {
            var mode = rules.PersonalData[key];
            if (mode == "off" || (mode == "external" && profile == Profile.Internal))
                continue;
            foreach (Match match in rx.Matches(view.Text))
            {
                var (start, length) = view.Original(match.Index, match.Length);
                if ((valid is null || valid(match.Value)) && !hits.Any(h => h.Kind is FindingKind.PersonalData or FindingKind.Secret && Overlaps(h, start, length)))
                    hits.Add(new Hit(FindingKind.PersonalData, rule, null, start, length, null));
            }
        }

        // The organisation's internal host names, for anyone outside.
        if (profile != Profile.Internal)
            foreach (var host in rules.Hosts)
                foreach (Match match in host.Matches(view.Text))
                    Add(FindingKind.InternalHost, "an internal host name", null, match, false);

        // The kit's terms and shapes, on the text with the allowed parts blanked out (lengths kept).
        if (profile == Profile.Kit && kit is not null)
        {
            var blanked = view.Text;
            foreach (var allowed in kit.Allowed)
                blanked = allowed.Replace(blanked, a => new string(' ', a.Length));
            var termRx = kit.Pattern;
            if (termRx is not null)
                foreach (Match match in termRx.Matches(blanked))
                    Add(FindingKind.Kit, kit.Why(match.Value), null, match, true);
            foreach (var (rule, rx) in Rules.Kit)
                foreach (Match match in rx.Matches(blanked))
                {
                    if (termRx is not null && termRx.IsMatch(match.Value))
                        continue;
                    var (start, length) = view.Original(match.Index, match.Length);
                    if (!hits.Any(h => Overlaps(h, start, length)))
                        hits.Add(new Hit(FindingKind.Kit, rule, null, start, length, field.Text.Substring(start, length)));
                }
        }
        return hits;
    }

    private static bool Overlaps(Hit h, int start, int length) => start < h.Start + h.Length && h.Start < start + length;

    /// <summary>Overlapping matches of need-to-know terms (a heard form inside a longer one): the earliest, then the longest.</summary>
    private static List<Hit> Dedupe(List<Hit> hits)
    {
        var kept = new List<Hit>();
        foreach (var h in hits.OrderBy(h => h.Start).ThenByDescending(h => h.Length))
            if (!kept.Any(k => Overlaps(k, h.Start, h.Length)))
                kept.Add(h);
        return kept;
    }

    private static int FrontmatterEnd(string text)
    {
        if (!text.StartsWith("---", StringComparison.Ordinal))
            return 0;
        var firstEnd = text.IndexOf('\n');
        if (firstEnd < 0 || text[..firstEnd].Trim() != "---")
            return 0;
        var at = firstEnd + 1;
        while (at <= text.Length)
        {
            var next = text.IndexOf('\n', at);
            var line = next < 0 ? text[at..] : text[at..next];
            if (line.Trim() == "---")
                return next < 0 ? text.Length : next + 1;
            if (next < 0)
                return 0;
            at = next + 1;
        }
        return 0;
    }

    private static int LineOf(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++)
            if (text[i] == '\n')
                line++;
        return line;
    }

    /// <summary>The finding's line number and its masked preview: every match on the line masked, about 40 characters
    /// either side of this one.</summary>
    private static (int Line, string Preview) Locate(string text, Hit hit, List<Hit> all)
    {
        var lineStart = hit.Start == 0 ? 0 : text.LastIndexOf('\n', Math.Max(0, hit.Start - 1)) + 1;
        if (hit.Start > 0 && text[hit.Start - 1] == '\n')
            lineStart = hit.Start;
        var lineEnd = text.IndexOf('\n', hit.Start);
        if (lineEnd < 0)
            lineEnd = text.Length;
        var b = new StringBuilder();
        var maskedAt = -1;
        var i = lineStart;
        foreach (var span in all.Where(h => h.Start < lineEnd && h.Start + h.Length > lineStart).OrderBy(h => h.Start))
        {
            var start = Math.Max(span.Start, lineStart);
            if (start < i)
                continue;   // inside a span already masked
            b.Append(text, i, start - i);
            if (span == hit || (maskedAt < 0 && Overlaps(span, hit.Start, hit.Length)))
                maskedAt = b.Length;
            b.Append(Mask);
            i = Math.Min(span.Start + span.Length, lineEnd);
        }
        if (i < lineEnd)
            b.Append(text, i, lineEnd - i);
        if (maskedAt < 0)
            maskedAt = 0;
        var masked = b.ToString().Replace('\t', ' ');
        const int around = 40;
        var from = Math.Max(0, maskedAt - around);
        var to = Math.Min(masked.Length, maskedAt + Mask.Length + around);
        var preview = (from > 0 ? "..." : "") + masked[from..to].Trim() + (to < masked.Length ? "..." : "");
        return (LineOf(text, hit.Start), preview);
    }

    private static string Hash(OutboundMessage m)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Part(string label, string? text)
        {
            sha.AppendData(Encoding.UTF8.GetBytes($"{label}\n{(text ?? "").Length.ToString(CultureInfo.InvariantCulture)}\n"));
            sha.AppendData(Encoding.UTF8.GetBytes(text ?? ""));
        }
        Part("subject", m.Subject);
        Part("body", m.Body);
        foreach (var file in m.Attachments)
        {
            Part("file", file.Name);
            byte[]? bytes = null;
            try
            {
                bytes = file.Bytes ?? (file.Text is { } t ? Encoding.UTF8.GetBytes(t) : file.Path is not null ? File.ReadAllBytes(file.Path) : null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
            Part("bytes", bytes is null ? "" : Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    // ---- terms, redaction and the prompt block -------------------------------------------------------------------

    private List<(int Start, int Length, string Alias)> TermSpans(string text)
    {
        var view = ScanView.Of(text);
        var spans = new List<(int Start, int Length, string Alias)>();
        foreach (var term in rules.Terms)
        {
            foreach (Match match in term.Words.Matches(view.Text))
            {
                var (s, l) = view.Original(match.Index, match.Length);
                spans.Add((s, l, term.Alias));
            }
            foreach (var extra in term.Extra)
                foreach (Match match in extra.Matches(view.Text))
                {
                    var (s, l) = view.Original(match.Index, match.Length);
                    spans.Add((s, l, term.Alias));
                }
        }
        var kept = new List<(int Start, int Length, string Alias)>();
        foreach (var s in spans.OrderBy(s => s.Start).ThenByDescending(s => s.Length))
            if (!kept.Any(k => s.Start < k.Start + k.Length && k.Start < s.Start + s.Length))
                kept.Add(s);
        return kept;
    }

    /// <summary>Whether a need-to-know name kept somewhere else (another tool's settings) is covered by a
    /// <c>[[term]]</c>: the guard would find it in text, case ignored, a heard form counting, and its plain plural or
    /// singular too ("code names" for "code name"). Says yes or no only, never which term.</summary>
    public bool Covers(string? word)
    {
        var w = word?.Trim() ?? "";
        if (w.Length == 0 || rules.Terms.Count == 0)
            return false;
        try
        {
            return Forms(w).Any(f => TermSpans(f).Count > 0);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>Whether a regular expression kept somewhere else (meeting-summaries' <c>never_terms</c>) is covered: it
    /// matches a term or one of its heard forms (or their plurals), or, when it's a plain word between <c>\b</c>s, that
    /// word is <see cref="Covers"/>ed. One that won't compile isn't covered.</summary>
    public bool CoversPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || rules.Terms.Count == 0)
            return false;
        try
        {
            var rx = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, Rules.Timeout);
            if (rules.Terms.SelectMany(t => (IEnumerable<string>)[t.Term, .. t.Heard]).SelectMany(Forms).Any(rx.IsMatch))
                return true;
            return LiteralOf(pattern) is { } literal && Covers(literal);
        }
        catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>A word, its plain plural, and its singular when it ends in s.</summary>
    private static IEnumerable<string> Forms(string word)
    {
        yield return word;
        yield return word + "s";
        if (word.EndsWith("es", StringComparison.OrdinalIgnoreCase) && word.Length > 3)
            yield return word[..^2];
        if (word.EndsWith('s') && word.Length > 2)
            yield return word[..^1];
    }

    /// <summary>A pattern that's only a word (anchors, <c>\b</c>, <c>(?i)</c> and escaped punctuation aside), as that
    /// word; null for anything else.</summary>
    private static string? LiteralOf(string pattern)
    {
        var p = Regex.Replace(pattern, @"\(\?i\)|\\b|\A\^|\$\z", "", RegexOptions.CultureInvariant);
        p = Regex.Replace(p, @"\\([ .\-'&/])", "$1", RegexOptions.CultureInvariant);
        return p.Length > 0 && !Regex.IsMatch(p, @"[\\()\[\]{}|*+?^$]", RegexOptions.CultureInvariant) ? p : null;
    }

    /// <summary>The need-to-know terms in some text, by alias and line (a group prep's check, say), never the words.
    /// A pattern that runs too long is a <see cref="RegexMatchTimeoutException"/>: treat it as found.</summary>
    public IReadOnlyList<TermHit> FindTerms(string? text)
    {
        if (string.IsNullOrEmpty(text) || rules.Terms.Count == 0)
            return [];
        return TermSpans(text).Select(s => new TermHit(s.Alias, LineOf(text, s.Start))).ToList();
    }

    /// <summary>
    /// <b>Anything a tool prints or logs that could carry a term goes through this first</b>: each need-to-know term,
    /// heard form or pattern match becomes <c>[alias]</c>. The rest of the text is kept exactly. A model's reply quoted
    /// in an error line, a shareable version's left-out bullets, a review item's title.
    /// <para>Never throws: if a pattern runs too long, the whole text becomes <c>[text withheld: the outbound guard
    /// couldn't check it]</c>.</para>
    /// </summary>
    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text) || rules.Terms.Count == 0)
            return text ?? "";
        try
        {
            var b = new StringBuilder();
            var at = 0;
            foreach (var (start, length, alias) in TermSpans(text))
            {
                b.Append(text, at, start - at).Append('[').Append(alias).Append(']');
                at = start + length;
            }
            return b.Append(text, at, text.Length - at).ToString();
        }
        catch (RegexMatchTimeoutException)
        {
            return "[text withheld: the outbound guard couldn't check it]";
        }
    }

    /// <summary>
    /// The definitions block a drafting prompt gets after its house rules (and style block): each term, how
    /// transcripts mis-hear it, and its alias, then one line for the use. <b>Empty when there are no terms.</b> Patterns
    /// are never in it. The prompt sent to the model has the words; the console never does
    /// (<see cref="PromptBlockRedacted"/>).
    /// </summary>
    public string PromptBlock(PromptUse use)
    {
        if (rules.Terms.Count == 0)
            return "";
        var defs = string.Join("; ", rules.Terms.Select(t =>
            $"{t.Alias}: *{Md(t.Term)}*" + (t.Heard.Count > 0 ? $" (also heard as {string.Join(", ", t.Heard.Select(h => $"*{Md(h)}*"))})" : "")));
        var line = use switch
        {
            PromptUse.Summary => "If the meeting names one, or a heard form, add `data-sensitivity: need-to-know (<alias>)`, naming the alias only. "
                                 + "In the body, write the term as said (the record is the owner's). A heard form you think is a new mis-hearing goes in "
                                 + "For review as **[Noted]** \"possible new mis-hearing of <alias>\", never in Glossary candidates.",
            PromptUse.Shareable => "Never write these words, or anything they cover. In the LEFT OUT bullets, name what you left out by alias only.",
            PromptUse.Prep => "The house rules below say where a prep may name them (the owner's) and where never (a group prep, a pre-read).",
            _ => throw new ArgumentOutOfRangeException(nameof(use)),
        };
        return "**Need-to-know terms.** These are the owner's need-to-know code names, with how transcripts mis-hear them: "
               + defs + ". Refer to one by its alias wherever these rules say it mustn't be named.\n" + line + "\n";
    }

    /// <summary>What a console shows in the block's place (meeting-preps' <c>prompt</c> command):
    /// <c>[need-to-know terms: code name A, code name B]</c>; empty when there are none.</summary>
    public string PromptBlockRedacted() =>
        rules.Terms.Count == 0 ? "" : $"[need-to-know terms: {string.Join(", ", rules.Terms.Select(t => t.Alias))}]\n";

    private static string Md(string text) => text.Replace("*", "\\*", StringComparison.Ordinal);

    private static string Plural(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";
}

/// <summary>The text the patterns see: invisible format characters (zero-width spaces and joiners, soft hyphens,
/// direction marks, a byte order mark) taken out, so a term can't hide behind one; each character mapped back to where
/// it was.</summary>
internal sealed class ScanView
{
    private ScanView(string text, int[]? map, int originalLength)
    {
        Text = text;
        this.map = map;
        this.originalLength = originalLength;
    }

    private readonly int[]? map;
    private readonly int originalLength;

    public string Text { get; }

    public static ScanView Of(string original)
    {
        if (!original.Any(c => char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            return new ScanView(original, null, original.Length);
        var b = new StringBuilder(original.Length);
        var map = new List<int>(original.Length);
        for (var i = 0; i < original.Length; i++)
        {
            if (char.GetUnicodeCategory(original[i]) == UnicodeCategory.Format)
                continue;
            b.Append(original[i]);
            map.Add(i);
        }
        return new ScanView(b.ToString(), [.. map], original.Length);
    }

    /// <summary>A span of the view as a span of the original (covering any format characters inside it).</summary>
    public (int Start, int Length) Original(int start, int length)
    {
        if (map is null)
            return (start, length);
        if (length == 0)
            return (start < map.Length ? map[start] : originalLength, 0);
        var s = map[start];
        var e = map[start + length - 1] + 1;
        return (s, e - s);
    }
}
