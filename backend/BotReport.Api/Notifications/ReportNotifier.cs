using BotReport.Api.Lookups;
using BotReport.Api.Storage;

namespace BotReport.Api.Notifications;

/// <summary>
/// Tells phones that a video check or an audience report they started is ready (docs/01 → Notifications).
/// Push tokens live only on the pending work and are removed once used ("taken" atomically, so each
/// piece of work notifies at most once even if two completions race).
/// </summary>
public sealed class ReportNotifier(IDocumentStore store, LookupService lookups, IPushSender push, ILogger<ReportNotifier> log)
{
    public const string Title = "Bot Report";

    /// <summary>Called by the background queue whenever it finishes scoring a video.</summary>
    public async Task OnVideoCompleteAsync(VideoDoc video, CancellationToken ct = default)
    {
        try
        {
            var messages = new List<PushMessage>();

            // 1. Someone checked this video and closed the app.
            var videoBody = video.Score is { BotShare: null }
                ? "Your video check is done, but the video doesn't have enough comments to rate."
                : "Your video check is ready.";
            foreach (var token in await TakeVideoTokensAsync(video.VideoId, ct))
                messages.Add(new PushMessage(token, Title, videoBody,
                    new Dictionary<string, string> { ["type"] = "video", ["videoId"] = video.VideoId }));

            // 2. This video may have been the last one an audience report was waiting for.
            if (!string.IsNullOrEmpty(video.Owner))
            {
                var account = await store.GetAsync<AccountDoc>(Collections.Accounts, video.Owner, ct);
                var request = account?.AudienceReportRequest;
                if (request is { NotifyTokens.Count: > 0 } && request.VideoIds.Contains(video.VideoId))
                {
                    var status = await lookups.AudienceReportStatusAsync(video.Owner, ct); // creates the report once complete
                    var body = status?.Report?.AudienceShortfall is null
                        ? $"Your audience report for @{video.Owner} is ready."
                        : $"Your audience report for @{video.Owner} is done, but there weren't enough comments to rate the audience.";
                    if (status?.Status == ScoreStatus.Complete)
                        foreach (var token in await TakeAudienceTokensAsync(video.Owner, ct))
                            messages.Add(new PushMessage(token, Title, body,
                                new Dictionary<string, string> { ["type"] = "audience", ["username"] = video.Owner }));
                }
            }

            if (messages.Count == 0) return;
            var dead = await push.SendAsync(messages, ct);
            if (dead.Count > 0) log.LogInformation("{Count} push token(s) are no longer registered and were dropped.", dead.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Sending the ready notification for video {VideoId} failed.", video.VideoId);
        }
    }

    private async Task<List<string>> TakeVideoTokensAsync(string videoId, CancellationToken ct)
    {
        var existing = await store.GetAsync<VideoDoc>(Collections.Videos, videoId, ct);
        if (existing is not { NotifyTokens.Count: > 0 }) return [];
        List<string> taken = [];
        await store.UpdateAsync<VideoDoc>(Collections.Videos, videoId, doc =>
        {
            taken = doc!.NotifyTokens;
            doc.NotifyTokens = [];
            return doc;
        }, ct);
        return taken;
    }

    private async Task<List<string>> TakeAudienceTokensAsync(string username, CancellationToken ct)
    {
        var existing = await store.GetAsync<AccountDoc>(Collections.Accounts, username, ct);
        if (existing?.AudienceReportRequest is not { NotifyTokens.Count: > 0 }) return [];
        List<string> taken = [];
        await store.UpdateAsync<AccountDoc>(Collections.Accounts, username, doc =>
        {
            if (doc!.AudienceReportRequest is { } r)
            {
                taken = r.NotifyTokens;
                r.NotifyTokens = [];
            }
            return doc;
        }, ct);
        return taken;
    }
}
