using BotReport.Api;
using BotReport.Api.Lookups;
using BotReport.Api.Reports;
using BotReport.Api.Scoring;
using BotReport.Api.SearchApi;
using BotReport.Api.Storage;
using BotReport.Api.VideoMatching;
using BotReport.MockData;

namespace BotReport.Tests;

public class TextAndSpamTests
{
    [Fact]
    public void Normalize_DropsEmojiPunctuationAndCase() =>
        Assert.Equal("nice video", TextTools.Normalize("🔥🔥 NICE   video!!"));

    [Fact]
    public void Similarity_IdenticalIsOne_UnrelatedIsLow()
    {
        Assert.Equal(1.0, TextTools.TrigramSimilarity("follow me back", "follow me back"));
        Assert.True(TextTools.TrigramSimilarity("follow me back", "the editing is so clean") < 0.2);
    }

    [Fact]
    public void SelfRepetition_CountsCommentsWithANearDuplicate()
    {
        var texts = new[] { "check my profile!!", "Check my profile", "great video", "love the dog" };
        Assert.Equal(0.5, SpamDetector.SelfRepetition(texts, 0.9));
    }

    [Fact]
    public void SelfRepetition_IgnoresEmojiOnlyComments() =>
        Assert.Equal(0, SpamDetector.SelfRepetition(["😂😂", "🔥", "❤️❤️❤️", "!!!", "this made my whole day", "the editing is so clean"], 0.9));

    [Fact]
    public void SelfRepetition_ShortTextStillCounts() =>
        Assert.Equal(1.0, SpamDetector.SelfRepetition(["😂", "nice 🔥", "nice 🔥", "Nice!!"], 0.9));

    [Fact]
    public void SelfRepetition_StillCatchesCopyPasteAmongReactions() =>
        Assert.Equal(1.0, SpamDetector.SelfRepetition(["😂", "🔥", "check my profile!!", "Check my profile", "check my profile 💯"], 0.9));

    [Fact]
    public void SelfRepetition_VariedCommentsAreZero() =>
        Assert.Equal(0, SpamDetector.SelfRepetition(["this made my day", "the editing is clean", "part two please"], 0.9));

    [Theory]
    [InlineData(0, 0, 0)] [InlineData(0.25, 0, 0.5)] [InlineData(0.1, 0.4, 0.8)] [InlineData(0.6, 0, 1)]
    public void SpamRisk_IsTwiceTheWorseOfTheTwo(double self, double cross, double expected) =>
        Assert.Equal(expected, SpamDetector.Risk(self, cross), 6);
}

public class ClassifierTests
{
    private readonly LexiconInflammatoryClassifier _c = new();

    [Theory]
    [InlineData("you are such an idiot")]
    [InlineData("what a CLOWN lol")]
    [InlineData("SHUT UP NOBODY CARES ABOUT THIS!!")]
    [InlineData("this is garbage")]
    public void Inflammatory(string text) => Assert.True(_c.IsInflammatory(text));

    [Theory]
    [InlineData("this made my whole day 😂")]
    [InlineData("OMG I LOVE THIS")] // shouting needs "!!" too
    [InlineData("the trashcan scene was great")] // word boundary: "trashcan" is not "trash"
    [InlineData("")]
    public void NotInflammatory(string text) => Assert.False(_c.IsInflammatory(text));
}

public class VideoAndAudienceScorerTests
{
    private static readonly ScoringOptions O = new();
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    private static List<Rating> Ratings(int green, int yellow, int red, int unknown = 0) =>
        [.. Enumerable.Repeat(Rating.Green, green), .. Enumerable.Repeat(Rating.Yellow, yellow),
         .. Enumerable.Repeat(Rating.Red, red), .. Enumerable.Repeat(Rating.Unknown, unknown)];

    [Fact]
    public void BotShare_CountsYellowAsHalf_AndExcludesUnknown()
    {
        var s = VideoScorer.Compute(Ratings(green: 14, yellow: 2, red: 4, unknown: 5), pending: 0, O, Now);
        Assert.Equal(0.25, s.BotShare); // (4 + 0.5·2) / 20
        Assert.Equal(Rating.Red, s.Rating);
        Assert.Equal(20, s.CommentersScored);
        Assert.Equal(ScoreStatus.Complete, s.Status);
    }

