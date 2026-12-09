using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BotReport.Api.Lookups;
using BotReport.Api.SearchApi;
using BotReport.Api.Storage;

namespace BotReport.Api.ExportIngest;

/// <summary>
/// The fields the app extracts from a TikTok data export ON THE PHONE (docs/02). The raw export,
/// with DMs, address, device ids etc., never reaches the server.
/// </summary>
public sealed class ExportPayload
{
    public string? UserName { get; set; }
    public long? FollowerCount { get; set; }
    public long? FollowingCount { get; set; }
    public int? PostsCount { get; set; }
    public List<ExportComment> Comments { get; set; } = [];
}

public sealed class ExportComment
{
    /// <summary>As in the export: "YYYY-MM-DD HH:MM:SS UTC".</summary>
    public string? Date { get; set; }
    public string? Text { get; set; }
    public string? VideoId { get; set; }
}

public sealed class ExportResult
{
    public string Username { get; set; } = "";
    public int CommentsReceived { get; set; }
    public int CommentsStored { get; set; }
    public AccountScore? Account { get; set; }
}

public sealed class ExportService(IDocumentStore store, AccountService accounts, CommentIngest ingest, TimeProvider time)
{
    public const int MaxComments = 20_000;
    public const int MaxCommentLength = 2_200;

    public async Task<LookupResult<ExportResult>> IngestAsync(ExportPayload payload, CancellationToken ct = default)
    {
        if (!Usernames.TryNormalize(payload.UserName, out var username))
            return LookupResult<ExportResult>.Fail(400, "invalidExport", "The export has no valid username in its profile section.");
        if (payload.Comments.Count > MaxComments)
            return LookupResult<ExportResult>.Fail(413, "tooManyComments", $"At most {MaxComments:N0} comments can be uploaded.");

        var comments = new List<IncomingComment>();
        foreach (var c in payload.Comments)
        {
            var text = (c.Text ?? "").Trim();
            if (text.Length == 0) continue;
            if (text.Length > MaxCommentLength) text = text[..MaxCommentLength];
            var videoId = c.VideoId is { Length: > 0 and <= 25 } v && v.All(char.IsAsciiDigit) ? v : null;
            var date = ParseDate(c.Date);
            comments.Add(new IncomingComment(StableId(c.Date, text, videoId), username, videoId, text, date, "export"));
        }

        // Age only comes from SearchApi (the export has no creation date): 1 call, user lane.
        AccountDoc? account;
        try { account = await accounts.EnsureProfileAsync(username, Lane.User, ct); }
        catch (BudgetExhaustedException) { account = null; }
        if (account is null)
        {
            // Not found on TikTok (or no budget): keep the export's numbers; the score will be "unknown" (no age).
            await store.UpdateAsync<AccountDoc>(Collections.Accounts, username, doc =>
            {
                doc ??= new AccountDoc { Username = username };
                doc.Profile ??= new ProfileData
                {
                    Followers = payload.FollowerCount ?? 0, Following = payload.FollowingCount ?? 0,
                    Posts = payload.PostsCount ?? 0, FetchedAt = time.GetUtcNow(),
                };
                return doc;
            }, ct);
        }

        await ingest.IngestAsync(comments, ct);
        account = await accounts.RecomputeAsync(username, ct: ct);
        return LookupResult<ExportResult>.Ok(new ExportResult
        {
            Username = username,
            CommentsReceived = payload.Comments.Count,
            CommentsStored = account.Comments.Count(c => c.Source == "export"),
            Account = account.Score,
        });
    }

    /// <summary>Export comments have no id: derive a stable one, so re-uploading changes nothing.</summary>
    private static string StableId(string? date, string text, string? videoId) =>
        "exp-" + Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{date}|{videoId}|{text}")))[..20];

    private static DateTimeOffset? ParseDate(string? date)
    {
        if (string.IsNullOrWhiteSpace(date)) return null;
        var s = date.Trim();
        if (s.EndsWith(" UTC", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;
    }
}
