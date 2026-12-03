using BackgroundTools.Frontmatter;

namespace Frontmatter.Tests;

using F = BackgroundTools.Frontmatter.Frontmatter;

public class WritingTests
{
    [Theory]
    [InlineData("draft", "draft")]
    [InlineData("2026-12-01", "2026-12-01")]
    [InlineData("10:30", "10:30")]
    [InlineData("the supplier's work", "the supplier's work")]
    [InlineData("a, b and [c]", "a, b and [c]")]
    [InlineData("-5", "-5")]
    [InlineData("caf\u00E9 \U0001F600", "caf\u00E9 \U0001F600")]
    [InlineData(@"C:\Users\alex\notes", @"C:\Users\alex\notes")]
    [InlineData("On the list at No.3: specs done", "'On the list at No.3: specs done'")]
    [InlineData("FW: Update", "'FW: Update'")]
    [InlineData("ends with:", "'ends with:'")]
    [InlineData("Issue #3", "'Issue #3'")]
    [InlineData("#3 on the list", "'#3 on the list'")]
    [InlineData("[DRAFT] - not yet sent", "'[DRAFT] - not yet sent'")]
    [InlineData("'quoted' start", "'''quoted'' start'")]
    [InlineData("\"FW: x\" from Sam", "'\"FW: x\" from Sam'")]
    [InlineData("- a dash", "'- a dash'")]
    [InlineData("-", "'-'")]
    [InlineData("? what", "'? what'")]
    [InlineData("{x}", "'{x}'")]
    [InlineData("&anchor", "'&anchor'")]
    [InlineData("*alias", "'*alias'")]
    [InlineData("!tag", "'!tag'")]
    [InlineData("| block", "'| block'")]
    [InlineData("> folded", "'> folded'")]
    [InlineData("%done", "'%done'")]
    [InlineData("@alex", "'@alex'")]
    [InlineData("`code`", "'`code`'")]
    [InlineData(" padded ", "' padded '")]
    [InlineData("", "''")]
    [InlineData(@"C:\it's here", @"C:\it's here")]
    [InlineData(@"'C:\x'", @"'''C:\x'''")]
    public void Value_quotes_only_when_needed(string value, string written) => Assert.Equal(written, F.Value(value));

    [Fact]
    public void Value_is_always_one_line()
    {
        Assert.Equal("'first line: second line'", F.Value("first line:\r\nsecond\tline"));
        Assert.Equal("a b c d", F.Value("a\nb\rc\u2028d"));
        Assert.Equal("a b", F.Value("a\u0001b"));
    }

    [Fact]
    public void List_and_Line()
    {
        Assert.Equal("[a, 'b, c', 'd: e', '', teams 2026-12-01 10:00, ':x', a:b]", F.List(["a", "b, c", "d: e", "", "teams 2026-12-01 10:00", ":x", "a:b"]));
        Assert.Equal("[]", F.List([]));
        Assert.Equal("source: 'alex@example.com \"FW: Update\", received 3 Dec 2026'",
            F.Line("source", "alex@example.com \"FW: Update\", received 3 Dec 2026"));
        Assert.Equal("shared: ['[x]', y]", F.Line("shared", ["[x]", "y"]));
        Assert.Throws<ArgumentException>(() => F.Line("a key", "x"));
        Assert.Throws<ArgumentException>(() => F.Line("", "x"));
    }
}

public class CheckTests
{
    private static string Header(params string[] lines) => "---\n" + string.Join("\n", lines) + "\n---\n\n# Body\n";

    [Fact]
    public void A_good_header_has_no_problems()
    {
        var text = Header(
            "date: 2026-12-01",
            "status: 'decided 1 Dec 2026: all eight as recommended'",
            "asked-by: 'Alex, 1 Dec 2026 (\"Frontmatter that YAML can''t read\")'",
            "title: \"A \\\"quoted\\\" title: with a colon\"",
            "tags: [a, 'b, c', \"d\"]",
            "empty: []",
            "# a comment",
            "",
            "people:",
            "  - Alex Morgan",
            "  - 'Sam: Rivers'",
            "- Jo Reed",
            "note: kept   # a comment after the value",
            "data_sensitivity: personnel (no chats)",
            "nothing:");
        Assert.Empty(F.Check(text));
    }

