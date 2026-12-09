using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotReport.Api;

public static class Json
{
    /// <summary>Our own documents and API responses: camelCase, enums as lower-case strings.</summary>
    public static readonly JsonSerializerOptions Store = Configure(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true, // the doc store is meant to be human-readable
    });

    /// <summary>SearchApi responses: snake_case.</summary>
    public static readonly JsonSerializerOptions SearchApi = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static JsonSerializerOptions Configure(JsonSerializerOptions o)
    {
        o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return o;
    }
}
