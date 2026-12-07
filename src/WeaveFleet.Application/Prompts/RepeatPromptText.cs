using System.Text;
using System.Text.RegularExpressions;

namespace WeaveFleet.Application.Prompts;

/// <summary>
/// What a prompt says once its particulars are gone: the words that make two prompts "the same" to the repeat
/// detector, as hashed three-word shingles. Plain code, no model.
/// </summary>
/// <param name="Shingles">The distinct hashed three-word shingles of its words.</param>
/// <param name="Template">The prompt with each particular (a URL, path, file name, #123, code) shown as "…".</param>
/// <param name="Variables">The particulars the template leaves out, in order.</param>
public sealed record RepeatPromptShape(IReadOnlySet<long> Shingles, string Template, IReadOnlyList<string> Variables);

public static partial class RepeatPromptText
{
    /// <summary>A longer prompt is pasted material, not something typed again.</summary>
    public const int MaxLength = 2_000;

    /// <summary>Fewer words than this and anything looks like anything.</summary>
    public const int MinWords = 8;

    /// <summary>The share of shingles two prompts have in common (Jaccard) for one to be like the other.</summary>
    public const double Similarity = 0.6;

    private const string Gap = "…";

    /// <summary>The shape of a prompt, or null for one the detector leaves alone: a slash command, too long, too few words.</summary>
    public static RepeatPromptShape? Analyze(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        if (trimmed.Length > MaxLength || trimmed.StartsWith('/'))
            return null;

        var variables = new List<string>();
        var template = Particulars().Replace(trimmed, match =>
        {
            variables.Add(match.Value.Trim());
            return Gap;
        });
        template = RepeatedGaps().Replace(template, Gap);

        var words = Words().Matches(template).Select(word => word.Value.ToLowerInvariant()).ToList();
        if (words.Count < MinWords)
            return null;

        var shingles = new HashSet<long>();
        for (var i = 0; i + 2 < words.Count; i++)
            shingles.Add(Hash($"{words[i]} {words[i + 1]} {words[i + 2]}"));

        return new RepeatPromptShape(shingles, template, variables);
    }

    /// <summary>The share of shingles <paramref name="a"/> and <paramref name="b"/> have in common: 0 to 1.</summary>
    public static double Jaccard(IReadOnlySet<long> a, IReadOnlyCollection<long> b)
    {
        var shared = b.Count(a.Contains);
        return Jaccard(a.Count, b.Count, shared);
    }

    /// <summary>Jaccard from the two sizes and what they share.</summary>
    public static double Jaccard(int a, int b, int shared)
    {
        var union = a + b - shared;
        return union <= 0 ? 0 : (double)shared / union;
    }

    /// <summary>FNV-1a, 64 bits: stable across runs and machines, unlike <see cref="string.GetHashCode()"/>.</summary>
    internal static long Hash(string shingle)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(shingle))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }

        return unchecked((long)hash);
    }

    // In order: a fenced block (to its end, or the end of the text), a tagged block such as <terminal>…</terminal>,
    // inline code, a URL, a whitespace-delimited token with a slash in it (a path), a file name, #123. A URL or path
    // leaves the punctuation after it alone.
    [GeneratedRegex(
        """
        ```[\s\S]*?(?:```|$)
        |<([A-Za-z][\w-]*)\b[^>]*>[\s\S]*?</\1\s*>
        |`[^`\r\n]+`
        |\b(?:https?|ftp|file)://\S+?(?=[.,;:!?)\]]*(?:\s|$))
        |\bwww\.\S+?(?=[.,;:!?)\]]*(?:\s|$))
        |(?<!\S)[^\s/\\]*[/\\]\S*?(?=[.,;:!?)\]]*(?:\s|$))
        |\b[\w-]+(?:\.[\w-]+)*\.[A-Za-z][A-Za-z0-9]{0,7}\b
        |\#\d+\b
        """,
        RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Particulars();

    [GeneratedRegex(@"…(?:[\s,;]*…)+")]
    private static partial Regex RepeatedGaps();

    // Letter-words; an apostrophe inside one ("don't") keeps it whole.
    [GeneratedRegex(@"\p{L}+(?:['’]\p{L}+)*")]
    private static partial Regex Words();
}
