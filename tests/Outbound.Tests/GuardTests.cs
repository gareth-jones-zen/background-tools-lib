using System.IO.Compression;
using System.Text;
using BackgroundTools.Outbound;
using WinBackground;

namespace Outbound.Tests;

public class TierTests
{
    [Fact]
    public void Tiers_are_found_kit_then_layers_by_word_then_the_owner()
    {
        var dir = Fixture.Folder(more: [("outbound-guard-zen.toml", ""), ("outbound-guard-acme.toml", ""), ("outbound-guard-new.toml", ""),
            ("outbound-guard-Zen.toml", ""), ("outbound-guard.toml.new", "")]);
        var tiers = GuardTiers.Find(dir);
        Assert.Equal(["kit", "acme", "zen", "owner"], tiers.Select(t => t.Who));
        Assert.True(tiers[0].IsKit);
        Assert.True(tiers[^1].IsOwner);
    }

    [Fact]
    public void The_kit_tier_as_shipped_reads_and_holds_no_terms()
    {
        var guard = OutboundGuard.LoadFolder(Fixture.Folder(owner: null));
        Assert.Equal(0, guard.TermCount);
        Assert.Contains("5 personnel phrases", guard.Summary);
        Assert.Contains("ni all, bank all, card all, phone external, dob external", guard.Summary);
    }

    [Fact]
    public void A_missing_kit_tier_fails_closed()
    {
        var dir = Fixture.Folder();
        File.Delete(Path.Combine(dir, "outbound-guard-kit.toml"));
        var error = Assert.Throws<OutboundGuardException>(() => OutboundGuard.LoadFolder(dir));
        Assert.Contains("outbound-guard-kit.toml", error.Message);
        Assert.Contains("nothing is sent", error.Message);
    }

    [Fact]
    public void A_missing_owner_tier_is_fine()
    {
        Assert.Equal(0, Fixture.Guard(owner: null).TermCount);
    }

    [Fact]
    public void A_tier_that_wont_parse_names_the_file_and_line_never_the_content()
    {
        var error = Assert.Throws<OutboundGuardException>(() => Fixture.Guard("[[term]]\nalias = \"code name A\"\nterm = \"Bluebell\nheard = [\n"));
        Assert.Contains("outbound-guard.toml", error.Message);
        Assert.Matches(@"\(line \d+\)", error.Message);
        Fixture.NoTerm(error.Message);
    }

    [Theory]
    [InlineData("[[term]]\nalias = \"code name A\"\nterm = \"Bluebell\"\npatterns = ['(unclosed']\n", "valid regex")]
    [InlineData("[[term]]\nterm = \"Bluebell\"\n", "has no alias")]
    [InlineData("[[term]]\nalias = \"code name A\"\n", "has no term")]
    [InlineData("[[term]]\nalias = \"the Bluebell one\"\nterm = \"Bluebell\"\n", "its alias names a need-to-know term")]
    [InlineData("[[term]]\nalias = \"A\"\nterm = \"Bluebell\"\n[[term]]\nalias = \"a\"\nterm = \"Kestrel\"\n", "given to two terms")]
    [InlineData("[[term]]\nalias = \"code name A\"\nterm = \"Bluebell\"\nBluebell = 1\n", "a key the guard doesn't know")]
    [InlineData("Bluebell = 1\n", "a key the guard doesn't know")]
    [InlineData("[personal_data]\nni = \"sometimes\"\n", "must be all, external or off")]
    [InlineData("[drafts]\nmarkers = \"[QQ]\"\n", "must be a list of text")]
    public void A_bad_owner_tier_fails_closed_without_naming_the_term(string owner, string expected)
    {
        var error = Assert.Throws<OutboundGuardException>(() => Fixture.Guard(owner));
        Assert.Contains(expected, error.Message);
        Assert.Contains("nothing is sent", error.Message);
        Fixture.NoTerm(error.Message);
    }

    [Fact]
    public void The_kit_tier_cant_hold_a_term()
    {
        var dir = Fixture.Folder(kit: OutboundGuard.KitTierText + "\n[[term]]\nalias = \"x\"\nterm = \"Bluebell\"\n");
        var error = Assert.Throws<OutboundGuardException>(() => OutboundGuard.LoadFolder(dir));
        Assert.Contains("the kit's tier can't hold need-to-know terms", error.Message);
    }

