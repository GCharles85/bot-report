using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using BotReport.Api.Notifications;
using BotReport.Api.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BotReport.Tests;

/// <summary>Stands in for Expo's push service: records what would have been sent.</summary>
public sealed class FakePushSender : IPushSender
{
    public ConcurrentQueue<PushMessage> Sent { get; } = new();
    /// <summary>Tokens to report back as "DeviceNotRegistered".</summary>
    public HashSet<string> Unregistered { get; } = [];

    public Task<IReadOnlyCollection<string>> SendAsync(IReadOnlyList<PushMessage> messages, CancellationToken ct = default)
    {
        foreach (var m in messages) Sent.Enqueue(m);
        IReadOnlyCollection<string> dead = messages.Select(m => m.To).Where(Unregistered.Contains).ToList();
        return Task.FromResult(dead);
    }

    /// <summary>Waits until at least <paramref name="count"/> notifications were sent (the queue runs in the background).</summary>
    public async Task<List<PushMessage>> WaitForAsync(int count, int timeoutMs = 30_000)
    {
        for (var waited = 0; Sent.Count < count && waited < timeoutMs; waited += 50) await Task.Delay(50);
        return Sent.ToList();
    }
}

/// <summary>
/// Notifications when a report is ready (docs/01 → Notifications). The API runs over mock data with a
/// fake push sender, so these check what would be sent, to whom, and how often, without a phone.
/// </summary>
public class NotificationTests
{
    private const string Phone = "ExponentPushToken[test-phone-0000000001]";
    private const string RedVideo = "7993000000001000003"; // demo_red_creator's video in the mock data
    private const string RedVideoLink = "https://www.tiktok.com/@demo_red_creator/video/" + RedVideo;

    // A little latency on the mock data source keeps the work "updating" long enough for the app to close.
    private static ApiHost SlowHost() => new(("MockSearchApi:LatencyMs", "20"));

    private static MultipartFormDataContent LinkWithToken(string token) => new()
    {
        { new StringContent(RedVideoLink), "link" },
        { new StringContent(token), "pushToken" },
    };

    // ---------------------------------------------------------------- end to end, through the API

    [Fact]
    public async Task VideoCheck_AppClosed_NotifiesOnce_WithoutTheRating()
    {
        using var host = SlowHost();
        var first = await host.LookupVideoAsync(LinkWithToken(Phone));
        Assert.Equal("updating", first["status"]!.GetValue<string>());
        // The app is "closed": nobody polls. The background queue finishes the video and notifies.

        var sent = await host.Push.WaitForAsync(1);
        var message = Assert.Single(sent);
        Assert.Equal(Phone, message.To);
        Assert.Equal("Your video check is ready.", message.Body);
        Assert.Equal("video", message.Data["type"]);
        Assert.Equal(RedVideo, message.Data["videoId"]);
        Assert.DoesNotContain("red", message.Body, StringComparison.OrdinalIgnoreCase); // no rating on the lock screen

        await Task.Delay(500);
        Assert.Single(host.Push.Sent); // never twice
        var video = await host.Services.GetRequiredService<IDocumentStore>().GetAsync<VideoDoc>(Collections.Videos, RedVideo);
        Assert.Empty(video!.NotifyTokens); // the token is deleted once used
    }

    [Fact]
    public async Task VideoCheck_TooFewComments_NotificationSaysSo()
    {
        using var host = new ApiHost(("MockSearchApi:LatencyMs", "20"), ("Scoring:MinScoredCommenters", "1000"));
        await host.LookupVideoAsync(LinkWithToken(Phone));

        var message = Assert.Single(await host.Push.WaitForAsync(1));
        Assert.Equal("Your video check is done, but the video doesn't have enough comments to rate.", message.Body);
    }

    [Fact]
    public async Task AudienceReport_TooFewRatedVideos_NotificationSaysSo()
    {
        using var host = new ApiHost(("MockSearchApi:LatencyMs", "20"), ("Scoring:MinVideosForAudience", "11"));
        await host.Client.PostAsJsonAsync("/api/accounts/demo_red_creator/audience-report", new { pushToken = Phone });

        await host.Push.WaitForAsync(1, timeoutMs: 60_000);
        var message = Assert.Single(host.Push.Sent, m => m.Data["type"] == "audience");
        Assert.Equal("Your audience report for @demo_red_creator is done, but there weren't enough comments to rate the audience.", message.Body);
    }

