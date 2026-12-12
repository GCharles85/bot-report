using BotReport.Api.Scoring;
using BotReport.Api.Storage;

namespace BotReport.Tests;

/// <summary>The account score: factor tables, combining rules, and the sanity-check table from docs/03.</summary>
public class AccountScorerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly ScoringOptions O = new();

    private static ProfileData Profile(double ageDays, int posts, long following, long followers) => new()
    {
        CreatedAt = Now.AddDays(-ageDays), Posts = posts, Following = following, Followers = followers, FetchedAt = Now,
    };

    private static List<StoredComment> Comments(params string[] texts)
    {
        var classifier = new LexiconInflammatoryClassifier();
        return texts.Select((t, i) => new StoredComment { Id = $"c{i}", Text = t, Inflammatory = classifier.IsInflammatory(t) }).ToList();
    }

    private static readonly string[] Friendly =
    [
        "this made my whole day 😂", "the editing is so clean", "please do a part two!!",
        "my mom laughed so hard at this", "your dog is the real star here",
    ];

    private static AccountScore Score(ProfileData? profile, List<StoredComment>? comments = null, double crossDup = 0,
        double[]? videoAssoc = null, double[]? audienceAssoc = null) =>
        AccountScorer.Compute(new AccountScoreInput(profile, comments ?? [], crossDup, videoAssoc ?? [], audienceAssoc ?? [], Now), O);

    // ---------------------------------------------------------------- docs/03 sanity-check table

    [Fact] // 1
    public void Row1_OldCreatorWithNormalComments_IsGreen()
    {
        var s = Score(Profile(5 * 365, 200, 100, 5000), Comments(Friendly[..3]));
        Assert.Equal(0.0, s.Score!.Value, 3);
        Assert.Equal(Rating.Green, s.Rating);
    }

    [Fact] // 2
    public void Row2_BrandNewLurkerWithOneComment_IsYellowLowConfidence()
    {
        var s = Score(Profile(14, 0, 200, 3), Comments(Friendly[0]));
        Assert.Equal(0.35, s.Score!.Value, 3);
        Assert.Equal(Rating.Yellow, s.Rating);
        Assert.Equal(Confidence.Low, s.Confidence);
    }

    [Fact] // 3
    public void Row3_BrandNewAccountWithFiveFriendlyComments_IsGreen()
    {
        var s = Score(Profile(14, 0, 200, 3), Comments(Friendly));
        Assert.Equal(0.175, s.Score!.Value, 3);
        Assert.Equal(Rating.Green, s.Rating);
        Assert.Equal(Confidence.High, s.Confidence);
    }

    [Fact] // 4
    public void Row4_NewAccountWithPosts_IsGreenLowConfidence()
    {
        var s = Score(Profile(14, 15, 100, 80));
        Assert.Equal(0.15, s.Score!.Value, 3);
        Assert.Equal(Rating.Green, s.Rating);
        Assert.Equal(Confidence.Low, s.Confidence);
    }

    [Fact] // 5
    public void Row5_OldLurkerFollowingMany_IsGreen()
    {
        var s = Score(Profile(3 * 365, 0, 300, 20));
        Assert.Equal(0.16, s.Score!.Value, 3);
        Assert.Equal(Rating.Green, s.Rating);
    }

    [Fact] // 6
    public void Row6_OldCreatorWhoIsInflammatory_IsYellow()
    {
        var s = Score(Profile(5 * 365, 200, 100, 5000),
            Comments("you are such an idiot", "what a clown lol", "this guy is pathetic honestly", "nice video"));
        Assert.Equal(0.30, s.Score!.Value, 3);
        Assert.Equal(Rating.Yellow, s.Rating);
    }

    [Fact] // 7
    public void Row7_SixMonthOldInflammatoryLurker_IsRed()
    {
        var s = Score(Profile(180, 0, 900, 20), Comments("you are such an idiot", "what a clown lol", "this guy is pathetic honestly"));
        Assert.Equal(0.52, s.Score!.Value, 3);
        Assert.Equal(Rating.Red, s.Rating);
    }

    [Fact] // 8
    public void Row8_CopyPasteSpamAlone_IsRed()
    {
        var s = Score(Profile(14, 0, 100, 80), Comments("nice 🔥", "nice 🔥", "nice 🔥", Friendly[0], Friendly[1]));
        Assert.Equal(1.0, s.Factors["spam"]);
        Assert.Equal(0.50, s.Score!.Value, 3);
        Assert.Equal(Rating.Red, s.Rating);
    }

    [Fact] // 9
    public void Row9_SpamPlusBadVideoAssociations_IsRed()
    {
        var s = Score(Profile(14, 0, 100, 80), Comments("nice 🔥", "nice 🔥", "nice 🔥", Friendly[0], Friendly[1]),
            videoAssoc: [0.4, 0.5, 0.3, 0.6, 0.05]);
        Assert.Equal(0.564, s.Score!.Value, 3);
        Assert.Equal(Rating.Red, s.Rating);
    }

    [Fact] // 10
    public void Row10_NewInflammatorySpammer_IsRed()
    {
        var s = Score(Profile(14, 0, 2000, 5), Comments("you are an idiot", "you are an idiot", "you are an idiot", "trash"));
        Assert.Equal(0.90, s.Score!.Value, 3);
        Assert.Equal(Rating.Red, s.Rating);
    }

    [Fact] // 11
    public void Row11_RealFanOfABottedCreator_StaysGreen()
    {
        var s = Score(Profile(5 * 365, 200, 100, 5000), Comments(Friendly[..3]),
            videoAssoc: [0.5, 0.5, 0.5, 0.5, 0.5], audienceAssoc: [0.4, 0.4, 0.4]);
        Assert.Equal(0.15, s.Score!.Value, 3);
        Assert.Equal(Rating.Green, s.Rating);
    }

    [Fact] // 12
    public void Row12_ProfileAndAssociationsAlone_AreCappedAtYellow()
    {
        var s = Score(Profile(14, 0, 200, 3), Comments(Friendly[0]),
            videoAssoc: [0.5, 0.5, 0.5], audienceAssoc: [0.5, 0.5, 0.5]);
        Assert.Equal(0.50, s.Score!.Value, 3);
        Assert.Equal(Rating.Yellow, s.Rating);
        Assert.Contains(s.Reasons, r => r.Contains("capped at yellow"));
    }

    // ---------------------------------------------------------------- rules

    [Fact]
    public void NoProfile_IsUnknown()
    {
        var s = Score(null);
        Assert.Equal(Rating.Unknown, s.Rating);
        Assert.Null(s.Score);
    }

    [Fact]
    public void MissingCreationDate_CountsAsNoAgeRisk_WithLowConfidence()
    {
        var p = Profile(5, 3, 900, 10); // brand new, few posts, follows far more than followed
        p.CreatedAt = null;
        var s = Score(p, Comments(Friendly));
        var sameButOld = Score(Profile(3000, 3, 900, 10), Comments(Friendly));

        Assert.NotEqual(Rating.Unknown, s.Rating);
        Assert.Equal(sameButOld.Score, s.Score); // an unknown age scores like a zero-risk age
        Assert.Null(s.Factors["age"]);
        Assert.Equal(Confidence.Low, s.Confidence);
        Assert.Equal(Confidence.High, sameButOld.Confidence);
        Assert.Contains("account age unknown", s.Reasons);
    }

    [Fact]
    public void FewerThanThreeComments_LeavesBehaviourUnknown()
    {
        var s = Score(Profile(14, 0, 200, 3), Comments("you are an idiot", "trash"));
        Assert.Null(s.Factors["inflammatory"]);
        Assert.Null(s.Factors["spam"]);
    }

    [Fact]
    public void ExactlyHalfInflammatory_IsNotInflammatory()
    {
        var s = Score(Profile(1000, 50, 10, 10), Comments("you are an idiot", "what a clown", Friendly[0], Friendly[1]));
        Assert.Equal(0.0, s.Factors["inflammatory"]);
    }

    [Fact]
    public void FollowRatio_IgnoredBelowMinimumFollowing()
    {
        var s = Score(Profile(1000, 50, 49, 0));
        Assert.Equal(0.0, s.Factors["followRatio"]);
    }

    [Fact]
    public void Associations_NeedAtLeastThreeDistinctEntries()
    {
        var s = Score(Profile(1000, 50, 10, 10), videoAssoc: [0.9, 0.9]);
        Assert.Null(s.Factors["videoAssoc"]);
    }

    [Fact]
    public void CrossAccountDuplication_CountsAsSpam()
    {
        var s = Score(Profile(1000, 50, 10, 10), Comments(Friendly[..4]), crossDup: 0.5);
        Assert.Equal(1.0, s.Factors["spam"]);
    }

    [Fact]
    public void ScoreIsCappedAtOne()
    {
        var s = Score(Profile(1, 0, 5000, 0), Comments("you are an idiot", "you are an idiot", "you are an idiot"),
            videoAssoc: [1, 1, 1], audienceAssoc: [1, 1, 1]);
        Assert.Equal(1.0, s.Score);
    }

    [Fact]
    public void SameInput_GivesSameScore()
    {
        var p = Profile(40, 1, 300, 10);
        var c = Comments("you are an idiot", "what a clown", "trash video");
        Assert.Equal(Score(p, c).Score, Score(p, c).Score);
    }

    [Theory]
    [InlineData(0, 1.00)] [InlineData(29, 1.00)] [InlineData(30, 0.70)] [InlineData(89, 0.70)]
    [InlineData(90, 0.40)] [InlineData(364, 0.40)] [InlineData(365, 0.15)] [InlineData(729, 0.15)] [InlineData(730, 0.00)]
    public void AgeRiskTable(double days, double risk) => Assert.Equal(risk, AccountScorer.AgeRisk(days));

    [Theory]
    [InlineData(0, 1.00)] [InlineData(1, 0.60)] [InlineData(2, 0.60)] [InlineData(3, 0.30)] [InlineData(9, 0.30)] [InlineData(10, 0.00)]
    public void LowContentRiskTable(int posts, double risk) => Assert.Equal(risk, AccountScorer.LowContentRisk(posts));

    [Theory]
    [InlineData(1.9, 0.00)] [InlineData(2, 0.30)] [InlineData(9.9, 0.30)] [InlineData(10, 0.60)] [InlineData(49, 0.60)] [InlineData(50, 1.00)]
    public void FollowRatioRiskTable(double ratio, double risk) => Assert.Equal(risk, AccountScorer.FollowRatioRisk(ratio));
}
