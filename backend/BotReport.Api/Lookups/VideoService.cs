using BotReport.Api.Scoring;
using BotReport.Api.SearchApi;
using BotReport.Api.Storage;
using Microsoft.Extensions.Options;

namespace BotReport.Api.Lookups;

/// <summary>
/// Video and audience scoring (docs/03): one comments call per video, commenters' stored scores
/// aggregated (leave-one-out), unknown commenters queued, associations written when complete.
/// </summary>
public sealed class VideoService(
    IDocumentStore store,
    ISearchApiClient searchApi,
    CommentIngest ingest,
    AccountService accounts,
    ProfileQueue queue,
    IOptionsMonitor<ScoringOptions> scoring,
    TimeProvider time)
{
    // One recompute at a time per video (and per page's audience): otherwise a second, faster recompute
    // could store "complete" while the first is still writing associations.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _videoLocks = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _audienceLocks = new();

    public static string LinkFor(string owner, string videoId) => $"https://www.tiktok.com/@{owner}/video/{videoId}";

    /// <summary>Creates or refreshes a video's metadata from a SearchApi video object.</summary>
    public Task<VideoDoc> UpsertMetadataAsync(SaVideo v, string owner, CancellationToken ct = default) =>
        store.UpdateAsync<VideoDoc>(Collections.Videos, v.Id, existing =>
        {
            var doc = existing ?? new VideoDoc { VideoId = v.Id };
            doc.Owner = owner;
            doc.Link = v.Link ?? LinkFor(owner, v.Id);
            doc.IsoDate = v.IsoDate ?? doc.IsoDate;
            doc.Duration = v.Duration ?? doc.Duration;
            doc.Thumbnail = v.Thumbnail ?? doc.Thumbnail;
            doc.Views = v.Views;
            doc.CommentCount = v.Comments ?? doc.CommentCount;
            return doc;
        }, ct);

    /// <summary>
    /// Fetches the first comments page (1 call) unless fetched recently, and stores every comment.
    /// Returns null if SearchApi doesn't know the video.
    /// </summary>
    public async Task<VideoDoc?> EnsureCommentsAsync(string videoId, string owner, Lane lane, CancellationToken ct = default)
    {
        var o = scoring.CurrentValue;
        var now = time.GetUtcNow();
        var video = await store.GetAsync<VideoDoc>(Collections.Videos, videoId, ct);
        if (video?.CommentsFetchedAt is { } fetched && now - fetched < TimeSpan.FromHours(o.CommentsFreshHours))
            return video;

        var response = await searchApi.GetCommentsAsync(videoId, lane, ct);
        if (response is null) return null;

        var comments = response.Comments
            .Where(c => !string.IsNullOrEmpty(c.Id) && Usernames.TryNormalize(c.Author.Username, out _))
            .DistinctBy(c => c.Id)
            .ToList();
        await ingest.IngestAsync(comments.Select(c =>
        {
            Usernames.TryNormalize(c.Author.Username, out var author);
            return new IncomingComment(c.Id, author, videoId, c.Text, c.IsoDate, "searchapi");
        }), ct);

        var commenters = new List<string>();
        foreach (var c in comments)
        {
            Usernames.TryNormalize(c.Author.Username, out var author);
            if (author != owner && !commenters.Contains(author)) commenters.Add(author);
        }

        return await store.UpdateAsync<VideoDoc>(Collections.Videos, videoId, existing =>
        {
            var doc = existing ?? new VideoDoc { VideoId = videoId, Owner = owner, Link = LinkFor(owner, videoId) };
            if (string.IsNullOrEmpty(doc.Owner)) doc.Owner = owner;
            doc.Commenters = commenters;
            doc.CommentsFetchedAt = now;
            if (response.Video is { Comments: > 0 } v) doc.CommentCount = v.Comments;
            return doc;
        }, ct);
    }

    /// <summary>
    /// Chooses which commenters the score is computed over (all of them, or a deterministic sample),
    /// queues the ones we have no profile for, and computes the score.
    /// </summary>
    public async Task<VideoDoc> ScoreAsync(string videoId, int commenterLimit, CancellationToken ct = default)
    {
        var video = await store.UpdateAsync<VideoDoc>(Collections.Videos, videoId, existing =>
        {
            var doc = existing ?? throw new InvalidOperationException($"Video {videoId} has no comments stored.");
            doc.ScoredCommenters = Sample(doc.Commenters, commenterLimit, videoId);
            return doc;
        }, ct);

        foreach (var username in video.ScoredCommenters)
        {
            var account = await store.GetAsync<AccountDoc>(Collections.Accounts, username, ct);
            if (account is null || account.ProfileStatus == ProfileStatus.Missing)
                queue.Enqueue(username, videoId);
        }
        return await RecomputeAsync(videoId, ct);
    }

    /// <summary>
    /// Recomputes a video's score from stored data. When no commenters are pending any more, also
    /// writes the video's verdict onto its commenters (associations) and refreshes the owner's audience.
    /// </summary>
    public async Task<VideoDoc> RecomputeAsync(string videoId, CancellationToken ct = default)
    {
        var gate = _videoLocks.GetOrAdd(videoId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try { return await RecomputeLockedAsync(videoId, ct); }
        finally { gate.Release(); }
    }

    /// <summary>
    /// How many of the video's sampled commenters have been checked so far (profile pulled, not on
    /// TikTok, or given up on). Read live, so the app's progress bar moves with every pull.
    /// </summary>
    public async Task<(int Total, int Checked)> CommenterProgressAsync(VideoDoc video, CancellationToken ct = default)
    {
        var total = video.ScoredCommenters.Count;
        if (video.Score is { Status: ScoreStatus.Complete }) return (total, total);
        var done = 0;
        foreach (var username in video.ScoredCommenters)
        {
            if (queue.HasFailed(username)) { done++; continue; }
            var account = await store.GetAsync<AccountDoc>(Collections.Accounts, username, ct);
            if (account is not null && account.ProfileStatus != ProfileStatus.Missing) done++;
        }
        return (total, done);
    }

    private async Task<VideoDoc> RecomputeLockedAsync(string videoId, CancellationToken ct)
    {
        var o = scoring.CurrentValue;
        var now = time.GetUtcNow();
        var video = await store.GetAsync<VideoDoc>(Collections.Videos, videoId, ct)
            ?? throw new InvalidOperationException($"Unknown video {videoId}.");

        var ratings = new List<Rating>();
        var pending = 0;
        var skipped = 0;
        foreach (var username in video.ScoredCommenters)
        {
            var account = await store.GetAsync<AccountDoc>(Collections.Accounts, username, ct);
            if (queue.HasFailed(username)) { skipped++; ratings.Add(Rating.Unknown); continue; } // couldn't pull: skip for now
            if (account is null || account.ProfileStatus == ProfileStatus.Missing)
            {
                pending++;
                if (!queue.IsQueued(username)) queue.Enqueue(username, videoId); // self-heal after a restart
                continue;
            }
            if (account.ProfileStatus == ProfileStatus.NotFound) { ratings.Add(Rating.Unknown); continue; }
            var score = await accounts.ComputeAsync(account, excludeVideoId: videoId, excludePage: video.Owner, ct);
            ratings.Add(score.Rating);
        }

        var videoScore = VideoScorer.Compute(ratings, pending, o, now);
        videoScore.CommentersSkipped = skipped;

        // Write the verdict onto commenters and the owner BEFORE storing "complete", so that once a
        // client sees "complete", every association and the audience score are already up to date.
        if (videoScore.Status == ScoreStatus.Complete)
        {
            video.Score = videoScore;
            await OnVideoCompleteAsync(video, ct);
        }

        video = await store.UpdateAsync<VideoDoc>(Collections.Videos, videoId, existing =>
        {
            var doc = existing!;
            var previous = doc.Score;
            doc.Score = videoScore;
            if (videoScore.Status == ScoreStatus.Complete &&
                (previous is null || previous.Status != ScoreStatus.Complete || previous.Rating != videoScore.Rating
                 || Math.Abs((previous.BotShare ?? 0) - (videoScore.BotShare ?? 0)) >= 0.05))
            {
                doc.History.Add(new HistoryEntry { ComputedAt = now, Score = videoScore.BotShare, Rating = videoScore.Rating, ScoringVersion = o.Version() });
            }
            return doc;
        }, ct);
        return video;
    }

    private async Task OnVideoCompleteAsync(VideoDoc video, CancellationToken ct)
    {
        var score = video.Score!;
        var now = time.GetUtcNow();

        // Owner: record the scored video (report rows + audience input).
        if (!string.IsNullOrEmpty(video.Owner))
        {
            await store.UpdateAsync<AccountDoc>(Collections.Accounts, video.Owner, existing =>
            {
                var doc = existing ?? new AccountDoc { Username = video.Owner };
                doc.Videos[video.VideoId] = new OwnedVideo
                {
                    VideoId = video.VideoId, Link = video.Link, UploadedAt = video.IsoDate, ScoredAt = score.ComputedAt,
                    Rating = score.Rating, BotShare = score.BotShare, CommentCount = video.CommentCount,
                    CommentersScored = score.CommentersScored,
                };
                return doc;
            }, ct);
        }

        // Commenters: overwrite this video's association (never add), then rescore the ones that changed.
        if (score.BotShare is { } botShare)
        {
            foreach (var username in video.Commenters)
            {
                if (await SetAssociationAsync(username, a => a.VideoAssociations, video.VideoId, botShare, now, ct))
                    await accounts.RecomputeAsync(username, ct: ct);
            }
        }

        if (!string.IsNullOrEmpty(video.Owner))
            await RecomputeAudienceAsync(video.Owner, ct);
    }

    /// <summary>Audience = mean botShare over the page's scored videos; written onto their commenters.</summary>
    public async Task<AccountDoc?> RecomputeAudienceAsync(string owner, CancellationToken ct = default)
    {
        var gate = _audienceLocks.GetOrAdd(owner, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try { return await RecomputeAudienceLockedAsync(owner, ct); }
        finally { gate.Release(); }
    }

    private async Task<AccountDoc?> RecomputeAudienceLockedAsync(string owner, CancellationToken ct)
    {
        var o = scoring.CurrentValue;
        var now = time.GetUtcNow();
        var page = await store.GetAsync<AccountDoc>(Collections.Accounts, owner, ct);
        if (page is null) return null;

        var recent = page.Videos.Values
            .Where(v => v.BotShare is not null && now - v.ScoredAt < TimeSpan.FromDays(o.AudienceVideoMaxAgeDays))
            .ToList();
        var audience = AudienceScorer.Compute(recent.Select(v => v.BotShare!.Value).ToList(), o, now);
        page = await store.UpdateAsync<AccountDoc>(Collections.Accounts, owner, existing =>
        {
            existing!.Audience = audience;
            return existing;
        }, ct);

        if (audience.BotShare is { } botShare)
        {
            var commenters = new HashSet<string>();
            foreach (var v in recent)
            {
                var video = await store.GetAsync<VideoDoc>(Collections.Videos, v.VideoId, ct);
                if (video is not null) commenters.UnionWith(video.Commenters);
            }
            commenters.Remove(owner);
            foreach (var username in commenters)
            {
                if (await SetAssociationAsync(username, a => a.AudienceAssociations, owner, botShare, now, ct))
                    await accounts.RecomputeAsync(username, ct: ct);
            }
        }
        return page;
    }

    /// <summary>Overwrites one association entry. Returns true if the stored value changed.</summary>
    private async Task<bool> SetAssociationAsync(string username, Func<AccountDoc, Dictionary<string, Association>> pick,
        string key, double botShare, DateTimeOffset now, CancellationToken ct)
    {
        var changed = false;
        await store.UpdateAsync<AccountDoc>(Collections.Accounts, username, existing =>
        {
            var doc = existing ?? new AccountDoc { Username = username };
            var map = pick(doc);
            if (!map.TryGetValue(key, out var current) || Math.Abs(current.BotShare - botShare) > 1e-9)
            {
                map[key] = new Association { BotShare = botShare, UpdatedAt = now };
                changed = true;
            }
            return doc;
        }, ct);
        return changed;
    }

    /// <summary>All commenters up to the limit, or a deterministic random sample (seeded by the video id).</summary>
    public static List<string> Sample(List<string> commenters, int limit, string videoId)
    {
        if (commenters.Count <= limit) return [.. commenters];
        var seed = videoId.Aggregate(17, (h, ch) => unchecked(h * 31 + ch));
        var rng = new Random(seed);
        return commenters.OrderBy(_ => rng.Next()).Take(limit).ToList();
    }
}
