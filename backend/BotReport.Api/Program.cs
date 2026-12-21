using BotReport.Api;
using BotReport.Api.Endpoints;
using BotReport.Api.ExportIngest;
using BotReport.Api.Lookups;
using BotReport.Api.Notifications;
using BotReport.Api.Reports;
using BotReport.Api.Scoring;
using BotReport.Api.SearchApi;
using BotReport.Api.Storage;
using Microsoft.AspNetCore.Diagnostics;

var builder = WebApplication.CreateBuilder(args);

// Optional log file next to the console log (Logging:File:Path, set in Development).
if (builder.Configuration["Logging:File:Path"] is { Length: > 0 } logPath)
    builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(builder.Environment.ContentRootPath, logPath)));

builder.Services.ConfigureHttpJsonOptions(o => Json.Configure(o.SerializerOptions));

builder.Services.Configure<ScoringOptions>(builder.Configuration.GetSection("Scoring"));
builder.Services.Configure<BudgetOptions>(builder.Configuration.GetSection("Budget"));
builder.Services.Configure<DocStoreOptions>(builder.Configuration.GetSection("DocStore"));
builder.Services.Configure<MockSearchApiOptions>(builder.Configuration.GetSection("MockSearchApi"));
builder.Services.Configure<SearchApiOptions>(builder.Configuration.GetSection("SearchApi"));

var searchApi = builder.Configuration.GetSection("SearchApi").Get<SearchApiOptions>() ?? new SearchApiOptions();
var live = searchApi.Mode == SearchApiMode.Live;
if (live)
{
    // Real data lives in its own store, and the optional test cap lowers the monthly hard stop.
    builder.Services.PostConfigure<DocStoreOptions>(o => o.Root = o.LiveRoot);
    if (searchApi.TestHardStop is { } cap)
        builder.Services.PostConfigure<BudgetOptions>(o => o.HardStop = Math.Min(o.HardStop, cap));
}
// Optional smaller commenter sample, so test reports cost fewer searches.
if (searchApi.TestCommenterSample is { } sample and > 0)
    builder.Services.PostConfigure<ScoringOptions>(o =>
    {
        o.AudienceSamplePerVideo = Math.Min(o.AudienceSamplePerVideo, sample);
        o.VideoCommenterLimit = Math.Min(o.VideoCommenterLimit, sample);
        // 60% of the sample must be rated (3 of 5), so one private or missing commenter doesn't drop the video.
        o.MinScoredCommenters = Math.Min(o.MinScoredCommenters, Math.Max(1, (int)Math.Ceiling(sample * 0.6)));
    });
builder.Services.Configure<ReportOptions>(builder.Configuration.GetSection("Reports"));
builder.Services.Configure<PushOptions>(builder.Configuration.GetSection("Push"));
builder.Services.Configure<DailyRecomputeOptions>(builder.Configuration.GetSection("DailyRecompute"));

// On the server, Caddy terminates HTTPS and forwards to us on localhost (docs/05-hosting.md). Trust its
// X-Forwarded-* headers (only from loopback, the default) so the client's real IP reaches the rate limits.
builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(o =>
    o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                       | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto);
var rateLimits = builder.Configuration.GetSection("RateLimits").Get<RateLimitOptions>() ?? new RateLimitOptions();
if (rateLimits.Enabled) builder.Services.AddBotReportRateLimits(rateLimits);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IDocumentStore, JsonFileDocumentStore>();
builder.Services.AddSingleton<Budget>();
if (live) builder.Services.AddSingleton<ISearchApiClient, HttpSearchApiClient>();
else builder.Services.AddSingleton<ISearchApiClient, FileSearchApiClient>();
builder.Services.AddSingleton<IInflammatoryClassifier, LexiconInflammatoryClassifier>(); // iteration 2: ONNX model
builder.Services.AddSingleton<CommentIngest>();
builder.Services.AddSingleton<AccountService>();
builder.Services.AddSingleton<VideoService>();
builder.Services.AddSingleton<LookupService>();
builder.Services.AddSingleton<ReportService>();
builder.Services.AddSingleton<ExportService>();
builder.Services.AddSingleton<DailyRecompute>();
builder.Services.AddSingleton<IPushSender, ExpoPushSender>();
builder.Services.AddSingleton<ReportNotifier>();
builder.Services.AddSingleton<ProfileQueue>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ProfileQueue>());
builder.Services.AddHostedService<DailyRecomputeService>();

var app = builder.Build();

// Share links are built from PublicBaseUrl: on the server it must be the real https address.
var publicBaseUrl = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ReportOptions>>().Value.PublicBaseUrl;
if (!app.Environment.IsDevelopment() && (publicBaseUrl.Contains("localhost") || publicBaseUrl.Contains("YOUR-DOMAIN")))
    throw new InvalidOperationException(
        $"Reports:PublicBaseUrl is '{publicBaseUrl}'. Set it to the API's public address (e.g. https://api.example.com) in appsettings.Production.json.");

app.UseForwardedHeaders();
if (rateLimits.Enabled) app.UseRateLimiter();

// Fail at startup, not on the first lookup, if Live mode has no key.
app.Services.GetRequiredService<ISearchApiClient>();
app.Logger.LogInformation("SearchApi mode: {Mode}. Doc store: {Root}. Monthly hard stop: {HardStop} calls. Commenters per video: {Sample}.",
    searchApi.Mode,
    app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<DocStoreOptions>>().Value.Root,
    app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<BudgetOptions>>().CurrentValue.HardStop,
    app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<ScoringOptions>>().CurrentValue.AudienceSamplePerVideo);

// The monthly SearchApi budget is used up → 429 with a plain message (docs/02).
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var (status, reason, message) = error switch
    {
        BudgetExhaustedException => (429, "budgetExhausted", "We've used up this month's lookups. Please try again next month."),
        HttpRequestException => (503, "dataSourceUnavailable", "Our data source isn't responding right now. Please try again in a few minutes."),
        SearchApiConfigurationException => (503, "dataSourceUnavailable", "Lookups are temporarily unavailable."),
        _ => (500, "serverError", "Something went wrong."),
    };
    if (status >= 500) app.Logger.LogError(error, "Request failed");
    context.Response.StatusCode = status;
    await context.Response.WriteAsJsonAsync(new { error = message, reason }, Json.Store);
}));

// `dotnet run --project BotReport.Api -- probe [shortLink] [privateUsername]`: check the live connection and exit.
if (args.Length > 0 && args[0] == "probe")
    return await SearchApiProbe.RunAsync(app.Services.GetRequiredService<ISearchApiClient>(), ProbeArguments(args[1..]));

// Settings ("--Section:Key=value" or "--key value") aren't probe arguments.
static string[] ProbeArguments(string[] rest)
{
    var result = new List<string>();
    for (var i = 0; i < rest.Length; i++)
    {
        if (!rest[i].StartsWith("--")) { result.Add(rest[i]); continue; }
        if (!rest[i].Contains('=')) i++; // skip the value of "--key value"
    }
    return [.. result];
}

app.MapGet("/", () => Results.Text("Bot Report API is running."));
app.MapBotReportEndpoints();

app.Run();
return 0;

public partial class Program; // for WebApplicationFactory in tests
