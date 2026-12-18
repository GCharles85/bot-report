namespace BotReport.Api.SearchApi;

// Shapes match SearchApi's documented responses (snake_case on the wire; see Json.SearchApi).
// Only the fields we use are declared; the rest are ignored.

public sealed class SaProfile
{
    public string? Id { get; set; }
    public string Username { get; set; } = "";
    public string? Name { get; set; }
    public string? Bio { get; set; }
    public bool IsVerified { get; set; }
    public bool IsPrivate { get; set; }
    public int Posts { get; set; }
    public long Followers { get; set; }
    public long Following { get; set; }
    public long Hearts { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public sealed class SaProfileResponse
{
    public SaProfile? Profile { get; set; }
}

public sealed class SaVideo
{
    public string Id { get; set; } = "";
    public string? Link { get; set; }
    public string? Caption { get; set; }
    public DateTimeOffset? IsoDate { get; set; }
    public int? Duration { get; set; }
    public long Views { get; set; }
    public long Likes { get; set; }
    /// <summary>Null if SearchApi left it out (so "unknown" isn't mistaken for "no comments").</summary>
    public long? Comments { get; set; }
    public string? Thumbnail { get; set; }
}

public sealed class SaPagination
{
    public bool HasMore { get; set; }
    public string? NextPageToken { get; set; }
}

public sealed class SaProfileVideosResponse
{
    public SaProfile? Profile { get; set; }
    public List<SaVideo> Videos { get; set; } = [];
    public SaPagination? Pagination { get; set; }
}

public sealed class SaCommentAuthor
{
    public string? Id { get; set; }
    public string Username { get; set; } = "";
    public string? Name { get; set; }
}

public sealed class SaComment
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public long Likes { get; set; }
    public long Replies { get; set; }
    public DateTimeOffset? IsoDate { get; set; }
    public string? Language { get; set; }
    public SaCommentAuthor Author { get; set; } = new();
}

public sealed class SaCommentsVideo
{
    public string Id { get; set; } = "";
    public string? Link { get; set; }
    public long Comments { get; set; }
}

public sealed class SaCommentsResponse
{
    public SaCommentsVideo? Video { get; set; }
    public List<SaComment> Comments { get; set; } = [];
    public SaPagination? Pagination { get; set; }
}

public sealed class SaVideoResponse
{
    public SaVideo? Video { get; set; }
    public SaProfile? Author { get; set; }
}
