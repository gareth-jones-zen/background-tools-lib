using System.Globalization;
using System.Text;

namespace BackgroundTools.Frontmatter;

/// <summary>A header line that doesn't read: its line number in the file (the opening <c>---</c> is line 1), the key it
/// belongs to (null when there's none), the line as it is, what's wrong in plain words, and the line as it should be
/// when there's an obvious fix (null when there isn't: a value carried onto a second line, a nested map).</summary>
public sealed record FrontmatterProblem(int Line, string? Key, string Text, string What, string? Fixed)
{
    /// <summary>"line 3: ': ' in an unquoted value; write it as `status: 'On the list at No.3: specs done'`".</summary>
    public override string ToString() => $"line {Line}: {What}" + (Fixed is null ? "" : $"; write it as `{Fixed}`");
}

/// <summary>What <see cref="Frontmatter.Repair"/> did: the text with each fixable line re-written, the problems it fixed
/// (each with its <c>Fixed</c> line), and the problems left (checked again after the repair).</summary>
public sealed record FrontmatterRepair(string Text, IReadOnlyList<FrontmatterProblem> Fixed, IReadOnlyList<FrontmatterProblem> Left)
{
    public bool Changed => Fixed.Count > 0;
}

/// <summary>A file's header read back: each key's value (a list's items joined with ", "), each list, the keys in order,
/// and the body after the header. Keys are matched without regard to case; a key given twice keeps its last value.</summary>
public sealed class FrontmatterHeader
{
    public bool HasHeader { get; init; }
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Lists { get; init; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<string> Keys { get; init; } = [];
    public string Body { get; init; } = "";

    /// <summary>The key's value, or "" when it isn't there.</summary>
    public string Get(string key) => Values.TryGetValue(key, out var v) ? v : "";

    /// <summary>The key's list; a single value as a list of one; nothing as an empty list.</summary>
    public IReadOnlyList<string> List(string key) =>
        Lists.TryGetValue(key, out var l) ? l : Values.TryGetValue(key, out var v) && v.Length > 0 ? [v] : [];
}

/// <summary>A markdown file's frontmatter, kept to the flat subset of YAML the folder's readers understand. A header is
/// <c>---</c>, then lines that are blank, a <c># comment</c>, <c>key: value</c>, <c>key: [a, b]</c>, or <c>key:</c> followed
/// by <c>- item</c> lines, then <c>---</c>. A key is letters, digits, <c>-</c> and <c>_</c>. A value is plain, single-quoted
/// (<c>''</c> for a quote) or double-quoted (YAML's escapes), and always on one line. Anything else (a value carried onto
/// a second line, a block value, a nested map) is reported even where YAML would accept it, because the tools' line
/// readers would misread it.</summary>
public static class Frontmatter
{
    // ------------------------------------------------------------------------------------------------- writing

    /// <summary>A value as written after <c>key: </c>: plain when the plain rules allow, else single-quoted with
    /// <c>'</c> doubled. Newlines, tabs and control characters become spaces, so it's always one line; an empty value
    /// is <c>''</c>.</summary>
    public static string Value(string? value)
    {
        var s = OneLine(value ?? "");
        return IsPlain(s, flow: false) ? s : Quote(s);
    }

    /// <summary>A list as <c>[a, b]</c>, each item quoted only if it needs to be.</summary>
    public static string List(IEnumerable<string?> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return "[" + string.Join(", ", items.Select(i =>
        {
            var s = OneLine(i ?? "");
            return IsPlain(s, flow: true) ? s : Quote(s);
        })) + "]";
    }

    /// <summary><c>key: </c> and the value as <see cref="Value"/> writes it. An invalid key throws.</summary>
    public static string Line(string key, string? value) => ValidKey(key) + ": " + Value(value);

    /// <summary><c>key: [a, b]</c>. An invalid key throws.</summary>
    public static string Line(string key, IEnumerable<string?> items) => ValidKey(key) + ": " + List(items);

