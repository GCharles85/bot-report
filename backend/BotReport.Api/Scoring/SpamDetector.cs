namespace BotReport.Api.Scoring;

public static class SpamDetector
{
    /// <summary>
    /// Fraction of an account's comments that are near-duplicates (trigram similarity ≥ threshold) of
    /// another comment by the same account. Comments with no letters or digits (emoji/punctuation only)
    /// are left out entirely: they all normalise to "", so counting them would make "😂" and "🔥" look
    /// like copy-paste. Short text still counts: "nice 🔥" posted over and over is bot-like.
    /// </summary>
    public static double SelfRepetition(IReadOnlyList<string> texts, double similarity)
    {
        var normalized = texts.Select(TextTools.Normalize).Where(t => t.Length > 0).ToList();
        if (normalized.Count < 2) return 0;
        var repeated = 0;
        for (var i = 0; i < normalized.Count; i++)
        {
            for (var j = 0; j < normalized.Count; j++)
            {
                if (i != j && TextTools.TrigramSimilarity(normalized[i], normalized[j]) >= similarity)
                {
                    repeated++;
                    break;
                }
            }
        }
        return (double)repeated / normalized.Count;
    }

    /// <summary>risk = min(1, 2 × max(selfRepetition, crossAccountDuplication)).</summary>
    public static double Risk(double selfRepetition, double crossAccountDuplication) =>
        Math.Min(1, 2 * Math.Max(selfRepetition, crossAccountDuplication));
}
