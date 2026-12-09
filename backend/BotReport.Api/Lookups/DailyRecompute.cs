using BotReport.Api.Storage;

namespace BotReport.Api.Lookups;

/// <summary>
/// Recomputes every stored account score from stored evidence: free (no API calls). Picks up
/// accounts getting older, new comments/associations, and changed weights (docs/03).
/// POC: triggered manually (POST /api/dev/recompute). Iteration 2: runs daily in the background service.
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