    [Fact]
    public void No_header_no_problems() => Assert.Empty(F.Check("# Just a heading\n\nkey: value: no header\n"));

    // Every shape the 1 Dec 2026 fix found, with the fix it applied.
    [Theory]
    [InlineData("source: alex@example.com \"FW: Weekly update\", received 3 Dec 2026", "': ' in an unquoted value",
        "source: 'alex@example.com \"FW: Weekly update\", received 3 Dec 2026'")]
    [InlineData("status: [DRAFT] - not yet sent", "text after the list's closing ']'", "status: '[DRAFT] - not yet sent'")]
    [InlineData("status: On the list at No.3: specs done", "': ' in an unquoted value", "status: 'On the list at No.3: specs done'")]
    [InlineData("data-sensitivity: personnel: never in chats", "': ' in an unquoted value", "data-sensitivity: 'personnel: never in chats'")]
    [InlineData("source: \"FW: Update\" from Sam", "text after the closing quote", "source: '\"FW: Update\" from Sam'")]
    [InlineData("status: 'done' (1 Dec)", "text after the closing quote", "status: '''done'' (1 Dec)'")]
    [InlineData("path: \"C:\\Users\\alex\\notes.md\"", "'\\U' isn't an escape in double quotes", "path: C:\\Users\\alex\\notes.md")]
    [InlineData("path: \"C:\\Users\\alex: notes\"", "'\\U' isn't an escape in double quotes", "path: 'C:\\Users\\alex: notes'")]
    [InlineData("tags: [a, 'b':c]", "text after a quoted list item", "tags: '[a, ''b'':c]'")]
    [InlineData("tags: [a, :b]", "an unquoted list item can't start with ':'", "tags: '[a, :b]'")]
    [InlineData("status: 'not closed", "a quoted value that isn't closed on its line", "status: '''not closed'")]
    [InlineData("tags: [a, b", "a list that isn't closed on its line ('[' with no ']')", "tags: '[a, b'")]
    [InlineData("tags: [a, b,]", "an empty item in the list", "tags: [a, b]")]
    [InlineData("tags: [a, [b]]", "a list inside a list, which the folder's readers don't understand", "tags: '[a, [b]]'")]
    [InlineData("tags: [a: b, c]", "': ' in an unquoted value", "tags: '[a: b, c]'")]
    [InlineData("check: {CHECK}", "a map in braces ('{'), which the folder's readers don't understand", "check: '{CHECK}'")]
    [InlineData("title: - a dash", "an unquoted value can't start with '- '", "title: '- a dash'")]
    [InlineData("title: @alex", "an unquoted value can't start with '@'", "title: '@alex'")]
    [InlineData("title: Re: thing # note", "': ' in an unquoted value", "title: 'Re: thing # note'")]
    [InlineData("title: ends with:", "an unquoted value can't end with ':'", "title: 'ends with:'")]
    [InlineData("status:draft", "no space after the key's ':'", "status: draft")]
    [InlineData("url:https://example.com", "no space after the key's ':'", "url: https://example.com")]
    public void A_broken_line_is_named_with_its_fix(string line, string what, string fixedLine)
    {
        var problem = Assert.Single(F.Check(Header("date: 2026-12-01", line)));
        Assert.Equal(3, problem.Line);
        Assert.Equal(line, problem.Text);
        Assert.Equal(what, problem.What);
        Assert.Equal(fixedLine, problem.Fixed);
        Assert.Empty(F.Check(Header("date: 2026-12-01", fixedLine)));
    }

    [Fact]
    public void A_list_item_is_fixed_in_place()
    {
        var problem = Assert.Single(F.Check(Header("people:", "  - Alex: lead", "  - Sam")));
        Assert.Equal("  - 'Alex: lead'", problem.Fixed);
        Assert.Equal("people", problem.Key);
    }

