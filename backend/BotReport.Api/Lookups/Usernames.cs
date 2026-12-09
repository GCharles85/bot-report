using System.Text.RegularExpressions;

namespace BotReport.Api.Lookups;

public static partial class Usernames
{
    /// <summary>
    /// Trims, drops a leading "@", lower-cases, then requires TikTok's username characters
    /// (letters, digits, "_" and "."), 1–30 long. Rejects anything else before it can become a file path.
    /// </summary>
    public static bool TryNormalize(string? input, out string username)
    {
        username = (input ?? "").Trim().TrimStart('@').ToLowerInvariant();
        return Pattern().IsMatch(username) && !username.StartsWith('.');
    }

    [GeneratedRegex("^[a-z0-9._]{1,30}$")]
    private static partial Regex Pattern();
}
