using BotReport.Api.Storage;

namespace BotReport.Api.Lookups;

/// <summary>
/// Recomputes every stored account score from stored evidence: free (no API calls). Picks up
/// accounts getting older, new comments/associations, and changed weights (docs/03).
/// Runs daily (<see cref="DailyRecomputeService"/>); also POST /api/dev/recompute in Development.
/// </summary>
public sealed class DailyRecompute(IDocumentStore store, AccountService accounts)
{
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var count = 0;
        await foreach (var username in store.ListKeysAsync(Collections.Accounts, ct))
        {
            if (!Usernames.TryNormalize(username, out var u)) continue;
            await accounts.RecomputeAsync(u, ct: ct);
            count++;
        }
        return count;
    }
}

public sealed class DailyRecomputeOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>Hour of day (UTC) to run: 9 is about 4–5 AM in US Eastern time, when few people use the app.</summary>
    public int HourUtc { get; set; } = 9;
}

/// <summary>Runs <see cref="DailyRecompute"/> once a day at <see cref="DailyRecomputeOptions.HourUtc"/>.</summary>
public sealed class DailyRecomputeService(
    DailyRecompute recompute,
    Microsoft.Extensions.Options.IOptions<DailyRecomputeOptions> options,
    TimeProvider time,
    ILogger<DailyRecomputeService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = time.GetUtcNow();
            await Task.Delay(NextRun(now, options.Value.HourUtc) - now, time, stoppingToken);
            try
            {
                var count = await recompute.RunAsync(stoppingToken);
                log.LogInformation("Daily recompute: {Count} account(s) rescored.", count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Daily recompute failed; trying again tomorrow.");
            }
        }
    }

    /// <summary>The next time it's <paramref name="hourUtc"/>:00 UTC, strictly after <paramref name="now"/>.</summary>
    public static DateTimeOffset NextRun(DateTimeOffset now, int hourUtc)
    {
        var utc = now.ToUniversalTime();
        var today = new DateTimeOffset(utc.Year, utc.Month, utc.Day, Math.Clamp(hourUtc, 0, 23), 0, 0, TimeSpan.Zero);
        return today > utc ? today : today.AddDays(1);
    }
}
