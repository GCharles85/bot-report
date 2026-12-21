using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotReport.Api;
using BotReport.Api.Storage;
using BotReport.MockData;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BotReport.Tests;

/// <summary>Fixed clock: the mock data is generated for 2026-12-09, so ages and freshness never drift.</summary>
public sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>A running API over freshly generated mock data and an empty doc store.</summary>
public sealed class ApiHost : IDisposable
{
    public static readonly DateTimeOffset Now = new(2026, 12, 9, 18, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "botreport-api-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    public string DocStore => Path.Combine(_root, "docstore");
    public string SampleUploads => Path.Combine(_root, "sample-uploads");
    /// <summary>The generated SearchApi responses; a test may edit them before its first request.</summary>
    public string MockRoot => Path.Combine(_root, "searchapi-mock");
    public HttpClient Client { get; }
    /// <summary>Every notification the API "sent". Tests never reach Expo's real push service.</summary>
    public FakePushSender Push { get; } = new();
    public IServiceProvider Services => _factory.Services;

    /// <param name="settings">Extra configuration, e.g. ("Budget:BackgroundGuard", "0").</param>
    public ApiHost(params (string Key, string Value)[] settings)
    {
        Generator.Generate(Path.Combine(_root, "searchapi-mock"), DateOnly.FromDateTime(Now.UtcDateTime));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("DocStore:Root", DocStore);
            b.UseSetting("MockSearchApi:Root", Path.Combine(_root, "searchapi-mock"));
            b.UseSetting("MockSearchApi:LatencyMs", "0");
            b.UseSetting("Reports:PublicBaseUrl", "http://test.local");
            b.UseSetting("Logging:File:Path", ""); // tests don't write the dev log file
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            b.ConfigureServices(s =>
            {
                s.Replace(ServiceDescriptor.Singleton<TimeProvider>(new FixedTime(Now)));
                s.Replace(ServiceDescriptor.Singleton<BotReport.Api.Notifications.IPushSender>(Push));
            });
        });
        Client = _factory.CreateClient();
    }

    public void Dispose()
    {
        Client.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    public async Task<JsonObject> Json(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

    public async Task<JsonObject> LookupVideoAsync(MultipartFormDataContent form, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await Client.PostAsync("/api/videos/lookup", form);
        Assert.Equal(expected, response.StatusCode);
        return await Json(response);
    }

    /// <summary>Polls GET /api/videos/{id} until the score is complete.</summary>
    public async Task<JsonObject> WaitForVideoAsync(string videoId)
    {
        for (var i = 0; i < 300; i++)
        {
            var body = await Json(await Client.GetAsync($"/api/videos/{videoId}"));
            if (body["status"]!.GetValue<string>() == "complete") return body;
            await Task.Delay(100);
        }
        throw new TimeoutException($"Video {videoId} never completed.");
    }

    public async Task<JsonObject> WaitForAudienceReportAsync(string username)
    {
        for (var i = 0; i < 600; i++)
        {
            var response = await Client.GetAsync($"/api/accounts/{username}/audience-report");
            if (response.StatusCode == HttpStatusCode.OK) return await Json(response);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            await Task.Delay(100);
        }
        throw new TimeoutException($"Audience report for {username} never completed.");
    }

    public static MultipartFormDataContent LinkForm(string link) => new() { { new StringContent(link), "link" } };

    /// <summary>Every account's stored score + associations, for idempotency checks.</summary>
    public string SnapshotAccounts()
    {
        var dir = Path.Combine(DocStore, "accounts");
        return string.Join("\n", Directory.GetFiles(dir).Order().Select(f =>
        {
            var doc = JsonSerializer.Deserialize<AccountDoc>(File.ReadAllText(f), BotReport.Api.Json.Store)!;
            return $"{doc.Username}|{doc.Score?.Score}|{doc.Score?.Rating}|{doc.Comments.Count}|" +
                   string.Join(",", doc.VideoAssociations.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value.BotShare}")) + "|" +
                   string.Join(",", doc.AudienceAssociations.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value.BotShare}"));
        }));
    }
}

public class AccountLookupApiTests
{
    [Fact]
    public async Task GreenCreator_GetsAccountScoreAndShareableReport()
    {
        using var host = new ApiHost();
        var response = await host.Client.PostAsJsonAsync("/api/accounts/lookup", new { username = "@demo_green_creator" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await host.Json(response);

        Assert.Equal("demo_green_creator", body["username"]!.GetValue<string>());
        Assert.Equal("green", body["account"]!["rating"]!.GetValue<string>());
        Assert.Null(body["audience"]); // account lookups never compute an audience score
        Assert.Empty(body["videos"]!.AsArray());
        Assert.True(body["canRequestAudienceReport"]!.GetValue<bool>());

        var id = body["id"]!.GetValue<string>();
        Assert.Equal($"http://test.local/r/{id}", body["url"]!.GetValue<string>());
        var html = await host.Client.GetAsync($"/r/{id}");
        Assert.Equal(HttpStatusCode.OK, html.StatusCode);
        Assert.Contains("@demo_green_creator", await html.Content.ReadAsStringAsync());

        var csv = await host.Client.GetAsync($"/api/reports/{id}.csv");
        Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
        Assert.StartsWith("video_id,video_url", await csv.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SpamBotAccount_IsRedOnceItsCommentsAreSeen()
    {
        using var host = new ApiHost();
        // Looking up a red video stores the bots' comments; then a bot looked up directly is red.
        var video = await host.LookupVideoAsync(ApiHost.LinkForm("https://vm.tiktok.com/ZMdemoRed1/"));
        await host.WaitForVideoAsync(video["videoId"]!.GetValue<string>());

        var accounts = Directory.GetFiles(Path.Combine(host.DocStore, "accounts"))
            .Select(f => JsonSerializer.Deserialize<AccountDoc>(File.ReadAllText(f), Json.Store)!)
            .Where(a => a.Username.StartsWith("demo_user") && a.Comments.Count >= 3)
            .ToList();
        Assert.NotEmpty(accounts);
        foreach (var bot in accounts)
        {
            var body = await host.Json(await host.Client.PostAsJsonAsync("/api/accounts/lookup", new { username = bot.Username }));
            Assert.Equal("red", body["account"]!["rating"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task UnknownAccount_Is404_AndBadUsername_Is400()
    {
        using var host = new ApiHost();
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.PostAsJsonAsync("/api/accounts/lookup", new { username = "demo_nobody" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsJsonAsync("/api/accounts/lookup", new { username = "../etc/passwd" })).StatusCode);
    }

    [Fact]
    public async Task PrivateAccount_CannotRequestAudienceReport()
    {
        using var host = new ApiHost();
        var body = await host.Json(await host.Client.PostAsJsonAsync("/api/accounts/lookup", new { username = "demo_private_creator" }));
        Assert.False(body["canRequestAudienceReport"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsync("/api/accounts/demo_private_creator/audience-report", null)).StatusCode);
    }
}

public class AudienceReportApiTests
{
    [Theory]
    [InlineData("demo_green_creator", "green")]
    [InlineData("demo_yellow_creator", "yellow")]
    [InlineData("demo_red_creator", "red")]
    public async Task AudienceReport_LandsOnThePagesColour(string page, string expected)
    {
        using var host = new ApiHost();
        var start = await host.Client.PostAsync($"/api/accounts/{page}/audience-report", null);
        Assert.Contains(start.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Accepted });

        var started = await host.Json(start);
        Assert.InRange(started["commentersChecked"]!.GetValue<int>(), 0, started["commentersTotal"]!.GetValue<int>());

        var status = await host.WaitForAudienceReportAsync(page);
        Assert.Equal(10, status["videosTotal"]!.GetValue<int>());
        Assert.True(status["commentersTotal"]!.GetValue<int>() > 0);
        Assert.Equal(status["commentersTotal"]!.GetValue<int>(), status["commentersChecked"]!.GetValue<int>());
        var report = status["report"]!;
        Assert.Equal(expected, report["audience"]!["rating"]!.GetValue<string>());
        Assert.Equal(10, report["videos"]!.AsArray().Count);

        var csv = await (await host.Client.GetAsync($"/api/reports/{report["id"]!.GetValue<string>()}.csv")).Content.ReadAsStringAsync();
        Assert.Equal(11, csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length); // header + 10 videos
    }

    [Fact]
    public async Task VideosWithTooFewComments_AreSkipped_AndReplacedByOthers()
    {
        using var host = new ApiHost();
        // The two most popular videos now say they have 0 and 2 comments (a video needs 10 to be rated).
        var listFile = Path.Combine(host.MockRoot, "tiktok_profile_videos", "demo_green_creator.popular.json");
        var list = JsonNode.Parse(File.ReadAllText(listFile))!;
        var videos = list["videos"]!.AsArray();
        var skipped = new[] { videos[0]!["id"]!.GetValue<string>(), videos[1]!["id"]!.GetValue<string>() };
        videos[0]!["comments"] = 0;
        videos[1]!["comments"] = 2;
        File.WriteAllText(listFile, list.ToJsonString());

        await host.Client.PostAsync("/api/accounts/demo_green_creator/audience-report", null);
        var status = await host.WaitForAudienceReportAsync("demo_green_creator");

        Assert.Equal(10, status["videosTotal"]!.GetValue<int>()); // topped up from the account's other videos
        var reported = status["report"]!["videos"]!.AsArray().Select(v => v!["videoId"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain(skipped[0], reported);
        Assert.DoesNotContain(skipped[1], reported);
        foreach (var id in skipped) // no comments search was spent on them
        {
            var doc = JsonSerializer.Deserialize<VideoDoc>(File.ReadAllText(Path.Combine(host.DocStore, "videos", id + ".json")), BotReport.Api.Json.Store)!;
            Assert.Null(doc.CommentsFetchedAt);
        }
    }

    [Fact]
    public async Task NotEnoughRatedVideos_ReportSaysSo_InsteadOfLookingUnstarted()
    {
        using var host = new ApiHost(("Scoring:MinVideosForAudience", "11")); // more than a report checks
        await host.Client.PostAsync("/api/accounts/demo_green_creator/audience-report", null);
        var report = (await host.WaitForAudienceReportAsync("demo_green_creator"))["report"]!;

        Assert.Null(report["audience"]);
        var shortfall = report["audienceShortfall"]!;
        Assert.Equal(10, shortfall["videosChecked"]!.GetValue<int>());
        Assert.Equal(11, shortfall["videosNeeded"]!.GetValue<int>());

        // Looking the account up again later still explains it.
        var lookup = await host.Json(await host.Client.PostAsJsonAsync("/api/accounts/lookup", new { username = "demo_green_creator" }));
        Assert.Equal(10, lookup["audienceShortfall"]!["videosChecked"]!.GetValue<int>());
    }

    [Fact]
    public async Task NoVideoHasEnoughComments_FailsClearly_WithoutSearchingComments()
    {
        using var host = new ApiHost();
        foreach (var sort in new[] { "popular", "latest" })
        {
            var file = Path.Combine(host.MockRoot, "tiktok_profile_videos", $"demo_green_creator.{sort}.json");
            var list = JsonNode.Parse(File.ReadAllText(file))!;
            foreach (var v in list["videos"]!.AsArray()) v!["comments"] = 1;
            File.WriteAllText(file, list.ToJsonString());
        }

        var response = await host.Client.PostAsync("/api/accounts/demo_green_creator/audience-report", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("enough comments", (await response.Content.ReadAsStringAsync()));
    }
}

public class RateLimitTests
{
    private static ApiHost Limited() => new(
        ("RateLimits:Enabled", "true"), ("RateLimits:AccountLookupsPerHour", "2"), ("RateLimits:PerIpMultiplier", "2"));

    private static async Task<HttpResponseMessage> Lookup(ApiHost host, string? clientId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/accounts/lookup")
        {
            Content = JsonContent.Create(new { username = "demo_green_creator" }),
        };
        if (clientId is not null) request.Headers.Add("X-Client-Id", clientId);
        return await host.Client.SendAsync(request);
    }

    [Fact]
    public async Task OverTheLimit_Gets429_WithAPlainMessage()
    {
        using var host = Limited();
        Assert.Equal(HttpStatusCode.OK, (await Lookup(host, "phone-aaaaaaaa")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Lookup(host, "phone-aaaaaaaa")).StatusCode);

        var third = await Lookup(host, "phone-aaaaaaaa");
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        var body = await host.Json(third);
        Assert.Equal("rateLimited", body["reason"]!.GetValue<string>());
        Assert.Contains("try again", body["error"]!.GetValue<string>());
        Assert.True(third.Headers.RetryAfter is not null);
    }

    [Fact]
    public async Task PhonesSharingAnIp_EachGetTheirOwnAllowance_UpToTheIpCeiling()
    {
        using var host = Limited(); // 2 per phone, 4 per IP
        Assert.Equal(HttpStatusCode.OK, (await Lookup(host, "phone-aaaaaaaa")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Lookup(host, "phone-aaaaaaaa")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Lookup(host, "phone-bbbbbbbb")).StatusCode); // another phone, same IP
        Assert.Equal(HttpStatusCode.OK, (await Lookup(host, "phone-bbbbbbbb")).StatusCode);
        // A fifth "phone" on the same IP: the IP ceiling stops one machine posing as many phones.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Lookup(host, "phone-cccccccc")).StatusCode);
    }

    [Fact]
    public async Task StatusPolls_AreNeverLimited()
    {
        using var host = Limited();
        await host.Client.PostAsync("/api/accounts/demo_green_creator/audience-report", null);
        for (var i = 0; i < 20; i++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests,
                (await host.Client.GetAsync("/api/accounts/demo_green_creator/audience-report")).StatusCode);
    }

    [Theory]
    [InlineData("2026-12-21T08:30:00Z", 9, "2026-12-21T09:00:00Z")] // later today
    [InlineData("2026-12-21T09:00:00Z", 9, "2026-12-22T09:00:00Z")] // exactly now: next is tomorrow
    [InlineData("2026-12-31T23:59:00Z", 9, "2027-01-01T09:00:00Z")] // across the year
    public void DailyRecompute_NextRun(string now, int hour, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected), BotReport.Api.Lookups.DailyRecomputeService.NextRun(DateTimeOffset.Parse(now), hour));
}

public class PrivacyPolicyTests
{
    [Fact]
    public async Task PrivacyPage_IsServed_WithTheContactAddress()
    {
        using var host = new ApiHost();
        var response = await host.Client.GetAsync("/privacy");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType!.MediaType);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("<h1>Privacy Policy</h1>", html);
        Assert.Contains("privacy@botreport.app", html);
    }
}

public class VideoLookupApiTests
{
    [Fact]
    public async Task FullLink_GoesFromUpdatingToComplete()
    {
        using var host = new ApiHost();
        var first = await host.LookupVideoAsync(ApiHost.LinkForm("https://www.tiktok.com/@demo_red_creator/video/7993000000001000003"));
        Assert.Equal("link", first["matchedBy"]!.GetValue<string>());
        Assert.InRange(first["commentersChecked"]!.GetValue<int>(), 0, first["commentersTotal"]!.GetValue<int>());
        var done = await host.WaitForVideoAsync("7993000000001000003");
        Assert.Equal("red", done["rating"]!.GetValue<string>());
        Assert.Equal(0, done["pendingCommenters"]!.GetValue<int>());
        Assert.True(done["commentersTotal"]!.GetValue<int>() > 0);
        Assert.Equal(done["commentersTotal"]!.GetValue<int>(), done["commentersChecked"]!.GetValue<int>());
    }

    [Fact]
    public async Task TestCommenterSample_ChecksFewerCommenters_AndStillRates()
    {
        using var host = new ApiHost(("SearchApi:TestCommenterSample", "5"));
        await host.LookupVideoAsync(ApiHost.LinkForm("https://www.tiktok.com/@demo_red_creator/video/7993000000001000003"));
        var done = await host.WaitForVideoAsync("7993000000001000003");
        Assert.Equal(5, done["commentersTotal"]!.GetValue<int>());
        Assert.NotEqual("unknown", done["rating"]!.GetValue<string>()); // the minimum drops with the sample
    }

    [Fact]
    public async Task CommentersWeCantPull_CountAsChecked_SoTheVideoStillFinishes()
    {
        // No background budget: every commenter's profile pull fails (as when SearchApi runs out of searches).
        using var host = new ApiHost(("Budget:BackgroundGuard", "0"), ("Budget:UserBudget", "1000"));
        await host.LookupVideoAsync(ApiHost.LinkForm("https://www.tiktok.com/@demo_red_creator/video/7993000000001000003"));
        var done = await host.WaitForVideoAsync("7993000000001000003");
        Assert.Equal("unknown", done["rating"]!.GetValue<string>()); // nobody could be rated
        Assert.Equal(done["commentersTotal"]!.GetValue<int>(), done["commentersChecked"]!.GetValue<int>());
    }

    [Fact]
    public async Task ShortLink_IsResolvedThroughTikTokVideo()
    {
        using var host = new ApiHost();
        var body = await host.LookupVideoAsync(ApiHost.LinkForm("https://vm.tiktok.com/ZMdemoGreen1/"));
        Assert.Equal("demo_green_creator", body["owner"]!.GetValue<string>());
        var done = await host.WaitForVideoAsync(body["videoId"]!.GetValue<string>());
        Assert.Equal("green", done["rating"]!.GetValue<string>());
    }

    [Fact]
    public async Task InvalidLink_Is400()
    {
        using var host = new ApiHost();
        var body = await host.LookupVideoAsync(ApiHost.LinkForm("https://example.com/not-tiktok"), HttpStatusCode.BadRequest);
        Assert.Equal("invalidLink", body["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task LookingUpTheSameVideoTwice_ChangesNothing()
    {
        using var host = new ApiHost();
        var form = () => ApiHost.LinkForm("https://www.tiktok.com/@demo_red_creator/video/7993000000001000003");
        await host.LookupVideoAsync(form());
        await host.WaitForVideoAsync("7993000000001000003");
        var before = host.SnapshotAccounts();

        await host.LookupVideoAsync(form());
        await host.WaitForVideoAsync("7993000000001000003");
        Assert.Equal(before, host.SnapshotAccounts());
    }

    [Fact]
    public async Task FileWithIdInName_MatchesByFilename()
    {
        using var host = new ApiHost();
        var file = Directory.GetFiles(host.SampleUploads, "demo_red_creator_*.mp4").Single();
        var body = await host.LookupVideoAsync(FileForm(file, "demo_red_creator"));
        Assert.Equal("filename", body["matchedBy"]!.GetValue<string>());
    }

    [Fact]
    public async Task FileWithoutId_OffersBackupOptions()
    {
        using var host = new ApiHost();
        var body = await host.LookupVideoAsync(FileForm(Path.Combine(host.SampleUploads, "my_saved_tiktok.mp4"), "demo_green_creator"),
            (HttpStatusCode)422);
        Assert.Equal("noIdInFilename", body["reason"]!.GetValue<string>());
        Assert.Contains("link", body["options"]!.AsArray().Select(o => o!.GetValue<string>()));
    }

    [Fact]
    public async Task FileWithoutId_PlusComments_MatchesByComments()
    {
        using var host = new ApiHost();
        var readme = await File.ReadAllLinesAsync(Path.Combine(host.SampleUploads, "README.md"));
        var comments = readme.Where(l => l.StartsWith("  - `")).Select(l => l.Trim()[3..^1]).ToList();
        var form = FileForm(Path.Combine(host.SampleUploads, "my_saved_tiktok.mp4"), "demo_green_creator");
        foreach (var c in comments) form.Add(new StringContent(c), "comments");

        var body = await host.LookupVideoAsync(form);
        Assert.Equal("comments", body["matchedBy"]!.GetValue<string>());
    }

    [Fact]
    public async Task FileWithoutUsername_Is400()
    {
        using var host = new ApiHost();
        var body = await host.LookupVideoAsync(FileForm(Path.Combine(host.SampleUploads, "my_saved_tiktok.mp4"), ""), HttpStatusCode.BadRequest);
        Assert.Equal("usernameRequired", body["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task FileNameAndDurationOnly_NoVideoBytes_MatchesByFilename()
    {
        using var host = new ApiHost();
        var form = new MultipartFormDataContent
        {
            { new StringContent("demo_red_creator_7993000000002000006.mp4"), "fileName" },
            { new StringContent("14"), "durationSeconds" },
            { new StringContent("demo_red_creator"), "username" },
        };
        var body = await host.LookupVideoAsync(form);
        Assert.Equal("filename", body["matchedBy"]!.GetValue<string>());
        Assert.Equal("7993000000002000006", body["videoId"]!.GetValue<string>());
    }

    [Fact]
    public async Task NameAndDurationWithoutId_PlusComments_MatchesByComments()
    {
        using var host = new ApiHost();
        var readme = await File.ReadAllLinesAsync(Path.Combine(host.SampleUploads, "README.md"));
        var form = new MultipartFormDataContent
        {
            { new StringContent("my_saved_tiktok.mp4"), "fileName" },
            { new StringContent("demo_green_creator"), "username" },
        };
        using (var stream = File.OpenRead(Path.Combine(host.SampleUploads, "my_saved_tiktok.mp4")))
            form.Add(new StringContent(BotReport.Api.VideoMatching.Mp4Duration.TryReadSeconds(stream)!.Value
                .ToString(System.Globalization.CultureInfo.InvariantCulture)), "durationSeconds");
        foreach (var c in readme.Where(l => l.StartsWith("  - `")).Select(l => l.Trim()[3..^1])) form.Add(new StringContent(c), "comments");

        var body = await host.LookupVideoAsync(form);
        Assert.Equal("comments", body["matchedBy"]!.GetValue<string>());
    }

    private static MultipartFormDataContent FileForm(string path, string username)
    {
        var file = new ByteArrayContent(File.ReadAllBytes(path));
        file.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        return new MultipartFormDataContent { { file, "file", Path.GetFileName(path) }, { new StringContent(username), "username" } };
    }
}

public class ExportApiTests
{
    // Hand-made payload in the shape the app extracts on the phone. Fake values only.
    private static object Payload() => new
    {
        userName = "demo_fan_maya",
        followerCount = 57,
        followingCount = 340,
        postsCount = 12,
        comments = new[]
        {
            new { date = "2026-05-01 00:00:33 UTC", text = "this made my whole day", videoId = (string?)"7991000000001000003" },
            new { date = "2026-05-02 10:11:12 UTC", text = "the editing is so clean", videoId = (string?)"7991000000002000006" },
            new { date = "2026-05-03 09:00:00 UTC", text = "please do a part two", videoId = (string?)null },
        },
    };

    [Fact]
    public async Task Export_ReturnsOwnRating_AndReuploadIsIdempotent()
    {
        using var host = new ApiHost();
        var first = await host.Json(await host.Client.PostAsJsonAsync("/api/exports/tiktok", Payload()));
        Assert.Equal("demo_fan_maya", first["username"]!.GetValue<string>());
        Assert.Equal(3, first["commentsStored"]!.GetValue<int>());
        Assert.Equal("green", first["account"]!["rating"]!.GetValue<string>());
        Assert.Equal("high", first["account"]!["confidence"]!.GetValue<string>());

        var second = await host.Json(await host.Client.PostAsJsonAsync("/api/exports/tiktok", Payload()));
        Assert.Equal(3, second["commentsStored"]!.GetValue<int>());
        Assert.Equal(first["account"]!["score"]!.ToJsonString(), second["account"]!["score"]!.ToJsonString());
    }

    [Fact]
    public async Task Export_WithoutUsername_Is400()
    {
        using var host = new ApiHost();
        var response = await host.Client.PostAsJsonAsync("/api/exports/tiktok", new { userName = "", comments = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