    [Fact]
    public void FewerThanTenScored_IsUnknown()
    {
        var s = VideoScorer.Compute(Ratings(green: 9, yellow: 0, red: 0, unknown: 20), pending: 0, O, Now);
        Assert.Equal(Rating.Unknown, s.Rating);
        Assert.Null(s.BotShare);
    }

    [Fact]
    public void PendingCommenters_MeanUpdating()
    {
        var s = VideoScorer.Compute(Ratings(10, 0, 0), pending: 3, O, Now);
        Assert.Equal(ScoreStatus.Updating, s.Status);
        Assert.Equal(3, s.PendingCommenters);
    }

    [Theory]
    [InlineData(0.0999, Rating.Green)] [InlineData(0.10, Rating.Yellow)] [InlineData(0.2499, Rating.Yellow)] [InlineData(0.25, Rating.Red)]
    public void ShareThresholds(double share, Rating rating) => Assert.Equal(rating, VideoScorer.ShareRating(share, O));

    [Fact]
    public void Audience_IsMeanOfVideos_AndNeedsThree()
    {
        Assert.Equal(Rating.Unknown, AudienceScorer.Compute([0.5, 0.5], O, Now).Rating);
        var a = AudienceScorer.Compute([0.0, 0.1, 0.2], O, Now);
        Assert.Equal(0.1, a.BotShare);
        Assert.Equal(Rating.Yellow, a.Rating);
    }

    [Fact]
    public void Sample_IsDeterministicPerVideo()
    {
        var people = Enumerable.Range(0, 50).Select(i => $"u{i}").ToList();
        Assert.Equal(VideoService.Sample(people, 20, "123"), VideoService.Sample(people, 20, "123"));
        Assert.Equal(20, VideoService.Sample(people, 20, "123").Distinct().Count());
        Assert.Equal(people, VideoService.Sample(people, 60, "123"));
    }
}

public class VideoLinkTests
{
    [Theory]
    [InlineData("https://www.tiktok.com/@stoolpresidente/video/7499229683859426602", "7499229683859426602", "stoolpresidente")]
    [InlineData("tiktok.com/@Some.User/video/7499229683859426602?is_from_webapp=1", "7499229683859426602", "some.user")]
    [InlineData("https://www.tiktok.com/@a_b/photo/7499229683859426602", "7499229683859426602", "a_b")]
    public void FullLinks(string input, string id, string owner)
    {
        var p = VideoLinks.Parse(input);
        Assert.Equal(LinkKind.Full, p.Kind);
        Assert.Equal(id, p.VideoId);
        Assert.Equal(owner, p.Owner);
    }

    [Theory]
    [InlineData("https://vm.tiktok.com/ZMabc123/")]
    [InlineData("vt.tiktok.com/ZSxyz/")]
    [InlineData("https://www.tiktok.com/t/ZTabc/")]
    public void ShortLinks(string input) => Assert.Equal(LinkKind.Short, VideoLinks.Parse(input).Kind);

    [Theory]
    [InlineData("")] [InlineData("https://example.com/@x/video/123456789")] [InlineData("not a link")]
    public void InvalidLinks(string input) => Assert.Equal(LinkKind.Invalid, VideoLinks.Parse(input).Kind);

    [Theory]
    [InlineData("demo_red_creator_7993000000002000006.mp4", "7993000000002000006")]
    [InlineData("7499229683859426602.mp4", "7499229683859426602")]
    [InlineData("IMG_1234.MOV", null)]
    [InlineData("clip_123456789012345678901.mp4", null)] // 21 digits: not an id
    public void IdFromFileName(string name, string? id) => Assert.Equal(id, VideoLinks.IdFromFileName(name));
}

public class Mp4DurationTests
{
    [Fact]
    public void ReadsDurationFromMvhd()
    {
        using var stream = new MemoryStream(Generator.MinimalMp4(23));
        Assert.Equal(23, Mp4Duration.TryReadSeconds(stream));
    }

    [Fact]
    public void GarbageReturnsNull()
    {
        using var stream = new MemoryStream("definitely not a video"u8.ToArray());
        Assert.Null(Mp4Duration.TryReadSeconds(stream));
    }
}

