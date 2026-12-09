using BotReport.Api.Scoring;
using BotReport.Api.Storage;
using Microsoft.Extensions.Options;

namespace BotReport.Api.Lookups;

public sealed record IncomingComment(string Id, string Author, string? VideoId, string Text, DateTimeOffset? IsoDate, string Source);

/// <summary>
/// Stores comments under their authors (keyed by comment id, so seeing a comment twice changes nothing)
/// and in the cross-account comment-text index.
/// </summary>
public sealed class CommentIngest(IDocumentStore store, IInflammatoryClassifier classifier, IOptionsMonitor<ScoringOptions> scoring)
{
    public async Task IngestAsync(IEnumerable<IncomingComment> comments, CancellationToken ct = default)
    {
        var o = scoring.CurrentValue;
        foreach (var group in comments.GroupBy(c => c.Author))
        {
            var author = group.Key;
            var incoming = group.ToList();
            await store.UpdateAsync<AccountDoc>(Collections.Accounts, author, existing =>
            {
                var doc = existing ?? new AccountDoc { Username = author };
                var known = doc.Comments.Select(c => c.Id).ToHashSet();
                foreach (var c in incoming.Where(c => known.Add(c.Id)))
                {
                    doc.Comments.Add(new StoredComment
                    {
                        Id = c.Id, VideoId = c.VideoId, Text = c.Text, IsoDate = c.IsoDate,
                        Inflammatory = classifier.IsInflammatory(c.Text), Source = c.Source,
                    });
                }
                if (doc.Comments.Count > o.MaxStoredCommentsPerAccount)
                {
                    doc.Comments = doc.Comments
                        .OrderBy(c => c.IsoDate ?? DateTimeOffset.MinValue)
                        .TakeLast(o.MaxStoredCommentsPerAccount).ToList();
                }
                return doc;
            }, ct);

            foreach (var c in incoming)
            {
                var normalized = TextTools.Normalize(c.Text);
                if (normalized.Length < o.CrossAccountMinTextLength) continue;
                await store.UpdateAsync<CommentIndexDoc>(Collections.CommentIndex, TextTools.HashKey(normalized), existing =>
                {
                    var doc = existing ?? new CommentIndexDoc { NormalizedText = normalized };
                    if (!doc.Entries.Any(e => e.CommentId == c.Id))
                        doc.Entries.Add(new CommentIndexEntry { Author = author, CommentId = c.Id });
                    return doc;
                }, ct);
            }
        }
    }
}
