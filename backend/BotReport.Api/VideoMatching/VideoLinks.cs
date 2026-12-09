using System.Text.RegularExpressions;

namespace BotReport.Api.VideoMatching;

public enum LinkKind { Full, Short, Invalid }

public sealed record ParsedLink(LinkKind Kind, string? VideoId = null, string? Owner = null, string? Url = null);

/// <summary>Parses TikTok share links and downloaded-file names (docs/04 → Part A).</summary>
public static partial class VideoLinks
{
    public static ParsedLink Parse(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.Length is 0 or > 500) return new ParsedLink(LinkKind.Invalid);

        var full = FullLink().Match(text);
        if (full.Success)
            return new ParsedLink(LinkKind.Full, full.Groups["id"].Value, full.Groups["user"].Value.ToLowerInvariant(), text);

        var shortLink = ShortLink().Match(text);
        if (shortLink.Success)
        {
            var url = shortLink.Value.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? shortLink.Value : "https://" + shortLink.Value;
            return new ParsedLink(LinkKind.Short, Url: url);
        }
        return new ParsedLink(LinkKind.Invalid);
    }

    /// <summary>A 18–20 digit run in the file name (not part of a longer number), or null.</summary>
    public static string? IdFromFileName(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        var m = FileNameId().Match(Path.GetFileName(fileName));
        return m.Success ? m.Value : null;
    }

    [GeneratedRegex(@"^(?:https?://)?(?:www\.|m\.)?tiktok\.com/@(?<user>[A-Za-z0-9._]{1,30})/(?:video|photo)/(?<id>\d{8,25})", RegexOptions.IgnoreCase)]
    private static partial Regex FullLink();

    [GeneratedRegex(@"^(?:https?://)?(?:(?:vm|vt)\.tiktok\.com/|(?:www\.)?tiktok\.com/t/)[A-Za-z0-9]+/?", RegexOptions.IgnoreCase)]
    private static partial Regex ShortLink();

    [GeneratedRegex(@"(?<!\d)\d{18,20}(?!\d)")]
    private static partial Regex FileNameId();
}
