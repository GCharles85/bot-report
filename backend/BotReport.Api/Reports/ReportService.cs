using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using BotReport.Api.Storage;
using Microsoft.Extensions.Options;

namespace BotReport.Api.Reports;

public sealed class ReportOptions
{
    /// <summary>Base of shareable links. POC: the PC's LAN address, e.g. http://192.168.1.20:5080.</summary>
    public string PublicBaseUrl { get; set; } = "http://localhost:5080";
}

/// <summary>What the app receives for an account lookup / audience report (docs/01 → HTTP API).</summary>
public sealed class ReportResponse
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string CsvUrl { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string Username { get; set; } = "";
    public AccountScore? Account { get; set; }
    public AudienceScore? Audience { get; set; }
    public List<ReportVideoRow> Videos { get; set; } = [];
    public bool CanRequestAudienceReport { get; set; }
    /// <summary>An audience report was started and is still checking commenters (the app resumes its progress bar).</summary>
    public bool AudienceReportInProgress { get; set; }
    /// <summary>Set when the latest audience report finished without a rating: too few videos had enough comments.</summary>
    public AudienceShortfall? AudienceShortfall { get; set; }
}

/// <summary>Of the videos an audience report checked, how many could be rated, and how many a rating needs.</summary>
public sealed record AudienceShortfall(int VideosChecked, int VideosRated, int VideosNeeded);

/// <summary>Immutable report snapshots, their CSV and their shareable HTML page.</summary>
public sealed class ReportService(IDocumentStore store, IOptionsMonitor<ReportOptions> options, TimeProvider time)
{
    // Lower-case only, so ids are safe as file names on case-insensitive file systems.
    // 12 characters from 36 → ~62 bits of randomness: not guessable or enumerable.
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
    private const int IdLength = 12;

    public static string NewId() => RandomNumberGenerator.GetString(Alphabet, IdLength);

    public async Task<ReportDoc> CreateAsync(AccountDoc account, CancellationToken ct = default)
    {
        var report = new ReportDoc
        {
            Id = NewId(),
            CreatedAt = time.GetUtcNow(),
            Username = account.Username,
            Account = account.Score,
            // Only shown once it's a real audience score (≥ the minimum number of scored videos).
            Audience = account.Audience is { BotShare: not null } a ? a : null,
            Videos = account.Videos.Values
                .OrderByDescending(v => v.UploadedAt)
                .Select(v => new ReportVideoRow
                {
                    VideoId = v.VideoId, Link = v.Link, UploadedAt = v.UploadedAt, ScoredAt = v.ScoredAt,
                    Rating = v.Rating, BotShare = v.BotShare, CommentCount = v.CommentCount, CommentersScored = v.CommentersScored,
                })
                .ToList(),
        };
        await store.PutAsync(Collections.Reports, report.Id, report, ct);
        return report;
    }

    public Task<ReportDoc?> GetAsync(string id, CancellationToken ct = default) =>
        IsValidId(id) ? store.GetAsync<ReportDoc>(Collections.Reports, id, ct) : Task.FromResult<ReportDoc?>(null);

    public static bool IsValidId(string id) => id.Length == IdLength && id.All(Alphabet.Contains);

    public ReportResponse ToResponse(ReportDoc report, bool canRequestAudienceReport)
    {
        var baseUrl = options.CurrentValue.PublicBaseUrl.TrimEnd('/');
        return new ReportResponse
        {
            Id = report.Id,
            Url = $"{baseUrl}/r/{report.Id}",
            CsvUrl = $"{baseUrl}/api/reports/{report.Id}.csv",
            CreatedAt = report.CreatedAt,
            Username = report.Username,
            Account = report.Account,
            Audience = report.Audience,
            Videos = report.Videos,
            CanRequestAudienceReport = canRequestAudienceReport,
        };
    }

