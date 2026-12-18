using BotReport.Api.Reports;
using BotReport.Api.Notifications;
using BotReport.Api.Scoring;
using BotReport.Api.SearchApi;
using BotReport.Api.Storage;
using BotReport.Api.VideoMatching;
using Microsoft.Extensions.Options;

namespace BotReport.Api.Lookups;

/// <summary>A lookup either succeeds or fails with a machine-readable reason (and backup options).</summary>
public sealed record LookupError(int StatusCode, string Reason, string Message, string[]? Options = null);

public sealed record LookupResult<T>(T? Value, LookupError? Error)
{
    public static LookupResult<T> Ok(T value) => new(value, null);
    public static LookupResult<T> Fail(int status, string reason, string message, params string[] options) =>
        new(default, new LookupError(status, reason, message, options.Length == 0 ? null : options));
}

public sealed class VideoLookupRequest
{
    public string? Link { get; init; }
    public string? FileName { get; init; }
    public double? FileDurationSeconds { get; init; }
    public bool HasFile { get; init; }
    public string? Username { get; init; }
    public List<string> Comments { get; init; } = [];
    /// <summary>Optional Expo push token: notify this phone if the score is still updating when we answer.</summary>
    public string? PushToken { get; init; }
}

public sealed class VideoResult
{
    public string VideoId { get; set; } = "";
    public string Owner { get; set; } = "";
    public string Link { get; set; } = "";
    public ScoreStatus Status { get; set; }
    public int PendingCommenters { get; set; }
    /// <summary>Progress for the app: sampled commenters, and how many have been checked so far.</summary>
    public int CommentersTotal { get; set; }
    public int CommentersChecked { get; set; }
    public Rating Rating { get; set; }
    public double? BotShare { get; set; }
    public int CommentersScored { get; set; }
    public string? MatchedBy { get; set; }

    public static VideoResult From(VideoDoc v, string? matchedBy) => new()
    {
        VideoId = v.VideoId, Owner = v.Owner, Link = v.Link,
        Status = v.Score?.Status ?? ScoreStatus.Updating,
        PendingCommenters = v.Score?.PendingCommenters ?? 0,
        Rating = v.Score?.Rating ?? Rating.Unknown,
        BotShare = v.Score?.BotShare,
        CommentersScored = v.Score?.CommentersScored ?? 0,
        MatchedBy = matchedBy,
    };
}

public sealed class AudienceReportStatus
{
    public ScoreStatus Status { get; set; }
    public int VideosTotal { get; set; }
    public int VideosComplete { get; set; }
    public int PendingCommenters { get; set; }
    /// <summary>Progress for the app, across all the report's videos (e.g. 10 videos × 20 = 200).</summary>
    public int CommentersTotal { get; set; }
    public int CommentersChecked { get; set; }
    /// <summary>Set once complete.</summary>
    public ReportResponse? Report { get; set; }
}

