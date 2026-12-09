using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BotReport.MockData;

/// <summary>
/// Deterministic (fixed seed) dummy dataset in SearchApi's exact response shapes (docs/04 → Mock dataset).
/// Every username is fictional and starts with "demo_", so no real person is ever shown with a made-up rating.
///
/// Archetypes:
///   fan        old account, posts, normal follow ratio, friendly comments        → green
///   newfan     2-week-old, 0 posts, follows many, friendly (1 comment per video)  → yellow until ≥ 3 comments seen, then green
///   troll      old account, posts, varied inflammatory comments (3 per video)     → yellow
///   spambot    new, 0 posts, follows thousands, copy-paste spam (3 per video)     → red
///   toxicbot   new, 0 posts, follows thousands, inflammatory (3 per video)        → red
///   deleted    appears as a commenter but has no profile (account gone)           → unknown
/// Pages: demo_green_creator (~2% bot share), demo_yellow_creator (~17%), demo_red_creator (~45%),
///        demo_private_creator (private: no audience report).
/// </summary>
public sealed class Generator
{
    public const string DefaultToday = "2026-12-09";

    private readonly Random _rng = new(42);
    private readonly DateTimeOffset _now;
    private readonly string _out;
    private long _nextCommentId = 7_990_000_000_000_000_000;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public List<string> Fans { get; } = [];
    public List<string> NewFans { get; } = [];
    public List<string> Trolls { get; } = [];
    public List<string> SpamBots { get; } = [];
    public List<string> ToxicBots { get; } = [];
    public Dictionary<string, List<VideoSpec>> PageVideos { get; } = [];

    public sealed record VideoSpec(string Id, string Owner, DateTimeOffset Uploaded, int Duration, long Views, long CommentCount, List<(string Author, string Text)> Comments);