    [Fact]
    public void Tiers_merge_lists_and_the_owner_can_take_a_kit_phrase_out()
    {
        var dir = Fixture.Folder(owner: "[personnel]\nremove_phrases = [\"grievance\"]\nphrases = [\"settlement agreement\"]\n[personal_data]\nphone = \"all\"\n",
            more: [("outbound-guard-zen.toml", "[external]\nhosts = ['\\bintranet\\.example\\.org\\b']\n[[term]]\nalias = \"layer word\"\nterm = \"Osprey\"\n")]);
        var guard = OutboundGuard.LoadFolder(dir, Fixture.Options);
        Assert.Equal(["layer word"], guard.Aliases);
        Assert.Empty(Fixture.Check(guard, "A grievance was raised.").Findings);
        Assert.Single(Fixture.Check(guard, "About the settlement agreement.").Findings);
        Assert.Single(Fixture.Check(guard, "Call 07700 900123.").Findings);   // phone on for everyone now
        Assert.Empty(Fixture.Check(guard, "See https://intranet.example.org/x").Findings);
        Assert.Single(Fixture.Check(guard, "See https://intranet.example.org/x", Fixture.Outside).Findings);
        Assert.Contains("(zen 1)", guard.Summary);
    }
}

public class TermTests
{
    private readonly OutboundGuard guard = Fixture.Guard();

    [Theory]
    [InlineData("The Bluebell rollout")]
    [InlineData("the bluebell rollout")]
    [InlineData("BLUEBELL.")]
    [InlineData("(bluebel)")]
    [InlineData("on blue   bell next week")]
    [InlineData("on blue\nbell next week")]
    [InlineData("Blue\u200Bbell hidden by a zero-width space")]
    [InlineData("Blue\u00ADbell with a soft hyphen")]
    [InlineData("the kestrel-42 build")]
    public void Terms_and_heard_forms_match_as_whole_words_case_ignored(string text)
    {
        var verdict = Fixture.Check(guard, text);
        var f = Assert.Single(verdict.Findings);
        Assert.Equal(FindingKind.NeedToKnow, f.Kind);
        Assert.NotNull(f.Alias);
        Assert.Equal(f.Alias, f.Id);
        Assert.Null(f.Matched);
    }

    [Theory]
    [InlineData("Bluebells in the wood")]
    [InlineData("subluebell")]
    [InlineData("bluebell_x")]
    [InlineData("a blue bellows")]
    [InlineData("a kestrels' nest")]
    public void A_near_miss_inside_a_longer_word_isnt_a_term(string text)
    {
        Assert.Empty(Fixture.Check(guard, text).Findings);
    }

    [Fact]
    public void Nothing_the_guard_prints_carries_a_term()
    {
        var verdict = Fixture.Check(guard, "line one\nThe Bluebell and blue bell and Kestrel plans, kestrel-42 too.\n", by: Actor.Hand, subject: "Bluebell");
        Assert.Equal(5, verdict.Findings.Count);
        foreach (var f in verdict.Findings)
        {
            Fixture.NoTerm(f.Label);
            Fixture.NoTerm(f.Preview);
            Fixture.NoTerm(f.Rule);
            Assert.Null(f.Matched);
        }
        foreach (var line in verdict.PreviewLines().Concat(verdict.LogLines()).Concat(verdict.PreviewLines(Allowances.From(["code name A"], null))))
            Fixture.NoTerm(line);
        var body = verdict.Findings.First(f => f.Field == "body");
        Assert.Equal(2, body.Line);
        Assert.Contains("█████", body.Preview);
        Assert.Contains("plans", body.Preview);
        Assert.Contains(verdict.PreviewLines(), l => l.Contains("--allow-term \"code name A\""));
        Fixture.NoTerm(guard.Summary);
        Fixture.NoTerm(string.Join(",", guard.Aliases));
    }

    [Fact]
    public void A_destination_naming_a_term_is_redacted_in_the_verdict()
    {
        var v = guard.Check(new OutboundMessage { Tool = "t", Recipients = Fixture.Inside, Body = "hello", Destination = "Bluebell team chat" });
        Assert.Equal("[code name A] team chat", v.Destination);
    }

