using System.Collections.Concurrent;
using System.Threading.Channels;
using BotReport.Api.SearchApi;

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
    private readonly ConcurrentDictionary<string, byte> _failed = new(); // not retried until restart
    private readonly ConcurrentDictionary<string, int> _progress = new(); // videoId → pulls since last rescore

    public void Enqueue(string username, string? waitingVideoId = null)
    {
        if (_failed.ContainsKey(username)) return;
        if (waitingVideoId is not null)
            _waiting.GetOrAdd(username, _ => new()).TryAdd(waitingVideoId, 0);
        if (_queued.TryAdd(username, 0))
            _channel.Writer.TryWrite(username);
    }

    /// <summary>True if the username is queued or failed (so lookups don't keep re-queuing it).</summary>
    public bool IsQueued(string username) => _queued.ContainsKey(username) || _failed.ContainsKey(username);

    public int Count => _queued.Count;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var username in _channel.Reader.ReadAllAsync(stoppingToken))
        {
            var ok = await PullAsync(username, stoppingToken);
            _queued.TryRemove(username, out _);
            if (!ok) continue; // waiting videos stay "updating"; nothing is rescored from a failed pull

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
        _failed.TryAdd(username, 0);
        return false;
    }

    private async Task RescoreAsync(string videoId, CancellationToken ct)
    {
        try { await services.GetRequiredService<VideoService>().RecomputeAsync(videoId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Rescoring video {VideoId} failed.", videoId);
        }
    }
}
