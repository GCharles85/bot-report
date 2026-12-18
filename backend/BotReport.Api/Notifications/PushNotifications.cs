using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace BotReport.Api.Notifications;

public sealed class PushOptions
{
    /// <summary>Off → notifications are silently skipped (tokens are still cleaned up).</summary>
    public bool Enabled { get; set; } = true;
    public string Endpoint { get; set; } = "https://exp.host/--/api/v2/push/send";
    /// <summary>Only needed if "enhanced security for push notifications" is on in the Expo dashboard. User-secrets only.</summary>
    public string? ExpoAccessToken { get; set; }
    public int TimeoutSeconds { get; set; } = 10;
}

/// <summary>One notification to one phone. <see cref="Data"/> tells the app what to open when it's tapped.</summary>
public sealed record PushMessage(string To, string Title, string Body, IReadOnlyDictionary<string, string> Data);

public interface IPushSender
{
    /// <summary>Sends the messages; returns the tokens that are no longer valid (app uninstalled etc.).</summary>
    Task<IReadOnlyCollection<string>> SendAsync(IReadOnlyList<PushMessage> messages, CancellationToken ct = default);
}

public static class PushTokens
{
    /// <summary>At most this many phones per piece of work (e.g. a report requested from two phones).</summary>
    public const int MaxPerItem = 5;

    /// <summary>Expo push tokens look like ExponentPushToken[xxxxxxxx] (older: ExpoPushToken[...]).</summary>
    public static bool IsValid(string? token) =>
        token is { Length: > 20 and <= 200 }
        && (token.StartsWith("ExponentPushToken[", StringComparison.Ordinal) || token.StartsWith("ExpoPushToken[", StringComparison.Ordinal))
        && token.EndsWith(']')
        && token.All(c => c > ' ' && c < 127);

    /// <summary>Adds a token to a list without duplicates, keeping the newest few.</summary>
    public static void Add(List<string> tokens, string token)
    {
        tokens.Remove(token);
        tokens.Add(token);
        if (tokens.Count > MaxPerItem) tokens.RemoveRange(0, tokens.Count - MaxPerItem);
    }
}

/// <summary>
/// Sends through Expo's push service (docs/02 → Expo push service): one POST per batch of up to 100.
/// A failure is logged and never thrown: a missed notification must not break a report.
/// </summary>
public sealed class ExpoPushSender : IPushSender, IDisposable
{
    private const int BatchSize = 100;
    private readonly HttpClient _http;
    private readonly IOptionsMonitor<PushOptions> _options;
    private readonly ILogger<ExpoPushSender> _log;

    public ExpoPushSender(IOptionsMonitor<PushOptions> options, ILogger<ExpoPushSender> log)
        : this(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }, options, log) { }

    public ExpoPushSender(HttpMessageHandler handler, IOptionsMonitor<PushOptions> options, ILogger<ExpoPushSender> log)
    {
        _http = new HttpClient(handler);
        _options = options;
        _log = log;
    }

    public async Task<IReadOnlyCollection<string>> SendAsync(IReadOnlyList<PushMessage> messages, CancellationToken ct = default)
    {
        var o = _options.CurrentValue;
        var dead = new List<string>();
        if (!o.Enabled || messages.Count == 0) return dead;

        foreach (var batch in messages.Chunk(BatchSize))
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, o.Endpoint)
                {
                    Content = JsonContent.Create(batch.Select(m => new ExpoMessage
                    {
                        To = m.To, Title = m.Title, Body = m.Body, Data = m.Data,
                    }).ToList(), options: Wire),
                };
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (!string.IsNullOrWhiteSpace(o.ExpoAccessToken))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.ExpoAccessToken);

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(o.TimeoutSeconds));
                using var response = await _http.SendAsync(request, timeout.Token);
                var body = await response.Content.ReadAsStringAsync(timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    _log.LogWarning("Expo push failed ({Status}) for {Count} notification(s): {Body}",
                        (int)response.StatusCode, batch.Length, Truncate(body));
                    continue;
                }

                var tickets = JsonSerializer.Deserialize<ExpoResponse>(body, Wire)?.Data ?? [];
                for (var i = 0; i < tickets.Count && i < batch.Length; i++)
                {
                    if (tickets[i].Status == "ok") continue;
                    var error = tickets[i].Details?.Error;
                    if (error == "DeviceNotRegistered") dead.Add(batch[i].To);
                    _log.LogWarning("Expo push ticket error {Error}: {Message}", error ?? "unknown", tickets[i].Message);
                }
                _log.LogInformation("Sent {Count} notification(s) ({Failed} failed).", batch.Length, tickets.Count(t => t.Status != "ok"));
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException && !ct.IsCancellationRequested)
            {
                _log.LogWarning("Expo push failed for {Count} notification(s): {Error}", batch.Length, ex.Message);
            }
        }
        return dead;
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300] + "…";

    public void Dispose() => _http.Dispose();

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed class ExpoMessage
    {
        public string To { get; set; } = "";
        public string Title { get; set; } = "";
        public string Body { get; set; } = "";
        public IReadOnlyDictionary<string, string>? Data { get; set; }
        /// <summary>Must match the channel the app creates (mobile/src/notifications.ts).</summary>
        public string ChannelId { get; set; } = "reports";
        public string Priority { get; set; } = "high";
        public string Sound { get; set; } = "default";
    }

    private sealed class ExpoResponse
    {
        public List<ExpoTicket> Data { get; set; } = [];
    }

    private sealed class ExpoTicket
    {
        public string Status { get; set; } = "";
        public string? Message { get; set; }
        public ExpoTicketDetails? Details { get; set; }
    }

    private sealed class ExpoTicketDetails
    {
        public string? Error { get; set; }
    }
}
