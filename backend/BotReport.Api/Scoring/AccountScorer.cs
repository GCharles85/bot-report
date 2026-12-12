using BotReport.Api.Storage;

namespace BotReport.Api.Scoring;

/// <summary>Everything the account score depends on. Built from stored evidence only (docs/03).</summary>
public sealed record AccountScoreInput(
    ProfileData? Profile,
    IReadOnlyList<StoredComment> Comments,
    double CrossAccountDuplication,
    IReadOnlyCollection<double> VideoAssociations,
    IReadOnlyCollection<double> AudienceAssociations,
    DateTimeOffset Now);

/// <summary>Pure function: same input, same score. Never increments anything.</summary>
public static class AccountScorer
{
    public static AccountScore Compute(AccountScoreInput input, ScoringOptions o)
    {
        var reasons = new List<string>();
        var factors = new Dictionary<string, double?>
        {
            ["age"] = null, ["lowContent"] = null, ["followRatio"] = null,
            ["inflammatory"] = null, ["spam"] = null, ["videoAssoc"] = null, ["audienceAssoc"] = null,
        };

        var profile = input.Profile;
        if (profile is null)
        {
            reasons.Add("profile not pulled yet");
            return new AccountScore
            {
                Rating = Rating.Unknown, Score = null, Confidence = Confidence.Low,
                Factors = factors, Reasons = reasons, ComputedAt = input.Now, ScoringVersion = o.Version(),
            };
        }

        // --- profile factors
        // Use the creation date when we have it. Without it (e.g. an export upload whose profile can't be
        // pulled) age counts as no risk, like an unknown inflammatory factor, and confidence drops to low.
        double age = 0;
        var ageKnown = profile.CreatedAt is not null;
        if (profile.CreatedAt is { } createdAt)
        {
            var ageDays = (input.Now - createdAt).TotalDays;
            age = AgeRisk(ageDays);
            reasons.Add(AgeReason(ageDays));
        }
        else
        {
            reasons.Add("account age unknown");
        }

        var lowContent = LowContentRisk(profile.Posts);
        reasons.Add(profile.Posts == 1 ? "1 post" : $"{profile.Posts:N0} posts");

        double followRatio = 0;
        if (profile.Following >= o.FollowRatioMinFollowing)
        {
            var r = (profile.Following + 1.0) / (profile.Followers + 1.0);
            followRatio = FollowRatioRisk(r);
            if (followRatio > 0)
                reasons.Add($"follows {profile.Following:N0} accounts but has {profile.Followers:N0} followers");
        }

        factors["age"] = ageKnown ? age : null;
        factors["lowContent"] = lowContent;
        factors["followRatio"] = followRatio;

        // --- behaviour factors (need enough comments)
        double? inflammatory = null, spam = null;
        var comments = input.Comments;
        if (comments.Count >= o.MinCommentsForBehaviour)
        {
            var inflamed = comments.Count(c => c.Inflammatory);
            inflammatory = inflamed * 2 > comments.Count ? 1 : 0;
            if (inflammatory > 0) reasons.Add($"{Math.Round((double)inflamed / comments.Count * 100)}% of their comments are inflammatory");

            var self = SpamDetector.SelfRepetition(comments.Select(c => c.Text).ToList(), o.SelfDuplicateSimilarity);
            spam = SpamDetector.Risk(self, input.CrossAccountDuplication);
            if (spam > 0)
            {
                if (self >= input.CrossAccountDuplication)
                    reasons.Add($"{Math.Round(self * 100)}% of their comments repeat each other");
                else
                    reasons.Add($"{Math.Round(input.CrossAccountDuplication * 100)}% of their comments are copied from/by other accounts");
            }
        }
        else
        {
            reasons.Add("not enough comments yet to judge tone");
        }
        factors["inflammatory"] = inflammatory;
        factors["spam"] = spam;

        // --- association factors (need enough distinct videos / pages)
        var videoAssoc = AssociationRisk(input.VideoAssociations, o);
        var audienceAssoc = AssociationRisk(input.AudienceAssociations, o);
        if (videoAssoc > 0) reasons.Add("often comments under bot-heavy videos");
        if (audienceAssoc > 0) reasons.Add("often comments on pages with bot-heavy audiences");
        factors["videoAssoc"] = videoAssoc;
        factors["audienceAssoc"] = audienceAssoc;

        // --- combine
        var profilePart = o.WeightAge * age + o.WeightLowContent * lowContent + o.WeightFollowRatio * followRatio;
        var behaviourKnown = inflammatory is not null;
        var behaviourClean = behaviourKnown && inflammatory == 0 && spam < o.CleanSpamBelow;
        if (behaviourClean)
        {
            profilePart *= o.CleanBehaviourProfileMultiplier;
            reasons.Add("comments seen look normal");
        }

        var score = profilePart
            + o.WeightInflammatory * (inflammatory ?? 0)
            + o.WeightSpam * (spam ?? 0)
            + o.WeightVideoAssociation * (videoAssoc ?? 0)
            + o.WeightAudienceAssociation * (audienceAssoc ?? 0);
        score = Math.Min(1, score);

        var rating = score < o.AccountGreenBelow ? Rating.Green
            : score < o.AccountYellowBelow ? Rating.Yellow
            : Rating.Red;

        // Red needs behaviour evidence: profile + associations alone can't make anyone red.
        var hasBadBehaviour = inflammatory > 0 || spam > 0;
        if (rating == Rating.Red && !hasBadBehaviour)
        {
            rating = Rating.Yellow;
            reasons.Add("capped at yellow: no bad comment behavior seen");
        }

        return new AccountScore
        {
            Rating = rating,
            Score = Math.Round(score, 3),
            Confidence = behaviourKnown && ageKnown ? Confidence.High : Confidence.Low,
            Factors = factors.ToDictionary(kv => kv.Key, kv => kv.Value is { } v ? Math.Round(v, 3) : (double?)null),
            Reasons = reasons,
            ComputedAt = input.Now,
            ScoringVersion = o.Version(),
        };
    }

    public static double AgeRisk(double days) => days switch
    {
        < 30 => 1.00,
        < 90 => 0.70,
        < 365 => 0.40,
        < 730 => 0.15,
        _ => 0.00,
    };

    public static double LowContentRisk(int posts) => posts switch
    {
        <= 0 => 1.00,
        <= 2 => 0.60,
        <= 9 => 0.30,
        _ => 0.00,
    };

    public static double FollowRatioRisk(double ratio) => ratio switch
    {
        < 2 => 0.00,
        < 10 => 0.30,
        < 50 => 0.60,
        _ => 1.00,
    };

    private static double? AssociationRisk(IReadOnlyCollection<double> botShares, ScoringOptions o)
    {
        if (botShares.Count < o.MinAssociations) return null;
        return (double)botShares.Count(b => b >= o.BadBotShare) / botShares.Count;
    }

    private static string AgeReason(double days) => days switch
    {
        < 1 => "account created today",
        < 60 => $"account created {Math.Floor(days)} days ago",
        < 730 => $"account is about {Math.Floor(days / 30.4)} months old",
        _ => "account is over 2 years old",
    };
}