/// <summary>The user-facing flows: account lookup, audience report, video lookup (docs/01, docs/02).</summary>
public sealed class LookupService(
    IDocumentStore store,
    ISearchApiClient searchApi,
    AccountService accounts,
    VideoService videos,
    ReportService reports,
    IOptionsMonitor<ScoringOptions> scoring,
    TimeProvider time)
{
    // ------------------------------------------------------------------ account lookup

    /// <summary>Account score only (≤ 1 call). Never computes an audience score; shows the stored one.</summary>
    public async Task<LookupResult<ReportResponse>> LookupAccountAsync(string username, CancellationToken ct = default)
    {
        var account = await accounts.EnsureProfileAsync(username, Lane.User, ct);
        if (account is null)
            return LookupResult<ReportResponse>.Fail(404, "accountNotFound", $"We couldn't find @{username} on TikTok.");

        account = await accounts.RecomputeAsync(username, ct: ct); // free: picks up new evidence and weights
        var report = await reports.CreateAsync(account, ct);
        var response = reports.ToResponse(report, CanRequestAudience(account));
        response.AudienceReportInProgress = account.AudienceReportRequest is { ReportId: null }
            && (await AudienceReportStatusAsync(username, ct))?.Status == ScoreStatus.Updating;
        if (account.AudienceReportRequest is { ReportId: not null } finished)
            response.AudienceShortfall = Shortfall(account, finished);
        return LookupResult<ReportResponse>.Ok(response);
    }

    private static bool CanRequestAudience(AccountDoc account) => account.Profile is { IsPrivate: false };

    /// <summary>Null if the account has an audience rating; else what the finished report fell short by.</summary>
    private AudienceShortfall? Shortfall(AccountDoc account, AudienceReportRequest request) =>
        account.Audience is { BotShare: not null }
            ? null
            : new AudienceShortfall(request.VideoIds.Count, account.Audience?.VideosScored ?? 0, scoring.CurrentValue.MinVideosForAudience);

    // ------------------------------------------------------------------ audience report

    /// <summary>Scores 7 popular + 3 recent videos (20 sampled commenters each), then reports.</summary>
    public async Task<LookupResult<AudienceReportStatus>> StartAudienceReportAsync(string username, string? pushToken = null, CancellationToken ct = default)
    {
        var o = scoring.CurrentValue;
        var account = await accounts.EnsureProfileAsync(username, Lane.User, ct);
        if (account is null)
            return LookupResult<AudienceReportStatus>.Fail(404, "accountNotFound", $"We couldn't find @{username} on TikTok.");
        if (!CanRequestAudience(account))
            return LookupResult<AudienceReportStatus>.Fail(409, "privateAccount", "This account is private, so its videos can't be analyzed.");

        var popular = await VideoListAsync(username, VideoSort.Popular, ct);
        var latest = await VideoListAsync(username, VideoSort.Latest, ct);
        if (popular.VideoIds.Count + latest.VideoIds.Count == 0)
            return LookupResult<AudienceReportStatus>.Fail(404, "noVideos", $"@{username} has no public videos to analyze.");

        // A video the list says has fewer comments than a video needs to be rated can only come out
        // "unknown": skip it (saves a comments search) and take the account's next video instead.
        var counts = latest.CommentCounts.Concat(popular.CommentCounts).GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => g.Last().Value);
        bool Usable(string id) => !counts.TryGetValue(id, out var n) || n >= o.MinScoredCommenters;

        // Preferred: 7 popular + 3 recent; then any other video of the account, popular first.
        var preferred = popular.VideoIds.Where(Usable).Take(o.AudiencePopularCount).ToList();
        preferred.AddRange(latest.VideoIds.Where(id => Usable(id) && !preferred.Contains(id)).Take(o.AudienceRecentCount));
        var candidates = preferred.Concat(popular.VideoIds).Concat(latest.VideoIds).Distinct().Where(Usable).ToList();
        var target = o.AudiencePopularCount + o.AudienceRecentCount;

        var now = time.GetUtcNow();
        var scoredIds = new List<string>();
        foreach (var videoId in candidates)
        {
            if (scoredIds.Count == target) break;
            var existing = await store.GetAsync<VideoDoc>(Collections.Videos, videoId, ct);
            var recentlyScored = existing?.Score is { Status: ScoreStatus.Complete, CommentersSkipped: 0 } s
                && now - s.ComputedAt < TimeSpan.FromHours(o.CommentsFreshHours);
            if (!recentlyScored)
            {
                var withComments = await videos.EnsureCommentsAsync(videoId, username, Lane.User, ct);
                if (withComments is null) continue; // no comments on TikTok after all: try the next video
                await videos.ScoreAsync(videoId, o.AudienceSamplePerVideo, ct);
            }
            scoredIds.Add(videoId);
        }
        if (scoredIds.Count == 0)
            return LookupResult<AudienceReportStatus>.Fail(422, "notEnoughComments",
                $"@{username}'s videos don't have enough comments to analyze the audience yet.");

        await store.UpdateAsync<AccountDoc>(Collections.Accounts, username, doc =>
        {
            var request = new AudienceReportRequest { VideoIds = scoredIds, RequestedAt = now };
            // Restarting a report that's still running keeps the phones already waiting for it.
            if (doc!.AudienceReportRequest is { ReportId: null } previous) request.NotifyTokens = previous.NotifyTokens;
            if (PushTokens.IsValid(pushToken)) PushTokens.Add(request.NotifyTokens, pushToken!);
            doc.AudienceReportRequest = request;
            return doc;
        }, ct);
        var status = await AudienceReportStatusAsync(username, ct) ?? new AudienceReportStatus();
        if (status.Status == ScoreStatus.Complete) await ClearAudienceTokensAsync(username, ct); // answered right away
        return LookupResult<AudienceReportStatus>.Ok(status);
    }

    /// <summary>Progress of the latest audience report; creates the report snapshot once complete.</summary>
    public async Task<AudienceReportStatus?> AudienceReportStatusAsync(string username, CancellationToken ct = default)
    {
        var account = await store.GetAsync<AccountDoc>(Collections.Accounts, username, ct);
        var request = account?.AudienceReportRequest;
        if (account is null || request is null) return null;

        var status = new AudienceReportStatus { VideosTotal = request.VideoIds.Count };
        foreach (var videoId in request.VideoIds)
        {
            var video = await store.GetAsync<VideoDoc>(Collections.Videos, videoId, ct);
            if (video?.Score is null) continue;
            var (total, done) = await videos.CommenterProgressAsync(video, ct);
            status.CommentersTotal += total;
            status.CommentersChecked += done;
            if (video.Score.Status == ScoreStatus.Complete) status.VideosComplete++;
            else status.PendingCommenters += video.Score.PendingCommenters;
        }
        status.Status = status.VideosComplete == status.VideosTotal ? ScoreStatus.Complete : ScoreStatus.Updating;
        if (status.Status != ScoreStatus.Complete) return status;

        ReportDoc? report = request.ReportId is { } id ? await reports.GetAsync(id, ct) : null;
        if (report is null)
        {
            account = await accounts.RecomputeAsync(username, ct: ct);
            report = await reports.CreateAsync(account, ct);
            await store.UpdateAsync<AccountDoc>(Collections.Accounts, username, doc =>
            {
                if (doc!.AudienceReportRequest is { } r) r.ReportId = report.Id;
                return doc;
            }, ct);
        }
        status.Report = reports.ToResponse(report, CanRequestAudience(account));
        status.Report.AudienceShortfall = Shortfall(account, request);
        return status;
    }

    /// <summary>The account's popular or latest video ids: stored if fresh, else 1 call (user lane).</summary>
    private async Task<VideoList> VideoListAsync(string username, VideoSort sort, CancellationToken ct)
    {
        var o = scoring.CurrentValue;
        var now = time.GetUtcNow();
        var account = await store.GetAsync<AccountDoc>(Collections.Accounts, username, ct);
        var cached = sort == VideoSort.Popular ? account?.PopularVideos : account?.LatestVideos;
        if (cached is not null && now - cached.FetchedAt < TimeSpan.FromHours(o.VideoListFreshHours))
            return cached;

        var response = await searchApi.GetProfileVideosAsync(username, sort, Lane.User, ct);
        var list = new VideoList { FetchedAt = now };
        foreach (var v in response?.Videos.DistinctBy(v => v.Id) ?? [])
        {
            if (string.IsNullOrEmpty(v.Id) || !v.Id.All(char.IsAsciiDigit)) continue;
            await videos.UpsertMetadataAsync(v, username, ct);
            list.VideoIds.Add(v.Id);
            if (v.Comments is { } n) list.CommentCounts[v.Id] = n;
        }
        await store.UpdateAsync<AccountDoc>(Collections.Accounts, username, doc =>
        {
            doc ??= new AccountDoc { Username = username };
            if (sort == VideoSort.Popular) doc.PopularVideos = list; else doc.LatestVideos = list;
            return doc;
        }, ct);
        return list;
    }

    // ------------------------------------------------------------------ video lookup

    public async Task<LookupResult<VideoResult>> LookupVideoAsync(VideoLookupRequest request, CancellationToken ct = default)
    {
        var resolved = await ResolveVideoAsync(request, ct);
        if (resolved.Error is not null) return LookupResult<VideoResult>.Fail(resolved.Error.StatusCode, resolved.Error.Reason, resolved.Error.Message, resolved.Error.Options ?? []);
        var (videoId, owner, matchedBy) = resolved.Value!;

        var o = scoring.CurrentValue;
        var video = await videos.EnsureCommentsAsync(videoId, owner, Lane.User, ct);
        if (video is null)
            return LookupResult<VideoResult>.Fail(422, "videoNotFound", "We couldn't find that video on TikTok.", "link", "usernameAndComments");

        // Remember the phone before scoring starts, so the background queue can't finish the video
        // in between and miss it. Cleared below if we can answer right away.
        if (PushTokens.IsValid(request.PushToken))
            await store.UpdateAsync<VideoDoc>(Collections.Videos, videoId, doc =>
            {
                PushTokens.Add(doc!.NotifyTokens, request.PushToken!);
                return doc;
            }, ct);

        var wanted = Math.Min(o.VideoCommenterLimit, video.Commenters.Count);
        video = video.ScoredCommenters.Count < wanted || video.Score is null
            ? await videos.ScoreAsync(videoId, o.VideoCommenterLimit, ct)
            : await videos.RecomputeAsync(videoId, ct);
        var result = await WithProgressAsync(VideoResult.From(video, matchedBy), video, ct);
        if (result.Status == ScoreStatus.Complete) await ClearVideoTokensAsync(videoId, ct); // answered right away
        return LookupResult<VideoResult>.Ok(result);
    }

    /// <summary>Current state of a video's score (the app polls this while it's "updating").</summary>
    public async Task<VideoResult?> VideoStatusAsync(string videoId, CancellationToken ct = default)
    {
        var video = await store.GetAsync<VideoDoc>(Collections.Videos, videoId, ct);
        if (video?.Score is null) return null;
        if (video.Score.Status == ScoreStatus.Updating)
            video = await videos.RecomputeAsync(videoId, ct); // free; also re-queues anything lost on restart
        return await WithProgressAsync(VideoResult.From(video, null), video, ct);
    }

    /// <summary>The app has the finished result in hand: nobody needs a notification for it.</summary>
    public async Task ClearAudienceTokensAsync(string username, CancellationToken ct = default)
    {
        var account = await store.GetAsync<AccountDoc>(Collections.Accounts, username, ct);
        if (account?.AudienceReportRequest is not { NotifyTokens.Count: > 0 }) return;
        await store.UpdateAsync<AccountDoc>(Collections.Accounts, username, doc =>
        {
            doc!.AudienceReportRequest?.NotifyTokens.Clear();
            return doc;
        }, ct);
    }

    /// <summary>The app has the finished video in hand: nobody needs a notification for it.</summary>
    public async Task ClearVideoTokensAsync(string videoId, CancellationToken ct = default)
    {
        var video = await store.GetAsync<VideoDoc>(Collections.Videos, videoId, ct);
        if (video is not { NotifyTokens.Count: > 0 }) return;
        await store.UpdateAsync<VideoDoc>(Collections.Videos, videoId, doc =>
        {
            doc!.NotifyTokens.Clear();
            return doc;
        }, ct);
    }

    private async Task<VideoResult> WithProgressAsync(VideoResult result, VideoDoc video, CancellationToken ct)
    {
        (result.CommentersTotal, result.CommentersChecked) = await videos.CommenterProgressAsync(video, ct);
        return result;
    }

    private async Task<LookupResult<(string VideoId, string Owner, string MatchedBy)>> ResolveVideoAsync(VideoLookupRequest r, CancellationToken ct)
    {
        // 1. Share link
        if (!string.IsNullOrWhiteSpace(r.Link))
        {
            var link = VideoLinks.Parse(r.Link);
            switch (link.Kind)
            {
                case LinkKind.Full:
                    return LookupResult<(string, string, string)>.Ok((link.VideoId!, link.Owner!, "link"));
                case LinkKind.Short:
                    var resolved = await searchApi.GetVideoAsync(link.Url!, Lane.User, ct);
                    if (resolved?.Video is not { } v || resolved.Author is null || !Usernames.TryNormalize(resolved.Author.Username, out var owner))
                        return LookupResult<(string, string, string)>.Fail(422, "videoNotFound",
                            "We couldn't open that short link. If it's a photo post, open it in a browser and paste the full URL.", "link");
                    await videos.UpsertMetadataAsync(v, owner, ct);
                    return LookupResult<(string, string, string)>.Ok((v.Id, owner, "link"));
                default:
                    return LookupResult<(string, string, string)>.Fail(400, "invalidLink", "That doesn't look like a TikTok video link.", "link");
            }
        }

        // 2–4. Downloaded file (needs the owner's username)
        if (!r.HasFile)
            return LookupResult<(string, string, string)>.Fail(400, "nothingToLookUp", "Paste a TikTok link or pick a video file.", "link");
        if (!Usernames.TryNormalize(r.Username, out var username))
            return LookupResult<(string, string, string)>.Fail(400, "usernameRequired", "Enter the username of the account that posted the video.", "link");

        var candidates = (await VideoListAsync(username, VideoSort.Popular, ct)).VideoIds
            .Union((await VideoListAsync(username, VideoSort.Latest, ct)).VideoIds).ToList();
        if (candidates.Count == 0)
            return LookupResult<(string, string, string)>.Fail(422, "videoNotFound", $"We couldn't find videos for @{username}.", "link");

        // 2. id in the file name
        var idFromName = VideoLinks.IdFromFileName(r.FileName);
        if (idFromName is not null && candidates.Contains(idFromName))
            return LookupResult<(string, string, string)>.Ok((idFromName, username, "filename"));

        // 4. duration filter + pasted comments
        var pasted = r.Comments.Select(TextTools.Normalize).Where(c => c.Length > 0).Take(3).ToList();
        if (pasted.Count == 0)
        {
            var reason = idFromName is null ? "noIdInFilename" : "videoNotFound";
            return LookupResult<(string, string, string)>.Fail(422, reason,
                "We couldn't identify this video from the file. Can you paste its share link instead, or add up to 3 comments from it?",
                "link", "usernameAndComments");
        }

        var filtered = new List<string>();
        foreach (var id in candidates)
        {
            var doc = await store.GetAsync<VideoDoc>(Collections.Videos, id, ct);
            if (r.FileDurationSeconds is { } d && doc?.Duration is { } vd && (d < vd - 0.5 || d > vd + 5)) continue;
            filtered.Add(id);
        }
        const int maxCandidates = 5; // each uncached candidate costs a comments call
        if (filtered.Count > maxCandidates)
            return LookupResult<(string, string, string)>.Fail(422, "tooManyCandidates",
                "Too many of this account's videos could match. Please paste the video's share link instead.", "link");

        var needed = Math.Min(2, pasted.Count);
        foreach (var id in filtered)
        {
            var doc = await videos.EnsureCommentsAsync(id, username, Lane.User, ct);
            if (doc is null) continue;
            var stored = new List<string>();
            foreach (var commenter in doc.Commenters.Append(username))
            {
                var account = await store.GetAsync<AccountDoc>(Collections.Accounts, commenter, ct);
                stored.AddRange(account?.Comments.Where(c => c.VideoId == id).Select(c => TextTools.Normalize(c.Text)) ?? []);
            }
            var matches = pasted.Count(p => stored.Any(s => TextTools.TrigramSimilarity(p, s) >= 0.8));
            if (matches >= needed)
                return LookupResult<(string, string, string)>.Ok((id, username, "comments"));
        }
        return LookupResult<(string, string, string)>.Fail(422, "videoNotFound",
            "We couldn't match those comments to one of this account's videos. Can you paste the share link instead?", "link");
    }
}
