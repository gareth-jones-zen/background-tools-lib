using System.Text;
using System.Text.RegularExpressions;

namespace BackgroundTools.Tiers;

/// <summary>One tier of an instruction file: whose it is (<see cref="Tiers.Kit"/>, a layer's word such as "acme", or
/// <see cref="Tiers.Owner"/>), its path as found, and its text (a byte order mark left off; line endings as in the
/// file).</summary>
public sealed record Tier(string Who, string Path, string Text)
{
    public bool IsKit => Who == Tiers.Kit;
    public bool IsOwner => Who == Tiers.Owner;
    public bool IsLayer => !IsKit && !IsOwner;
}

/// <summary>An instruction file in up to three tiers beside the owner's own: <c>X.kit.md</c> (a kit's base, replaced
/// when the kit updates), any <c>X.&lt;word&gt;.md</c> (an organisation's layer; the word lower-case letters, digits and
/// hyphens), then <c>X.md</c> (the owner's additions). Read in that order, layers alphabetically; the owner's last, and
/// winning where they differ. Copies a tool or an update leaves beside a file are never tiers: the words
/// <c>new</c>, <c>local</c>, <c>old</c>, <c>bak</c> and <c>pre-tiers</c>, and anything with more than one word
/// (<c>X.md.new</c>, <c>X.kit.md.local</c>).</summary>
public static class Tiers
{
    /// <summary>The kit's tier, <c>X.kit.md</c>.</summary>
    public const string Kit = "kit";

    /// <summary>The owner's own file, <c>X.md</c>.</summary>
    public const string Owner = "owner";

    /// <summary>Words that name a copy beside a file, not a tier.</summary>
    public static readonly IReadOnlyList<string> NotTiers = ["new", "local", "old", "bak", "pre-tiers"];

    /// <summary>The framing <see cref="Compose"/> puts above each tier when there's more than one.</summary>
    public const string KitHeading = "## The kit's base rules";
    public const string LayerHeading = "## The organisation's rules";
    public const string OwnerHeading = "## The owner's rules: where they differ from anything above, these win. A base rule named under 'Not for me' doesn't apply.";

    private static readonly Regex Word = new("^[a-z0-9-]+$", RegexOptions.CultureInvariant);

    /// <summary>The kit's tier for an owner's file: <c>config/rules/library.md</c> gives
    /// <c>config/rules/library.kit.md</c> (the same folder, the same separators).</summary>
    public static string KitPath(string path) => Beside(path, Kit);

    /// <summary>The path of tier <paramref name="who"/> beside an owner's file (<c>X.who.md</c>).</summary>
    public static string Beside(string path, string who)
    {
        var (stem, ext) = Split(path);
        var name = System.IO.Path.GetFileName(path);
        return path[..^name.Length] + stem + "." + who + ext;
    }

    /// <summary>The tiers of an owner's file that exist, in reading order: the kit's, each layer's (by word, ordinal),
    /// then the owner's. Paths only, nothing read. Empty when there are none.</summary>
    public static IReadOnlyList<(string Who, string Path)> Find(string path)
    {
        var (stem, ext) = Split(path);
        var name = System.IO.Path.GetFileName(path);
        var dir = path[..^name.Length];
        var found = new List<(string, string)>();
        var kit = dir + stem + "." + Kit + ext;
        if (File.Exists(kit))
            found.Add((Kit, kit));
        var look = dir.Length == 0 ? "." : dir;
        if (Directory.Exists(look))
        {
            var layers = new List<(string Word, string Path)>();
            foreach (var f in Directory.EnumerateFiles(look, stem + ".*" + ext))
            {
                var fn = System.IO.Path.GetFileName(f);
                if (!fn.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase) || !fn.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                    || fn.Length <= stem.Length + 1 + ext.Length)
                    continue;
                var word = fn[(stem.Length + 1)..^ext.Length];
                if (!Word.IsMatch(word) || word == Kit || NotTiers.Contains(word))
                    continue;
                layers.Add((word, dir + stem + "." + word + ext));
            }
            foreach (var (w, p) in layers.OrderBy(l => l.Word, StringComparer.Ordinal))
                found.Add((w, p));
        }
        if (File.Exists(path))
            found.Add((Owner, path));
        return found;
    }

    /// <summary>The tiers of an owner's file, read, in reading order; null when none of them exists.</summary>
    public static IReadOnlyList<Tier>? TryRead(string path)
    {
        var found = Find(path);
        if (found.Count == 0)
            return null;
        return found.Select(t => new Tier(t.Who, t.Path, ReadText(t.Path))).ToList();
    }

    /// <summary>The tiers of an owner's file, read, in reading order. Succeeds when any tier exists (the owner's file
    /// alone, as before there were tiers; the kit's alone, when the owner has none); throws
    /// <see cref="FileNotFoundException"/> naming the owner's file when none does.</summary>
    public static IReadOnlyList<Tier> Read(string path) =>
        TryRead(path) ?? throw new FileNotFoundException($"{path} doesn't exist, and nor does any tier of it ({System.IO.Path.GetFileName(KitPath(path))} or another beside it)", path);

    /// <summary>The tiers as one text. One tier is its text unchanged, so a file without tiers reads exactly as it did.
    /// More than one: each under its heading (<see cref="KitHeading"/>, <see cref="LayerHeading"/>,
    /// <see cref="OwnerHeading"/>), separated by a blank line, line endings as <c>\n</c>, ending in one newline.</summary>
    public static string Compose(IReadOnlyList<Tier> tiers)
    {
        if (tiers.Count == 0)
            throw new ArgumentException("no tiers to compose", nameof(tiers));
        if (tiers.Count == 1)
            return tiers[0].Text;
        var sb = new StringBuilder();
        foreach (var t in tiers)
        {
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append(t.IsKit ? KitHeading : t.IsOwner ? OwnerHeading : LayerHeading).Append("\n\n");
            var text = t.Text.Replace("\r\n", "\n").TrimStart('﻿').Trim('\n');
            if (text.Length > 0)
                sb.Append(text).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary><see cref="Read"/> then <see cref="Compose"/>.</summary>
    public static string ReadComposed(string path) => Compose(Read(path));

    private static (string Stem, string Ext) Split(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        if (name.Length == 0)
            throw new ArgumentException($"{path} names no file", nameof(path));
        var ext = System.IO.Path.GetExtension(name);
        var stem = name[..^ext.Length];
        if (stem.Length == 0)
            throw new ArgumentException($"{path} has no name before its extension", nameof(path));
        return (stem, ext);
    }

    private static string ReadText(string path) => File.ReadAllText(path, new UTF8Encoding(false));
}
