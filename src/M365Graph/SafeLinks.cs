using System.Text.RegularExpressions;

namespace M365Graph;

/// <summary>A link found in an email's text: the real address, and whether it came wrapped in a Safe Link.</summary>
public sealed record FoundLink(string Url, bool WasSafeLink);

/// <summary>Links in an email's text, with Microsoft Defender's Safe Links unwrapped
/// (https://eur01.safelinks.protection.outlook.com/?url=&lt;encoded&gt;&amp;data=...: the real link is url=, percent-encoded).
/// Done in code because a model decoding them by eye gets them wrong (claude-headless's `links` step, 11 Dec 2026; the
/// rules of the PowerShell script it replaced, kept exactly).</summary>
public static partial class SafeLinks
{
    /// <summary>The real address inside a Safe Link, or the address as it is when it isn't one (or has no url=).</summary>
    public static string Unwrap(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return Wrapped().Match(url) is { Success: true } m ? Uri.UnescapeDataString(m.Groups[1].Value) : url;
    }

    /// <summary>Whether the address is (still) a Safe Link.</summary>
    public static bool IsSafeLink(string url) => SafeLinkHost().IsMatch(url ?? "");

    /// <summary>Every http(s) link in the text, in the order they appear, each once (as unwrapped): trailing
    /// punctuation (. , ; : ! ?) is taken off, a Safe Link is unwrapped, and one that can't be unwrapped is left out
    /// rather than passed on.</summary>
    public static IReadOnlyList<FoundLink> In(string text)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var links = new List<FoundLink>();
        foreach (Match m in Link().Matches(text ?? ""))
        {
            var raw = m.Value.TrimEnd('.', ',', ';', ':', '!', '?');
            var link = Unwrap(raw);
            if (IsSafeLink(link))
                continue;   // couldn't unwrap it: leave it out
            if (seen.Add(link))
                links.Add(new FoundLink(link, link != raw));
        }
        return links;
    }

    [GeneratedRegex(@"https?://[^\s<>""'\]\)]+", RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    [GeneratedRegex(@"^https?://[^/]*safelinks\.protection\.outlook\.com/.*?[?&]url=([^&]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Wrapped();

    [GeneratedRegex(@"safelinks\.protection\.outlook\.com", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SafeLinkHost();
}
