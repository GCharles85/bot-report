using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BotReport.Api.Scoring;

public static class TextTools
{
    /// <summary>
    /// Lower-case, keep only letters/digits, collapse whitespace. Emoji and punctuation are dropped,
    /// so "🔥🔥 Nice!!" and "nice" normalise to the same text.
    /// </summary>
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        var lastWasSpace = true;
        foreach (var ch in text.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLower(ch, CultureInfo.InvariantCulture));
                lastWasSpace = false;
            }
            else if (!lastWasSpace)
            {
                sb.Append(' ');
                lastWasSpace = true;
            }
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Jaccard similarity of character trigrams (on normalised text). 1 = identical.</summary>
    public static double TrigramSimilarity(string normalizedA, string normalizedB)
    {
        if (normalizedA.Length == 0 && normalizedB.Length == 0) return 1;
        var a = Trigrams(normalizedA);
        var b = Trigrams(normalizedB);
        if (a.Count == 0 || b.Count == 0) return 0;
        var intersection = a.Count(b.Contains);
        return (double)intersection / (a.Count + b.Count - intersection);
    }

    private static HashSet<string> Trigrams(string s)
    {
        var padded = "  " + s + " "; // padding gives short strings enough trigrams to compare
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 3 <= padded.Length; i++) set.Add(padded.Substring(i, 3));
        return set;
    }

    /// <summary>Stable document key for a normalised comment text (comment-index/{key}.json).</summary>
    public static string HashKey(string normalizedText) =>
        Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(normalizedText)));
}