public class ReportCsvTests
{
    [Fact]
    public void Csv_HasHeaderAndOneRowPerVideo()
    {
        var report = new ReportDoc
        {
            Videos =
            [
                new ReportVideoRow
                {
                    VideoId = "7499229683859426602", Link = "https://www.tiktok.com/@a/video/7499229683859426602",
                    UploadedAt = new DateTimeOffset(2026, 11, 30, 15, 2, 11, TimeSpan.Zero),
                    ScoredAt = new DateTimeOffset(2026, 12, 9, 18, 0, 0, TimeSpan.Zero),
                    Rating = Rating.Yellow, BotShare = 0.15, CommentCount = 48211, CommentersScored = 20,
                },
            ],
        };
        var lines = ReportService.ToCsv(report).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("video_id,video_url,uploaded_at,scored_at,rating,bot_share,comment_count,commenters_scored", lines[0]);
        Assert.Equal("7499229683859426602,https://www.tiktok.com/@a/video/7499229683859426602,2026-11-30T15:02:11Z,2026-12-09T18:00:00Z,yellow,0.15,48211,20", lines[1]);
    }

    [Fact]
    public void Ids_AreLowerCaseAndValid()
    {
        var id = ReportService.NewId();
        Assert.Equal(12, id.Length);
        Assert.True(ReportService.IsValidId(id));
        Assert.False(ReportService.IsValidId("../../etc/passwd"));
    }

    [Fact]
    public void Html_EncodesUsername()
    {
        var html = ReportService.ToHtml(new ReportDoc { Username = "<script>" });
        Assert.DoesNotContain("<script>", html);
    }
}

public class DocumentStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "botreport-store-" + Guid.NewGuid().ToString("N"));
    private JsonFileDocumentStore Store() => new(_dir);

    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    [Fact]
    public async Task RoundTrips()
    {
        var store = Store();
        await store.PutAsync(Collections.Accounts, "demo_a", new AccountDoc { Username = "demo_a", Rank = 1.5 });
        var back = await store.GetAsync<AccountDoc>(Collections.Accounts, "demo_a");
        Assert.Equal(1.5, back!.Rank);
        Assert.Null(await store.GetAsync<AccountDoc>(Collections.Accounts, "missing"));
    }

    [Theory]
    [InlineData("../escape")] [InlineData("UPPER")] [InlineData(".hidden")] [InlineData("a/b")] [InlineData("")]
    public async Task RejectsUnsafeKeys(string key) =>
        await Assert.ThrowsAsync<ArgumentException>(() => Store().GetAsync<AccountDoc>(Collections.Accounts, key));

    [Fact]
    public async Task ConcurrentUpdates_AreNotLost()
    {
        var store = Store();
        await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => store.UpdateAsync<BudgetDoc>(Collections.System, "budget", d =>
        {
            d ??= new BudgetDoc();
            d.UserCalls++;
            return d;
        })));
        Assert.Equal(100, (await store.GetAsync<BudgetDoc>(Collections.System, "budget"))!.UserCalls);
    }

    [Fact]
    public async Task LeavesNoTempFiles()
    {
        var store = Store();
        await store.PutAsync(Collections.Accounts, "demo_a", new AccountDoc());
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp", SearchOption.AllDirectories));
    }
}

public class BudgetAndUsernameTests
{
    private static readonly BudgetOptions O = new() { BackgroundGuard = 7600, UserBudget = 2000, HardStop = 9800 };

    [Fact]
    public void Background_StopsAtGuard() =>
        Assert.False(Budget.HasRoom(new BudgetDoc { BackgroundCalls = 7600 }, Lane.Background, O));

    [Fact]
    public void User_CanBorrowUnspentBackground() =>
        Assert.True(Budget.HasRoom(new BudgetDoc { UserCalls = 2500, BackgroundCalls = 1000 }, Lane.User, O));

    [Fact]
    public void User_StopsWhenOwnBudgetAndSlackAreGone() =>
        Assert.False(Budget.HasRoom(new BudgetDoc { UserCalls = 2000, BackgroundCalls = 7600 }, Lane.User, O));

    [Fact]
    public void HardStop_AppliesToEveryone() =>
        Assert.False(Budget.HasRoom(new BudgetDoc { UserCalls = 4000, BackgroundCalls = 5800 }, Lane.User, O));

    [Theory]
    [InlineData("@Khaby.Lame", true, "khaby.lame")]
    [InlineData("  demo_user123 ", true, "demo_user123")]
    [InlineData("../etc", false, null)]
    [InlineData("has space", false, null)]
    [InlineData(".dot", false, null)]
    [InlineData("", false, null)]
    public void Usernames_AreNormalizedAndValidated(string input, bool ok, string? expected)
    {
        Assert.Equal(ok, Usernames.TryNormalize(input, out var u));
        if (ok) Assert.Equal(expected, u);
    }
}
