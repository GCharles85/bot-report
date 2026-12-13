using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace BotReport.Api.SearchApi;

public enum SearchApiMode { Mock, Live }

public sealed class SearchApiOptions
{
    /// <summary>Mock (default): canned files, no network. Live: real SearchApi calls.</summary>
    public SearchApiMode Mode { get; set; } = SearchApiMode.Mock;

    public string BaseUrl { get; set; } = "https://www.searchapi.io/api/v1/search";

    /// <summary>From user-secrets locally or an environment variable on AWS. Never in appsettings or the repo.</summary>
    public string? ApiKey { get; set; }

    public int MaxConcurrency { get; set; } = 2;
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Attempts per call, including the first. Retries only on 429, 5xx and timeouts (docs/02).</summary>
    public int MaxAttempts { get; set; } = 4;
    public int RetryBaseDelayMs { get; set; } = 2_000;
    public int RetryMaxDelayMs { get; set; } = 60_000;

    /// <summary>Dev aid: save every raw response to <see cref="RecordRoot"/> (git-ignored: it's real data).</summary>
    public bool RecordResponses { get; set; }
    public string RecordRoot { get; set; } = "../../data/searchapi-recorded";

    /// <summary>Optional lower monthly hard stop for Live testing (appsettings.Development.json).</summary>
    public int? TestHardStop { get; set; }

    /// <summary>
    /// Optional smaller commenter sample for Live testing: caps commenters checked per audience video
    /// (normally 20) and per video lookup (normally 50), so a report costs fewer searches. Also lowers
    /// the "enough commenters to score" minimum (normally 10) to 60% of the sample (3 of 5), so small
    /// samples still give a rating even if a commenter or two can't be rated.
    /// </summary>
    public int? TestCommenterSample { get; set; }
}

/// <summary>Bad or missing API key, or the plan is out of credits: fail loudly, never treat as "not found".</summary>
public sealed class SearchApiConfigurationException(string message) : Exception(message);

