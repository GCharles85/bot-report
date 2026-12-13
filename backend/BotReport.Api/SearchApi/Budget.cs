using BotReport.Api.Storage;
using Microsoft.Extensions.Options;

namespace BotReport.Api.SearchApi;

public sealed class BudgetOptions
{
    public int BackgroundGuard { get; set; } = 7_600;
    public int UserBudget { get; set; } = 2_000;
    public int HardStop { get; set; } = 9_800;
}

/// <summary>
/// Counts successful SearchApi calls per lane for the current billing month (system/budget.json).
/// Background stops at its guard; user lookups get their budget plus any background slack;
/// everything stops at the hard stop (docs/02).
/// </summary>
public sealed class Budget(IDocumentStore store, IOptionsMonitor<BudgetOptions> options, TimeProvider time)
{
    private const string Key = "budget";

    public async Task EnsureAvailableAsync(Lane lane, CancellationToken ct = default)
    {
        var doc = Current(await store.GetAsync<BudgetDoc>(Collections.System, Key, ct));
        if (!HasRoom(doc, lane, options.CurrentValue)) throw new BudgetExhaustedException(lane);
        // Out of searches: the background queue waits, but a person's lookup always tries (a refused
        // call costs nothing), so an upgraded plan works straight away.
        if (lane == Lane.Background && doc.PlanExhaustedUntil > time.GetUtcNow()) throw new BudgetExhaustedException(lane);
    }

    /// <summary>
    /// SearchApi said the plan has no searches left: the background queue stops calling for an hour.
    /// Any successful call (e.g. a lookup after the plan is upgraded) lifts the pause.
    /// </summary>
    public async Task MarkPlanExhaustedAsync(CancellationToken ct = default)
    {
        await store.UpdateAsync<BudgetDoc>(Collections.System, Key, existing =>
        {
            var doc = Current(existing);
            doc.PlanExhaustedUntil = time.GetUtcNow().AddHours(1);
            return doc;
        }, ct);
    }

    public async Task RecordAsync(Lane lane, CancellationToken ct = default)
    {
        await store.UpdateAsync<BudgetDoc>(Collections.System, Key, existing =>
        {
            var doc = Current(existing);
            if (lane == Lane.User) doc.UserCalls++; else doc.BackgroundCalls++;
            doc.PlanExhaustedUntil = null; // a call worked, so the plan has searches again
            return doc;
        }, ct);
    }

    public async Task<BudgetDoc> GetAsync(CancellationToken ct = default) =>
        Current(await store.GetAsync<BudgetDoc>(Collections.System, Key, ct));

    public static bool HasRoom(BudgetDoc doc, Lane lane, BudgetOptions o)
    {
        var total = doc.UserCalls + doc.BackgroundCalls;
        if (total >= o.HardStop) return false;
        return lane switch
        {
            Lane.Background => doc.BackgroundCalls < o.BackgroundGuard,
            // User lookups may borrow whatever the background lane hasn't spent.
            _ => doc.UserCalls < o.UserBudget + Math.Max(0, o.BackgroundGuard - doc.BackgroundCalls),
        };
    }

    private BudgetDoc Current(BudgetDoc? doc)
    {
        var month = time.GetUtcNow().ToString("yyyy-MM");
        return doc is not null && doc.Month == month ? doc : new BudgetDoc { Month = month };
    }
}
