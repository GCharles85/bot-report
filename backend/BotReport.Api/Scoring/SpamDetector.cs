namespace BotReport.Api.Scoring;

public static class SpamDetector
{
    /// <summary>
    /// Fraction of an account's comments that are near-duplicates (trigram similarity ≥ threshold)
    /// of another comment by the same account.
    /// </summary>
    public static double SelfRepetition(IReadOnlyList<string> texts, double similarity)
    {
        if (texts.Count < 2) return 0;
        var normalized = texts.Select(TextTools.Normalize).ToList();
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