    [Fact]
    public void Redact_puts_the_alias_in_each_terms_place_and_keeps_the_rest()
    {
        Assert.Equal("Left out: [code name A] costs, and [code name B] ([code name A]).\r\nok",
            guard.Redact("Left out: Bluebell costs, and kestrel-7 (blue bell).\r\nok"));
        Assert.Equal("[code name A] hidden", guard.Redact("Blue\u200Bbell hidden"));
        Assert.Equal("nothing here", guard.Redact("nothing here"));
        Assert.Equal("", guard.Redact(null));
        Assert.Equal("Bluebell", Fixture.Guard(owner: null).Redact("Bluebell"));
    }

    [Fact]
    public void FindTerms_says_alias_and_line_only()
    {
        Assert.Equal([new TermHit("code name B", 1), new TermHit("code name A", 3)], guard.FindTerms("Kestrel\n\nbluebel"));
    }

    [Fact]
    public void The_prompt_block_has_term_heard_forms_and_alias_never_the_patterns()
    {
        var block = guard.PromptBlock(PromptUse.Summary);
        Assert.StartsWith("**Need-to-know terms.**", block);
        Assert.Contains("code name A: *Bluebell* (also heard as *blue bell*, *bluebel*)", block);
        Assert.Contains("code name B: *Kestrel*", block);
        Assert.DoesNotContain("trel-?", block);
        Assert.Contains("data-sensitivity: need-to-know (<alias>)", block);
        Assert.Contains("LEFT OUT", guard.PromptBlock(PromptUse.Shareable));
        Assert.Contains("a group prep, a pre-read", guard.PromptBlock(PromptUse.Prep));
        Assert.Equal("[need-to-know terms: code name A, code name B]\n", guard.PromptBlockRedacted());
    }

    [Fact]
    public void No_terms_no_block()
    {
        var none = Fixture.Guard(owner: null);
        Assert.Equal("", none.PromptBlock(PromptUse.Summary));
        Assert.Equal("", none.PromptBlockRedacted());
    }
}

public class ProfileTests
{
    private readonly OutboundGuard guard = Fixture.Guard();

    [Fact]
    public void The_profile_comes_from_the_recipients()
    {
        Assert.Equal(Profile.Internal, guard.ProfileFor(["a@example.org", "b@Sub.Example.ORG", "<c@example.org>"]));
        Assert.Equal(Profile.External, guard.ProfileFor(["a@example.org", "x@example.org.evil.test"]));
        Assert.Equal(Profile.External, guard.ProfileFor(["a@notexample.org"]));
        Assert.Equal(Profile.External, guard.ProfileFor(["a display name"]));
        Assert.Equal(Profile.External, guard.ProfileFor([]));
        Assert.Equal(Profile.External, guard.ProfileFor(null));
        Assert.Equal(Profile.External, Fixture.Guard(options: new GuardOptions()).ProfileFor(["a@example.org"]));
    }

    [Fact]
    public void Phone_numbers_and_dates_of_birth_hold_only_outside()
    {
        const string text = "Call me on 07700 900123 or 0161 496 0000. DOB: 01/02/1980";
        Assert.Empty(Fixture.Check(guard, text).Findings);
        var outside = Fixture.Check(guard, text, Fixture.Outside);
        Assert.Equal(Profile.External, outside.Profile);
        Assert.Equal(["a phone number", "a phone number", "a date of birth"], outside.Findings.Select(f => f.Rule));
        Assert.All(outside.Findings, f => Assert.Null(f.Matched));
    }
}

public class CorpusTests
{
    private readonly OutboundGuard guard = Fixture.Guard();

