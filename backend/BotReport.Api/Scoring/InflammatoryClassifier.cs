using System.Text.RegularExpressions;

namespace BotReport.Api.Scoring;

public interface IInflammatoryClassifier
{
    bool IsInflammatory(string text);
}

/// <summary>
/// POC classifier: a small lexicon plus a "shouting" heuristic. Crude but deterministic and testable.
/// Iteration 2 replaces it with a local open-source toxicity model (docs/03).
/// </summary>
public sealed partial class LexiconInflammatoryClassifier : IInflammatoryClassifier
{
    private static readonly string[] Lexicon =
    [
        "idiot", "idiots", "stupid", "moron", "morons", "loser", "losers", "trash", "garbage",
        "pathetic", "clown", "clowns", "dumb", "dumbest", "shut up", "hate you", "hate this",
        "disgusting", "worthless", "ugly", "fraud", "scam", "liar", "kys", "get lost", "nobody likes you",
    ];

    private static readonly Regex LexiconPattern = new(
        @"\b(" + string.Join("|", Lexicon.Select(Regex.Escape)) + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public bool IsInflammatory(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (LexiconPattern.IsMatch(text)) return true;
        return IsShouting(text);
    }

    /// <summary>Mostly capital letters (≥ 80% of ≥ 10 letters) and at least "!!".</summary>
    private static bool IsShouting(string text)
    {
        var letters = text.Where(char.IsLetter).ToList();
        if (letters.Count < 10) return false;
        var upper = letters.Count(char.IsUpper);
        return (double)upper / letters.Count >= 0.8 && text.Contains("!!", StringComparison.Ordinal);
    }
}
