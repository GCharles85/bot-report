using System.Collections.Concurrent;
using System.Threading.Channels;
using BotReport.Api.Notifications;
using BotReport.Api.SearchApi;
using BotReport.Api.Storage;

namespace BotReport.Api.Lookups;

/// <summary>
/// Profiles to pull for commenters we don't know yet. Lookups enqueue them; this worker pulls them
/// right away (charged to the background lane, docs/02) and rescores the videos waiting on them.
/// Iteration 2 adds the background crawler's own work behind these, paced by the budget.
/// </summary>
public sealed class ProfileQueue(IServiceProvider services, ILogger<ProfileQueue> log) : BackgroundService
{
    /// <summary>Rescore a waiting video after every N pulls (and always when its last pull finishes).</summary>
    private const int RescoreEvery = 10;

    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _waiting = new(); // username → videoIds
    private readonly ConcurrentDictionary<string, byte> _queued = new();
    /// <summary>Pulls that failed, and when they may be tried again.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failed = new();
    private static readonly TimeSpan RetryFailedAfter = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, int> _progress = new(); // videoId → pulls since last rescore

    public void Enqueue(string username, string? waitingVideoId = null)
    {
        if (HasFailed(username)) return;
        if (waitingVideoId is not null)
            _waiting.GetOrAdd(username, _ => new()).TryAdd(waitingVideoId, 0);
        if (_queued.TryAdd(username, 0))
            _channel.Writer.TryWrite(username);
    }

    /// <summary>True if the username is queued or failed (so lookups don't keep re-queuing it).</summary>
    public bool IsQueued(string username) => _queued.ContainsKey(username) || HasFailed(username);

    /// <summary>True if pulling this profile failed (e.g. out of searches): it counts as checked, rated unknown.</summary>
    /// After <see cref="RetryFailedAfter"/> it may be queued again (e.g. once the plan has searches).
    public bool HasFailed(string username)
    {
        if (!_failed.TryGetValue(username, out var retryAt)) return false;
        if (DateTimeOffset.UtcNow < retryAt) return true;
        _failed.TryRemove(username, out _);
        return false;
    }

    public int Count => _queued.Count;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // don't hold up server startup
        await ResumeUnfinishedAsync(stoppingToken);
        await foreach (var username in _channel.Reader.ReadAllAsync(stoppingToken))
        {
            await PullAsync(username, stoppingToken);
            _queued.TryRemove(username, out _);
            // A failed pull counts as checked (rated unknown), so videos waiting on it still finish.

            if (!_waiting.TryRemove(username, out var videoIds)) continue;
            foreach (var videoId in videoIds.Keys)
            {
                var stillWaiting = _waiting.Values.Any(set => set.ContainsKey(videoId));
                var count = _progress.AddOrUpdate(videoId, 1, (_, n) => n + 1);
                if (stillWaiting && count % RescoreEvery != 0) continue;
                if (!stillWaiting) _progress.TryRemove(videoId, out _);
                await RescoreAsync(videoId, stoppingToken);
            }
        }
    }

    /// <summary>
    /// The queue lives in memory, so a restart forgets it. Rescoring every video still marked "updating"
    /// re-queues its unchecked commenters, so reports started before the restart finish without anyone polling.
    /// </summary>
    private async Task ResumeUnfinishedAsync(CancellationToken ct)
    {
        try
        {
            var store = services.GetRequiredService<IDocumentStore>();
            var videos = services.GetRequiredService<VideoService>();
            var resumed = 0;
            await foreach (var videoId in store.ListKeysAsync(Collections.Videos, ct))
            {
                var video = await store.GetAsync<VideoDoc>(Collections.Videos, videoId, ct);
                if (video?.Score is not { Status: ScoreStatus.Updating }) continue;
                var rescored = await videos.RecomputeAsync(videoId, ct);
                if (rescored.Score?.Status == ScoreStatus.Complete) await NotifyAsync(rescored, ct);
                resumed++;
            }
            if (resumed > 0) log.LogInformation("Resumed {Count} unfinished video score(s) after a restart.", resumed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Resuming unfinished video scores failed.");
        }
    }

    private async Task<bool> PullAsync(string username, CancellationToken ct)
    {
        try
        {
            await services.GetRequiredService<AccountService>().PullProfileAsync(username, Lane.Background, ct);
            return true;
        }
        catch (BudgetExhaustedException)
        {
            log.LogWarning("Background budget used up; {Username} stays pending.", username);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Profile pull failed for {Username}.", username);
        }
        _failed[username] = DateTimeOffset.UtcNow + RetryFailedAfter;
        return false;
    }

    /// <summary>Tells phones waiting on this video (or on its owner's audience report) that it's ready.</summary>
    private Task NotifyAsync(VideoDoc video, CancellationToken ct) =>
        services.GetRequiredService<ReportNotifier>().OnVideoCompleteAsync(video, ct);

    private async Task RescoreAsync(string videoId, CancellationToken ct)
    {
        try
        {
            var video = await services.GetRequiredService<VideoService>().RecomputeAsync(videoId, ct);
            if (video.Score?.Status == ScoreStatus.Complete) await NotifyAsync(video, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Rescoring video {VideoId} failed.", videoId);
        }
    }
}