    /// <summary>Whether a key is one the subset allows: letters, digits, <c>-</c> and <c>_</c>.</summary>
    public static bool IsKey(string? key) => !string.IsNullOrEmpty(key) && key.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    private static string ValidKey(string key) => IsKey(key) ? key
        : throw new ArgumentException($"'{key}' isn't a frontmatter key: letters, digits, '-' and '_' only.", nameof(key));

    private static string Quote(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>The text on one line: a line break (CRLF counted once), a tab or anything YAML can't print becomes a
    /// space.</summary>
    internal static string OneLine(string s)
    {
        var b = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\r' && i + 1 < s.Length && s[i + 1] == '\n')
                continue;
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                b.Append(c).Append(s[++i]);
                continue;
            }
            b.Append(IsSafe(c) ? c : ' ');
        }
        return b.ToString();
    }

    /// <summary>A character every reader takes as itself on one line: YAML's printable set, less tab, the line breaks
    /// (YAML 1.1 also breaks at NEL, LS and PS), the byte order mark and lone surrogates.</summary>
    private static bool IsSafe(char c) => c is >= ' ' and <= '~' or >= '\u00A0' and <= '\uD7FF' or >= '\uE000' and <= '\uFFFD'
                                          && c is not ('\u2028' or '\u2029' or '\uFEFF');

