# 01 — Architecture

Status: draft v2 (redesigned 2026-12-09). Nothing is built yet.

## Goals

1. **Account lookup.** A user enters a TikTok username and gets:
   - the **account rating** (red / yellow / green): how likely the account itself is a bot. Costs ≤ 1 API call.
   - a **report**: the account's videos that have **already been scored**, plus its audience rating if ≥ 3 videos are scored. Shareable as a link and downloadable as a CSV.
   - a **"Get audience report"** button that scores **10 of the account's videos (7 most popular + 3 most recent)** on demand ([02](02-data-sources-and-rate-limits.md#user-lookups-and-what-they-cost)).
2. **Video lookup.** A user identifies one video (share link, or file + username) and gets **a rating only**. It may say "updating…" for a couple of minutes while unknown commenters are scored.
3. **TikTok data export upload.** The app extracts a few fields **on the phone** and uploads only those. The user gets their own account rating.
4. **Disputes.** An account owner disputes their rating by proving ownership with a code in their TikTok bio. The admin reviews it (iteration 2).
5. **Background service.** It keeps pulling account profiles (1 call each) and discovers new accounts through popular videos' comments.

Terminology: a "**page**" is an account whose videos we analyse; a "**commenter**" is an account that commented on one. Both are TikTok accounts, scored by the same account-scoring function ([03](03-scoring.md)).

## Shape: a modular monolith

```
┌───────────────────────┐        HTTPS/JSON        ┌──────────────────────────────────────────┐
│  Expo app             │ ───────────────────────▶ │  BotReport.Api  (ASP.NET Core, .NET 10)  │
│  iOS / Android        │ ◀─────────────────────── │                                          │
└───────────────────────┘                          │  Endpoints  (minimal APIs + /admin page) │
                                                   │  ├─ Scoring        (pure functions)      │
                                                   │  ├─ Lookups        (account/video/audience)
                                                   │  ├─ Reports        (build, CSV, links)   │
                                                   │  ├─ VideoMatching  (link/file → id)      │
                                                   │  ├─ ExportIngest   (validate payload)    │
                                                   │  ├─ Disputes       (codes, bio checks)   │
                                                   │  └─ Background     (BackgroundService:   │
                                                   │                     pull, discover, daily)│
                                                   │        │                                 │
                                                   │  ISearchApiClient      IDocumentStore    │
                                                   └────────┼──────────────────────┼──────────┘
                                                            ▼                      ▼
                                             iteration 1: data/searchapi-mock   data/docstore (JSON files)
                                             iteration 2: searchapi.io          data/docstore (JSON files, EBS on AWS)
```

There is one deployable process. Only `ISearchApiClient` changes between iterations:

| Interface | Iteration 1 (POC) | Iteration 2 |
|---|---|---|
| `ISearchApiClient` | `FileSearchApiClient` reads `data/searchapi-mock/**.json` | `HttpSearchApiClient`, paced, budgeted and retried ([02](02-data-sources-and-rate-limits.md)) |
| `IDocumentStore` | `JsonFileDocumentStore` | same |

The mock files use **the exact SearchApi response shapes**, so the swap needs no other code changes.

## Repository layout (planned)