    [Fact]
    public async Task AudienceReport_AppClosed_NotifiesOnce_WhenTheWholeReportIsReady()
    {
        using var host = SlowHost();
        var start = await host.Client.PostAsJsonAsync("/api/accounts/demo_red_creator/audience-report", new { pushToken = Phone });
        Assert.Equal(HttpStatusCode.Accepted, start.StatusCode); // still checking commenters

        var sent = await host.Push.WaitForAsync(1, timeoutMs: 60_000);
        var message = Assert.Single(sent, m => m.Data["type"] == "audience");
        Assert.Equal(Phone, message.To);
        Assert.Equal("Your audience report for @demo_red_creator is ready.", message.Body);
        Assert.Equal("demo_red_creator", message.Data["username"]);

        // When the notification is sent, the report already exists: tapping it opens a finished report.
        var status = await host.Json(await host.Client.GetAsync("/api/accounts/demo_red_creator/audience-report"));
        Assert.Equal("complete", status["status"]!.GetValue<string>());
        Assert.NotNull(status["report"]);

        await Task.Delay(500);
        Assert.Single(host.Push.Sent, m => m.Data["type"] == "audience"); // never twice
    }

    [Fact]
    public async Task NoToken_NoNotification()
    {
        using var host = SlowHost();
        await host.LookupVideoAsync(ApiHost.LinkForm(RedVideoLink));
        await host.WaitForVideoAsync(RedVideo);
        await Task.Delay(300);
        Assert.Empty(host.Push.Sent);
    }

    [Fact]
    public async Task InvalidToken_IsIgnored()
    {
        using var host = SlowHost();
        await host.LookupVideoAsync(LinkWithToken("not-a-push-token"));
        var video = await host.Services.GetRequiredService<IDocumentStore>().GetAsync<VideoDoc>(Collections.Videos, RedVideo);
        Assert.Empty(video!.NotifyTokens);
    }

    // ---------------------------------------------------------------- the notifier on its own

    /// <summary>A finished video with a phone waiting on it, written straight to the store.</summary>
    private static async Task<(ApiHost Host, ReportNotifier Notifier, IDocumentStore Store)> FinishedVideoWaitingOnPhone(params string[] tokens)
    {
        var host = new ApiHost();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        await store.PutAsync(Collections.Videos, "7000000000000000001", new VideoDoc
        {
            VideoId = "7000000000000000001",
            Owner = "demo_nobody",
            NotifyTokens = [.. tokens],
            Score = new VideoScore { Status = ScoreStatus.Complete, Rating = Rating.Green },
        });
        return (host, host.Services.GetRequiredService<ReportNotifier>(), store);
    }

    [Fact]
    public async Task Notifier_CalledTwice_SendsOnce()
    {
        var (host, notifier, store) = await FinishedVideoWaitingOnPhone(Phone);
        using var _ = host;
        var video = (await store.GetAsync<VideoDoc>(Collections.Videos, "7000000000000000001"))!;

        await notifier.OnVideoCompleteAsync(video);
        await notifier.OnVideoCompleteAsync(video); // e.g. a restart rescoring it again

        Assert.Single(host.Push.Sent);
    }

    [Fact]
    public async Task AppAlreadySawTheResult_NoNotification()
    {
        var (host, notifier, store) = await FinishedVideoWaitingOnPhone(Phone);
        using var _ = host;

        // The app was open and polled the finished video: GET /api/videos/{id} clears the waiting phones.
        await host.Client.GetAsync("/api/videos/7000000000000000001");
        await notifier.OnVideoCompleteAsync((await store.GetAsync<VideoDoc>(Collections.Videos, "7000000000000000001"))!);

        Assert.Empty(host.Push.Sent);
    }

    [Fact]
    public async Task UninstalledApp_TokenIsDropped_AndNothingBreaks()
    {
        var (host, notifier, store) = await FinishedVideoWaitingOnPhone(Phone, "ExponentPushToken[test-phone-0000000002]");
        using var _ = host;
        host.Push.Unregistered.Add(Phone);

        await notifier.OnVideoCompleteAsync((await store.GetAsync<VideoDoc>(Collections.Videos, "7000000000000000001"))!);

        Assert.Equal(2, host.Push.Sent.Count); // both phones were tried
        Assert.Empty((await store.GetAsync<VideoDoc>(Collections.Videos, "7000000000000000001"))!.NotifyTokens);
    }

