namespace BotReport.Api.SearchApi;

/// <summary>Which budget a call is charged to (docs/02 → "Budget split").</summary>
public enum Lane { User, Background }

public enum VideoSort { Popular, Latest }

/// <summary>
/// The four SearchApi engines we use. Iteration 1: FileSearchApiClient (mock files).
/// Iteration 2: HttpSearchApiClient (real calls, paced, retried, budgeted).
/// Methods return null when the account/video doesn't exist.
/// </summary>
public interface ISearchApiClient
{
    /// <summary>engine=tiktok_profile</summary>
    Task<SaProfileResponse?> GetProfileAsync(string username, Lane lane, CancellationToken ct = default);

    /// <summary>engine=tiktok_profile_videos (first page only)</summary>
    Task<SaProfileVideosResponse?> GetProfileVideosAsync(string username, VideoSort sort, Lane lane, CancellationToken ct = default);

    /// <summary>engine=tiktok_comments (first page only: up to 50 comments)</summary>
    Task<SaCommentsResponse?> GetCommentsAsync(string videoId, Lane lane, CancellationToken ct = default);

    /// <summary>engine=tiktok_video, used to resolve short share links</summary>
    Task<SaVideoResponse?> GetVideoAsync(string url, Lane lane, CancellationToken ct = default);
}

public sealed class BudgetExhaustedException(Lane lane)
    : Exception($"The monthly SearchApi budget for {lane} calls is used up.")
{
    public Lane Lane { get; } = lane;
}