    // GJ's rule for a quoted value that doesn't read (3 Dec 2026): starting and ending with the same quote, the inside is
    // re-quoted with every ' doubled; otherwise the whole value is quoted, which reads back as typed. Before it, the
    // whole value was always quoted, so `'built GJ's request'` became `'''built GJ''s request'''`.
    [Theory]
    [InlineData("status: 'this is a 'test' string'", "text after the closing quote", "status: 'this is a ''test'' string'", "this is a 'test' string")]
    [InlineData("status: 'built GJ's request'", "text after the closing quote", "status: 'built GJ''s request'", "built GJ's request")]
    [InlineData("status: \"say \"hi\" now\"", "text after the closing quote", "status: 'say \"hi\" now'", "say \"hi\" now")]
    [InlineData("status: 'built GJ's request' # from the 3 Dec run", "text after the closing quote",
        "status: 'built GJ''s request' # from the 3 Dec run", "built GJ's request")]
    [InlineData("status: 'it's #2 of 3'   # see 'x'", "text after the closing quote", "status: 'it''s #2 of 3'   # see 'x'", "it's #2 of 3")]
    [InlineData("path: \"C:\\Users\\alex\" or \"D:\\x\"", "text after the closing quote", "path: 'C:\\Users\\alex\" or \"D:\\x'", "C:\\Users\\alex\" or \"D:\\x")]
    [InlineData("status: 'strange test", "a quoted value that isn't closed on its line", "status: '''strange test'", "'strange test")]
    [InlineData("status: 'GJ's call # maybe", "text after the closing quote", "status: '''GJ''s call # maybe'", "'GJ's call # maybe")]
    [InlineData("status: '", "a quoted value that isn't closed on its line", "status: ''''", "'")]
    [InlineData("status: \"", "a quoted value that isn't closed on its line", "status: '\"'", "\"")]
    public void A_quoted_value_that_doesnt_read_keeps_its_wrapper(string line, string what, string fixedLine, string reads)
    {
        var problem = Assert.Single(F.Check(Header("date: 2026-12-01", line)));
        Assert.Equal(what, problem.What);
        Assert.Equal(fixedLine, problem.Fixed);
        var repair = F.Repair(Header("date: 2026-12-01", line));
        Assert.Empty(repair.Left);
        Assert.Equal(reads, F.Read(repair.Text).Get(line[..line.IndexOf(':', StringComparison.Ordinal)]));
        Assert.Empty(F.Check(repair.Text));
    }

    [Fact]
    public void A_list_items_wrapper_is_kept_too()
    {
        var text = Header("people:", "  - 'GJ's team' # leads", "  - \"Sam \"the\" lead\"", "  - 'Alex");
        var problems = F.Check(text);
        Assert.Equal(["  - 'GJ''s team' # leads", "  - 'Sam \"the\" lead'", "  - '''Alex'"], problems.Select(p => p.Fixed));
        var repair = F.Repair(text);
        Assert.Empty(repair.Left);
        Assert.Equal(["GJ's team", "Sam \"the\" lead", "'Alex"], F.Read(repair.Text).List("people"));
    }

    [Theory]
    [InlineData(new[] { "title: a value", "  carried on" }, 3, "the value of 'title' carries on onto this line; keep a value on one line")]
    [InlineData(new[] { "owner:", "  name: Alex", "  team: Platform" }, 3, "a nested map under 'owner', which the folder's readers don't understand")]
    [InlineData(new[] { "summary: |", "  line one", "  line two" }, 2, "a value on the lines below ('|'), which the folder's readers don't understand; keep a value on one line")]
    [InlineData(new[] { "summary: >-", "  folded" }, 2, "a value on the lines below ('>'), which the folder's readers don't understand; keep a value on one line")]
    [InlineData(new[] { "status: draft", "status: read" }, 3, "'status' appears twice (first on line 2)")]
    [InlineData(new[] { "just some text" }, 2, "not a 'key: value' line")]
    [InlineData(new[] { "a key: value" }, 2, "a key of letters, digits, '-' and '_' only, before the first ':'")]
    [InlineData(new[] { "- orphan" }, 2, "a list item with no key above it")]
    [InlineData(new[] { "title: x", "- item" }, 3, "a list item under 'title', which already has a value")]
    [InlineData(new[] { "https://example.com" }, 2, "no space after the key's ':'")]
    public void What_quoting_cant_fix_is_named_without_a_fix(string[] lines, int line, string what)
    {
        var problem = Assert.Single(F.Check(Header(lines)));
        Assert.Equal(line, problem.Line);
        Assert.Equal(what, problem.What);
        Assert.Null(problem.Fixed);
    }

