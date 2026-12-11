using System.Text.RegularExpressions;

namespace BackgroundTools.Outbound;

/// <summary>The checks built into the guard: shapes, not lists. The tiers say which of the personal data ones run
/// where; the rest always run. Fake values only in the tests (published formats).</summary>
internal static class Rules
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private const RegexOptions Plain = RegexOptions.CultureInvariant;
    private const RegexOptions NoCase = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private static Regex Rx(string pattern, RegexOptions options = Plain) => new(pattern, options, Timeout);

    /// <summary>Secrets, in order: where two overlap, the first is kept (a JWT after "Bearer" is one finding).</summary>
    internal static readonly (string Rule, Regex Rx)[] Secrets =
    [
        ("a private key block", Rx(@"-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----")),
        ("a connection string's key or password", Rx(@"\b(?:AccountKey|SharedAccessKey|SharedAccessSignature|Password|Pwd)\s*=\s*[^\s;'""<>]{6,}", NoCase)),
        ("a SAS signature", Rx(@"(?:[?&]|\b)sig=[A-Za-z0-9%+/=]{30,}", NoCase)),
        ("a JWT", Rx(@"\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}")),
        ("a Bearer token", Rx(@"\b(?i:bearer)\s+[A-Za-z0-9\-._~+/]{20,}=*")),
        ("a GitHub token", Rx(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{36,}\b|\bgithub_pat_[A-Za-z0-9_]{50,}")),
        ("an Anthropic key", Rx(@"\bsk-ant-[A-Za-z0-9_-]{20,}")),
        ("an OpenAI key", Rx(@"\bsk-(?!ant-)(?:proj-|svcacct-|admin-)?[A-Za-z0-9_-]{32,}")),
        ("an AWS access key", Rx(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b")),
        ("an AWS secret key", Rx(@"\baws_secret_access_key\b[""']?\s*[=:]\s*[""']?[A-Za-z0-9/+=]{40}", NoCase)),
        ("a Slack token", Rx(@"\bxox[abposr]-[A-Za-z0-9-]{10,}")),
        ("a Slack webhook", Rx(@"https://hooks\.slack\.com/services/[A-Za-z0-9/_-]{20,}", NoCase)),
        ("an Azure client secret", Rx(@"\bclient[_-]?secret\b[""']?\s*[:=]\s*[""']?[A-Za-z0-9~._\-]{30,}", NoCase)),
    ];

    /// <summary>The personal data checks, by their key in <c>[personal_data]</c>.</summary>
    internal static readonly (string Key, string Rule, Regex Rx, Func<string, bool>? Valid)[] PersonalData =
    [
        ("ni", "a National Insurance number", Rx(@"\b(?!BG|GB|NK|KN|TN|NT|ZZ)[A-CEGHJ-PR-TW-Z][A-CEGHJ-NPR-TW-Z] ?\d{2} ?\d{2} ?\d{2} ?[A-D]\b"), null),
        ("bank", "a sort code and account number", Rx(@"\b\d{2}-\d{2}-\d{2}\b[^\d\n]{0,40}?\b\d{8}\b|\b\d{8}\b[^\d\n]{0,40}?\b\d{2}-\d{2}-\d{2}\b|\bsort[\s-]?code\b[^\n]{0,60}?\b\d{8}\b", NoCase), null),
        ("card", "a card number", Rx(@"(?<![\d-])(?:\d[ -]?){12,18}\d(?![\d-])"), Luhn),
        ("phone", "a phone number", Rx(@"(?<!\d)(\+44\s?7\d{3}|07\d{3})\s?\d{3}\s?\d{3}(?!\d)"), null),
        ("phone", "a phone number", Rx(@"(?<![\d+])(?:\+44\s?(?:\(0\)\s?)?|0)(?:1\d{2,3}|2\d)\s?\d{3,4}\s?\d{3,4}(?!\d)"), null),
        ("dob", "a date of birth", Rx(@"(?:\bDOB\b|\bD\.O\.B\.?|\bdate\s+of\s+birth\b)[\s:.\-]{0,5}(?:\d{1,2}[/.\-]\d{1,2}[/.\-]\d{2,4}|\d{1,2}(?:st|nd|rd|th)?\s+[A-Za-z]{3,9}\.?\s+\d{4})", NoCase), null),
    ];

    internal static readonly IReadOnlyList<string> PersonalDataKeys = ["ni", "bank", "card", "phone", "dob"];

    internal static readonly IReadOnlyList<string> PersonalDataModes = ["all", "external", "off"];

    /// <summary>The kit profile's shapes, as kit-candidates' OutboundTerms had them (its pre-push extraction, ported).</summary>
    internal static readonly (string Rule, Regex Rx)[] Kit =
    [
        ("an email address", Rx(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")),
        ("a GUID", Rx(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")),
        ("a Teams id", Rx(@"19:[A-Za-z0-9_-]{6,}@thread[.a-z0-9]*")),
        ("a phone number", Rx(@"(?<!\d)(\+44\s?7\d{3}|07\d{3})\s?\d{3}\s?\d{3}(?!\d)")),
    ];

    /// <summary>[DRAFT] in a title or the first heading.</summary>
    internal static readonly Regex DraftTag = Rx(@"\[\s*DRAFT\s*\]", NoCase);

    internal static readonly Regex Heading = Rx(@"^\s{0,3}#{1,6}\s+(.*)$");

    /// <summary>The Luhn check, on the digits of a card-shaped number of 13 to 19 digits, not all the same digit.</summary>
    internal static bool Luhn(string text)
    {
        var digits = text.Where(char.IsAsciiDigit).Select(c => c - '0').ToArray();
        if (digits.Length is < 13 or > 19 || digits.All(d => d == digits[0]))
            return false;
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[digits.Length - 1 - i];
            if (i % 2 == 1)
            {
                d *= 2;
                if (d > 9)
                    d -= 9;
            }
            sum += d;
        }
        return sum % 10 == 0;
    }

    /// <summary>Words as a whole-word pattern, case ignored: letters, digits and underscore can't touch either end;
    /// spaces inside match any run of white space (a line break included).</summary>
    internal static string WholeWords(IEnumerable<string> words) =>
        @"(?<![\p{L}\p{N}_])(?:" + string.Join("|", words
            .Select(w => w.Trim())
            .Where(w => w.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(w => w.Length)
            .Select(w => string.Join(@"\s+", w.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape))))
        + @")(?![\p{L}\p{N}_])";

    internal static Regex WholeWordsRx(IEnumerable<string> words) => Rx(WholeWords(words), NoCase);

    internal static Regex Pattern(string pattern) => Rx(pattern, NoCase);
}