    [Theory]
    [InlineData("ExponentPushToken[xxxxxxxxxxxxxxxxxxxxxx]", true)]
    [InlineData("ExpoPushToken[xxxxxxxxxxxxxxxxxxxxxx]", true)]
    [InlineData("ExponentPushToken[]", false)]
    [InlineData("fcm-device-token-abc", false)]
    [InlineData("ExponentPushToken[abc def ghi jkl mno]", false)]
    [InlineData("", false)]
    public void PushTokenFormat(string token, bool valid) => Assert.Equal(valid, PushTokens.IsValid(token));

    [Fact]
    public void AtMostFivePhonesPerReport_NewestKept()
    {
        var tokens = new List<string>();
        for (var i = 1; i <= 7; i++) PushTokens.Add(tokens, $"ExponentPushToken[phone-{i:0000000000}]");
        PushTokens.Add(tokens, "ExponentPushToken[phone-0000000007]"); // the same phone again: no duplicate
        Assert.Equal(5, tokens.Count);
        Assert.Equal("ExponentPushToken[phone-0000000003]", tokens[0]);
    }
}

/// <summary>The real sender, against a fake network: what goes over the wire to Expo, and how answers are read.</summary>
public class ExpoPushSenderTests
{
    private sealed class FakeExpo(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }
        public string? Authorization { get; private set; }
        public string? Url { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri!.ToString();
            Authorization = request.Headers.Authorization?.ToString();
            RequestBody = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private sealed class Monitor(PushOptions value) : IOptionsMonitor<PushOptions>
    {
        public PushOptions CurrentValue => value;
        public PushOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<PushOptions, string?> listener) => null;
    }

    private static readonly PushMessage[] TwoPhones =
    [
        new("ExponentPushToken[phone-a-000000000]", "Bot Report", "Your video check is ready.", new Dictionary<string, string> { ["type"] = "video", ["videoId"] = "1" }),
        new("ExponentPushToken[phone-b-000000000]", "Bot Report", "Your video check is ready.", new Dictionary<string, string> { ["type"] = "video", ["videoId"] = "1" }),
    ];

    [Fact]
    public async Task SendsExpoFormat_AndReportsUnregisteredPhones()
    {
        var net = new FakeExpo(HttpStatusCode.OK, """
            { "data": [ { "status": "ok", "id": "a" },
                        { "status": "error", "message": "not registered", "details": { "error": "DeviceNotRegistered" } } ] }
            """);
        using var sender = new ExpoPushSender(net, new Monitor(new PushOptions()), NullLogger<ExpoPushSender>.Instance);

        var dead = await sender.SendAsync(TwoPhones);

        Assert.Equal(["ExponentPushToken[phone-b-000000000]"], dead);
        Assert.Equal("https://exp.host/--/api/v2/push/send", net.Url);
        var sent = JsonNode.Parse(net.RequestBody!)!.AsArray();
        Assert.Equal(2, sent.Count);
        Assert.Equal("ExponentPushToken[phone-a-000000000]", sent[0]!["to"]!.GetValue<string>());
        Assert.Equal("reports", sent[0]!["channelId"]!.GetValue<string>()); // the channel the app creates
        Assert.Equal("1", sent[0]!["data"]!["videoId"]!.GetValue<string>());
        Assert.Null(net.Authorization); // no access token configured → no header
    }

    [Fact]
    public async Task AccessToken_GoesInTheHeader()
    {
        var net = new FakeExpo(HttpStatusCode.OK, """{ "data": [ { "status": "ok" }, { "status": "ok" } ] }""");
        using var sender = new ExpoPushSender(net, new Monitor(new PushOptions { ExpoAccessToken = "test-access-token" }), NullLogger<ExpoPushSender>.Instance);
        await sender.SendAsync(TwoPhones);
        Assert.Equal("Bearer test-access-token", net.Authorization);
    }

    [Fact]
    public async Task ExpoDown_IsLoggedNotThrown()
    {
        var net = new FakeExpo(HttpStatusCode.InternalServerError, """{ "errors": [ { "code": "INTERNAL", "message": "oops" } ] }""");
        using var sender = new ExpoPushSender(net, new Monitor(new PushOptions()), NullLogger<ExpoPushSender>.Instance);
        Assert.Empty(await sender.SendAsync(TwoPhones));
    }

    [Fact]
    public async Task Disabled_SendsNothing()
    {
        var net = new FakeExpo(HttpStatusCode.OK, "{}");
        using var sender = new ExpoPushSender(net, new Monitor(new PushOptions { Enabled = false }), NullLogger<ExpoPushSender>.Instance);
        await sender.SendAsync(TwoPhones);
        Assert.Null(net.Url);
    }
}
