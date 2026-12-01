using YamlDotNet.RepresentationModel;

namespace Frontmatter.Tests;

using F = BackgroundTools.Frontmatter.Frontmatter;

/// <summary>Headers in the shapes a folder's files use (project pages, summary drafts, team-chat drafts, research,
/// converted decks, preps), with made-up values: each passes Check, and Read agrees with YAML on every key.</summary>
public class CorpusTests
{
    public static TheoryData<string> Files() => new(Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Corpus"), "*.md").Select(Path.GetFileName)!);

    [Theory]
    [MemberData(nameof(Files))]
    public void Reads_cleanly_and_as_YAML_does(string name)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Corpus", name));
        Assert.Empty(F.Check(text));
        Assert.False(F.Repair(text).Changed);
        var read = F.Read(text);
        if (!read.HasHeader || read.Keys.Count == 0)
            return;
        var header = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        header = header[4..header.IndexOf("\n---", 3, StringComparison.Ordinal)] + "\n";
        var stream = new YamlStream();
        stream.Load(new StringReader(header));
        var map = (YamlMappingNode)stream.Documents[0].RootNode;
        Assert.Equal(read.Keys, map.Children.Keys.Select(k => ((YamlScalarNode)k).Value));
        foreach (var (key, node) in map.Children)
        {
            var k = ((YamlScalarNode)key).Value!;
            if (node is YamlSequenceNode list)
                Assert.Equal(list.Children.Select(c => ((YamlScalarNode)c).Value ?? ""), read.List(k));
            else
                Assert.Equal(((YamlScalarNode)node).Value ?? "", read.Get(k));
        }
    }

    [Fact]
    public void The_values_that_matter()
    {
        string Read(string file, string key) => F.Read(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Corpus", file))).Get(key);
        Assert.Equal("alex@example.com \"FW: Weekly update: what's new\", received 3 Dec 2026", Read("team-chat-draft.md", "source"));
        Assert.Equal(@"C:\Users\alex\OneDrive\Decks\2026-11 update.pptx", Read("deck.md", "source"));
        Assert.Equal("read", Read("prep.md", "status"));
        Assert.Equal("Sam Rivers, Jo Reed", Read("prep.md", "people"));
        Assert.Equal("", Read("no-header.md", "key"));
    }
}
