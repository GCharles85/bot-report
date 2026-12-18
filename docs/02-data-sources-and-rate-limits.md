# 02 — Data sources, budget, background service and disputes

Status: draft v2 (redesigned 2026-12-09). SearchApi facts researched 2026-12-06/08 from their docs and pricing pages, and checked against example responses the project owner collected. Re-check before iteration 2, since vendors change these things.

## SearchApi.io: the engines we use

All engines share one endpoint: `GET https://www.searchapi.io/api/v1/search?engine=<engine>&...`
Auth: `Authorization: Bearer <key>` (we use the header, not `api_key=` in the URL, so keys never end up in logs). The key lives in .NET user-secrets locally and in an environment variable or secrets manager on AWS. It never goes in the repo.

| Engine | Used for | Calls |
|---|---|---|
| `tiktok_profile` | every account score: background pulls, account lookups, export uploaders' age, dispute bio checks | 1 per account |
| `tiktok_comments` | video lookups, audience reports, background discovery | 1 per video (50 comments) |
| `tiktok_profile_videos` | audience reports, background discovery (`sort_by=popular`), identifying a video from an uploaded file | 1 per account (sometimes 2) |
| `tiktok_video` | turning a short share link (`vm.`/`vt.`) into a video id | 1 per short link |

### `tiktok_profile`: one account's profile
Params: `username` (with or without `@`, or the numeric user id).
Fields we use: `profile.created_at` (**account age**; the only source of it), `posts`, `followers`, `following`, `hearts`, `is_private`, `is_verified`, `bio` (dispute codes).

> ⚠ Every response also has `search_metadata.created_at`. That's **when the request ran**, not the account's age. `tiktok_profile_videos`' `profile` object has `posts` but **no** `created_at`.

`created_at` isn't explained in SearchApi's docs. Spot-check it against a few accounts with known creation dates before trusting it.

### `tiktok_comments`: comments on one video
Params: `video_id` **or** `url` (full `tiktok.com/@user/video/<id>` only; short links are **rejected**), `next_page_token`, `comment_id` (replies).
Fields: `comments[]{ id, text, likes, replies, iso_date, language, author{ id, username, name } }`, `video{ id, comments (count) }`.
**50 comments per call.** The example `next_page_token` decodes to `{"cursor":"50",…}`. We only ever fetch the **first page**, which comes in TikTok's ranked order. Dedupe by `id`.

### `tiktok_profile_videos`: an account's videos
Params: `username`, `sort_by` = `latest` | `popular` | `oldest`, `next_page_token`.
Fields: `profile{ …, posts }`, `videos[]{ id, link, caption, iso_date, duration, views, likes, comments, shares, saves, thumbnail, … }`, `pagination{ has_more, next_page_token }`.
Page size isn't documented, so measure it with the first real call. Pages can repeat a video, so dedupe by `id`. We **store every video** on the page, so later steps can reuse them for free.

