using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace BotReport.Api;

/// <summary>
/// Per-client limits on the lookups that spend SearchApi searches (docs/05-hosting.md). The API has no
/// login, so without these one script could use up the month's searches for every user.
/// </summary>
public sealed class RateLimitOptions
{
    public bool Enabled { get; set; } = true;
    public int AccountLookupsPerHour { get; set; } = 30;
    public int AudienceReportsPerHour { get; set; } = 5;
    public int VideoChecksPerHour { get; set; } = 10;
    /// <summary>
    /// Many phones can share one IP address (mobile carriers, campus Wi-Fi), so the per-IP ceiling is this
    /// many times the per-client limit. It stops one machine pretending to be many clients.
    /// </summary>
    public int PerIpMultiplier { get; set; } = 5;
}

public static class RateLimits
{
    public const string ClientIdHeader = "X-Client-Id";
    private const int SegmentsPerHour = 6;
    private static readonly TimeSpan Segment = TimeSpan.FromHours(1) / SegmentsPerHour;

    private enum Kind { AccountLookup, AudienceReport, VideoCheck }

    public static void AddBotReportRateLimits(this IServiceCollection services, RateLimitOptions o)
    {
        services.AddRateLimiter(limiter =>
        {
            limiter.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                Limiter(o, perIp: false),
                Limiter(o, perIp: true));
            limiter.OnRejected = async (context, ct) =>
            {
                var response = context.HttpContext.Response;
                response.StatusCode = StatusCodes.Status429TooManyRequests;
                // Sliding windows don't report a wait; allowance returns one segment (10 min) at a time.
                var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var reported) ? reported : Segment;
                response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                await response.WriteAsJsonAsync(new
                {
                    error = "You've done a lot of lookups in a short time. Please wait a bit and try again.",
                    reason = "rateLimited",
                }, Json.Store, ct);
            };
        });
    }

    private static PartitionedRateLimiter<HttpContext> Limiter(RateLimitOptions o, bool perIp) =>
        PartitionedRateLimiter.Create<HttpContext, string>(context =>
        {
            var kind = KindOf(context.Request);
            if (kind is null) return RateLimitPartition.GetNoLimiter("unlimited");
            var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var client = perIp ? $"ip:{ip}" : ClientId(context.Request) is { } id ? $"client:{id}" : $"ip:{ip}";
            var perHour = kind switch
            {
                Kind.AccountLookup => o.AccountLookupsPerHour,
                Kind.AudienceReport => o.AudienceReportsPerHour,
                _ => o.VideoChecksPerHour,
            } * (perIp ? o.PerIpMultiplier : 1);
            return RateLimitPartition.GetSlidingWindowLimiter($"{kind}|{client}", _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = perHour,
                Window = TimeSpan.FromHours(1),
                SegmentsPerWindow = SegmentsPerHour, // allowance comes back in 10-minute steps
                QueueLimit = 0,
            });
        });

    /// <summary>Only the requests that can spend searches are limited; status polls and report links are not.</summary>
    private static Kind? KindOf(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method)) return null;
        var path = request.Path.Value ?? "";
        if (path.Equals("/api/accounts/lookup", StringComparison.OrdinalIgnoreCase)) return Kind.AccountLookup;
        if (path.Equals("/api/videos/lookup", StringComparison.OrdinalIgnoreCase)) return Kind.VideoCheck;
        if (path.StartsWith("/api/accounts/", StringComparison.OrdinalIgnoreCase)
            && path.EndsWith("/audience-report", StringComparison.OrdinalIgnoreCase)) return Kind.AudienceReport;
        return null;
    }

    /// <summary>The app's per-run id, if it looks like one (anything else falls back to the IP).</summary>
    private static string? ClientId(HttpRequest request)
    {
        var id = request.Headers[ClientIdHeader].ToString();
        return id.Length is >= 8 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? id : null;
    }
}
