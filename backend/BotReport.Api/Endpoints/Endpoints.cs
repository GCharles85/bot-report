using BotReport.Api.ExportIngest;
using BotReport.Api.Lookups;
using BotReport.Api.Reports;
using BotReport.Api.SearchApi;
using BotReport.Api.Storage;
using BotReport.Api.VideoMatching;
using Microsoft.AspNetCore.Mvc;

namespace BotReport.Api.Endpoints;

public sealed record AccountLookupBody(string? Username);

public static class Endpoints
{
    public const long MaxVideoUploadBytes = 300L * 1024 * 1024;
    public const long MaxExportBytes = 50L * 1024 * 1024;

    private static readonly Lazy<string> PrivacyPolicyHtml = new(() =>
    {
        using var stream = typeof(Endpoints).Assembly.GetManifestResourceStream("PrivacyPolicy.html")
            ?? throw new InvalidOperationException("PrivacyPolicy.html isn't embedded in the build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static void MapBotReportEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // ---- accounts
        api.MapPost("/accounts/lookup", async (AccountLookupBody body, LookupService lookups, CancellationToken ct) =>
        {
            if (!Usernames.TryNormalize(body.Username, out var username)) return InvalidUsername();
            return ToHttp(await lookups.LookupAccountAsync(username, ct));
        });

        // Started work keeps going if the app is closed mid-request (the request's token would cancel it):
        // only stopping the server cancels it. Commenter checks then finish in the background queue.
        api.MapPost("/accounts/{username}/audience-report", async (string username, HttpRequest request, LookupService lookups, IHostApplicationLifetime lifetime) =>
        {
            if (!Usernames.TryNormalize(username, out var u)) return InvalidUsername();
            // Optional body { "pushToken": "ExponentPushToken[...]" }: notify this phone when the report is ready.
            var body = request.HasJsonContentType() ? await request.ReadFromJsonAsync<AudienceReportBody>() : null;
            var result = await lookups.StartAudienceReportAsync(u, body?.PushToken, lifetime.ApplicationStopping);
            if (result.Error is not null) return ToHttp(result);
            return result.Value!.Status == ScoreStatus.Complete ? Results.Ok(result.Value) : Results.Accepted(null, result.Value);
        });

        api.MapGet("/accounts/{username}/audience-report", async (string username, LookupService lookups, CancellationToken ct) =>
        {
            if (!Usernames.TryNormalize(username, out var u)) return InvalidUsername();
            var status = await lookups.AudienceReportStatusAsync(u, ct);
            if (status is null) return Error(404, "noAudienceReport", "No audience report has been requested for this account.");
            if (status.Status == ScoreStatus.Complete) await lookups.ClearAudienceTokensAsync(u, ct); // the app has it: no push
            return status.Status == ScoreStatus.Complete ? Results.Ok(status) : Results.Accepted(null, status);
        });

        // ---- videos
        api.MapPost("/videos/lookup", async (HttpRequest request, LookupService lookups, IHostApplicationLifetime lifetime, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) return Error(400, "formRequired", "Send the lookup as multipart/form-data.");
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            // The app reads the video's length on the phone and sends only fileName + durationSeconds,
            // so the video itself never leaves the phone. Uploading the file still works (older clients, tests).
            var fileName = form["fileName"].ToString() is { Length: > 0 and <= 255 } original ? original : file?.FileName;
            double? duration = double.TryParse(form["durationSeconds"].ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var sent) && sent is > 0 and < 86_400 ? sent : null;
            if (file is not null && duration is null)
            {
                // Only the name and the container's duration are used; the video itself is never stored.
                await using var stream = file.OpenReadStream();
                duration = Mp4Duration.TryReadSeconds(stream);
            }
            var lookup = new VideoLookupRequest
            {
                Link = form["link"].ToString(),
                HasFile = file is not null || !string.IsNullOrEmpty(fileName),
                FileName = fileName,
                FileDurationSeconds = duration,
                Username = form["username"].ToString(),
                Comments = form["comments"].Select(c => c ?? "").Where(c => c.Length is > 0 and <= 2_200).Take(3).ToList(),
                PushToken = form["pushToken"].ToString(),
            };
            return ToHttp(await lookups.LookupVideoAsync(lookup, lifetime.ApplicationStopping));
        }).DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(MaxVideoUploadBytes))
          .WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = MaxVideoUploadBytes });

        api.MapGet("/videos/{videoId}", async (string videoId, LookupService lookups, CancellationToken ct) =>
        {
            if (videoId.Length is 0 or > 25 || !videoId.All(char.IsAsciiDigit)) return Error(400, "invalidVideoId", "Invalid video id.");
            var result = await lookups.VideoStatusAsync(videoId, ct);
            if (result is null) return Error(404, "videoNotScored", "This video hasn't been looked up yet.");
            if (result.Status == ScoreStatus.Complete) await lookups.ClearVideoTokensAsync(videoId, ct); // the app has it: no push
            return Results.Ok(result);
        });

        // ---- reports
        api.MapGet("/reports/{file}", async (string file, ReportService reports, AccountService accounts, IDocumentStore store, CancellationToken ct) =>
        {
            var isCsv = file.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
            var id = isCsv ? file[..^4] : file;
            var report = await reports.GetAsync(id, ct);
            if (report is null) return Error(404, "reportNotFound", "No report with that id.");
            if (isCsv)
                return Results.File(System.Text.Encoding.UTF8.GetBytes(ReportService.ToCsv(report)), "text/csv; charset=utf-8",
                    $"bot-report-{report.Username}-{report.Id}.csv");
            var account = await store.GetAsync<AccountDoc>(Collections.Accounts, report.Username, ct);
            return Results.Ok(reports.ToResponse(report, account?.Profile is { IsPrivate: false }));
        });

        app.MapGet("/r/{id}", async (string id, ReportService reports, CancellationToken ct) =>
        {
            var report = await reports.GetAsync(id, ct);
            return report is null
                ? Results.Content("<!DOCTYPE html><p>Report not found.</p>", "text/html; charset=utf-8", statusCode: 404)
                : Results.Content(ReportService.ToHtml(report), "text/html; charset=utf-8");
        });

        // ---- privacy policy (linked from the app and the Play Store listing)
        app.MapGet("/privacy", () => Results.Content(PrivacyPolicyHtml.Value, "text/html; charset=utf-8"));

        // ---- data export (extracted on the phone)
        api.MapPost("/exports/tiktok", async (ExportPayload payload, ExportService exports, CancellationToken ct) =>
            ToHttp(await exports.IngestAsync(payload, ct)))
            .WithMetadata(new RequestSizeLimitAttribute(MaxExportBytes));

        // ---- dev-only helpers
        if (app.Environment.IsDevelopment())
        {
            api.MapPost("/dev/recompute", async (DailyRecompute recompute, CancellationToken ct) =>
                Results.Ok(new { accountsRecomputed = await recompute.RunAsync(ct) }));
            api.MapGet("/dev/budget", async (Budget budget, ProfileQueue queue,
                Microsoft.Extensions.Options.IOptions<SearchApiOptions> searchApi,
                Microsoft.Extensions.Options.IOptionsMonitor<BudgetOptions> limits, CancellationToken ct) =>
                Results.Ok(new
                {
                    mode = searchApi.Value.Mode.ToString().ToLowerInvariant(),
                    budget = await budget.GetAsync(ct),
                    hardStop = limits.CurrentValue.HardStop,
                    profileQueue = queue.Count,
                }));
        }
    }

    private static IResult InvalidUsername() =>
        Error(400, "invalidUsername", "Usernames use only letters, numbers, \"_\" and \".\" (max 30).");

    private static IResult Error(int status, string reason, string message, string[]? options = null) =>
        Results.Json(new { error = message, reason, options }, Json.Store, statusCode: status);

    private static IResult ToHttp<T>(LookupResult<T> result) =>
        result.Error is { } e ? Error(e.StatusCode, e.Reason, e.Message, e.Options) : Results.Json(result.Value, Json.Store);
}

public sealed record AudienceReportBody(string? PushToken);