    // Fake keys in the published shapes only.
    [Theory]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----", "a private key block")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----", "a private key block")]
    [InlineData("DefaultEndpointsProtocol=https;AccountName=x;AccountKey=AAAAbbbbCCCCdddd==;EndpointSuffix=core", "a connection string's key or password")]
    [InlineData("Server=db;User Id=app;Password=NotARealOne1!;", "a connection string's key or password")]
    [InlineData("https://x.blob.core.windows.net/c/f?sv=2024-01-01&sig=AbCdEfGhIjKlMnOpQrStUvWxYz0123456789%2B", "a SAS signature")]
    [InlineData("token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ0ZXN0In0.c2lnbmF0dXJlLW5vdC1yZWFs", "a JWT")]
    [InlineData("Authorization: Bearer abcdefghijklmnopqrstuvwxyz012345", "a Bearer token")]
    [InlineData("ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", "a GitHub token")]
    [InlineData("github_pat_11ABCDEFG0123456789_abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRS", "a GitHub token")]
    [InlineData("sk-ant-api03-ABCDEFGHIJKLMNOPQRSTUVWXYZ", "an Anthropic key")]
    [InlineData("sk-proj-ABCDEFGHIJKLMNOPQRSTUVWXYZabcdef012345", "an OpenAI key")]
    [InlineData("AKIAIOSFODNN7EXAMPLE", "an AWS access key")]
    [InlineData("aws_secret_access_key = wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "an AWS secret key")]
    [InlineData("xoxb-1234567890-abcdefghij", "a Slack token")]
    [InlineData("https://hooks.slack.com/services/T000/B000/XXXXXXXXXXXXXXXXXXXXXXXX", "a Slack webhook")]
    [InlineData("client_secret = \"Abc8Q~abcdefghijklmnopqrstuvwxyz0123456\"", "an Azure client secret")]
    public void Secrets_are_held_and_never_echoed(string text, string rule)
    {
        var verdict = Fixture.Check(guard, $"before {text} after");
        var f = Assert.Single(verdict.Findings);
        Assert.Equal(FindingKind.Secret, f.Kind);
        Assert.Equal(rule, f.Rule);
        Assert.Equal("secret-1", f.Id);
        Assert.Null(f.Matched);
        Assert.DoesNotContain(text, f.Preview);
        Assert.DoesNotContain(text, string.Join("\n", verdict.PreviewLines().Concat(verdict.LogLines())));
    }

    [Theory]
    [InlineData("Event 0f8fdb7c-1c2a-4b9e-9d3f-123456789abc moved")]
    [InlineData("Type your password = in the box")]
    [InlineData("The Password field is required")]
    [InlineData("a bearer of good news")]
    [InlineData("the risk-assessment-document-for-the-whole-programme")]
    [InlineData("Order 1234 5678 9012 3456 shipped")]
    [InlineData("This is a draft of the plan, and drafts are fine.")]
    [InlineData("On 2026-12-11 at 14:02, ref 12-34-56.")]
    [InlineData("Our disciplined approach")]
    public void Near_misses_are_not_findings(string text)
    {
        Assert.Empty(Fixture.Check(guard, text, Fixture.Outside).Findings);
    }

    [Theory]
    [InlineData("NI number AB 12 34 56 C", "a National Insurance number")]
    [InlineData("card 4111 1111 1111 1111 exp 12/29", "a card number")]
    [InlineData("Sort code 20-00-00, account 12345678", "a sort code and account number")]
    public void Personal_data_on_for_every_send(string text, string rule)
    {
        var f = Assert.Single(Fixture.Check(guard, text).Findings);
        Assert.Equal(FindingKind.PersonalData, f.Kind);
        Assert.Equal(rule, f.Rule);
        Assert.Null(f.Matched);
    }

    [Fact]
    public void Personal_data_can_be_switched_off()
    {
        var off = Fixture.Guard("[personal_data]\nni = \"off\"\ncard = \"external\"\n");
        Assert.Empty(Fixture.Check(off, "AB 12 34 56 C and 4111 1111 1111 1111").Findings);
        Assert.Single(Fixture.Check(off, "4111 1111 1111 1111", Fixture.Outside).Findings);
    }

    [Theory]
    [InlineData("subject", "[DRAFT] Weekly update", null, "[DRAFT] in the subject")]
    [InlineData("body", null, "# [Draft] Weekly update\n\nText", "[DRAFT] in the first heading")]
    [InlineData("body", null, "---\ntitle: x\nstatus: draft\n---\n# Weekly update", "status: draft in the frontmatter")]
    [InlineData("body", null, "Is this right? [owner] please confirm", "an unanswered question marker")]
    [InlineData("body", null, "Is this right? [QQ]", "an unanswered question marker")]
    public void Drafts_are_held(string field, string? subject, string? body, string rule)
    {
        var f = Assert.Single(guard.Check(new OutboundMessage { Tool = "t", Recipients = Fixture.Inside, Subject = subject, Body = body }).Findings);
        Assert.Equal(FindingKind.Draft, f.Kind);
        Assert.Equal("draft", f.Id);
        Assert.Equal(field, f.Field);
        Assert.Equal(rule, f.Rule);
    }

    [Fact]
    public void A_draft_heading_further_down_isnt_the_first_heading()
    {
        Assert.Empty(Fixture.Check(guard, "# Update\n\n## [DRAFT] ideas section\n").Findings);
    }

    [Theory]
    [InlineData("The disciplinary hearing is on Monday", "a personnel phrase")]
    [InlineData("A Performance Improvement\nPlan starts", "a personnel phrase")]
    [InlineData("---\ndata-sensitivity: need-to-know (code name A)\n---\nBody", "data-sensitivity: names need-to-know")]
    [InlineData("data-sensitivity: personnel (a review)", "data-sensitivity: names personnel")]
    public void Personnel_markers_are_held(string text, string rule)
    {
        var f = Assert.Single(Fixture.Check(guard, text).Findings);
        Assert.Equal(FindingKind.Personnel, f.Kind);
        Assert.Equal(rule, f.Rule);
        Assert.Equal("personnel-1", f.Id);
    }

    [Fact]
    public void A_data_sensitivity_line_naming_nothing_sensitive_passes()
    {
        Assert.Empty(Fixture.Check(guard, "---\ndata-sensitivity: chats\n---\nBody").Findings);
    }

    [Fact]
    public void Html_is_read_as_text_with_link_targets_and_entities()
    {
        var v = guard.Check(new OutboundMessage
        {
            Tool = "t", Recipients = Fixture.Inside, BodyFormat = TextFormat.Html,
            Body = "<p>Hello</p><p><a href=\"https://example.org/bluebell/plan\">the plan</a> and Kes&shy;trel<script>var x='Bluebell'</script></p>",
        });
        Assert.Equal(["code name A", "code name B"], v.Findings.Select(f => f.Alias));
    }
}

public class FileTests
{
    private readonly OutboundGuard guard = Fixture.Guard(options: Fixture.Options with { OwnerFolder = TestTemp.NewFolder("owner") });

    private Verdict Send(params OutboundFile[] files) =>
        guard.Check(new OutboundMessage { Tool = "t", Recipients = Fixture.Inside, Body = "see attached", Attachments = files });

    [Fact]
    public void A_pdf_without_its_source_an_image_and_a_broken_docx_are_held_as_unread()
    {
        var v = Send(new OutboundFile { Name = "pack.pdf", Bytes = [1, 2, 3] }, new OutboundFile { Name = "chart.png", Bytes = [1] },
            new OutboundFile { Name = "notes.docx", Bytes = Encoding.UTF8.GetBytes("not a zip") }, new OutboundFile { Name = "gone.md", Path = Path.Combine(TestTemp.RunFolder, "nope.md") });
        Assert.Equal(["unread:pack.pdf", "unread:chart.png", "unread:notes.docx", "unread:gone.md"], v.Findings.Select(f => f.Id));
        Assert.True(v.Findings.All(f => f.Overridable));
    }

    [Fact]
    public void A_pdf_is_read_through_its_source()
    {
        var source = TestTemp.NewFile("summary.md");
        File.WriteAllText(source, "# Summary\n\nThe Bluebell plan.\n");
        var f = Assert.Single(Send(new OutboundFile { Name = "summary.pdf", Bytes = [1], Source = source }).Findings);
        Assert.Equal(("summary.pdf", 3, "code name A"), (f.Field, f.Line, f.Alias));
    }

    [Fact]
    public void A_word_document_is_read_body_headers_and_title()
    {
        var f = Send(new OutboundFile { Name = "notes.docx", Bytes = Docx("Plain text here", "Header with grievance", "Kestrel") }).Findings;
        Assert.Equal([FindingKind.Personnel, FindingKind.NeedToKnow], f.Select(x => x.Kind));
    }

    [Fact]
    public void A_file_from_a_personnel_folder_is_held_by_its_place()
    {
        var g = Fixture.Guard(options: Fixture.Options with { OwnerFolder = @"C:\owner" });
        var v = g.Check(new OutboundMessage
        {
            Tool = "t", Recipients = Fixture.Inside, Body = "hello",
            Attachments = [new OutboundFile { Name = "profile.md", Path = @"C:\owner\team\someone\profile.md", Text = "nothing sensitive" },
                new OutboundFile { Name = "x.md", Path = @"C:\owner\projects\x.md", Text = "fine" }],
        });
        var f = Assert.Single(v.Findings);
        Assert.Equal(("personnel-1", "a file from the owner's team/ folder", "profile.md"), (f.Id, f.Rule, f.Field));
        var relative = Fixture.Guard().Check(new OutboundMessage { Tool = "t", Recipients = Fixture.Inside, Body = "x", Sources = ["me/goals.md"] });
        Assert.Contains(relative.Findings, x => x.Rule == "a file from the owner's me/ folder");
    }

    [Fact]
    public void A_sources_frontmatter_is_checked_not_its_body()
    {
        var source = TestTemp.NewFile("summary.md");
        File.WriteAllText(source, "---\ndata-sensitivity: personnel\n---\nBody naming Bluebell.\n");
        var v = guard.Check(new OutboundMessage { Tool = "t", Recipients = Fixture.Inside, Body = "Posted text", Sources = [source] });
        var f = Assert.Single(v.Findings);
        Assert.Equal("data-sensitivity: names personnel", f.Rule);
    }

    private static byte[] Docx(string body, string header, string title)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Entry(string name, string xml)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                w.Write(xml);
            }
            const string ns = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";
            Entry("word/document.xml", $"<w:document {ns}><w:body><w:p><w:r><w:t>{body}</w:t></w:r></w:p></w:body></w:document>");
            Entry("word/header1.xml", $"<w:hdr {ns}><w:p><w:r><w:t xml:space=\"preserve\">{header}</w:t><w:tab/></w:r></w:p></w:hdr>");
            Entry("docProps/core.xml", $"<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:title>{title}</dc:title></cp:coreProperties>");
        }
        return stream.ToArray();
    }
}

