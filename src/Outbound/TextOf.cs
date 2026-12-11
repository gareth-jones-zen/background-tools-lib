using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Decks;

namespace BackgroundTools.Outbound;

/// <summary>The text the guard reads from what's sent: markdown and text as they are, HTML as its text, Word and
/// PowerPoint from their Open XML. Anything else can't be read, which holds the send.</summary>
public static class TextOf
{
    /// <summary>Extensions read as text (UTF-8, a byte order mark dropped).</summary>
    public static readonly IReadOnlySet<string> TextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".txt", ".text", ".csv", ".tsv", ".json", ".jsonl", ".xml", ".yaml", ".yml", ".toml", ".log", ".ics", ".vtt", ".srt",
    };

    public static readonly IReadOnlySet<string> HtmlExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".html", ".htm" };

    /// <summary>Whether a file of this name can be read at all.</summary>
    public static bool CanRead(string name)
    {
        var ext = Path.GetExtension(name);
        return TextExtensions.Contains(ext) || HtmlExtensions.Contains(ext) || ext.Equals(".docx", StringComparison.OrdinalIgnoreCase)
               || ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A file's text by its name's extension; null when it isn't a kind the guard reads.</summary>
    /// <exception cref="InvalidDataException">The file is the kind it says but won't read (a broken .docx).</exception>
    public static string? Read(string name, byte[] bytes)
    {
        var ext = Path.GetExtension(name);
        if (TextExtensions.Contains(ext))
            return Utf8(bytes);
        if (HtmlExtensions.Contains(ext))
            return Html(Utf8(bytes));
        if (ext.Equals(".docx", StringComparison.OrdinalIgnoreCase))
            return Docx(bytes);
        if (ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return DeckMarkdown.Write(Deck.Read(bytes));
            }
            catch (DeckException error)
            {
                throw new InvalidDataException($"{name} isn't a PowerPoint deck it can read", error);
            }
        }
        return null;
    }

    /// <summary>UTF-8, a byte order mark dropped; bytes that aren't UTF-8 read as U+FFFD (and are still checked).</summary>
    public static string Utf8(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
    }

    private static readonly Regex ScriptOrStyle = new(@"<(script|style)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, Rules.Timeout);
    private static readonly Regex Comment = new(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant, Rules.Timeout);
    private static readonly Regex Tag = new(@"<(/?)([A-Za-z][A-Za-z0-9:-]*)((?:[^>""']|""[^""]*""|'[^']*')*)>", RegexOptions.CultureInvariant, Rules.Timeout);
    private static readonly Regex Attribute = new(@"\b(href|src|alt|title)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Rules.Timeout);
    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "li", "tr", "td", "th", "h1", "h2", "h3", "h4", "h5", "h6", "table", "ul", "ol", "blockquote", "pre", "hr", "section", "article", "header", "footer",
    };

    /// <summary>HTML as text: scripts, styles and comments out; a block tag a line break; link targets, image sources,
    /// alternative text and titles kept in brackets where they sit; entities decoded.</summary>
    public static string Html(string html)
    {
        var text = Comment.Replace(ScriptOrStyle.Replace(html, " "), " ");
        text = Tag.Replace(text, m =>
        {
            var kept = string.Join(' ', Attribute.Matches(m.Groups[3].Value).Select(a =>
                a.Groups[2].Success ? a.Groups[2].Value : a.Groups[3].Success ? a.Groups[3].Value : a.Groups[4].Value).Where(v => v.Length > 0));
            var gap = Blocks.Contains(m.Groups[2].Value) ? "\n" : "";
            return kept.Length > 0 ? $"{gap} [{kept}] " : gap;
        });
        return WebUtility.HtmlDecode(text);
    }

    /// <summary>A Word document's text: the body, headers, footers, footnotes, endnotes and comments, a paragraph a
    /// line; and the document's title, subject and keywords.</summary>
    public static string Docx(byte[] bytes)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            if (zip.GetEntry("word/document.xml") is null)
                throw new InvalidDataException("It isn't a Word document: it has no word/document.xml.");
            var parts = zip.Entries
                .Where(e => e.FullName.Equals("word/document.xml", StringComparison.OrdinalIgnoreCase)
                            || Regex.IsMatch(e.FullName, @"^word/(header\d*|footer\d*|footnotes|endnotes|comments)\.xml$", RegexOptions.IgnoreCase)
                            || e.FullName.Equals("docProps/core.xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName.Equals("word/document.xml", StringComparison.OrdinalIgnoreCase) ? 0 : e.FullName.StartsWith("docProps/", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
                .ThenBy(e => e.FullName, StringComparer.Ordinal);
            var b = new StringBuilder();
            foreach (var entry in parts)
            {
                using var stream = entry.Open();
                WordXml(stream, b, entry.FullName.StartsWith("docProps/", StringComparison.OrdinalIgnoreCase));
            }
            return b.ToString();
        }
        catch (Exception error) when (error is InvalidDataException or XmlException or IOException)
        {
            throw new InvalidDataException("It isn't a Word document it can read.", error);
        }
    }

    private static void WordXml(Stream stream, StringBuilder b, bool properties)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var inText = false;
        while (reader.Read())
        {
            if (properties)
            {
                if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
                    b.Append(reader.Value).Append('\n');
                continue;
            }
            switch (reader.NodeType)
            {
                case XmlNodeType.Element when reader.LocalName is "t" or "delText" or "instrText":
                    inText = !reader.IsEmptyElement;
                    break;
                case XmlNodeType.EndElement when reader.LocalName is "t" or "delText" or "instrText":
                    inText = false;
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace when inText:
                    b.Append(reader.Value);
                    break;
                case XmlNodeType.Element when reader.LocalName == "tab":
                    b.Append('\t');
                    break;
                case XmlNodeType.Element when reader.LocalName is "br" or "cr":
                    b.Append('\n');
                    break;
                case XmlNodeType.EndElement when reader.LocalName == "p":
                    b.Append('\n');
                    break;
            }
        }
    }
}