```
bot-report/
├─ README.md
├─ docs/
├─ backend/
│  ├─ BotReport.sln
│  ├─ BotReport.Api/
│  │  ├─ Program.cs
│  │  ├─ Endpoints/        Accounts, Videos, Reports, Exports, Disputes, Admin
│  │  ├─ Scoring/          AccountScorer, VideoScorer, AudienceScorer, InflammatoryClassifier, SpamDetector, ScoringOptions
│  │  ├─ Lookups/          AccountLookup, VideoLookup, AudienceReport, ProfileQueue
│  │  ├─ Reports/          ReportBuilder, CsvWriter, ReportIdGenerator
│  │  ├─ SearchApi/        ISearchApiClient, FileSearchApiClient, HttpSearchApiClient (it. 2), Budget, Models/
│  │  ├─ Storage/          IDocumentStore, JsonFileDocumentStore, Documents/
│  │  ├─ VideoMatching/    VideoIdResolver
│  │  ├─ ExportIngest/     ExportPayloadValidator
│  │  ├─ Disputes/         DisputeService, BioCodeChecker (it. 2)
│  │  └─ Background/       BackgroundCrawler (it. 2), DailyRecompute
│  └─ BotReport.Tests/     xUnit: scoring, associations, CSV, id resolution, export extraction
├─ mobile/                 Expo app (expo-router); export extraction runs here
└─ data/
   ├─ seeds/top50.json     Wikipedia snapshot, brand accounts removed
   ├─ searchapi-mock/      "SearchApi's backend": canned responses in SearchApi's exact shapes
   │  ├─ tiktok_profile/{username}.json
   │  ├─ tiktok_profile_videos/{username}.json
   │  ├─ tiktok_video/{shortCode}.json
   │  └─ tiktok_comments/{videoId}.json
   └─ docstore/            "our doc store" (JSON files)
      ├─ accounts/{username}.json
      ├─ videos/{videoId}.json
      ├─ reports/{reportId}.json
      ├─ comment-index/{textHash}.json
      ├─ disputes/{disputeId}.json      (it. 2)
      ├─ queue.json  rankings.json  budget.json  do-not-crawl.json
      └─ api-cache/{engine}/{key}.json  (it. 2: raw responses)
```

## Storage: JSON files

Everything is stored as JSON files on local disk, read and written with `System.Text.Json`. There is no database server. At ~7,000 new accounts a month, that's under 100k small files after a year, well within what a file system handles.

### Documents are shaped around how they're read
Every read is "get by id", so **the file path is the index**. Data that's needed together lives in one document.

