namespace BotReport.Api.Storage;

public enum Rating { Green, Yellow, Red, Unknown }

public enum Confidence { High, Low }

public enum ScoreStatus { Complete, Updating }

public enum ProfileStatus { Missing, Ok, NotFound }

// ---------------------------------------------------------------- accounts/{username}.json

public sealed class AccountDoc
{
    public int SchemaVersion { get; set; } = 1;
    public string Username { get; set; } = "";
    public ProfileStatus ProfileStatus { get; set; } = ProfileStatus.Missing;
    public ProfileData? Profile { get; set; }

    /// <summary>Comments we've seen from this account, newest last. Keyed by comment id (no duplicates).</summary>
    public List<StoredComment> Comments { get; set; } = [];

    /// <summary>videoId → that video's latest botShare. Overwritten on rescore, never added to.</summary>
    public Dictionary<string, Association> VideoAssociations { get; set; } = [];

    /// <summary>page username → that page's latest audience botShare. Overwritten, never added to.</summary>
    public Dictionary<string, Association> AudienceAssociations { get; set; } = [];

    public AccountScore? Score { get; set; }

    /// <summary>Set when this account is a page with scored videos.</summary>
    public AudienceScore? Audience { get; set; }

    /// <summary>This account's own scored videos (it's the owner), for reports and the audience score.</summary>
    public Dictionary<string, OwnedVideo> Videos { get; set; } = [];

    /// <summary>Cached video lists from tiktok_profile_videos.</summary>
    public VideoList? PopularVideos { get; set; }
    public VideoList? LatestVideos { get; set; }

    /// <summary>The video ids of the most recent "Get audience report" request.</summary>
    public AudienceReportRequest? AudienceReportRequest { get; set; }

    public double? Rank { get; set; }
    public bool Mined { get; set; }
    public List<HistoryEntry> History { get; set; } = [];
}

