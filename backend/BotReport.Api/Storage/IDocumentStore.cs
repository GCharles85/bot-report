namespace BotReport.Api.Storage;

/// <summary>
/// Stores JSON documents by collection + key. Every read is "get by key"; there is no querying.
/// See docs/01-architecture.md → "Storage: JSON files".
/// </summary>
public interface IDocumentStore
{
    Task<T?> GetAsync<T>(string collection, string key, CancellationToken ct = default) where T : class;

    Task PutAsync<T>(string collection, string key, T document, CancellationToken ct = default) where T : class;

    /// <summary>
    /// Locked read-modify-write. <paramref name="update"/> receives the current document (null if missing)
    /// and returns the document to save. Keep it free of other store calls, so locks never nest.
    /// </summary>
    Task<T> UpdateAsync<T>(string collection, string key, Func<T?, T> update, CancellationToken ct = default) where T : class;

    IAsyncEnumerable<string> ListKeysAsync(string collection, CancellationToken ct = default);
}

public static class Collections
{
    public const string Accounts = "accounts";
    public const string Videos = "videos";
    public const string Reports = "reports";
    public const string CommentIndex = "comment-index";
    public const string System = "system";
}
