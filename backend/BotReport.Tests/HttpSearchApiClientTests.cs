using System.Net;
using BotReport.Api.SearchApi;
using BotReport.Api.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BotReport.Tests;

/// <summary>
/// The live client against a fake network: no credits spent. Response bodies are synthetic, shaped like
/// SearchApi's real ones (fictional usernames only).
/// </summary>
public sealed class HttpSearchApiClientTests : IDisposable
{
    private const string Key = "test-key-123";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "botreport-http-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHandler _net = new();
    private readonly Budget _budget;

    public HttpSearchApiClientTests()
    {
        _budget = new Budget(new JsonFileDocumentStore(Path.Combine(_dir, "store")), new StaticMonitor<BudgetOptions>(new BudgetOptions()), TimeProvider.System);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private HttpSearchApiClient Client(bool record = false) => new(_net,
        new SearchApiOptions { ApiKey = Key, RetryBaseDelayMs = 1, RetryMaxDelayMs = 5, MaxAttempts = 3, TimeoutSeconds = 5 },
        _budget, NullLogger<HttpSearchApiClient>.Instance, record ? Path.Combine(_dir, "recorded") : null);

    private const string ProfileJson = """
        { "search_metadata": { "status": "Success" },
          "profile": { "id": "1", "username": "demo_live_user", "is_private": false, "posts": 42, "followers": 1200,
                       "following": 80, "hearts": 5000, "created_at": "2019-10-07T22:33:27Z" } }
        """;

    [Fact]
    public async Task Profile_SendsEngineAndUsername_KeyOnlyInHeader_AndParses()
    {
        _net.Respond(HttpStatusCode.OK, ProfileJson);
        var p = (await Client().GetProfileAsync("demo_live_user", Lane.User))!.Profile!;

        Assert.Equal(new DateTimeOffset(2019, 10, 7, 22, 33, 27, TimeSpan.Zero), p.CreatedAt);
        Assert.Equal(42, p.Posts);
        var request = Assert.Single(_net.Requests);
        Assert.Equal("https://www.searchapi.io/api/v1/search?engine=tiktok_profile&username=demo_live_user", request.Url);
        Assert.Equal($"Bearer {Key}", request.Authorization);
        Assert.DoesNotContain(Key, request.Url);
    }

    [Fact]
    public async Task OtherEngines_SendTheRightParameters()
    {
        _net.Respond(HttpStatusCode.OK, """{ "profile": { "username": "demo_a" }, "videos": [ { "id": "7499229683859426602" } ] }""");
        _net.Respond(HttpStatusCode.OK, """{ "video": { "id": "7499229683859426602" }, "comments": [] }""");
        _net.Respond(HttpStatusCode.OK, """{ "video": { "id": "7499229683859426602" }, "author": { "username": "demo_a" } }""");
        var c = Client();
        await c.GetProfileVideosAsync("demo_a", VideoSort.Latest, Lane.User);
        await c.GetCommentsAsync("7499229683859426602", Lane.User);
        await c.GetVideoAsync("https://vm.tiktok.com/ZMabc123/", Lane.User);

        Assert.EndsWith("?engine=tiktok_profile_videos&username=demo_a&sort_by=latest", _net.Requests[0].Url);
        Assert.EndsWith("?engine=tiktok_comments&video_id=7499229683859426602", _net.Requests[1].Url);
        Assert.EndsWith("?engine=tiktok_video&url=https%3A%2F%2Fvm.tiktok.com%2FZMabc123%2F", _net.Requests[2].Url);
    }

    [Fact]
    public async Task SuccessfulCalls_AreCountedInTheBudget_FailuresAreNot()
    {
        _net.Respond(HttpStatusCode.OK, ProfileJson);
        _net.Respond(HttpStatusCode.NotFound, """{ "error": "Profile not found." }""");
        _net.Respond(HttpStatusCode.OK, """{ "error": "No results found." }""");
        var c = Client();

        Assert.NotNull(await c.GetProfileAsync("demo_live_user", Lane.User));
        Assert.Null(await c.GetProfileAsync("demo_nobody", Lane.User));   // 404
        Assert.Null(await c.GetProfileAsync("demo_nobody2", Lane.User));  // 200 + error, no profile
        Assert.Equal(1, (await _budget.GetAsync()).UserCalls);
    }

    [Fact]
    public async Task RetriesOn429And5xx_ThenSucceeds()
    {
        _net.Respond((HttpStatusCode)429, """{ "error": "Too many requests" }""");
        _net.Respond(HttpStatusCode.BadGateway, "");
        _net.Respond(HttpStatusCode.OK, ProfileJson);

        Assert.NotNull(await Client().GetProfileAsync("demo_live_user", Lane.Background));
        Assert.Equal(3, _net.Requests.Count);
        Assert.Equal(1, (await _budget.GetAsync()).BackgroundCalls);
    }

    [Fact]
    public async Task GivesUpAfterMaxAttempts()
    {
        for (var i = 0; i < 3; i++) _net.Respond(HttpStatusCode.ServiceUnavailable, "");
        await Assert.ThrowsAsync<HttpRequestException>(() => Client().GetProfileAsync("demo_live_user", Lane.User));
        Assert.Equal(3, _net.Requests.Count);
    }

    [Fact]
    public async Task DoesNotRetryOtherClientErrors()
    {
        _net.Respond(HttpStatusCode.BadRequest, """{ "error": "Invalid username." }""");
        Assert.Null(await Client().GetProfileAsync("demo_x", Lane.User));
        Assert.Single(_net.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.PaymentRequired)]
    public async Task BadKeyOrNoCredits_FailsLoudly_NotAsNotFound(HttpStatusCode status)
    {
        _net.Respond(status, """{ "error": "Invalid API key." }""");
        await Assert.ThrowsAsync<SearchApiConfigurationException>(() => Client().GetProfileAsync("demo_live_user", Lane.User));
    }

    [Fact]
    public async Task OutOfSearches429_IsNotRetried_AndPausesFurtherCalls()
    {
        _net.Respond((HttpStatusCode)429, """{ "error": "You have used all of the searches for the month. Please upgrade your plan on SearchApi.io." }""");
        await Assert.ThrowsAsync<BudgetExhaustedException>(() => Client().GetProfileAsync("demo_live_user", Lane.Background));
        Assert.Single(_net.Requests);

        // The background queue doesn't even try for a while...
        await Assert.ThrowsAsync<BudgetExhaustedException>(() => Client().GetProfileAsync("demo_other_user", Lane.Background));
        Assert.Single(_net.Requests);
        Assert.NotNull((await _budget.GetAsync()).PlanExhaustedUntil);

        // ...but a person's lookup still tries (e.g. after upgrading the plan), and success lifts the pause.
        _net.Respond(HttpStatusCode.OK, ProfileJson);
        Assert.NotNull(await Client().GetProfileAsync("demo_live_user", Lane.User));
        Assert.Null((await _budget.GetAsync()).PlanExhaustedUntil);
        _net.Respond(HttpStatusCode.OK, ProfileJson);
        Assert.NotNull(await Client().GetProfileAsync("demo_live_user", Lane.Background));
    }

    [Fact]
    public async Task ExhaustedBudget_MakesNoRequest()
    {
        var budget = new Budget(new JsonFileDocumentStore(Path.Combine(_dir, "store2")),
            new StaticMonitor<BudgetOptions>(new BudgetOptions { HardStop = 0 }), TimeProvider.System);
        var client = new HttpSearchApiClient(_net, new SearchApiOptions { ApiKey = Key }, budget, NullLogger<HttpSearchApiClient>.Instance);
        await Assert.ThrowsAsync<BudgetExhaustedException>(() => client.GetProfileAsync("demo_live_user", Lane.User));
        Assert.Empty(_net.Requests);
    }

    [Fact]
    public void MissingKey_FailsAtStartup() =>
        Assert.Throws<SearchApiConfigurationException>(() =>
            new HttpSearchApiClient(_net, new SearchApiOptions { ApiKey = " " }, _budget, NullLogger<HttpSearchApiClient>.Instance));

    [Fact]
    public async Task RecordsRawResponses_WithTheKeyScrubbed()
    {
        _net.Respond(HttpStatusCode.OK, ProfileJson.Replace("\"Success\"", $"\"echo {Key}\""));
        await Client(record: true).GetProfileAsync("demo_live_user", Lane.User);

        var file = Assert.Single(Directory.GetFiles(Path.Combine(_dir, "recorded", "tiktok_profile")));
        Assert.StartsWith("demo_live_user.", Path.GetFileName(file));
        var text = await File.ReadAllTextAsync(file);
        Assert.DoesNotContain(Key, text);
        Assert.Contains("<redacted>", text);
    }

    // ---------------------------------------------------------------- helpers

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();
        public List<(string Url, string? Authorization)> Requests { get; } = [];

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
            var (status, body) = _responses.Dequeue();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}

/// <summary>Opt-in: one real call (1 credit). Runs only with BOTREPORT_LIVE_TESTS=1 and SearchApi__ApiKey set.</summary>
public class LiveSmokeTest
{
    [Fact]
    public async Task RealProfileLookup()
    {
        var key = Environment.GetEnvironmentVariable("SearchApi__ApiKey");
        if (Environment.GetEnvironmentVariable("BOTREPORT_LIVE_TESTS") != "1" || string.IsNullOrWhiteSpace(key))
            return; // skipped: costs a credit
        var dir = Path.Combine(Path.GetTempPath(), "botreport-live-" + Guid.NewGuid().ToString("N"));
        var budget = new Budget(new JsonFileDocumentStore(dir), new LiveMonitor(), TimeProvider.System);
        using var client = new HttpSearchApiClient(new SocketsHttpHandler(), new SearchApiOptions { ApiKey = key }, budget,
            NullLogger<HttpSearchApiClient>.Instance);
        var profile = (await client.GetProfileAsync("therock", Lane.User))?.Profile;
        Assert.NotNull(profile);
        Assert.NotNull(profile.CreatedAt);
        Directory.Delete(dir, true);
    }

    private sealed class LiveMonitor : IOptionsMonitor<BudgetOptions>
    {
        public BudgetOptions CurrentValue { get; } = new();
        public BudgetOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<BudgetOptions, string?> listener) => null;
    }
}
