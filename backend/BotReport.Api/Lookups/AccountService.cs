using BotReport.Api.Scoring;
using BotReport.Api.SearchApi;
using BotReport.Api.Storage;
using Microsoft.Extensions.Options;

namespace BotReport.Api.Lookups;

/// <summary>
/// Pulls profiles and (re)computes account scores from stored evidence.
/// Scores are never incremented: every recompute starts from the stored comments,
/// associations and profile (docs/03 → "Core principle").
/// </summary>
public sealed class AccountService(
    IDocumentStore store,
    ISearchApiClient searchApi,
    IOptionsMonitor<ScoringOptions> scoring,
    TimeProvider time)
{
    /// <summary>
    /// Makes sure we have a fresh-enough profile, pulling it (1 call) if missing or stale.
    /// Returns null if the account doesn't exist.
    /// </summary>
    public async Task<AccountDoc?> EnsureProfileAsync(string username, Lane lane, CancellationToken ct = default)
    {
        var doc = await store.GetAsync<AccountDoc>(Collections.Accounts, username, ct);
        var o = scoring.CurrentValue;
        var now = time.GetUtcNow();
        var fresh = doc?.ProfileStatus == ProfileStatus.Ok && doc.Profile is not null
            && now - doc.Profile.FetchedAt < TimeSpan.FromDays(o.ProfileStaleDays);
        if (fresh) return doc;
        return await PullProfileAsync(username, lane, ct);
    }

    /// <summary>Always pulls the profile (1 call), stores it, and recomputes the score.</summary>
    public async Task<AccountDoc?> PullProfileAsync(string username, Lane lane, CancellationToken ct = default)
    {
        var response = await searchApi.GetProfileAsync(username, lane, ct);
        var now = time.GetUtcNow();
        var p = response?.Profile;

        await store.UpdateAsync<AccountDoc>(Collections.Accounts, username, existing =>
        {
            var doc = existing ?? new AccountDoc { Username = username };
            if (p is null)
            {
                doc.ProfileStatus = ProfileStatus.NotFound;
                return doc;
            }
            doc.ProfileStatus = ProfileStatus.Ok;
            doc.Profile = new ProfileData
            {
                CreatedAt = p.CreatedAt, Posts = p.Posts, Followers = p.Followers, Following = p.Following,
                Hearts = p.Hearts, IsPrivate = p.IsPrivate, IsVerified = p.IsVerified, FetchedAt = now,
            };
            // Discovery rank (docs/02): log scale; "following" deliberately left out.
            doc.Rank = Math.Round(3 * Math.Log10(p.Followers + 1) + 2 * Math.Log10(p.Hearts + 1), 3);
            return doc;
        }, ct);

        if (p is null) return null;
        return await RecomputeAsync(username, profileRepulled: true, ct);
    }

    /// <summary>Recomputes and stores the account's score from stored evidence. Free (no API calls).</summary>
    public async Task<AccountDoc> RecomputeAsync(string username, bool profileRepulled = false, CancellationToken ct = default)
    {
        var snapshot = await store.GetAsync<AccountDoc>(Collections.Accounts, username, ct)
            ?? new AccountDoc { Username = username };
        var score = await ComputeAsync(snapshot, excludeVideoId: null, excludePage: null, ct);

        return await store.UpdateAsync<AccountDoc>(Collections.Accounts, username, existing =>
        {
            var doc = existing ?? snapshot;
            var previous = doc.Score;
            doc.Score = score;
            if (ShouldRecordHistory(previous, score, profileRepulled))
                doc.History.Add(new HistoryEntry
                {
                    ComputedAt = score.ComputedAt, Score = score.Score, Rating = score.Rating, ScoringVersion = score.ScoringVersion,
                });
            return doc;
        }, ct);
    }

    /// <summary>
    /// Computes (without storing) the account's score. For scoring video V, pass V and its owner so
    /// V's own verdict doesn't feed back into the commenters it's computed from (leave-one-out).
    /// </summary>
    public async Task<AccountScore> ComputeAsync(AccountDoc doc, string? excludeVideoId, string? excludePage, CancellationToken ct = default)
    {
        var o = scoring.CurrentValue;
        var videoAssoc = doc.VideoAssociations
            .Where(kv => kv.Key != excludeVideoId && !doc.Videos.ContainsKey(kv.Key)) // never its own videos
            .Select(kv => kv.Value.BotShare).ToList();
        var audienceAssoc = doc.AudienceAssociations
            .Where(kv => kv.Key != excludePage && kv.Key != doc.Username) // never its own audience
            .Select(kv => kv.Value.BotShare).ToList();

        var crossDup = doc.Comments.Count >= o.MinCommentsForBehaviour
            ? await CrossAccountDuplicationAsync(doc, o, ct)
            : 0;

        return AccountScorer.Compute(
            new AccountScoreInput(doc.Profile, doc.Comments, crossDup, videoAssoc, audienceAssoc, time.GetUtcNow()), o);
    }

    /// <summary>Fraction of the account's comments whose text also comes from ≥ N other accounts.</summary>
    private async Task<double> CrossAccountDuplicationAsync(AccountDoc doc, ScoringOptions o, CancellationToken ct)
    {
        if (doc.Comments.Count == 0) return 0;
        var duplicated = 0;
        var cache = new Dictionary<string, bool>();
        foreach (var comment in doc.Comments)
        {
            var normalized = TextTools.Normalize(comment.Text);
            if (normalized.Length < o.CrossAccountMinTextLength) continue;
            var key = TextTools.HashKey(normalized);
            if (!cache.TryGetValue(key, out var isDup))
            {
                var index = await store.GetAsync<CommentIndexDoc>(Collections.CommentIndex, key, ct);
                var others = index?.Entries.Select(e => e.Author).Where(a => a != doc.Username).Distinct().Count() ?? 0;
                isDup = others >= o.CrossAccountMinOtherAuthors;
                cache[key] = isDup;
            }
            if (isDup) duplicated++;
        }
        return (double)duplicated / doc.Comments.Count;
    }

    private static bool ShouldRecordHistory(AccountScore? previous, AccountScore next, bool profileRepulled) =>
        previous is null
        || profileRepulled
        || previous.Rating != next.Rating
        || Math.Abs((previous.Score ?? 0) - (next.Score ?? 0)) >= 0.05;
}
