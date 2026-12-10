using BackgroundTools.Tiers;

namespace Tiers.Tests;

public class TiersTests
{
    private static string Folder(params (string Name, string Text)[] files)
    {
        var dir = TestTemp.NewFolder("tiers");
        foreach (var (name, text) in files)
            File.WriteAllText(Path.Combine(dir, name), text);
        return dir;
    }

    private static string Owner(string dir) => Path.Combine(dir, "library.md");

    [Fact]
    public void Tiers_are_found_kit_then_layers_by_word_then_the_owner()
    {
        var dir = Folder(("library.md", "mine\n"), ("library.zen.md", "z\n"), ("library.kit.md", "k\n"), ("library.acme-2.md", "a\n"),
            ("other.kit.md", "not this file's\n"));
        var tiers = BackgroundTools.Tiers.Tiers.Read(Owner(dir));
        Assert.Equal(["kit", "acme-2", "zen", "owner"], tiers.Select(t => t.Who));
        Assert.Equal(["library.kit.md", "library.acme-2.md", "library.zen.md", "library.md"], tiers.Select(t => Path.GetFileName(t.Path)));
        Assert.Equal(["k\n", "a\n", "z\n", "mine\n"], tiers.Select(t => t.Text));
        Assert.True(tiers[0].IsKit);
        Assert.True(tiers[1].IsLayer);
        Assert.True(tiers[3].IsOwner);
    }

    [Fact]
    public void Copies_beside_a_file_are_never_tiers()
    {
        var dir = Folder(("library.md", "mine\n"),
            ("library.new.md", "x"), ("library.local.md", "x"), ("library.old.md", "x"), ("library.bak.md", "x"), ("library.pre-tiers.md", "x"),
            ("library.md.new", "x"), ("library.kit.md.local", "x"), ("library.md.bak", "x"), ("library.a.b.md", "x"),
            ("library.Zen.md", "x"), ("library.zen.txt", "x"), ("library.zen_1.md", "x"));
        var tiers = BackgroundTools.Tiers.Tiers.Read(Owner(dir));
        Assert.Equal(["owner"], tiers.Select(t => t.Who));
    }

    [Fact]
    public void Any_one_tier_is_enough_and_none_is_an_error()
    {
        var dir = Folder(("library.kit.md", "base\n"));
        Assert.Equal(["kit"], BackgroundTools.Tiers.Tiers.Read(Owner(dir)).Select(t => t.Who));
        Assert.Equal("base\n", BackgroundTools.Tiers.Tiers.ReadComposed(Owner(dir)));

        dir = Folder(("library.acme.md", "theirs\n"));
        Assert.Equal(["acme"], BackgroundTools.Tiers.Tiers.Read(Owner(dir)).Select(t => t.Who));

        dir = Folder(("library.md.new", "an offer only"));
        Assert.Null(BackgroundTools.Tiers.Tiers.TryRead(Owner(dir)));
        Assert.Empty(BackgroundTools.Tiers.Tiers.Find(Owner(dir)));
        var e = Assert.Throws<FileNotFoundException>(() => BackgroundTools.Tiers.Tiers.Read(Owner(dir)));
        Assert.Contains("library.md doesn't exist, and nor does any tier of it (library.kit.md", e.Message, StringComparison.Ordinal);

        Assert.Null(BackgroundTools.Tiers.Tiers.TryRead(Path.Combine(dir, "no-such-folder", "library.md")));
    }

    [Fact]
    public void Composed_with_the_fixed_framing()
    {
        var dir = Folder(("library.kit.md", "# Base\n\n**A rule.** Text.\n"), ("library.acme.md", "**Theirs.** Yes.\n"), ("library.md", "# Mine\n\n## Learnings\n"));
        Assert.Equal(
            "## The kit's base rules\n\n# Base\n\n**A rule.** Text.\n\n" +
            "## The organisation's rules\n\n**Theirs.** Yes.\n\n" +
            "## The owner's rules: where they differ from anything above, these win. A base rule named under 'Not for me' doesn't apply.\n\n# Mine\n\n## Learnings\n",
            BackgroundTools.Tiers.Tiers.ReadComposed(Owner(dir)));

        dir = Folder(("library.kit.md", "base"), ("library.md", ""));
        Assert.Equal("## The kit's base rules\n\nbase\n\n## The owner's rules: where they differ from anything above, these win. A base rule named under 'Not for me' doesn't apply.\n\n",
            BackgroundTools.Tiers.Tiers.ReadComposed(Owner(dir)));
    }

    [Fact]
    public void One_tier_is_returned_unframed_exactly_as_read()
    {
        var dir = Folder(("library.md", "# Mine\r\n\r\nline\r\n"));
        Assert.Equal("# Mine\r\n\r\nline\r\n", BackgroundTools.Tiers.Tiers.ReadComposed(Owner(dir)));
    }

    [Fact]
    public void A_byte_order_mark_is_left_off_and_crlf_becomes_lf_when_composed()
    {
        var dir = TestTemp.NewFolder("tiers");
        File.WriteAllBytes(Path.Combine(dir, "library.kit.md"), [0xEF, 0xBB, 0xBF, .. "base\r\nrule\r\n"u8]);
        File.WriteAllBytes(Path.Combine(dir, "library.md"), [0xEF, 0xBB, 0xBF, .. "mine\r\n"u8]);
        var tiers = BackgroundTools.Tiers.Tiers.Read(Owner(dir));
        Assert.Equal("base\r\nrule\r\n", tiers[0].Text);
        Assert.Equal("mine\r\n", tiers[1].Text);
        var composed = BackgroundTools.Tiers.Tiers.Compose(tiers);
        Assert.DoesNotContain("\r", composed, StringComparison.Ordinal);
        Assert.DoesNotContain("\uFEFF", composed, StringComparison.Ordinal);
        Assert.StartsWith("## The kit's base rules\n\nbase\nrule\n\n## The owner's rules", composed, StringComparison.Ordinal);

        // One tier with a mark: the text without it, line endings kept.
        File.Delete(Path.Combine(dir, "library.kit.md"));
        Assert.Equal("mine\r\n", BackgroundTools.Tiers.Tiers.ReadComposed(Owner(dir)));
    }

    [Fact]
    public void The_kit_path_and_a_tier_beside_keep_the_folder_as_given()
    {
        Assert.Equal("config/rules/library.kit.md", BackgroundTools.Tiers.Tiers.KitPath("config/rules/library.md"));
        Assert.Equal(@"C:\f\house-rules.acme.md", BackgroundTools.Tiers.Tiers.Beside(@"C:\f\house-rules.md", "acme"));
        Assert.Equal("x.kit.md", BackgroundTools.Tiers.Tiers.KitPath("x.md"));
        Assert.Throws<ArgumentException>(() => BackgroundTools.Tiers.Tiers.KitPath("config/"));
        Assert.Throws<ArgumentException>(() => BackgroundTools.Tiers.Tiers.Compose([]));
    }

    [Fact]
    public void A_relative_path_reads_from_the_current_folder_s_view()
    {
        var dir = Folder(("library.kit.md", "base\n"), ("library.md", "mine\n"));
        var rel = Path.GetRelativePath(Directory.GetCurrentDirectory(), Owner(dir));
        Assert.Equal(["kit", "owner"], BackgroundTools.Tiers.Tiers.Read(rel).Select(t => t.Who));
    }
}
