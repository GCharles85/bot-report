using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace BotReport.Api.SearchApi;

public sealed class MockSearchApiOptions
{
    /// <summary>Folder with canned responses ("SearchApi's backend"). Relative to the content root.</summary>
    public string Root { get; set; } = "../../data/searchapi-mock";

    /// <summary>Artificial latency per call, so "updating…" states are visible in the POC.</summary>
    public int LatencyMs { get; set; } = 150;
}

/// <summary>
/// Iteration 1 stand-in for SearchApi: reads canned responses in SearchApi's exact JSON shapes from
///   tiktok_profile/{username}.json
///   tiktok_profile_videos/{username}.{popular|latest}.json
///   tiktok_comments/{videoId}.json
///   tiktok_video/{shortCode}.json
/// Every successful "call" is counted in the budget, like a real one would be.
/// </summary>
public sealed partial class FileSearchApiClient : ISearchApiClient
{
    private readonly string _root;
    private readonly int _latencyMs;
    private readonly Budget _budget;

    public FileSearchApiClient(IOptions<MockSearchApiOptions> options, IHostEnvironment env, Budget budget)
        : this(Path.GetFullPath(Path.Combine(env.ContentRootPath, options.Value.Root)), options.Value.LatencyMs, budget) { }

    public FileSearchApiClient(string absoluteRoot, int latencyMs, Budget budget)
    {
        _root = absoluteRoot;
        _latencyMs = latencyMs;
        _budget = budget;
    }

    public Task<SaProfileResponse?> GetProfileAsync(string username, Lane lane, CancellationToken ct = default) =>
        ReadAsync<SaProfileResponse>("tiktok_profile", username, lane, ct);

    public Task<SaProfileVideosResponse?> GetProfileVideosAsync(string username, VideoSort sort, Lane lane, CancellationToken ct = default) =>
        ReadAsync<SaProfileVideosResponse>("tiktok_profile_videos", $"{username}.{sort.ToString().ToLowerInvariant()}", lane, ct);

    public Task<SaCommentsResponse?> GetCommentsAsync(string videoId, Lane lane, CancellationToken ct = default) =>
        ReadAsync<SaCommentsResponse>("tiktok_comments", videoId, lane, ct);

    public Task<SaVideoResponse?> GetVideoAsync(string url, Lane lane, CancellationToken ct = default)
    {
        // Mock short links are keyed by their code: https://vm.tiktok.com/ZMdemo1/ → zmdemo1.json
        var match = ShortCode().Match(url);
        return match.Success
            ? ReadAsync<SaVideoResponse>("tiktok_video", match.Groups["code"].Value.ToLowerInvariant(), lane, ct)
            : Task.FromResult<SaVideoResponse?>(null);
    }

    private async Task<T?> ReadAsync<T>(string engine, string name, Lane lane, CancellationToken ct) where T : class
    {
        if (!SafeName().IsMatch(name)) return null;
        await _budget.EnsureAvailableAsync(lane, ct);
        if (_latencyMs > 0) await Task.Delay(_latencyMs, ct);

        var path = Path.Combine(_root, engine, name + ".json");
        if (!File.Exists(path)) return null; // SearchApi would answer with an error: not billed

        await using var stream = File.OpenRead(path);
        var result = await JsonSerializer.DeserializeAsync<T>(stream, Json.SearchApi, ct);
        await _budget.RecordAsync(lane, ct);
        return result;
    }

    [GeneratedRegex(@"^[a-z0-9._-]{1,80}$")]
    private static partial Regex SafeName();

    [GeneratedRegex(@"(?:(?:vm|vt)\.tiktok\.com/|tiktok\.com/t/)(?<code>[A-Za-z0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ShortCode();
}