public class OverrideTests
{
    private readonly OutboundGuard guard = Fixture.Guard();
    private const string Text = "The Bluebell plan. Token ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 and the disciplinary note. [owner] later";

    [Fact]
    public void An_override_covers_only_the_named_finding()
    {
        var v = Fixture.Check(guard, Text, by: Actor.Hand);
        Assert.Equal(["code name A", "secret-1", "personnel-1", "draft"], v.Findings.Select(f => f.Id));
        var some = Allowances.From(["code name A"], ["secret-1"]);
        Assert.False(v.Clear(some));
        Assert.Equal(["personnel-1", "draft"], v.Open(some).Select(f => f.Id));
        var all = Allowances.From(["Code Name A "], ["secret-1", "personnel-1", "draft"]);
        Assert.True(v.Clear(all));
        Assert.Contains(v.PreviewLines(all), l => l.StartsWith("  overridden by hand: need-to-know code name A", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unattended_send_is_never_overridden()
    {
        var v = Fixture.Check(guard, Text, by: Actor.Auto);
        var all = Allowances.From(["code name A"], ["secret-1", "personnel-1", "draft"]);
        Assert.False(v.Clear(all));
        Assert.Empty(v.Overridden(all));
        Assert.Empty(v.Overrides(all));
        Assert.DoesNotContain(v.PreviewLines(all), l => l.Contains("--allow"));
        Assert.Contains(v.PreviewLines(all), l => l.Contains("unattended"));
    }

    [Fact]
    public void Overrides_are_recorded_by_handle_with_the_hash_and_never_the_term()
    {
        var v = Fixture.Check(guard, "Bluebell and bluebel and ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", by: Actor.Hand);
        var records = v.Overrides(Allowances.From(["code name A"], ["secret-1"]));
        Assert.Equal(["code name A", "secret-1"], records.Select(r => r.Handle));
        Assert.Contains("and 1 more", records[0].Label);
        Assert.All(records, r => Assert.Equal(v.Sha256, r.Sha256));
        Assert.All(records, r => Fixture.NoTerm(r.Label));
        Assert.Equal(64, v.Sha256.Length);
    }

    [Fact]
    public void Unused_overrides_are_said()
    {
        var v = Fixture.Check(guard, "Bluebell", by: Actor.Hand);
        Assert.Equal(["--allow-term \"code name B\"", "--allow secret-9"], v.Unused(Allowances.From(["code name A", "code name B"], ["secret-9"])));
    }

    [Fact]
    public void The_hash_is_of_what_is_sent()
    {
        var a = Fixture.Check(guard, "one").Sha256;
        Assert.Equal(a, Fixture.Check(guard, "one").Sha256);
        Assert.NotEqual(a, Fixture.Check(guard, "two").Sha256);
    }
}

public class KitProfileTests
{
    private readonly OutboundGuard guard = Fixture.Guard();

    private static KitTerms Terms()
    {
        var kit = new KitTerms();
        Assert.True(kit.Add("Pat Example-Person", "a name from the directory"));
        Assert.True(kit.Add("acmewidgets.test", "the organisation's email domain"));
        Assert.False(kit.Add("team", "a common word"));
        Assert.False(kit.Add("abc", "too short"));
        Assert.False(kit.Add("pat example-person", "already there"));
        return kit;
    }

    private Verdict Kit(string body) => guard.CheckKit(new OutboundMessage { Tool = "right-hand", Body = body, By = Actor.Hand }, Terms());

    [Fact]
    public void The_kit_profile_finds_terms_addresses_ids_and_mobiles()
    {
        var v = Kit("Ask Pat Example-Person (pat@acmewidgets.test) about 0f8fdb7c-1c2a-4b9e-9d3f-123456789abc in 19:abcdefgh@thread.v2, or 07700 900123.");
        Assert.Equal(Profile.Kit, v.Profile);
        Assert.Equal(["a name from the directory", "the organisation's email domain", "a GUID", "a Teams id", "a phone number"],
            v.Findings.Select(f => f.Rule));
        Assert.Equal("Pat Example-Person", v.Findings[0].Matched);
        Assert.Equal("kit-1", v.Findings[0].Id);
    }

    [Fact]
    public void An_address_whose_value_is_a_term_is_one_finding_and_an_unknown_one_is_an_address()
    {
        var v = Kit("Mail someone@other.test today");
        Assert.Equal(["an email address"], v.Findings.Select(f => f.Rule));
        Assert.Equal("someone@other.test", v.Findings[0].Matched);
    }

    [Fact]
    public void Example_addresses_and_the_kits_fictional_names_are_allowed()
    {
        Assert.Empty(Kit("Alex Morgan (alex@example.com) of Example Ltd asked; trailer noreply@anthropic.com").Findings);
    }

    [Fact]
    public void The_kit_profile_includes_the_external_checks_and_the_owners_terms()
    {
        var v = Kit("The Bluebell plan; DOB 01/02/1980; ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");
        Assert.Equal([FindingKind.NeedToKnow, FindingKind.PersonalData, FindingKind.Secret], v.Findings.Select(f => f.Kind));
    }
}

/// <summary>Covers and CoversPattern: whether a need-to-know name kept in another tool's settings is one of the
/// guard's terms (right-hand check's line for terms not yet moved into the guard).</summary>
public class CoverageTests
{
    [Theory]
    [InlineData("Bluebell", true)]
    [InlineData("BLUEBELL", true)]
    [InlineData("blue bell", true)]        // a heard form
    [InlineData("Bluebells", true)]        // a plain plural
    [InlineData("Project Kestrel", true)]  // the guard would find it in the phrase
    [InlineData("Kestrel-7", true)]        // a term's pattern
    [InlineData("Heron", false)]
    [InlineData("", false)]
    public void A_word_is_covered_by_a_term_its_heard_forms_or_plurals(string word, bool covered) =>
        Assert.Equal(covered, Fixture.Guard().Covers(word));

    [Theory]
    [InlineData(@"\bbluebell\b", true)]
    [InlineData(@"blue\s?bell", true)]       // matches the term
    [InlineData(@"(?i)\bkestrels?\b", true)]
    [InlineData(@"\bheron\b", false)]
    [InlineData(@"(unclosed", false)]
    public void A_pattern_is_covered_when_it_matches_a_term_or_is_a_covered_word(string pattern, bool covered) =>
        Assert.Equal(covered, Fixture.Guard().CoversPattern(pattern));

    [Fact]
    public void Nothing_is_covered_without_terms()
    {
        var guard = Fixture.Guard(owner: null);
        Assert.False(guard.Covers("Bluebell"));
        Assert.False(guard.CoversPattern(@"\bbluebell\b"));
    }
}