    [Fact]
    public void An_unclosed_header_is_one_problem()
    {
        var problem = Assert.Single(F.Check("---\ntitle: x\n\n# Body\n"));
        Assert.Equal(1, problem.Line);
        Assert.Equal("the header's '---' is never closed", problem.What);
    }

    [Fact]
    public void ToString_says_line_problem_and_fix() =>
        Assert.Equal("line 2: ': ' in an unquoted value; write it as `status: 'a: b'`", F.Check(Header("status: a: b"))[0].ToString());
}

public class RepairTests
{
    [Fact]
    public void Fixable_lines_are_quoted_and_the_rest_kept_byte_for_byte()
    {
        var text = "\uFEFF---\r\ndate: 2026-12-01\r\nsource: alex@example.com \"FW: Update\", received 3 Dec\r\nowner:\r\n  name: Alex\r\n---\r\n\r\nbody: not: header\r\n";
        var repair = F.Repair(text);
        Assert.True(repair.Changed);
        Assert.Equal("\uFEFF---\r\ndate: 2026-12-01\r\nsource: 'alex@example.com \"FW: Update\", received 3 Dec'\r\nowner:\r\n  name: Alex\r\n---\r\n\r\nbody: not: header\r\n", repair.Text);
        Assert.Equal("source", Assert.Single(repair.Fixed).Key);
        var left = Assert.Single(repair.Left);
        Assert.Equal(5, left.Line);
    }

    [Fact]
    public void A_good_file_is_left_alone()
    {
        const string text = "---\nstatus: draft\n---\nbody\n";
        var repair = F.Repair(text);
        Assert.False(repair.Changed);
        Assert.Same(text, repair.Text);
        Assert.Empty(repair.Left);
    }

    [Fact]
    public void Every_broken_line_is_fixed_in_one_pass()
    {
        var repair = F.Repair("---\na: x: y\nb: [DRAFT] z\nc: 'q' r\nd: \"C:\\Users\"\ne: [p, ]\n---\n");
        Assert.Equal(5, repair.Fixed.Count);
        Assert.Empty(repair.Left);
        var read = F.Read(repair.Text);
        Assert.Equal("x: y", read.Get("a"));
        Assert.Equal("[DRAFT] z", read.Get("b"));
        Assert.Equal("'q' r", read.Get("c"));
        Assert.Equal(@"C:\Users", read.Get("d"));
        Assert.Equal(["p"], read.List("e"));
    }
}

public class ReadTests
{
    [Fact]
    public void Values_are_unquoted_properly()
    {
        var read = F.Read("---\r\na: 'the supplier''s work'\nb: \"tab\\there \\\"q\\\" \\u00e9\"\nc: plain # comment\nd: [x, 'y, z', \"w\"]\ne:\n  - one\n  - 'two: 2'\nF: Upper\nempty:\n---\n# Title\n");
        Assert.True(read.HasHeader);
        Assert.Equal("the supplier's work", read.Get("a"));
        Assert.Equal("tab\there \"q\" \u00E9", read.Get("b"));
        Assert.Equal("plain", read.Get("c"));
        Assert.Equal(["x", "y, z", "w"], read.List("d"));
        Assert.Equal("x, y, z, w", read.Get("d"));
        Assert.Equal(["one", "two: 2"], read.List("e"));
        Assert.Equal("one, two: 2", read.Get("e"));
        Assert.Equal("Upper", read.Get("f"));
        Assert.Equal("", read.Get("empty"));
        Assert.Empty(read.List("empty"));
        Assert.Equal(["plain"], read.List("c"));
        Assert.Equal(["a", "b", "c", "d", "e", "F", "empty"], read.Keys);
        Assert.Equal("# Title\n", read.Body);
    }

    [Fact]
    public void A_broken_line_reads_as_its_raw_value() =>
        Assert.Equal("x \"FW: y\", received z", F.Read("---\nsource: x \"FW: y\", received z\n---\n").Get("source"));

    [Fact]
    public void No_header_or_an_unclosed_one_is_all_body()
    {
        Assert.False(F.Read("# Title\r\n").HasHeader);
        Assert.Equal("# Title\n", F.Read("\uFEFF# Title\r\n").Body);
        var unclosed = F.Read("---\ntitle: x\n");
        Assert.False(unclosed.HasHeader);
        Assert.Equal("---\ntitle: x\n", unclosed.Body);
    }
}
