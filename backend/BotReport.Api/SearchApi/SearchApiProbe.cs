namespace BotReport.Api.SearchApi;

/// <summary>
/// One-off check of the live connection (about 5 credits):
///   dotnet run --project BotReport.Api -- probe [shortLink] [privateUsername]
/// Makes one call per engine plus a made-up username, prints what parsed (shapes and counts, no personal
/// data), and, with RecordResponses on, saves the raw responses to data/searchapi-recorded for inspection.
/// Public, well-known accounts only.
/// </summary>
public static class SearchApiProbe
{
    public static async Task<int> RunAsync(ISearchApiClient client, string[] args)
    {
        if (client is not HttpSearchApiClient)
        {
            Console.WriteLine("SearchApi:Mode is Mock. Run with --SearchApi:Mode=Live (and the key in user-secrets).");
            return 1;
        }
        var shortLink = args.ElementAtOrDefault(0);
        var privateUser = args.ElementAtOrDefault(1);
        var failures = 0;

        async Task Step(string name, Func<Task<string>> run)
        {
            try { Console.WriteLine($"✔ {name}: {await run()}"); }
            catch (Exception ex) { failures++; Console.WriteLine($"✘ {name}: {ex.GetType().Name}: {ex.Message}"); }
        }

        await Step("tiktok_profile (therock)", async () =>
        {
            var p = (await client.GetProfileAsync("therock", Lane.User))?.Profile;
            return p is null ? "NULL (unexpected)"
                : $"created_at={(p.CreatedAt is null ? "MISSING" : "present")}, posts={p.Posts}, private={p.IsPrivate}, followers>0={p.Followers > 0}";
        });

        await Step("tiktok_profile (made-up user)", async () =>
        {
            var r = await client.GetProfileAsync("zz_botreport_probe_x7q9", Lane.User);
            return r is null ? "null → shown as \"not found\" (expected)" : $"UNEXPECTED: got a profile (private={r.Profile?.IsPrivate})";
        });

        if (privateUser is not null)
            await Step($"tiktok_profile (private: {privateUser})", async () =>
            {
                var p = (await client.GetProfileAsync(privateUser, Lane.User))?.Profile;
                return p is null ? "null" : $"is_private={p.IsPrivate}, created_at={(p.CreatedAt is null ? "MISSING" : "present")}";
            });

        string? videoId = null;
        await Step("tiktok_profile_videos (khaby.lame, popular)", async () =>
        {
            var r = await client.GetProfileVideosAsync("khaby.lame", VideoSort.Popular, Lane.User);
            videoId = r?.Videos.FirstOrDefault()?.Id;
            return r is null ? "NULL (unexpected)"
                : $"{r.Videos.Count} videos, ids numeric={r.Videos.All(v => v.Id.All(char.IsAsciiDigit))}, " +
                  $"duration present={r.Videos.Count(v => v.Duration is not null)}/{r.Videos.Count}, iso_date present={r.Videos.Count(v => v.IsoDate is not null)}/{r.Videos.Count}";
        });

        if (videoId is not null)
        {
            await Step($"tiktok_comments (video_id={videoId})", async () =>
            {
                var r = await client.GetCommentsAsync(videoId, Lane.User);
                return r is null ? "NULL (video_id may not be accepted: switch to url)"
                    : $"{r.Comments.Count} comments, authors with username={r.Comments.Count(c => c.Author.Username.Length > 0)}, " +
                      $"iso_date present={r.Comments.Count(c => c.IsoDate is not null)}, next page={(r.Pagination?.NextPageToken is null ? "no" : "yes")}";
            });
        }

        if (shortLink is not null)
            await Step("tiktok_video (short link)", async () =>
            {
                var r = await client.GetVideoAsync(shortLink, Lane.User);
                return r?.Video is null ? "NULL"
                    : $"video id numeric={r.Video.Id.All(char.IsAsciiDigit)}, author username present={!string.IsNullOrEmpty(r.Author?.Username)}";
            });
        else
            Console.WriteLine("– tiktok_video skipped (pass a short link as the first argument to test it)");

        Console.WriteLine(failures == 0 ? "Probe finished." : $"Probe finished with {failures} failure(s).");
        return failures == 0 ? 0 : 2;
    }
}
