using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BotReport.Api.Scoring;

/// <summary>
/// Weights and thresholds from appsettings.json → "Scoring". Read through IOptionsMonitor, so
/// editing the file applies to the next score without a restart (docs/03).
/// </summary>
public sealed class ScoringOptions
{
    // Account factor weights (sum to 1.05; the score is capped at 1).
    public double WeightAge { get; set; } = 0.15;
    public double WeightLowContent { get; set; } = 0.10;
    public double WeightFollowRatio { get; set; } = 0.10;
    public double WeightInflammatory { get; set; } = 0.30;
    public double WeightSpam { get; set; } = 0.25;
    public double WeightVideoAssociation { get; set; } = 0.08;
    public double WeightAudienceAssociation { get; set; } = 0.07;

    // Account rating thresholds.
    public double AccountGreenBelow { get; set; } = 0.25;
    public double AccountYellowBelow { get; set; } = 0.50;

    // Behaviour.
    public int MinCommentsForBehaviour { get; set; } = 3;
    public double CleanBehaviourProfileMultiplier { get; set; } = 0.5;
    public double CleanSpamBelow { get; set; } = 0.2;
    public double SelfDuplicateSimilarity { get; set; } = 0.9;
    public int CrossAccountMinOtherAuthors { get; set; } = 3;
    public int CrossAccountMinTextLength { get; set; } = 10;
    public int MaxStoredCommentsPerAccount { get; set; } = 500;

    // Follow ratio.
    public int FollowRatioMinFollowing { get; set; } = 50;

    // Associations.
    public int MinAssociations { get; set; } = 3;
    public double BadBotShare { get; set; } = 0.25;

    // Video / audience.
    public int VideoCommenterLimit { get; set; } = 50;
    public int MinScoredCommenters { get; set; } = 10;
    public double VideoGreenBelow { get; set; } = 0.10;
    public double VideoYellowBelow { get; set; } = 0.25;
    public int MinVideosForAudience { get; set; } = 3;
    public int AudienceSamplePerVideo { get; set; } = 20;
    public int AudiencePopularCount { get; set; } = 7;
    public int AudienceRecentCount { get; set; } = 3;

    // Freshness.
    public int ProfileStaleDays { get; set; } = 30;
    public int CommentsFreshHours { get; set; } = 24;
    public int VideoListFreshHours { get; set; } = 24;
    public int AudienceVideoMaxAgeDays { get; set; } = 30;

    /// <summary>Short hash of all settings, stored with every score so changed weights can be detected.</summary>
    public string Version()
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this)));
        return Convert.ToHexStringLower(bytes)[..8];
    }
}