### `tiktok_video`: one video's details
Params: `url` (full **or short** link; short links to photo posts aren't accepted), or `video_id` + `username`.
Returns `video{ id, iso_date, duration, thumbnail, comments (count), … }` and `author{ username, … }`. **No comment text.** Used only to resolve short links.

### Kept in reserve
`tiktok_transcripts` (`url` incl. short links → `transcripts[]{ text, start, duration }`) is a possible future "comment relevance" signal. Others: `tiktok_profile_followers`, `tiktok_profile_following`, `tiktok_search`.

## Pricing, limits and our budget

**Plan: Developer, $40/month, 10,000 credits.**
- **1 successful request = 1 credit.** Only HTTP 200 responses are billed. A 429 or 5xx costs nothing, but wastes time.
- **Hourly cap:** "up to 20% of your plan's credits each hour", which is 2,000/hour for us. This is the only published limit. Per-second limits, concurrency caps, the 429 format and `Retry-After` behaviour are all undocumented.
- Not stated: whether unused credits roll over, and whether hitting 10,000 is a hard stop or overage. Check the dashboard. Our guard stops us before 10,000 either way.

### Budget split (decided 2026-12-09)

| Lane | Monthly budget | Guard |
|---|---|---|
| **Background** (account pulls, discovery, commenter profiles for lookups) | 8,000 | stops at **7,600**: a 400-credit buffer for retries and spikes |
| **User lookups** (account lookups, video lookups, audience reports, dispute checks) | 2,000 | may also use whatever the background lane hasn't spent |
| **Hard stop, everything** | 9,800 | after this, uncached lookups get "try again next month" |

### Pacing: spend by what's left
The background service doesn't run on a fixed timer. Before each call it computes:

```
delay = (time left in the billing month) / (background credits left before the 7,600 guard)
        clamped to ≥ 2.25 s (our hourly-cap limiter)
```

| | per day | per hour | one call every |
|---|---|---|---|
| 7,600 credits over a 30-day month | ~253 | ~10.5 | ~5.7 min |

Recomputing the delay every time has three effects:
- After an outage it speeds up slightly to catch up.
- When user lookups pull commenter profiles early (charged to this lane), it slows down by the same amount.
- It can never overspend.

### Live client (`HttpSearchApiClient`, built 2026-12-13)
Switched on with `SearchApi:Mode = Live` (default `Mock`). Behaviour:
- **Auth:** `Authorization: Bearer` from `SearchApi:ApiKey` (user-secrets locally). Live mode refuses to start without it.
- **Parameters:** `tiktok_profile?username=`, `tiktok_profile_videos?username=&sort_by=popular|latest`, `tiktok_comments?video_id=`, `tiktok_video?url=`.
- **Answers:**
  - 2xx with data → parsed, and counted in the budget (SearchApi bills only successful requests).
  - 2xx with an `error` and no data, or 400/404 → `null` ("not found"), not counted.
  - 401/403/402 → a configuration error (bad key or no credits). It surfaces as 503 and is never shown as "not found".
  - 429/5xx/timeouts → retried (below). If they still fail, the API returns 503 `dataSourceUnavailable`.
  - 429 with `"You have used all of the searches for the month…"` is **not** a rate limit (seen 2026-12-13 on the trial plan): it isn't retried. The budget is marked `planExhaustedUntil` = now + 1 h: until then the background queue makes no calls, but a person's lookup still tries (a refused call is free and fails fast with 429 `budgetExhausted`), and any successful call lifts the pause, so an upgraded plan works straight away. Commenters that couldn't be pulled count as checked (rated unknown) so scores still finish; they're retried after 10 minutes, and a score with skipped commenters (`commentersSkipped > 0`) is redone instead of reused.
- **Live data is kept apart:** the doc store switches to `data/docstore-live/`. With `SearchApi:RecordResponses` (on in Development), raw responses are saved to `data/searchapi-recorded/<engine>/`. Both are git-ignored because they hold real data, and the key is scrubbed from recordings.
- **Test cap:** `SearchApi:TestHardStop` (300 in Development) lowers the monthly hard stop in Live mode only.
- **Probe:** `dotnet run --project BotReport.Api -- probe [shortLink] [privateUsername]` makes about 5 calls (one per engine plus a made-up username) and reports what parsed.

### Throttling and retries
Built now (in `HttpSearchApiClient`, no extra packages):
1. **Concurrency 2** to start (`SearchApi:MaxConcurrency`); raise it only after seeing no 429s.
2. **Budget guard:** persisted per-lane counters in `budget.json`, reset each calendar month. Checked before every call.
3. **Retries:** on 429, 5xx and timeouts (30 s per attempt). Exponential backoff with jitter (base 2 s, ×5, cap 60 s), up to 4 attempts; honour `Retry-After` if present. Never retry other 4xx errors.

Added with the background service (iteration 2), when call volume makes them matter:
4. **Hourly limiter:** token bucket at 80% of the cap (1,600/h), refilled continuously.
5. **Circuit breaker:** if > 50% of calls fail within 1 minute, pause for 2 minutes.
6. **Priority:** user lookups (and the commenter profiles they trigger) always go ahead of background work.
7. **Cache first:** comments pages are reused for 24 h. Profiles are reused until stale (> 30 days) *and* needed ([03](03-scoring.md#recalculation-and-history)).

## Background service (iteration 2)

A `BackgroundService` inside the API process. It only does cheap, 1-call-per-account work, and does no audience scoring.

```
1. SEED:      ~48 accounts from the Wikipedia top-50 snapshot (brand accounts dropped).
              Queue the ones we have no score for.
2. PULL:      take the next queued username → tiktok_profile (1 call) → account score
              → compute its rank → store.
3. DISCOVER:  when the queue is empty:
              a. pick the highest-ranked account not yet "mined"
              b. tiktok_profile_videos(sort_by=popular) (1 call); store all its videos
              c. pick its most popular video not yet mined
              d. tiktok_comments (1 call): store the comments, queue unknown commenters
              e. score that video once its commenters' profiles are in (same as a user lookup)
              f. mark the video mined (and the account, once its stored videos are used up)
              → back to 2
4. DAILY:     recompute all scores from stored data (free); optionally re-pull stale red/yellow accounts.
```

- **Rank** (used only to choose what to mine next): `rank = 3·log10(followers + 1) + 2·log10(hearts + 1)`. Log scale, so billions of hearts don't drown out followers. `following` is left out, since it's not a popularity signal and bots inflate it. The top unmined accounts are kept in `rankings.json`, so choosing one doesn't mean scanning every file.
- **Discovery cost:** 2 calls (popular videos + comments) yield up to 50 new usernames, so about 4% overhead.
- **Queue priority:** commenters from user lookups → seeds → discovery commenters. Private accounts are pulled once (their profile still scores) but never mined. Accounts removed through disputes are never queued.
- **Throughput:** ~7,300 new accounts/month at the paced rate (~240/day), minus whatever user-triggered commenter pulls use.

### Seeds
The 50 accounts in [List of most-followed TikTok accounts](https://en.wikipedia.org/wiki/List_of_most-followed_TikTok_accounts) (columns: Rank, Username, Owner, Brand account, Followers, Likes, Description, Country), kept as a committed snapshot `data/seeds/top50.json`. **Brand accounts are dropped** (any row marked "Brand account", e.g. `@tiktok`). Refresh it by hand or with a small script using the MediaWiki `action=parse` API.

## User lookups and what they cost

| Lookup | User-lane calls | Background-lane calls |
|---|---|---|
| **Account lookup** | 1 `tiktok_profile`, or 0 if stored and fresh | — |
| **Video lookup**, full link | 1 `tiktok_comments` (0 if fetched in the last 24 h) | up to 50 commenter profiles, only for those we don't have, fetched immediately |
| **Video lookup**, short link | +1 `tiktok_video` | same |
| **Video lookup**, file + username | 1–2 `tiktok_profile_videos` (+1 comments per candidate when narrowing by comments) | same |
| **Get audience report** (7 popular + 3 recent videos) | 2 `tiktok_profile_videos` calls (`sort_by=popular` and `sort_by=latest`; 0 if stored and fresh) + up to 10 `tiktok_comments` (videos scored in the last 24 h are reused; videos the list says have fewer comments than a video needs to be rated are skipped without a search and replaced by the account's next video, and a video SearchApi returns no comments for is replaced too; if none qualify, 422 `notEnoughComments`) | up to 200 commenter profiles (20 sampled per video), only for those we don't have |
| **Dispute check** | 1–2 `tiktok_profile` | — |

With 2,000 user-lane credits: ≈ 1,000–2,000 video lookups, or ≈ 150 audience reports, or a mix.

Commenter profiles triggered by a lookup are charged to the **background** lane but fetched **immediately** (≈ 27/min at the hourly limiter). Those accounts would have been pulled eventually anyway, and the background pacing slows down to compensate. If the background lane is nearly used up, they go into the normal queue, and the result stays "updating" for longer.

## TikTok data export (user upload)

### What the export actually looks like
Inspected from a real export (2026-12-09; the owner's, structure only, no values copied). A single `user_data_tiktok.json`, ~13 MB for a light user. The top-level keys don't match older public descriptions:

| Top-level key | Contains | We use |
|---|---|---|
| `Profile And Settings` → `Profile Info.ProfileMap` | `userName`, `followerCount`, `followingCount`, `likesReceived` (a string), `bioDescription`, … plus **`birthDate`, `emailAddress`, `telephoneNumber`, `inferredGender`** | `userName`, `followerCount`, `followingCount` only |
| `Profile And Settings` (other keys) | `Autofill` (**phone, email, name, home address**), `Block List`, `Follower`, `Following`, `Settings`, `Off TikTok Activity`, … | nothing |
| `Comment` → `Comments.CommentsList[]` | `date` (`"YYYY-MM-DD HH:MM:SS UTC"`), `comment`, `photo`/`video`/`sticker` (`"N/A"` when empty), `originalPostUrl` (`https://www.tiktok.com/@<numeric id>/video/<video id>`), `original post link` | `date`, `comment`, video id parsed from `originalPostUrl` |
| `Post` → `Posts.VideoList` | the user's uploads (**`null` when there are none**) | count only (optional) |
| `Your Activity` → `Reposts.RepostList[]` | `Date`, `Link` (contains the video id). **Real repost data.** | not used (see below) |
| `Your Activity` (other keys) | login history, searches, watch history, `Status` (**device ids**), purchases, … | nothing |
| `Direct Message`, `Likes and Favorites`, `Location Review`, `TikTok Live` | private messages, likes, … | nothing |

**There is no account creation date** anywhere in the profile. The uploader's age still comes from 1 `tiktok_profile` call.

**Reposts:** `Your Activity` does contain real repost data, so for uploaders the original reposts/uploads ratio could be computed. But that section also holds device ids, login history and watch history, so we **don't ask for it**. "Low content" (`posts`) stays the factor for everyone.

### Which sections users should select
Tell users to select **Profile and settings + Comments** only (and optionally Posts). Note that even "Profile and settings" includes their address, phone and birth date.

### Privacy: extract on the phone, upload only what we need
The app parses the file **on the device** and uploads only:
`{ userName, followerCount, followingCount, postsCount?, comments: [{ date, text, videoId }] }`.
The raw file never leaves the phone. The server never sees DMs, the address or device ids, even if the user exported everything. The server validates this small payload, stores the comments under the account (`source: "export"`, which gives a full comment history, so behaviour factors are known), and returns **the uploader's own account rating** (decided).

Parser rules (shared by the app and a server-side test fixture): tolerate missing sections and `null` lists, match keys case-insensitively, and treat `"N/A"` as empty. The test fixture is **hand-made with fake values** in the observed shape; nothing is copied from a real export.

## Disputes (iteration 2)

There's no TikTok login. Ownership is proven with a **code in the TikTok bio**, and the admin (project owner) makes the final call.

1. **Open.** Next to an account rating, the user taps **"Dispute this rating"**, chooses **"mark as not a bot"** or **"remove my account"**, and can add a note. The server creates `disputes/{id}.json` with a short code (e.g. `BR-7K2Q`) and `status: awaitingCode`.
   - **Rate limits:** a maximum of 3 disputes per device per day and 10 per IP address per day, and only one open dispute per username.
2. **"In dispute" label.** The app stores the dispute id on the device (a random device id from the app's local storage). **On that device only**, the account shows "in dispute". Everyone else still sees the plain score.
3. **Prove ownership.** The app asks the user to put the code anywhere in their TikTok bio. When they tap **"I've added it"**, the server makes 1 `tiktok_profile` call and checks `bio`. If the code isn't found, it schedules **one** recheck 24 h later. That's at most 2 calls per dispute, from the user lane. Result: `verified` or `failed`.
4. **Admin review.** Verified disputes trigger an email to the admin (**Amazon SES**). All disputes, whatever their status, are listed on **`/admin`**: a server-rendered page behind a password from secrets (HTTPS only once public). The admin looks at the account on TikTok and chooses **approve** or **reject**.
5. **Outcome.**
   - Approve "not a bot": the account shows **"green (reviewed)"**.
   - Approve "remove": the rating is hidden and the account is added to `do-not-crawl`.
   - Either way, **only the account score changes**. The computed score keeps feeding video and audience botShares ([03](03-scoring.md#disputes-and-overrides-iteration-2)).

Caveats:
- A bot operator controls their bots' bios, so the bio code proves *control*, not *innocence*. The human review is what protects against that.
- If removed accounts still count toward video botShares, the privacy policy must say we keep an anonymised rating for aggregate scores.

## Expo push service (notifications)
Used only to tell a phone that its report is ready ([01](01-architecture.md#notifications-when-a-report-is-ready)).
- `POST https://exp.host/--/api/v2/push/send`, up to 100 messages per request, 600 notifications/s per project. Free.
- No authentication by default; with "enhanced security" turned on in the Expo dashboard, every request needs `Authorization: Bearer <access token>` (kept in user-secrets as `Push:ExpoAccessToken`, never in the repo).
- The response holds one ticket per message. `"status": "ok"` means Expo accepted it, not that the phone received it. A `DeviceNotRegistered` error means the app was uninstalled or the token is stale: drop it.
- Android delivery goes through Firebase Cloud Messaging, so the Expo project needs an FCM V1 service-account key uploaded to EAS (the key itself never enters the repo).
- What we send: a fixed sentence, the creator's username or video id, and the push token. No ratings.

## Legal / platform notes (not legal advice)
- We consume TikTok data through a third party. Review SearchApi's and TikTok's terms on automated access before launch.
- We store other people's usernames and comments, and we **label people as suspected bots**. Ratings are *probabilistic signals*, not accusations. Always show the reasons, and offer the dispute flow above.
- Export uploads are personal data. The on-device extraction above keeps what we receive to a minimum. Write a privacy policy before any public release.
