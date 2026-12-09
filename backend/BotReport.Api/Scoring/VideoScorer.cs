using BotReport.Api.Storage;

namespace BotReport.Api.Scoring;

public static class VideoScorer
{
    /// <summary>
    /// botShare = (red + 0.5 · yellow) / scored, unknowns excluded; unknown below the minimum sample.
    /// <paramref name="commenterRatings"/> are the (leave-one-out) ratings of commenters we have profiles for.
    /// </summary>
    public static VideoScore Compute(IReadOnlyCollection<Rating> commenterRatings, int pending, ScoringOptions o, DateTimeOffset now)
    {
        var scored = commenterRatings.Where(r => r != Rating.Unknown).ToList();
        double? botShare = null;
        var rating = Rating.Unknown;
        if (scored.Count >= o.MinScoredCommenters)
        {
            var red = scored.Count(r => r == Rating.Red);
            var yellow = scored.Count(r => r == Rating.Yellow);
            botShare = Math.Round((red + 0.5 * yellow) / scored.Count, 3);
            rating = ShareRating(botShare.Value, o);
        }
        return new VideoScore
        {
            Rating = rating,
            BotShare = botShare,
            Status = pending > 0 ? ScoreStatus.Updating : ScoreStatus.Complete,
            PendingCommenters = pending,
            CommentersScored = scored.Count,
            ComputedAt = now,
        };
    }

    public static Rating ShareRating(double botShare, ScoringOptions o) =>
        botShare < o.VideoGreenBelow ? Rating.Green
        : botShare < o.VideoYellowBelow ? Rating.Yellow
        : Rating.Red;
}

public static class AudienceScorer
{
    /// <summary>Mean botShare over the page's scored videos; unknown below the minimum video count.</summary>
    public static AudienceScore Compute(IReadOnlyCollection<double> videoBotShares, ScoringOptions o, DateTimeOffset now)
    {
        if (videoBotShares.Count < o.MinVideosForAudience)
            return new AudienceScore { Rating = Rating.Unknown, VideosScored = videoBotShares.Count, ComputedAt = now };
        var mean = Math.Round(videoBotShares.Average(), 3);
        return new AudienceScore
        {
            Rating = VideoScorer.ShareRating(mean, o),
            BotShare = mean,
            VideosScored = videoBotShares.Count,
            ComputedAt = now,
        };
    }
}