    /// <summary>The text has nothing but safe characters (surrogate pairs whole); tabs allowed when <paramref name="tabs"/>.</summary>
    private static bool AllSafe(string s, bool tabs)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                i++;
            else if (!(IsSafe(c) || tabs && c == '\t'))
                return false;
        }
        return true;
    }

    private static bool IsBlank(char c) => c is ' ' or '\t';

    private const string Indicators = "[]{},#&*!|>'\"%@`";

    /// <summary>Whether the text can be written unquoted: not empty, no space at either end, no indicator first, no
    /// <c>': '</c>, no <c>' #'</c>, no <c>':'</c> last, and (in a list) none of <c>, [ ] { }</c>.</summary>
    internal static bool IsPlain(string s, bool flow) => s.Length > 0 && !char.IsWhiteSpace(s[0]) && !char.IsWhiteSpace(s[^1])
                                                         && PlainProblem(s, flow) is null && AllSafe(s, tabs: false) && CutComment(s) == s;

    /// <summary>What's wrong with an unquoted value (already cut at a comment), or null.</summary>
    private static string? PlainProblem(string s, bool flow)
    {
        var c = s[0];
        if (Indicators.Contains(c, StringComparison.Ordinal))
            return $"an unquoted value can't start with '{c}'";
        if (flow && c == ':')   // after a quoted item, some parsers (YamlDotNet) read ':' as the start of a map's value
            return "an unquoted list item can't start with ':'";
        if (c is '-' or '?' or ':' && (s.Length == 1 || IsBlank(s[1])))
            return s.Length == 1 ? $"an unquoted '{c}' alone isn't a value" : $"an unquoted value can't start with '{c} '";
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == ':' && (i + 1 == s.Length || IsBlank(s[i + 1])))
                return i + 1 == s.Length ? "an unquoted value can't end with ':'" : "': ' in an unquoted value";
            if (flow && ",[]{}".Contains(s[i], StringComparison.Ordinal))
                return $"'{s[i]}' in an unquoted list item";
        }
        if (!AllSafe(s, tabs: true))
            return "a control character in the value";
        return null;
    }

    // ------------------------------------------------------------------------------------------------- checking

    /// <summary>The header's problems, each with its line, what's wrong and (when obvious) the line as it should be. A
    /// file without a header has none; a header whose <c>---</c> is never closed is one.</summary>
    public static IReadOnlyList<FrontmatterProblem> Check(string text) => Parse(text).Problems;

    /// <summary>The text with each fixable line re-written (a value quoted, as <see cref="Value"/> would write it), the
    /// line endings and byte order mark kept; what couldn't be fixed is <c>Left</c>.</summary>
    public static FrontmatterRepair Repair(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parsed = Parse(text);
        var fixes = parsed.Problems.Where(p => p.Fixed is not null).ToList();
        if (fixes.Count == 0)
            return new FrontmatterRepair(text, [], parsed.Problems);
        var bom = text.StartsWith('\uFEFF') ? "\uFEFF" : "";
        var segments = text[bom.Length..].Split('\n');
        foreach (var fix in fixes)
        {
            var i = fix.Line - 1;
            segments[i] = fix.Fixed + (segments[i].EndsWith('\r') ? "\r" : "");
        }
        var repaired = bom + string.Join('\n', segments);
        return new FrontmatterRepair(repaired, fixes, Parse(repaired).Problems);
    }

    // ------------------------------------------------------------------------------------------------- reading

    /// <summary>The header's keys, values and lists, unquoted properly (<c>''</c> to <c>'</c>, double-quoted escapes
    /// undone, a comment left off), and the body. Lenient: a line that doesn't read gives its raw value. A file without
    /// a header, or with one never closed, is all body.</summary>
    public static FrontmatterHeader Read(string text)
    {
        var parsed = Parse(text);
        if (!parsed.HasHeader)
        {
            var t = (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
            return new FrontmatterHeader { Body = t.StartsWith('\uFEFF') ? t[1..] : t };
        }
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in parsed.Values)
            values[key] = value;
        foreach (var (key, list) in parsed.Lists)
            if (!values.TryGetValue(key, out var v) || v.Length == 0)
                values[key] = string.Join(", ", list);
        return new FrontmatterHeader
        {
            HasHeader = true,
            Values = values,
            Lists = parsed.Lists.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)p.Value, StringComparer.OrdinalIgnoreCase),
            Keys = parsed.Keys,
            Body = parsed.Body,
        };
    }

    // ------------------------------------------------------------------------------------------------- the parser

    private sealed class Parsed
    {
        public bool HasHeader;
        public readonly List<FrontmatterProblem> Problems = [];
        public readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<string>> Lists = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Keys = [];
        public string Body = "";
    }

    /// <summary>A value parsed: what it reads as (a string, or a list's items), or what's wrong and the raw text to
    /// quote as the fix (null when quoting wouldn't fix it).</summary>
    private readonly record struct Scalar(string? Text, List<string>? Items, string? Problem, string? FixRaw);

    private static Parsed Parse(string? text)
    {
        var result = new Parsed();
        text ??= "";
        if (text.StartsWith('\uFEFF'))
            text = text[1..];
        var lines = text.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToArray();
        if (lines.Length == 0 || lines[0].TrimEnd() != "---")
            return result;
        var close = Array.FindIndex(lines, 1, l => l.TrimEnd() == "---");
        if (close < 0)
        {
            result.Problems.Add(new FrontmatterProblem(1, null, lines[0], "the header's '---' is never closed", null));
            return result;
        }
        result.HasHeader = true;
        result.Body = string.Join('\n', lines.Skip(close + 1));

        string? lastKey = null;           // the key above, for a line that carries on from it
        string? listKey = null;           // a key whose "- item" lines may follow
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var skipping = false;             // inside a block already reported: its indented lines aren't reported again
        for (var i = 1; i < close; i++)
        {
            var raw = lines[i];
            var number = i + 1;
            void Problem(string? key, string what, string? fix) => result.Problems.Add(new FrontmatterProblem(number, key, raw, what, fix));

            if (raw.Trim().Length == 0)
                continue;
            var indented = IsBlank(raw[0]);
            if (skipping && indented)
                continue;
            skipping = false;
            var trimmed = raw.TrimStart(' ', '\t');
            if (trimmed.StartsWith('#'))
                continue;

            // A "- item" line: belongs to the key above, which had no value on its own line.
            if (trimmed == "-" || trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("-\t", StringComparison.Ordinal))
            {
                if (listKey is null)
                {
                    Problem(lastKey, lastKey is null ? "a list item with no key above it" : $"a list item under '{lastKey}', which already has a value", null);
                    skipping = indented;
                    continue;
                }
                var prefix = raw[..(raw.Length - trimmed.Length)] + "- ";
                var itemRaw = trimmed[1..].Trim(' ', '\t');
                if (itemRaw.Length == 0 || itemRaw.StartsWith('#'))
                {
                    result.Lists[listKey].Add("");
                    continue;
                }
                var item = ParseScalar(itemRaw, inList: false, item: true);
                if (item.Problem is not null)
                    Problem(listKey, item.Problem, item.FixRaw is null ? null : prefix + item.FixRaw);
                result.Lists[listKey].Add(item.Text ?? itemRaw);
                continue;
            }

            if (indented)
            {
                var nested = listKey is not null && result.Lists[listKey].Count == 0 && KeyLike(trimmed);
                Problem(lastKey, lastKey is null ? "an indented line with no key above it"
                    : nested ? $"a nested map under '{lastKey}', which the folder's readers don't understand"
                    : $"the value of '{lastKey}' carries on onto this line; keep a value on one line", null);
                skipping = true;
                continue;
            }

            listKey = null;
            var colon = raw.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                Problem(null, "not a 'key: value' line", null);
                continue;
            }
            var key = raw[..colon];
            var rest = raw[(colon + 1)..];
            if (!IsKey(key))
            {
                Problem(null, "a key of letters, digits, '-' and '_' only, before the first ':'", null);
                continue;
            }
            lastKey = key;
            if (seen.TryGetValue(key, out var first))
                Problem(key, $"'{key}' appears twice (first on line {first})", null);
            else
            {
                seen[key] = number;
                result.Keys.Add(key);
            }
            if (rest.Length > 0 && !IsBlank(rest[0]))
            {
                var value = rest.Trim(' ', '\t');
                Problem(key, "no space after the key's ':'", value.StartsWith('/') ? null : key + ": " + Value(value));
                result.Values[key] = value;
                continue;
            }
            var v = rest.Trim(' ', '\t');
            if (v.Length == 0 || v.StartsWith('#'))
            {
                result.Values[key] = "";
                result.Lists[key] = [];
                listKey = key;
                continue;
            }
            if (v[0] is '|' or '>' && BlockHeader(v))
            {
                Problem(key, $"a value on the lines below ('{v[0]}'), which the folder's readers don't understand; keep a value on one line", null);
                result.Values[key] = "";
                skipping = true;
                continue;
            }
            var parsed = ParseScalar(v, inList: false, item: false);
            if (parsed.Problem is not null)
                Problem(key, parsed.Problem, parsed.FixRaw is null ? null : key + ": " + parsed.FixRaw);
            if (parsed.Items is { } items)
            {
                result.Lists[key] = items;
                result.Values[key] = string.Join(", ", items);
            }
            else
            {
                result.Lists.Remove(key);
                result.Values[key] = parsed.Text ?? v;
            }
        }
        return result;
    }

    /// <summary>"key: ..." or "key:" at the start of a line.</summary>
    private static bool KeyLike(string s)
    {
        var colon = s.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && IsKey(s[..colon]) && (colon + 1 == s.Length || IsBlank(s[colon + 1]));
    }

    /// <summary>A block value's header: | or >, then optional chomping and indentation (|-, >+, |2), then nothing but a
    /// comment.</summary>
    private static bool BlockHeader(string v)
    {
        var i = 1;
        while (i < v.Length && (v[i] is '-' or '+' || char.IsAsciiDigit(v[i])))
            i++;
        var after = v[i..];
        return after.Trim(' ', '\t').Length == 0 || IsBlank(after[0]) && after.TrimStart(' ', '\t').StartsWith('#');
    }

    /// <summary>Only a comment, or nothing, after a closed value.</summary>
    private static bool OnlyComment(string after) =>
        after.Trim(' ', '\t').Length == 0 || IsBlank(after[0]) && after.TrimStart(' ', '\t').StartsWith('#');

    /// <summary>A value (already trimmed, not empty). The fix, when there is one, is the value as <see cref="Value"/>
    /// writes it: the raw text for anything that didn't read, the inside of a double-quoted value with a backslash that
    /// isn't an escape (a Windows path), the items of a list with an empty item; a quoted value that doesn't read is
    /// <see cref="Requote"/>'s.</summary>
    private static Scalar ParseScalar(string v, bool inList, bool item)
    {
        if (v[0] is '\'' or '"')
        {
            var end = v[0] == '\'' ? SingleQuoted(v, 0, out var text, out var problem) : DoubleQuoted(v, 0, out text, out problem);
            if (end < 0)
                return new Scalar(null, null, problem, Requote(v));
            if (!OnlyComment(v[(end + 1)..]))
                return new Scalar(null, null, "text after the closing quote", Requote(v));
            if (problem is not null)   // a backslash that isn't an escape (a Windows path): the inside as it was typed
                return new Scalar(text, null, problem, Value(problem.Contains("escape", StringComparison.Ordinal) ? v[1..end] : text));
            return new Scalar(text, null, null, null);
        }
        if (v[0] == '[' && !item)
            return FlowList(v);
        if (v[0] is '[' or '{')
            return new Scalar(null, null, v[0] == '{' ? "a map in braces ('{'), which the folder's readers don't understand" : "a list inside a list item", Value(v));
        var plain = CutComment(v);
        if (PlainProblem(plain, inList) is { } what)
            return new Scalar(null, null, what, Value(v));
        return new Scalar(plain, null, null, null);
    }

    /// <summary>The fix for a quoted value that doesn't read (text after its closing quote, or never closed), by GJ's rule
    /// of 3 Dec 2026. When it starts and ends with the same quote (two characters at least; a <c> # comment</c> after that
    /// quote counts, and stays a comment on the fixed line), the outer quotes were meant as the wrapper and the ones
    /// inside as text, so the fix is the inside in single quotes with every <c>'</c> doubled: <c>'built GJ's request'</c>
    /// becomes <c>'built GJ''s request'</c>, <c>"say "hi" now"</c> becomes <c>'say "hi" now'</c>. Quoting the whole raw
    /// value instead made the outer quotes part of the text (<c>'''built GJ''s request'''</c>). Otherwise (<c>'strange
    /// test</c>) the whole value is quoted as <see cref="Value"/> writes it (<c>'''strange test'</c>), which reads back as
    /// typed.</summary>
    private static string Requote(string v)
    {
        var quote = v[0];
        // The first ' #' straight after a quote starts the comment, as it would after a value that read.
        for (var i = 2; i < v.Length; i++)
        {
            if (v[i] != '#' || !IsBlank(v[i - 1]))
                continue;
            var value = v[..i].TrimEnd(' ', '\t');
            if (value.Length >= 2 && value[^1] == quote)
                return Quote(OneLine(value[1..^1])) + v[value.Length..];
        }
        if (v.Length >= 2 && v[^1] == quote)
            return Quote(OneLine(v[1..^1]));
        return Value(v);
    }

    /// <summary>A plain value up to a comment (' #'), trimmed.</summary>
    private static string CutComment(string v)
    {
        for (var i = 1; i < v.Length; i++)
            if (v[i] == '#' && IsBlank(v[i - 1]))
                return v[..i].TrimEnd(' ', '\t');
        return v.TrimEnd(' ', '\t');
    }

    /// <summary>A single-quoted value starting at <paramref name="start"/>: the index of its closing quote (-1 if it isn't
    /// closed on the line), its text with '' as '.</summary>
    private static int SingleQuoted(string v, int start, out string text, out string? problem)
    {
        var b = new StringBuilder();
        problem = null;
        for (var i = start + 1; i < v.Length; i++)
        {
            if (v[i] == '\'')
            {
                if (i + 1 < v.Length && v[i + 1] == '\'')
                {
                    b.Append('\'');
                    i++;
                    continue;
                }
                text = b.ToString();
                if (!AllSafe(text, tabs: true))
                    problem = "a control character in the value";
                return i;
            }
            b.Append(v[i]);
        }
        text = b.ToString();
        problem = "a quoted value that isn't closed on its line";
        return -1;
    }

    /// <summary>A double-quoted value starting at <paramref name="start"/>: the index of its closing quote (-1 if it isn't
    /// closed on the line), its text with YAML's escapes undone; a backslash that isn't an escape is a problem.</summary>
    private static int DoubleQuoted(string v, int start, out string text, out string? problem)
    {
        var b = new StringBuilder();
        problem = null;
        for (var i = start + 1; i < v.Length; i++)
        {
            var c = v[i];
            if (c == '"')
            {
                text = b.ToString();
                if (problem is null && !AllSafe(text, tabs: true))
                    problem = "a control character in the value";
                return i;
            }
            if (c != '\\')
            {
                b.Append(c);
                continue;
            }
            if (i + 1 >= v.Length)
            {
                text = b.ToString();
                problem = "a quoted value that isn't closed on its line";
                return -1;
            }
            var e = v[++i];
            var hex = e switch { 'x' => 2, 'u' => 4, 'U' => 8, _ => 0 };
            if (hex > 0)
            {
                if (i + hex < v.Length && int.TryParse(v.AsSpan(i + 1, hex), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
                    && code is >= 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF))
                {
                    b.Append(char.ConvertFromUtf32(code));
                    i += hex;
                    continue;
                }
                problem ??= $"'\\{e}' isn't an escape in double quotes";
                b.Append('\\').Append(e);
                continue;
            }
            var unescaped = e switch
            {
                '0' => "\0", 'a' => "\a", 'b' => "\b", 't' or '\t' => "\t", 'n' => "\n", 'v' => "\v", 'f' => "\f", 'r' => "\r",
                'e' => "\u001B", ' ' => " ", '"' => "\"", '/' => "/", '\\' => "\\", 'N' => "\u0085", '_' => "\u00A0",
                'L' => "\u2028", 'P' => "\u2029", _ => null,
            };
            if (unescaped is null)
            {
                problem ??= $"'\\{e}' isn't an escape in double quotes";
                b.Append('\\').Append(e);
                continue;
            }
            b.Append(unescaped);
        }
        text = b.ToString();
        problem = "a quoted value that isn't closed on its line";
        return -1;
    }

    /// <summary>A list on its line, [a, 'b, c', "d"]; anything nested, or anything after the ], is a problem fixed by
    /// quoting the whole value; an empty item ("[a, , b]", "[a, ]") by leaving it out.</summary>
    private static Scalar FlowList(string v)
    {
        var items = new List<string>();
        bool expectItem = true, anyComma = false, sawEmpty = false;
        var i = 1;
        Scalar Broken(string what) => new(null, null, what, Value(v));
        while (true)
        {
            while (i < v.Length && IsBlank(v[i]))
                i++;
            if (i >= v.Length)
                return Broken("a list that isn't closed on its line ('[' with no ']')");
            var c = v[i];
            if (c == ']')
            {
                if (expectItem && (items.Count > 0 || anyComma))
                    sawEmpty = true;
                break;
            }
            if (c == ',')
            {
                if (expectItem)
                    sawEmpty = true;
                anyComma = expectItem = true;
                i++;
                continue;
            }
            string itemText;
            if (c is '\'' or '"')
            {
                var end = c == '\'' ? SingleQuoted(v, i, out itemText, out var problem) : DoubleQuoted(v, i, out itemText, out problem);
                if (end < 0 || problem is not null)
                    return Broken(problem ?? "a quoted list item that isn't closed");
                i = end + 1;
                while (i < v.Length && IsBlank(v[i]))
                    i++;
                if (i < v.Length && v[i] is not (',' or ']'))
                    return Broken("text after a quoted list item");
            }
            else if (c is '[' or '{')
                return Broken(c == '[' ? "a list inside a list, which the folder's readers don't understand" : "a map inside a list, which the folder's readers don't understand");
            else
            {
                var start = i;
                while (i < v.Length && v[i] is not (',' or ']'))
                    i++;
                itemText = v[start..i].TrimEnd(' ', '\t');
                for (var k = 1; k < itemText.Length; k++)
                    if (itemText[k] == '#' && IsBlank(itemText[k - 1]))
                        return Broken("' #' in a list item starts a comment, which hides the rest of the list");
                if (PlainProblem(itemText, flow: true) is { } what)
                    return Broken(what);
            }
            items.Add(itemText);
            expectItem = false;
        }
        if (!OnlyComment(v[(i + 1)..]))
            return Broken("text after the list's closing ']'");
        if (sawEmpty)
            return new Scalar(null, items, "an empty item in the list", List(items));
        return new Scalar(null, items, null, null);
    }
}
