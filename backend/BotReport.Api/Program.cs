using BotReport.Api;
using BotReport.Api.Endpoints;
using BotReport.Api.ExportIngest;
using BotReport.Api.Lookups;
using BotReport.Api.Reports;
using BotReport.Api.Scoring;
using BotReport.Api.SearchApi;
using BotReport.Api.Storage;
using Microsoft.AspNetCore.Diagnostics;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(o => Json.Configure(o.SerializerOptions));

builder.Services.Configure<ScoringOptions>(builder.Configuration.GetSection("Scoring"));
builder.Services.Configure<BudgetOptions>(builder.Configuration.GetSection("Budget"));
builder.Services.Configure<DocStoreOptions>(builder.Configuration.GetSection("DocStore"));
builder.Services.Configure<MockSearchApiOptions>(builder.Configuration.GetSection("MockSearchApi"));
builder.Services.Configure<ReportOptions>(builder.Configuration.GetSection("Reports"));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IDocumentStore, JsonFileDocumentStore>();
builder.Services.AddSingleton<Budget>();
builder.Services.AddSingleton<ISearchApiClient, FileSearchApiClient>(); // iteration 2: HttpSearchApiClient
builder.Services.AddSingleton<IInflammatoryClassifier, LexiconInflammatoryClassifier>(); // iteration 2: ONNX model
builder.Services.AddSingleton<CommentIngest>();
builder.Services.AddSingleton<AccountService>();
builder.Services.AddSingleton<VideoService>();
builder.Services.AddSingleton<LookupService>();
builder.Services.AddSingleton<ReportService>();
builder.Services.AddSingleton<ExportService>();
builder.Services.AddSingleton<DailyRecompute>();
builder.Services.AddSingleton<ProfileQueue>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ProfileQueue>());

var app = builder.Build();

// The monthly SearchApi budget is used up → 429 with a plain message (docs/02).
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var (status, reason, message) = error is BudgetExhaustedException
        ? (429, "budgetExhausted", "We've used up this month's lookups. Please try again next month.")
        : (500, "serverError", "Something went wrong.");
    context.Response.StatusCode = status;
    await context.Response.WriteAsJsonAsync(new { error = message, reason }, Json.Store);
}));

app.MapGet("/", () => Results.Text("Bot Report API is running."));
app.MapBotReportEndpoints();

app.Run();

public partial class Program; // for WebApplicationFactory in tests