    public static string ToCsv(ReportDoc report)
    {
        var sb = new StringBuilder();
        sb.Append("video_id,video_url,uploaded_at,scored_at,rating,bot_share,comment_count,commenters_scored\r\n");
        foreach (var v in report.Videos)
        {
            sb.Append(string.Join(",",
                Csv(v.VideoId), Csv(v.Link), Csv(Iso(v.UploadedAt)), Csv(Iso(v.ScoredAt)),
                Csv(Lower(v.Rating)), Csv(v.BotShare?.ToString("0.###", CultureInfo.InvariantCulture) ?? ""),
                Csv(v.CommentCount.ToString(CultureInfo.InvariantCulture)), Csv(v.CommentersScored.ToString(CultureInfo.InvariantCulture))));
            sb.Append("\r\n");
        }
        return sb.ToString();
    }

    public static string ToHtml(ReportDoc report)
    {
        var h = HtmlEncoder.Default;
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">")
          .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
          .Append("<title>Bot Report: @").Append(h.Encode(report.Username)).Append("</title>")
          .Append("<style>body{font-family:system-ui,sans-serif;margin:16px;max-width:900px}table{border-collapse:collapse;width:100%}")
          .Append("th,td{border-bottom:1px solid #ddd;padding:6px;text-align:left;font-size:14px}.green{color:#1a7f37}.yellow{color:#9a6700}.red{color:#cf222e}.unknown{color:#666}")
          .Append("small{color:#666}</style></head><body>");
        sb.Append("<h1>Bot Report: @").Append(h.Encode(report.Username)).Append("</h1>");
        sb.Append("<p><small>Snapshot taken ").Append(h.Encode(Iso(report.CreatedAt))).Append(".</small></p>");

        if (report.Account is { } a)
        {
            sb.Append("<p><b>Account:</b> ").Append(Badge(a.Rating)).Append(a.Score is { } s ? $" ({s:0.00})" : "")
              .Append(a.Confidence == Confidence.Low ? " <small>low confidence</small>" : "").Append("</p><ul>");
            foreach (var reason in a.Reasons) sb.Append("<li>").Append(h.Encode(reason)).Append("</li>");
            sb.Append("</ul>");
        }
        sb.Append("<p><b>Audience:</b> ")
          .Append(report.Audience is { BotShare: { } share } au ? $"{Badge(au.Rating)} ({Pct(share)} suspected bots)" : "not scored yet")
          .Append("</p>");

        if (report.Videos.Count == 0)
        {
            sb.Append("<p>No videos scored yet.</p>");
        }
        else
        {
            sb.Append("<table><tr><th>Video</th><th>Uploaded</th><th>Rating</th><th>Bot share</th><th>Scored</th></tr>");
            foreach (var v in report.Videos)
            {
                sb.Append("<tr><td><a href=\"").Append(h.Encode(v.Link)).Append("\">").Append(h.Encode(v.VideoId)).Append("</a></td>")
                  .Append("<td>").Append(h.Encode(v.UploadedAt?.ToString("yyyy-MM-dd") ?? "")).Append("</td>")
                  .Append("<td>").Append(Badge(v.Rating)).Append("</td>")
                  .Append("<td>").Append(v.BotShare is { } b ? Pct(b) : "–").Append("</td>")
                  .Append("<td>").Append(h.Encode(v.ScoredAt.ToString("yyyy-MM-dd"))).Append("</td></tr>");
            }
            sb.Append("</table>");
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static string Badge(Rating r) => $"<span class=\"{Lower(r)}\">● {Lower(r).ToUpperInvariant()}</span>";

    private static string Pct(double share) => $"{Math.Round(share * 100):0}%";

    private static string Lower(Rating r) => r.ToString().ToLowerInvariant();

    private static string Iso(DateTimeOffset? d) => d?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) ?? "";

    /// <summary>RFC 4180 quoting, plus a leading ' on values a spreadsheet would run as a formula.</summary>
    private static string Csv(string value)
    {
        if (value.Length > 0 && "=+-@".Contains(value[0])) value = "'" + value;
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}