    public Generator(string outputRoot, DateOnly today)
    {
        _out = outputRoot;
        _now = new DateTimeOffset(today.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
    }

    public static void Generate(string outputRoot, DateOnly? today = null) =>
        new Generator(outputRoot, today ?? DateOnly.Parse(DefaultToday, CultureInfo.InvariantCulture)).Run();

    public void Run()
    {
        foreach (var engine in new[] { "tiktok_profile", "tiktok_profile_videos", "tiktok_comments", "tiktok_video" })
        {
            var dir = Path.Combine(_out, engine);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(dir);
        }

        CreateCommenters();
        CreatePage("demo_green_creator", followers: 2_400_000, videoCount: 13, idBase: 7_991_000_000_000_000_000,
            mix: new Mix(Fans: 22, NewFans: 1, Trolls: 0, SpamBots: 0, ToxicBots: 0, Deleted: true));
        CreatePage("demo_yellow_creator", followers: 1_100_000, videoCount: 13, idBase: 7_992_000_000_000_000_000,
            mix: new Mix(Fans: 18, NewFans: 2, Trolls: 2, SpamBots: 2, ToxicBots: 0, Deleted: false));
        CreatePage("demo_red_creator", followers: 860_000, videoCount: 13, idBase: 7_993_000_000_000_000_000,
            mix: new Mix(Fans: 12, NewFans: 0, Trolls: 2, SpamBots: 7, ToxicBots: 3, Deleted: false));
        CreatePrivatePage();
        CreateShortLinks();
        CreateSampleUploads();
    }

    // ------------------------------------------------------------------ people

    private static readonly string[] FanNames =
    [
        "maya", "jonah", "priya", "leo", "sofia", "kai", "amara", "theo", "zara", "eli", "noor", "finn", "ivy", "omar",
        "luna", "rafa", "tess", "milo", "ada", "jude", "nia", "remy", "cleo", "sami", "wren", "otto", "lila", "dev",
        "rosa", "ezra", "mina", "cruz", "hana", "beau", "iris", "nico", "jade", "arlo", "esme", "tobi",
    ];

    private void CreateCommenters()
    {
        foreach (var name in FanNames)
        {
            var u = $"demo_fan_{name}";
            Fans.Add(u);
            WriteProfile(u, ageDays: _rng.Next(730, 2200), posts: _rng.Next(15, 300),
                followers: _rng.Next(80, 3000), following: _rng.Next(40, 500));
        }
        for (var i = 1; i <= 6; i++)
        {
            var u = $"demo_newfan_{i}";
            NewFans.Add(u);
            WriteProfile(u, ageDays: _rng.Next(5, 20), posts: 0, followers: _rng.Next(0, 5), following: _rng.Next(80, 300));
        }
        for (var i = 1; i <= 6; i++)
        {
            var u = $"demo_troll_{i}";
            Trolls.Add(u);
            WriteProfile(u, ageDays: _rng.Next(900, 1800), posts: _rng.Next(12, 60), followers: _rng.Next(100, 900), following: _rng.Next(100, 400));
        }
        for (var i = 0; i < 16; i++)
        {
            var u = $"demo_user{_rng.NextInt64(1_000_000_000, 9_999_999_999)}";
            SpamBots.Add(u);
            WriteProfile(u, ageDays: _rng.Next(3, 20), posts: 0, followers: _rng.Next(0, 10), following: _rng.Next(800, 3000));
        }
        for (var i = 0; i < 6; i++)
        {
            var u = $"demo_user{_rng.NextInt64(1_000_000_000, 9_999_999_999)}";
            ToxicBots.Add(u);
            WriteProfile(u, ageDays: _rng.Next(3, 20), posts: 0, followers: _rng.Next(0, 10), following: _rng.Next(800, 3000));
        }
        // demo_deleted_1 deliberately has no profile file.
    }

    // ------------------------------------------------------------------ comments

    private static readonly string[] FriendlyOpeners = ["omg", "honestly", "ok but", "lol", "wait", "not me", "yesss", "aww", "ngl", "bro"];
    private static readonly string[] FriendlyMiddles =
    [
        "this made my whole day", "the ending got me", "how do you always come up with these", "my mom laughed at this",
        "i've watched this five times", "the editing is so clean", "your dog is the real star", "this is exactly my family",
        "please do a part two", "the timing on that was perfect", "sending this to my sister", "i needed this after work",
        "this deserves way more views", "you never miss", "the background music fits so well", "how is this so relatable",
    ];
    private static readonly string[] FriendlyClosers = ["😂", "❤️", "🙌", "", "!!", " 🔥", " lol", " 💀", " haha", " 🥹"];

    private string FriendlyComment() =>
        $"{Pick(FriendlyOpeners)} {Pick(FriendlyMiddles)}{Pick(FriendlyClosers)}".Trim();

    private static readonly string[] Insults = ["idiot", "clown", "loser", "pathetic", "trash", "garbage", "moron", "fraud"];
    private static readonly string[] TrollTargets =
    [
        "who even watches this", "you are such a", "imagine being this much of a", "this guy is a total",
        "only a", "everyone here is a", "what a", "stop posting you",
    ];
    private static readonly string[] TrollTails = ["", " lol", " honestly", " fr", " smh", " nobody asked", " delete this", " cringe"];

    private string TrollComment() => $"{Pick(TrollTargets)} {Pick(Insults)}{Pick(TrollTails)}";

    private static readonly string[] SpamTexts =
    [
        "Wow amazing content!! Check my profile for more 🔥🔥",
        "Follow me back, I always follow back 💯💯",
        "I made $500 today from home, link in my bio!!",
        "Great video! Visit my page for free giveaways 🎁",
        "Who's watching in 2026? Check my profile 👀",
        "Nice! DM me for a collab opportunity 📩",
    ];

    private static readonly string[] OwnerReplies =
    [
        "thank you all for the love ❤️", "part two is coming friday!", "you guys are the best, seriously",
        "reading every comment rn 😭",
    ];

    private static readonly string[] ToxicTexts =
    [
        "you are so stupid lol",
        "SHUT UP NOBODY CARES ABOUT THIS!!",
        "worst creator on this app, pathetic",
        "this is garbage and so are you",
        "nobody likes you, just quit",
    ];

    // ------------------------------------------------------------------ pages

    private sealed record Mix(int Fans, int NewFans, int Trolls, int SpamBots, int ToxicBots, bool Deleted);

    private void CreatePage(string owner, long followers, int videoCount, long idBase, Mix mix)
    {
        WriteProfile(owner, ageDays: 1600, posts: 420, followers: followers, following: 48, hearts: followers * 31);

        var videos = new List<VideoSpec>();
        for (var i = 0; i < videoCount; i++)
        {
            var id = (idBase + (i + 1) * 1_000_003).ToString(CultureInfo.InvariantCulture);
            var uploaded = _now.AddDays(-(4 + i * 9)).AddHours(-_rng.Next(0, 20));
            var duration = 11 + i * 3; // distinct per video, so the duration filter can tell them apart
            var views = _rng.NextInt64(40_000, 9_000_000);

            var comments = new List<(string, string)>();
            foreach (var u in Sample(Fans, mix.Fans)) comments.Add((u, FriendlyComment()));
            foreach (var u in Sample(NewFans, mix.NewFans)) comments.Add((u, FriendlyComment()));
            foreach (var u in Sample(Trolls, mix.Trolls))
                for (var k = 0; k < 3; k++) comments.Add((u, TrollComment()));
            foreach (var u in Sample(SpamBots, mix.SpamBots))
            {
                var main = Pick(SpamTexts);
                comments.Add((u, main));
                comments.Add((u, main));
                comments.Add((u, Pick(SpamTexts)));
            }
            foreach (var u in Sample(ToxicBots, mix.ToxicBots))
                for (var k = 0; k < 3; k++) comments.Add((u, Pick(ToxicTexts)));
            if (mix.Deleted && i % 2 == 0) comments.Add(("demo_deleted_1", FriendlyComment()));
            if (i % 4 == 0) comments.Add((owner, OwnerReplies[i / 4 % OwnerReplies.Length])); // the owner replying is not a commenter

            Shuffle(comments);
            var commentCount = comments.Count + _rng.Next(200, 40_000);
            var spec = new VideoSpec(id, owner, uploaded, duration, views, commentCount, comments);
            videos.Add(spec);
            WriteComments(spec);
        }
        PageVideos[owner] = videos;

        var profileNode = ProfileNode(owner, ageDays: 1600, posts: 420, followers: followers, following: 48, hearts: followers * 31, isPrivate: false, includeCreatedAt: false);
        WriteVideoList(owner, "popular", profileNode, videos.OrderByDescending(v => v.Views).ToList());
        WriteVideoList(owner, "latest", profileNode, videos.OrderByDescending(v => v.Uploaded).ToList());
    }

    private void CreatePrivatePage()
    {
        const string owner = "demo_private_creator";
        WriteProfile(owner, ageDays: 800, posts: 40, followers: 1200, following: 300, isPrivate: true);
        var profileNode = ProfileNode(owner, 800, 40, 1200, 300, 1200 * 9, isPrivate: true, includeCreatedAt: false);
        WriteVideoList(owner, "popular", profileNode, []);
        WriteVideoList(owner, "latest", profileNode, []);
    }

    /// <summary>Mock short links: https://vm.tiktok.com/ZMdemoRed1/ etc.</summary>
    private void CreateShortLinks()
    {
        WriteShortLink("zmdemored1", PageVideos["demo_red_creator"].OrderByDescending(v => v.Uploaded).First());
        WriteShortLink("zmdemogreen1", PageVideos["demo_green_creator"].OrderByDescending(v => v.Views).First());
        WriteShortLink("zmdemoyellow1", PageVideos["demo_yellow_creator"][2]);
    }

    /// <summary>
    /// Header-only MP4 files (ftyp + moov/mvhd: valid containers with a duration, but no playable frames)
    /// for testing the "upload a file" path from a phone.
    /// </summary>
    private void CreateSampleUploads()
    {
        var dir = Path.Combine(_out, "..", "sample-uploads");
        Directory.CreateDirectory(dir);
        var red = PageVideos["demo_red_creator"][1];
        var green = PageVideos["demo_green_creator"][5];
        File.WriteAllBytes(Path.Combine(dir, $"demo_red_creator_{red.Id}.mp4"), MinimalMp4(red.Duration + 2));
        File.WriteAllBytes(Path.Combine(dir, "my_saved_tiktok.mp4"), MinimalMp4(green.Duration + 2));

        var pasteable = green.Comments.Where(c => c.Author.StartsWith("demo_fan_", StringComparison.Ordinal)).Take(3).Select(c => c.Text);
        File.WriteAllText(Path.Combine(dir, "README.md"),
            "# Sample uploads (generated)\n\n" +
            "Header-only MP4 files for testing video lookups by file. They have a valid duration but no playable frames.\n\n" +
            $"- `demo_red_creator_{red.Id}.mp4`: the video id is in the name. Username: `demo_red_creator`.\n" +
            "- `my_saved_tiktok.mp4`: no id in the name. Username: `demo_green_creator`, plus any of these comments:\n" +
            string.Concat(pasteable.Select(t => $"  - `{t}`\n")) +
            "\nShort links that work against the mock data: `https://vm.tiktok.com/ZMdemoRed1/`, `https://vm.tiktok.com/ZMdemoGreen1/`, `https://vm.tiktok.com/ZMdemoYellow1/`.\n");
    }

    // ------------------------------------------------------------------ writers (SearchApi shapes)

    private void WriteProfile(string username, int ageDays, int posts, long followers, long following, long? hearts = null, bool isPrivate = false)
    {
        var node = new JsonObject
        {
            ["search_metadata"] = Metadata(),
            ["search_parameters"] = new JsonObject { ["engine"] = "tiktok_profile", ["username"] = username },
            ["profile"] = ProfileNode(username, ageDays, posts, followers, following, hearts ?? followers * _rng.Next(2, 40), isPrivate, includeCreatedAt: true),
        };
        Write("tiktok_profile", username, node);
    }

    private JsonObject ProfileNode(string username, int ageDays, int posts, long followers, long following, long hearts, bool isPrivate, bool includeCreatedAt)
    {
        var p = new JsonObject
        {
            ["username"] = username,
            ["link"] = $"https://www.tiktok.com/@{username}",
            ["name"] = username.Replace('_', ' '),
            ["bio"] = "",
            ["is_verified"] = false,
            ["is_private"] = isPrivate,
            ["is_business"] = false,
            ["posts"] = posts,
            ["followers"] = followers,
            ["following"] = following,
            ["hearts"] = hearts,
        };
        if (includeCreatedAt) p["created_at"] = Iso(_now.AddDays(-ageDays).AddHours(-_rng.Next(0, 23)));
        return p;
    }

    private void WriteVideoList(string owner, string sort, JsonObject profile, List<VideoSpec> videos)
    {
        var arr = new JsonArray();
        var position = 1;
        foreach (var v in videos) arr.Add(VideoNode(v, position++));
        var node = new JsonObject
        {
            ["search_metadata"] = Metadata(),
            ["search_parameters"] = new JsonObject { ["engine"] = "tiktok_profile_videos", ["username"] = owner, ["sort_by"] = sort },
            ["profile"] = profile.DeepClone(),
            ["videos"] = arr,
            ["pagination"] = new JsonObject { ["has_more"] = false },
        };
        Write("tiktok_profile_videos", $"{owner}.{sort}", node);
    }

    private static JsonObject VideoNode(VideoSpec v, int position) => new()
    {
        ["position"] = position,
        ["id"] = v.Id,
        ["link"] = $"https://www.tiktok.com/@{v.Owner}/video/{v.Id}",
        ["type"] = "video",
        ["caption"] = $"demo video #{position}",
        ["iso_date"] = Iso(v.Uploaded),
        ["duration"] = v.Duration,
        ["views"] = v.Views,
        ["likes"] = v.Views / 9,
        ["comments"] = v.CommentCount,
        ["shares"] = v.Views / 200,
        ["saves"] = v.Views / 150,
        ["thumbnail"] = $"https://example.invalid/thumbnails/{v.Id}.jpg",
    };

    private void WriteComments(VideoSpec v)
    {
        var arr = new JsonArray();
        var position = 1;
        var t = v.Uploaded.AddMinutes(5);
        foreach (var (author, text) in v.Comments.Take(50)) // one SearchApi page = 50 comments
        {
            t = t.AddMinutes(_rng.Next(1, 90));
            arr.Add(new JsonObject
            {
                ["position"] = position++,
                ["id"] = (_nextCommentId++).ToString(CultureInfo.InvariantCulture),
                ["text"] = text,
                ["likes"] = _rng.Next(0, 900),
                ["replies"] = _rng.Next(0, 4),
                ["iso_date"] = Iso(t),
                ["language"] = "en",
                ["author"] = new JsonObject
                {
                    ["id"] = (6_800_000_000_000_000_000 + StableHash(author) % 1_000_000).ToString(CultureInfo.InvariantCulture),
                    ["username"] = author,
                    ["link"] = $"https://www.tiktok.com/@{author}",
                    ["name"] = author,
                    ["avatar"] = "https://example.invalid/avatar.jpg",
                },
            });
        }
        var node = new JsonObject
        {
            ["search_metadata"] = Metadata(),
            ["search_parameters"] = new JsonObject { ["engine"] = "tiktok_comments", ["video_id"] = v.Id },
            ["video"] = new JsonObject { ["id"] = v.Id, ["link"] = $"https://www.tiktok.com/@{v.Owner}/video/{v.Id}", ["comments"] = v.CommentCount },
            ["comments"] = arr,
            ["pagination"] = new JsonObject { ["next_page_token"] = "mock-next-page" },
        };
        Write("tiktok_comments", v.Id, node);
    }

    private void WriteShortLink(string code, VideoSpec v)
    {
        var node = new JsonObject
        {
            ["search_metadata"] = Metadata(),
            ["search_parameters"] = new JsonObject { ["engine"] = "tiktok_video", ["url"] = $"https://vm.tiktok.com/{code}/" },
            ["video"] = VideoNode(v, 1),
            ["author"] = new JsonObject { ["username"] = v.Owner, ["link"] = $"https://www.tiktok.com/@{v.Owner}" },
        };
        Write("tiktok_video", code, node);
    }

    private JsonObject Metadata() => new()
    {
        ["id"] = "search_mock",
        ["status"] = "Success",
        ["created_at"] = Iso(_now), // when the "request" ran, NOT an account's age
    };

    private void Write(string engine, string name, JsonNode node) =>
        File.WriteAllText(Path.Combine(_out, engine, name + ".json"), node.ToJsonString(_json));

    public static byte[] MinimalMp4(int durationSeconds)
    {
        const uint timescale = 1000;
        var ftyp = new byte[] { 0, 0, 0, 20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 2, 0, (byte)'m', (byte)'p', (byte)'4', (byte)'1' };
        var mvhd = new byte[108];
        BinaryPrimitives.WriteUInt32BigEndian(mvhd, 108);
        "mvhd"u8.CopyTo(mvhd.AsSpan(4));
        // version 0, flags 0, creation 0, modification 0
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(20), timescale);
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(24), (uint)(durationSeconds * timescale));
        var moov = new byte[8 + mvhd.Length];
        BinaryPrimitives.WriteUInt32BigEndian(moov, (uint)moov.Length);
        "moov"u8.CopyTo(moov.AsSpan(4));
        mvhd.CopyTo(moov, 8);
        return [.. ftyp, .. moov];
    }

    // ------------------------------------------------------------------ helpers

    private string Pick(string[] items) => items[_rng.Next(items.Length)];

    private List<string> Sample(List<string> pool, int count) => pool.OrderBy(_ => _rng.Next()).Take(count).ToList();

    private void Shuffle<T>(List<T> list)
    {
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = _rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    /// <summary>FNV-1a: deterministic across runs (string.GetHashCode is randomised per process).</summary>
    private static long StableHash(string s)
    {
        unchecked
        {
            ulong h = 14695981039346656037;
            foreach (var ch in s) { h ^= ch; h *= 1099511628211; }
            return (long)(h & 0x7FFF_FFFF_FFFF_FFFF);
        }
    }

    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