/// <summary>
/// Real SearchApi client (docs/02): Bearer-header auth (the key never appears in a URL or log),
/// bounded concurrency, retries with backoff on 429/5xx/timeouts, and the monthly budget, which counts
/// only successful calls since SearchApi bills only those. "Doesn't exist" answers become null, like the mock.
/// </summary>
public sealed partial class HttpSearchApiClient : ISearchApiClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly SearchApiOptions _o;
    private readonly Budget _budget;
    private readonly ILogger<HttpSearchApiClient> _log;
    private readonly SemaphoreSlim _concurrency;
    private readonly string? _recordRoot;

    public HttpSearchApiClient(IOptions<SearchApiOptions> options, Budget budget, ILogger<HttpSearchApiClient> log, IHostEnvironment env)
        : this(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }, options.Value, budget, log,
               options.Value.RecordResponses ? Path.GetFullPath(Path.Combine(env.ContentRootPath, options.Value.RecordRoot)) : null) { }

    /// <summary>Tests pass a fake handler.</summary>
    public HttpSearchApiClient(HttpMessageHandler handler, SearchApiOptions options, Budget budget, ILogger<HttpSearchApiClient> log, string? recordRoot = null)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            throw new SearchApiConfigurationException(
                "SearchApi:Mode is Live but no API key is set. Run: dotnet user-secrets set \"SearchApi:ApiKey\" \"<key>\" (in backend/BotReport.Api).");
        _o = options;
        _budget = budget;
        _log = log;
        _recordRoot = recordRoot;
        _concurrency = new SemaphoreSlim(Math.Max(1, options.MaxConcurrency));
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }; // per-attempt timeout below
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public void Dispose()
    {
        _http.Dispose();
        _concurrency.Dispose();
    }

    public Task<SaProfileResponse?> GetProfileAsync(string username, Lane lane, CancellationToken ct = default) =>
        CallAsync<SaProfileResponse>("tiktok_profile", [("username", username)], username, lane,
            r => r.Profile is not null, ct);

    public Task<SaProfileVideosResponse?> GetProfileVideosAsync(string username, VideoSort sort, Lane lane, CancellationToken ct = default) =>
        CallAsync<SaProfileVideosResponse>("tiktok_profile_videos",
            [("username", username), ("sort_by", sort == VideoSort.Popular ? "popular" : "latest")],
            $"{username}.{sort.ToString().ToLowerInvariant()}", lane, r => r.Profile is not null || r.Videos.Count > 0, ct);

    public Task<SaCommentsResponse?> GetCommentsAsync(string videoId, Lane lane, CancellationToken ct = default) =>
        CallAsync<SaCommentsResponse>("tiktok_comments", [("video_id", videoId)], videoId, lane,
            r => r.Video is not null || r.Comments.Count > 0, ct);

    public Task<SaVideoResponse?> GetVideoAsync(string url, Lane lane, CancellationToken ct = default) =>
        CallAsync<SaVideoResponse>("tiktok_video", [("url", url)], RecordName(url), lane, r => r.Video is not null, ct);

    private async Task<T?> CallAsync<T>(string engine, (string Key, string Value)[] query, string recordName, Lane lane,
        Func<T, bool> hasResult, CancellationToken ct) where T : class
    {
        await _budget.EnsureAvailableAsync(lane, ct);
        var url = _o.BaseUrl + "?" + string.Join("&",
            query.Prepend(("engine", engine)).Select(p => $"{Uri.EscapeDataString(p.Item1)}={Uri.EscapeDataString(p.Item2)}"));

        await _concurrency.WaitAsync(ct);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var sw = Stopwatch.StartNew();
                HttpResponseMessage response;
                string body;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(_o.TimeoutSeconds));
                    response = await _http.GetAsync(url, timeout.Token);
                    body = await response.Content.ReadAsStringAsync(timeout.Token);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or HttpRequestException)
                {
                    // Timeout or network failure: retryable.
                    if (attempt >= _o.MaxAttempts) throw new HttpRequestException($"SearchApi {engine} failed after {attempt} attempts.", ex);
                    var wait = Backoff(attempt, null);
                    _log.LogWarning("SearchApi {Engine} ({Name}) attempt {Attempt} failed ({Error}); retrying in {Delay} ms",
                        engine, recordName, attempt, ex.GetType().Name, (int)wait.TotalMilliseconds);
                    await Task.Delay(wait, ct);
                    continue;
                }

                using (response)
                {
                    var status = (int)response.StatusCode;
                    _log.LogInformation("SearchApi {Engine} ({Name}) → {Status} in {Ms} ms", engine, recordName, status, sw.ElapsedMilliseconds);
                    await RecordAsync(engine, recordName, status, body);

                    if (status == 429 && IsPlanExhausted(body))
                    {
                        // Not a rate limit: the plan's searches for the month are gone. Retrying can't help, so
                        // stop every lookup for a while instead of letting each one burn through its retries.
                        _log.LogWarning("SearchApi plan has no searches left this month; pausing lookups. {Error}", ErrorText(body));
                        await _budget.MarkPlanExhaustedAsync(ct);
                        throw new BudgetExhaustedException(lane);
                    }

                    if (status == 429 || status >= 500)
                    {
                        if (attempt >= _o.MaxAttempts)
                            throw new HttpRequestException($"SearchApi {engine} returned {status} after {attempt} attempts.");
                        var wait = Backoff(attempt, response.Headers.RetryAfter);
                        _log.LogWarning("SearchApi {Engine} ({Name}) returned {Status}; retrying in {Delay} ms",
                            engine, recordName, status, (int)wait.TotalMilliseconds);
                        await Task.Delay(wait, ct);
                        continue;
                    }

                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired)
                        throw new SearchApiConfigurationException(
                            $"SearchApi rejected the request ({status}): check the API key and the plan's remaining credits. {ErrorText(body)}");

                    if (!response.IsSuccessStatusCode)
                    {
                        // 400/404 etc.: the account/video doesn't exist or isn't accessible. Not billed.
                        _log.LogInformation("SearchApi {Engine} ({Name}): no result ({Status}) {Error}", engine, recordName, status, ErrorText(body));
                        return null;
                    }

                    var result = JsonSerializer.Deserialize<T>(body, Json.SearchApi);
                    if (result is null || !hasResult(result))
                    {
                        // 200 with an "error" field and no data, e.g. "no results": treat as not found.
                        _log.LogInformation("SearchApi {Engine} ({Name}): empty result {Error}", engine, recordName, ErrorText(body));
                        return null;
                    }
                    await _budget.RecordAsync(lane, ct);
                    return result;
                }
            }
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private TimeSpan Backoff(int attempt, RetryConditionHeaderValue? retryAfter)
    {
        var fromHeader = retryAfter?.Delta ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        if (fromHeader is { } h && h > TimeSpan.Zero) return h < TimeSpan.FromMilliseconds(_o.RetryMaxDelayMs) ? h : TimeSpan.FromMilliseconds(_o.RetryMaxDelayMs);
        // base 2 s, ×5 per attempt, capped at 60 s, plus up to 20% jitter (docs/02)
        var ms = Math.Min(_o.RetryMaxDelayMs, _o.RetryBaseDelayMs * Math.Pow(5, attempt - 1));
        return TimeSpan.FromMilliseconds(ms * (1 + Random.Shared.NextDouble() * 0.2));
    }

    /// <summary>
    /// SearchApi answers 429 both for "slow down" and for "no searches left this month"
    /// ({"error": "You have used all of the searches for the month. ..."}); only the second is final.
    /// </summary>
    internal static bool IsPlanExhausted(string body)
    {
        var error = ErrorText(body);
        return error.Contains("all of the searches", StringComparison.OrdinalIgnoreCase)
            || error.Contains("upgrade your plan", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The "error" message SearchApi puts in failed responses, if any (never contains the key).</summary>
    private static string ErrorText(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e)
                ? e.ToString() : "";
        }
        catch (JsonException) { return ""; }
    }

    private async Task RecordAsync(string engine, string name, int status, string body)
    {
        if (_recordRoot is null) return;
        try
        {
            var dir = Path.Combine(_recordRoot, engine);
            Directory.CreateDirectory(dir);
            var safe = SafeFileChars().Replace(name.ToLowerInvariant(), "_");
            var file = Path.Combine(dir, $"{safe}.{DateTimeOffset.UtcNow:yyyyMMddTHHmmss}.{status}.json");
            // Belt and braces: the key is sent only as a header, but scrub it if a response ever echoed it.
            await File.WriteAllTextAsync(file, body.Replace(_o.ApiKey!, "<redacted>"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Couldn't record a SearchApi response: {Error}", ex.Message);
        }
    }

    private static string RecordName(string url)
    {
        var m = LinkTail().Match(url);
        return m.Success ? m.Groups[1].Value : "link";
    }

    [GeneratedRegex("[^a-z0-9._-]+")]
    private static partial Regex SafeFileChars();

    [GeneratedRegex(@"([A-Za-z0-9]+)/?(?:\?.*)?$")]
    private static partial Regex LinkTail();
}