| Document | Path | Contains |
|---|---|---|
| Account | `accounts/{username}.json` | `profile` (createdAt, posts, followers, following, hearts, isPrivate, fetchedAt); `comments[]` keyed by comment id (videoId, text, isoDate, inflammatory, source); `videoAssociations{ videoId → botShare, updatedAt }`; `audienceAssociations{ page → botShare, updatedAt }`; `score` (current, with factors/reasons/confidence); `audience` (if it's a page); `history[]`; `rank`; `mined`; `override` |
| Video | `videos/{videoId}.json` | owner, isoDate, duration, thumbnail, views, commentCount, `commentsFetchedAt`, `commenters[]`, `score` (botShare, rating, status `complete`/`updating`, pending count), `history[]`, `mined` |
| Report | `reports/{reportId}.json` | immutable snapshot (see [Report format](#report-format)) |
| Comment index | `comment-index/{sha1 of normalised text}.json` | `[{ author, commentId }]`. Powers the cross-account duplicate check without searching |
| Queue | `queue.json` | usernames waiting for a profile pull, with priority + reason (`userLookup`, `seed`, `discovery`) |
| Rankings | `rankings.json` | top ~500 unmined accounts by rank, for discovery |
| Budget | `budget.json` | billing month, calls per lane |
| Disputes | `disputes/{id}.json` | username, requested outcome, code, status, device id, IP hash, checks, admin decision |
| Do-not-crawl | `do-not-crawl.json` | usernames removed through disputes |

An account stores **at most 500 comments** (newest kept). That's plenty for the behaviour factors.

### Rules `JsonFileDocumentStore` must follow
1. **Crash-safe writes.** Write to `{file}.tmp`, then `File.Move(tmp, file, overwrite: true)`.
2. **One writer per document.** Keep a `SemaphoreSlim` per key (in a `ConcurrentDictionary`). This works because there's a single process.
3. **Safe file names.** Usernames are lower-cased and must match `^[a-z0-9._]{1,30}$`, or they're rejected. Never build a path from unchecked input.
4. **Schema version.** Every document has `"schemaVersion": 1`, so old files can be upgraded when read.
5. **Split big folders** (a scale safeguard, not needed for a long time). Once a folder passes ~50k files, put each file in a sub-folder named after the first two characters of its name. That groups **many** accounts per sub-folder (`accounts/kh/khaby.lame.json`, `accounts/kh/khloe.k.json`, …); it is not one folder per account. If one bucket gets lopsided (lots of `user…` names), split by a hash of the name instead. This is hidden behind `IDocumentStore`.
6. **Backups:** scheduled EBS snapshots on AWS.

### Hosting on AWS
- **A separate EBS volume** (e.g. mounted at `/data`, set as `DocStore:Root`), with "delete on termination" **off**. EBS attaches to one EC2 instance in one Availability Zone, which matches the one-process design.
- **Plain EC2 + EBS** is the simplest fit. Elastic Beanstalk replaces instances during some deploys, so attaching a specific volume there needs extra setup (or EFS, which survives replacement but is slower per file).
- **Backups:** daily snapshots through Amazon Data Lifecycle Manager, keeping 7.
- **When to move on:** a feature needs queries across documents, the store passes a few hundred thousand files, or we need more than one server. Then move to an **embedded** database: LiteDB (document store, Mongo-like C# API) or SQLite. MongoDB only if we ever need several servers.

## HTTP API

JSON unless noted. `rating` ∈ `green | yellow | red | unknown`.

### `POST /api/accounts/lookup` → `{ "username": "khaby.lame" }`
- Pulls the profile only if it isn't stored or is stale (> 30 days). That's ≤ 1 call.
- **Never computes an audience score.** It returns the stored one if there is one.
- Creates a report snapshot.

Response `200` = the report:
```json
{
  "id": "V1StGXR8_Z",
  "url": "https://<host>/r/V1StGXR8_Z",
  "csvUrl": "https://<host>/api/reports/V1StGXR8_Z.csv",
  "createdAt": "2026-12-09T18:00:00Z",
  "username": "khaby.lame",
  "account":  { "rating": "green", "score": 0.03, "confidence": "low", "computedAt": "2026-12-09T18:00:00Z",
                "factors": { "age": 0, "lowContent": 0, "followRatio": 0, "inflammatory": null, "spam": null, "videoAssoc": null, "audienceAssoc": null },
                "reasons": ["account is over 2 years old", "1,335 posts", "too few comments seen to judge tone"] },
  "audience": null,
  "videos":   [],
  "canRequestAudienceReport": true
}
```
`audience` is `{ rating, botShare, videosScored }` once ≥ 3 of the account's videos are scored. `videos` lists every already-scored video of the account. A private account still gets an account score, but `canRequestAudienceReport` is `false`.

### `POST /api/accounts/{username}/audience-report`
Scores **10 videos: the 7 most popular (`sort_by=popular`) plus the 3 most recent (`sort_by=latest`)** not already among them. Popular videos have the most comments to look at; recent ones show who's commenting *now*. Videos scored in the last 24 h are reused. Returns `{ status, videosTotal, videosComplete, pendingCommenters, commentersTotal, commentersChecked, report }`: `202` with `status: "updating"` while sampled commenters are still being pulled, `200` with `report` (same shape as above) once every video is complete. `409 privateAccount` for private accounts. `commentersChecked` of `commentersTotal` (about 200 for 10 videos × 20) drives the app's progress bar; a commenter counts as checked once their profile is pulled, turns out not to exist, or can't be pulled (out of searches or an error: rated unknown, so the report still finishes).

Started work doesn't depend on the app staying open: the audience-report start and the video lookup run to the end even if the app disconnects mid-request, commenter checks run in the server's background queue, and after a server restart every video still "updating" is rescored, which re-queues its unchecked commenters. The account lookup returns `audienceReportInProgress: true` while a started report is still running, so a reopened app goes straight back to the progress bar. When a finished report has too few rated videos for an audience rating, the account lookup and the finished status carry `audienceShortfall: { videosChecked, videosRated, videosNeeded }` so the app can say so instead of offering the button as if nothing had run.

Optional JSON body `{ "pushToken": "ExponentPushToken[…]" }`: notify this phone when the report is ready ([Notifications](#notifications-when-a-report-is-ready)).

### `GET /api/accounts/{username}/audience-report`
Polls the request above (same body). The report is created once, when the last video completes; later polls return the same report. Cost: [02](02-data-sources-and-rate-limits.md#user-lookups-and-what-they-cost).

### `POST /api/videos/lookup` (multipart/form-data)
| field | purpose |
|---|---|
| `link` | share link. **Preferred.** A full URL is parsed for free; a short `vm.`/`vt.` link costs 1 `tiktok_video` call |
| `fileName` + `durationSeconds` | the downloaded video's name and length (fallback). The app reads the length from the MP4 header on the phone, so the **video is never uploaded** |
| `file` | the video itself. Still accepted (older clients, tests); the server then reads the name and length and discards the bytes |
| `username` | owner. Required with `fileName` / `file` |
| `comments` | up to 3 comment texts, used to narrow candidates when the file has no id |
| `pushToken` | optional Expo push token: notify this phone when the score is ready ([Notifications](#notifications-when-a-report-is-ready)) |

Response `200`:
```json
{ "videoId": "7301234567890123456", "status": "updating", "pendingCommenters": 31, "commentersTotal": 50, "commentersChecked": 19,
  "rating": "yellow", "botShare": 0.18, "commentersScored": 14, "matchedBy": "link" }
```
- **When the score is still updating:** the app polls `GET /api/videos/{videoId}` every ~15 s until `status` is `complete`.
- **`422` (video not identified):** the body is `{ "reason": "noIdInFilename" | "videoNotFound", "options": ["link", "usernameAndComments"] }` ([04](04-video-lookup-and-iterations.md)).

### Notifications when a report is ready
An audience report or a video check can take minutes, and people close the app. The app can ask to be notified (decided 2026-12-16):

1. **Permission is asked the first time someone starts a report or checks a video**, not on launch (Android 13+ asks the user). If they decline, nothing else changes.
2. **The app sends its Expo push token with the request** (`pushToken` above). The server stores it only on the pending work (the audience report request, or the video) and **deletes it once the notification is sent** or once the app has seen the finished result. There are no user accounts and tokens are kept nowhere else.
3. **The server notices completion itself.** When the background queue finishes a video, it sends the video's notification and checks whether the owner's audience report is now complete; if so it creates the report and sends that notification. Each piece of work notifies once.
4. **Sending:** one `POST https://exp.host/--/api/v2/push/send` per batch (Expo's push service, which forwards to Firebase Cloud Messaging on Android and Apple's service on iOS). An optional Expo access token goes in user-secrets (`Push:ExpoAccessToken`). `DeviceNotRegistered` drops the token. A failed push is logged and never affects the report.
5. **Text:** "Your audience report for @creator is ready" / "Your video check is ready". If there weren't enough comments for a rating, it says so instead: "Your audience report for @creator is done, but there weren't enough comments to rate the audience" / "Your video check is done, but the video doesn't have enough comments to rate". **No rating on the lock screen**, for privacy; the app shows it. The payload is `{ type: "audience", username }` or `{ type: "video", videoId }`, and tapping the notification opens the app on that result.
6. **While the app is open**, a notification for the result on screen right now is not shown (its progress bar is already showing it); one for any other result (e.g. a report the user moved away from to start another lookup) shows as usual.

**Expo Go can't receive remote pushes on Android (SDK 53+).** Notifications need a **development build** (`expo-dev-client`, built with EAS). Expo Go keeps working for everything else; it simply never sends a push token. Setup: README → Notifications.

### Reports
- `GET /api/reports/{id}` → the same JSON as above.
- `GET /api/reports/{id}.csv` → `text/csv` attachment.
- `GET /r/{id}` → a minimal server-rendered HTML table. This is what "Copy link" shares, so recipients don't need the app.

### Development only
Only mapped when `ASPNETCORE_ENVIRONMENT=Development`: `POST /api/dev/recompute` runs the daily recompute now (it also runs by itself every day at `DailyRecompute:HourUtc`, in every environment), and `GET /api/dev/budget` shows this month's call counts per lane.

### `POST /api/exports/tiktok`
The body is the **extracted payload**, not the raw file:
```json
{ "userName": "…", "followerCount": 57, "followingCount": 340, "postsCount": 0,
  "comments": [ { "date": "2026-05-01 00:00:33 UTC", "text": "…", "videoId": "7499229683859426602" } ] }
```
Returns the uploader's account rating. See [02 → export](02-data-sources-and-rate-limits.md#tiktok-data-export-user-upload).

### Disputes (iteration 2)
- `POST /api/disputes` `{ username, requestedOutcome: "green" | "remove", note?, deviceId }` → `{ id, code }`. Rate-limited.
- `POST /api/disputes/{id}/check` → checks the bio now; schedules one recheck 24 h later if the code isn't found.
- `GET /api/disputes/{id}` → status (for the "in dispute" label on that device).
- `GET /admin` (+ approve/reject actions) → password-protected admin page.

## Report format

A report is an immutable snapshot. A new lookup makes a new report id, so a shared link never changes under its reader.
```json
{
  "id": "V1StGXR8_Z", "createdAt": "…", "username": "khaby.lame",
  "account":  { "rating": "green", "score": 0.03, "confidence": "low" },
  "audience": { "rating": "yellow", "botShare": 0.14, "videosScored": 10 },
  "videos": [
    { "videoId": "7301234567890123456", "link": "https://www.tiktok.com/@khaby.lame/video/7301234567890123456",
      "uploadedAt": "2026-11-30T15:02:11Z", "scoredAt": "2026-12-09T18:00:00Z",
      "rating": "yellow", "botShare": 0.15, "commentCount": 48211, "commentersScored": 20 }
  ]
}
```
CSV columns: `video_id,video_url,uploaded_at,scored_at,rating,bot_share,comment_count,commenters_scored`. `scored_at` is included because the videos may have been scored at different times by different lookups.

## Shareable links
- Report ids are 12 lowercase letters/digits from .NET's `RandomNumberGenerator` (~62 bits, no package needed), so they can't be guessed. Lowercase only, because Windows file names are case-insensitive. They're generated locally; no third-party shortener ever sees report data.
- Link = `{PublicBaseUrl}/r/{id}`. In the POC this is the PC's LAN address (e.g. `http://192.168.1.20:5080`), so a phone on the same Wi-Fi can open it. Public links need the AWS deployment with HTTPS.

## Frontend (Expo)

One screen, functional styling only:

```
┌─────────────────────────────────────────┐
│ Look up an account                      │
│ [ @username                   ] [Go]    │
│  ● Account: GREEN (low confidence)      │
│    reasons…           [Dispute] (it. 2) │
│  ● Audience: — not scored yet           │
│  [Get audience report]                  │
│  [Copy link]  [Download CSV]            │
│  table: video | uploaded | rating       │
├─────────────────────────────────────────┤
│ Look up a video                         │
│ [ paste TikTok link           ] [Check] │
│  — or — [Pick video file] [ @username ] │
│  (comment boxes appear only if needed)  │
│  ● YELLOW 18% — updating (31 pending)…  │
├─────────────────────────────────────────┤
│ Rate my account from my TikTok data     │
│ (select only Profile + Comments)        │
│ [Choose JSON]                           │
└─────────────────────────────────────────┘
```

Packages: `expo-document-picker` (video and JSON picking), `expo-file-system` (read the export on the device; download the CSV), `expo-sharing` (share sheet for the CSV), `expo-clipboard` (copy link). The API URL comes from `EXPO_PUBLIC_API_URL`. All of these work in **Expo Go**. Push notifications (`expo-notifications`) are the exception: they need a development build ([Notifications](#notifications-when-a-report-is-ready)). At launch, `expo-splash-screen` shows the logo on blue natively, then `src/Splash.tsx` takes over with an identical screen, animates the logo and name, and fades out after about 1.5 s while the app loads underneath (reduced-motion settings skip the bounce).

**Export extraction on the device:** the app reads the JSON locally, picks out only the payload fields above, and uploads those. This is about 13 MB to parse on the phone for a light user; fine for `JSON.parse`. Very large exports may need a streaming parser later.

### Testing on phones, not web
The product is a mobile app, so every flow is **tested in Expo Go on a real iPhone and a real Android phone**. The web target behaves differently for exactly what this app relies on:

| Feature | iOS / Android | Web |
|---|---|---|
| Pick a video / JSON | system picker, Photos, file copied to the app's cache | browser `<input type=file>` |
| Save the CSV | download → share sheet | browser download (different code path) |
| Copy link | native clipboard | browser clipboard API |
| Reach the API | `http://<LAN IP>:5080` on the same Wi-Fi (Windows firewall must allow 5080); store builds need HTTPS | `localhost` |
| Layout | safe areas, notches, keyboard covering inputs | none |
