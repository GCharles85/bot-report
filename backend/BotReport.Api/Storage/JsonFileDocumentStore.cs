using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace BotReport.Api.Storage;

public sealed class DocStoreOptions
{
    /// <summary>Folder holding the doc store. Relative paths resolve against the content root.</summary>
    public string Root { get; set; } = "../../data/docstore";

    /// <summary>Used instead of <see cref="Root"/> when SearchApi:Mode is Live, so real data never mixes with demo data.</summary>
    public string LiveRoot { get; set; } = "../../data/docstore-live";
}

/// <summary>
/// One JSON file per document: {Root}/{collection}/{key}.json.
/// Rules (docs/01): crash-safe writes (temp file + rename), one writer per document, validated names.
/// </summary>
public sealed partial class JsonFileDocumentStore : IDocumentStore
{
    private readonly string _root;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public JsonFileDocumentStore(IOptions<DocStoreOptions> options, IHostEnvironment env)
        : this(Path.GetFullPath(Path.Combine(env.ContentRootPath, options.Value.Root))) { }

    public JsonFileDocumentStore(string absoluteRoot)
    {
        _root = absoluteRoot;
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;

    public async Task<T?> GetAsync<T>(string collection, string key, CancellationToken ct = default) where T : class
    {
        var path = PathFor(collection, key);
        // Reads take the document's lock too: on Windows a file can't be replaced while it's open,
        // so readers and writers of the same document must not overlap (single process, so this is enough).
        var gate = LockFor(path);
        await gate.WaitAsync(ct);
        try { return await ReadAsync<T>(path, ct); }
        finally { gate.Release(); }
    }

    public async Task PutAsync<T>(string collection, string key, T document, CancellationToken ct = default) where T : class
    {
        var path = PathFor(collection, key);
        var gate = LockFor(path);
        await gate.WaitAsync(ct);
        try { await WriteAsync(path, document, ct); }
        finally { gate.Release(); }
    }

    public async Task<T> UpdateAsync<T>(string collection, string key, Func<T?, T> update, CancellationToken ct = default) where T : class
    {
        var path = PathFor(collection, key);
        var gate = LockFor(path);
        await gate.WaitAsync(ct);
        try
        {
            var current = await ReadAsync<T>(path, ct);
            var next = update(current);
            await WriteAsync(path, next, ct);
            return next;
        }
        finally { gate.Release(); }
    }

    public async IAsyncEnumerable<string> ListKeysAsync(string collection, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ValidateCollection(collection);
        var dir = Path.Combine(_root, collection);
        if (!Directory.Exists(dir)) yield break;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            yield return Path.GetFileNameWithoutExtension(file);
        }
        await Task.CompletedTask;
    }

    private string PathFor(string collection, string key)
    {
        ValidateCollection(collection);
        if (!KeyPattern().IsMatch(key) || key.StartsWith('.'))
            throw new ArgumentException($"Invalid document key '{key}'.", nameof(key));
        return Path.Combine(_root, collection, key + ".json");
    }

    private static void ValidateCollection(string collection)
    {
        if (!CollectionPattern().IsMatch(collection))
            throw new ArgumentException($"Invalid collection '{collection}'.", nameof(collection));
    }

    // Keys are lower-case only: Windows file names are case-insensitive, so "Abc" and "abc" would collide.
    [GeneratedRegex("^[a-z0-9._-]{1,64}$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex("^[a-z][a-z0-9-]{0,31}$")]
    private static partial Regex CollectionPattern();

    private SemaphoreSlim LockFor(string path) => _locks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));

    private static async Task<T?> ReadAsync<T>(string path, CancellationToken ct) where T : class
    {
        if (!File.Exists(path)) return null;
        // FileShare.Delete lets a concurrent writer replace the file while we read it.
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
        return await JsonSerializer.DeserializeAsync<T>(stream, Json.Store, ct);
    }

    private static async Task WriteAsync<T>(string path, T document, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
        {
            await JsonSerializer.SerializeAsync(stream, document, Json.Store, ct);
        }
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 8)
            {
                // Outside processes (antivirus, search indexer, an editor) can briefly hold the file open.
                await Task.Delay(25 * attempt, ct);
            }
        }
    }
}