public sealed class ProfileData
{
    public DateTimeOffset? CreatedAt { get; set; }
    public int Posts { get; set; }
    public long Followers { get; set; }
    public long Following { get; set; }
    public long Hearts { get; set; }
    public bool IsPrivate { get; set; }
    public bool IsVerified { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
}

public sealed class StoredComment
{
    public string Id { get; set; } = "";
    public string? VideoId { get; set; }
    public string Text { get; set; } = "";
    public DateTimeOffset? IsoDate { get; set; }
    public bool Inflammatory { get; set; }
    /// <summary>"searchapi" or "export".</summary>
    public string Source { get; set; } = "searchapi";
}

public sealed class Association
{
    public double BotShare { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AccountScore
{
    public Rating Rating { get; set; } = Rating.Unknown;
    public double? Score { get; set; }
    public Confidence Confidence { get; set; } = Confidence.Low;
    public Dictionary<string, double?> Factors { get; set; } = [];
    public List<string> Reasons { get; set; } = [];
    public DateTimeOffset ComputedAt { get; set; }
    public string ScoringVersion { get; set; } = "";
}

public sealed class AudienceScore
{
    public Rating Rating { get; set; } = Rating.Unknown;
    public double? BotShare { get; set; }
    public int VideosScored { get; set; }
    public DateTimeOffset ComputedAt { get; set; }
}

public sealed class OwnedVideo
{
    public string VideoId { get; set; } = "";
    public string Link { get; set; } = "";
    public DateTimeOffset? UploadedAt { get; set; }
    public DateTimeOffset ScoredAt { get; set; }
    public Rating Rating { get; set; }
    public double? BotShare { get; set; }
    public long CommentCount { get; set; }
    public int CommentersScored { get; set; }
}

public sealed class VideoList
{
    public List<string> VideoIds { get; set; } = [];
    /// <summary>Comment count per video as the list reported it (only the ones it reported).</summary>
    public Dictionary<string, long> CommentCounts { get; set; } = [];
    public DateTimeOffset FetchedAt { get; set; }
}

public sealed class AudienceReportRequest
{
    public List<string> VideoIds { get; set; } = [];
    public DateTimeOffset RequestedAt { get; set; }
    /// <summary>Set once every video is complete and the report snapshot exists.</summary>
    public string? ReportId { get; set; }
    /// <summary>Expo push tokens to notify when the report is ready; cleared once used (docs/01 → Notifications).</summary>
    public List<string> NotifyTokens { get; set; } = [];
}

public sealed class HistoryEntry
{
    public DateTimeOffset ComputedAt { get; set; }
    public double? Score { get; set; }
    public Rating Rating { get; set; }
    public string ScoringVersion { get; set; } = "";
}

// ---------------------------------------------------------------- videos/{videoId}.json

public sealed class VideoDoc
{
    public int SchemaVersion { get; set; } = 1;
    public string VideoId { get; set; } = "";
    public string Owner { get; set; } = "";
    public string Link { get; set; } = "";
    public DateTimeOffset? IsoDate { get; set; }
    public int? Duration { get; set; }
    public string? Thumbnail { get; set; }
    public long Views { get; set; }
    public long CommentCount { get; set; }
    public DateTimeOffset? CommentsFetchedAt { get; set; }

    /// <summary>Unique commenters on the fetched comments page, owner excluded, in page order.</summary>
    public List<string> Commenters { get; set; } = [];

    /// <summary>The commenters this video's score is computed over (all of them, or a sample for audience reports).</summary>
    public List<string> ScoredCommenters { get; set; } = [];

    public VideoScore? Score { get; set; }
    public bool Mined { get; set; }
    public List<HistoryEntry> History { get; set; } = [];
    /// <summary>Expo push tokens to notify when this video check is ready; cleared once used.</summary>
    public List<string> NotifyTokens { get; set; } = [];
}

public sealed class VideoScore
{
    public Rating Rating { get; set; } = Rating.Unknown;
    public double? BotShare { get; set; }
    public ScoreStatus Status { get; set; } = ScoreStatus.Updating;
    public int PendingCommenters { get; set; }
    public int CommentersScored { get; set; }
    /// <summary>Commenters we couldn't check (e.g. out of searches). A score with skips is redone on the next request.</summary>
    public int CommentersSkipped { get; set; }
    public DateTimeOffset ComputedAt { get; set; }
}

// ---------------------------------------------------------------- reports/{id}.json

public sealed class ReportDoc
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string Username { get; set; } = "";
    public AccountScore? Account { get; set; }
    public AudienceScore? Audience { get; set; }
    public List<ReportVideoRow> Videos { get; set; } = [];
}

public sealed class ReportVideoRow
{
    public string VideoId { get; set; } = "";
    public string Link { get; set; } = "";
    public DateTimeOffset? UploadedAt { get; set; }
    public DateTimeOffset ScoredAt { get; set; }
    public Rating Rating { get; set; }
    public double? BotShare { get; set; }
    public long CommentCount { get; set; }
    public int CommentersScored { get; set; }
}

// ---------------------------------------------------------------- comment-index/{hash}.json

public sealed class CommentIndexDoc
{
    public int SchemaVersion { get; set; } = 1;
    public string NormalizedText { get; set; } = "";
    public List<CommentIndexEntry> Entries { get; set; } = [];
}

public sealed class CommentIndexEntry
{
    public string Author { get; set; } = "";
    public string CommentId { get; set; } = "";
}

// ---------------------------------------------------------------- system/budget.json

public sealed class BudgetDoc
{
    public int SchemaVersion { get; set; } = 1;
    /// <summary>Billing month, "yyyy-MM".</summary>
    public string Month { get; set; } = "";
    public int UserCalls { get; set; }
    public int BackgroundCalls { get; set; }
    /// <summary>Set when SearchApi says the plan has no searches left; the background queue waits until then.</summary>
    public DateTimeOffset? PlanExhaustedUntil { get; set; }
}
