using System.Text;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Frontmatter.Tests;

using F = BackgroundTools.Frontmatter.Frontmatter;

/// <summary>Frontmatter against a real YAML parser (YamlDotNet, here only): what it writes reads back the same, and
/// whatever it passes, YAML parses to what Read returns. Generated from a fixed seed over the characters that matter.</summary>
public class DifferentialTests
{
    private static readonly string[] Pieces =
    [
        "a", "b", "x", "Z", "0", "9", " ", " ", "  ", ":", ": ", "#", " #", "'", "''", "\"", "[", "]", "{", "}", ",", "-", "- ",
        "?", "&", "*", "!", "|", ">", "%", "@", "`", "\\", "\\U", "\\n", "\\\"", "\u00E9", "\U0001F600", "\t", "\n", "\r\n", "~",
        "FW: ", "C:\\Users\\", "null", "yes", "...", "---", "<<", "=", "/", "\u00A0",
    ];

    private static string Random(Random random, int maxPieces)
    {
        var b = new StringBuilder();
        var n = random.Next(1, maxPieces + 1);
        for (var i = 0; i < n; i++)
            b.Append(Pieces[random.Next(Pieces.Length)]);
        return b.ToString();
    }

    private static YamlMappingNode Yaml(string header)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(header));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    private static YamlNode Node(YamlMappingNode map, string key) => map.Children[new YamlScalarNode(key)];

    private static string Text(YamlNode node) => ((YamlScalarNode)node).Value ?? "";

    [Fact]
    public void Every_written_value_reads_back_the_same()
    {
        var random = new Random(20261201);
        for (var n = 0; n < 5000; n++)
        {
            var s = Random(random, 8);
            var line = F.Line("k", s);
            var expected = F.OneLine(s);
            Assert.True(Text(Node(Yaml(line + "\n"), "k")) == expected, $"YAML read {line} as something other than {expected}");
            var header = "---\n" + line + "\n---\n";
            Assert.True(F.Check(header).Count == 0, $"Check flagged what Value wrote: {line}: {F.Check(header).FirstOrDefault()}");
            Assert.Equal(expected, F.Read(header).Get("k"));
        }
    }

    [Fact]
    public void Every_written_list_reads_back_the_same()
    {
        var random = new Random(1201);
        for (var n = 0; n < 2000; n++)
        {
            var items = Enumerable.Range(0, random.Next(0, 4)).Select(_ => Random(random, 4)).ToList();
            var line = F.Line("k", items);
            var expected = items.Select(F.OneLine).ToList();
            var yaml = ((YamlSequenceNode)Node(Yaml(line + "\n"), "k")).Children.Select(Text).ToList();
            Assert.True(expected.SequenceEqual(yaml), $"YAML read {line} differently");
            var header = "---\n" + line + "\n---\n";
            Assert.True(F.Check(header).Count == 0, $"Check flagged what List wrote: {line}: {F.Check(header).FirstOrDefault()}");
            Assert.Equal(expected, F.Read(header).List("k"));
        }
    }

    /// <summary>Raw lines, as a person or a template might write them: whatever Check passes, YAML parses, to what Read
    /// returns; whatever YAML refuses, Check flags; and whatever Repair fixes, YAML then parses.</summary>
    [Fact]
    public void What_Check_passes_YAML_reads_as_Read_does()
    {
        var random = new Random(42);
        int passed = 0, flagged = 0, yamlRefused = 0;
        for (var n = 0; n < 20000; n++)
        {
            var value = F.OneLine(Random(random, 6)).TrimEnd();
            var shape = random.Next(4);
            var lines = shape switch
            {
                0 => "k: " + value,
                1 => "k: [" + value + "]",
                2 => "k:\n  - " + value,
                _ => "k: '" + value + "'",
            };
            var header = "---\n" + lines + "\n---\n";
            var problems = F.Check(header);
            YamlMappingNode? yaml;
            try
            {
                yaml = Yaml(lines + "\n");
            }
            catch (Exception error) when (error is YamlException or ArgumentException)
            {
                yaml = null;
                yamlRefused++;
            }
            if (problems.Count == 0)
            {
                passed++;
                Assert.True(yaml is not null, $"Check passed what YAML refuses: {lines}");
                var read = F.Read(header);
                var node = Node(yaml!, "k");
                if (node is YamlSequenceNode sequence)
                    Assert.True(sequence.Children.Select(Text).SequenceEqual(read.List("k")), $"YAML and Read differ on {lines}");
                else
                    Assert.True(Text(node) == read.Get("k"), $"YAML read {lines} as [{Text(node)}], Read as [{read.Get("k")}]");
                continue;
            }
            flagged++;
            var repair = F.Repair(header);
            if (problems.All(p => p.Fixed is not null))
            {
                Assert.True(repair.Left.Count == 0, $"Repair left {lines}: {repair.Left.FirstOrDefault()}");
                var fixedHeader = repair.Text.Split("---\n")[1];
                Assert.NotNull(Yaml(fixedHeader));
            }
        }
        // The generator covers both sides.
        Assert.True(passed > 3000 && flagged > 3000 && yamlRefused > 1000, $"passed {passed}, flagged {flagged}, refused by YAML {yamlRefused}");
    }
}
