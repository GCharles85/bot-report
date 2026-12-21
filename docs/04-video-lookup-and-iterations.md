# 04 — Video identification, iteration plan and POC scope

## Part A: identifying the video a user means

To score a video we need its **numeric TikTok video id** (19 digits today, e.g. `7301234567890123456`). The resolver tries strategies from cheapest and most reliable to most expensive, and stops at the first confident match. The response records which one worked (`matchedBy`), so we learn which strategies earn their keep.

### 1. Share link (primary input)
Every TikTok video has *Share → Copy link*. Two forms reach us:

| Link form | Typical source | Contains id? | How we resolve it | Cost |
|---|---|---|---|---|
| Full: `https://www.tiktok.com/@{user}/video/{id}` (or `/photo/{id}`) | desktop web, browser address bar | yes | regex the id locally | **0 calls** |
| Short: `vm.tiktok.com/…`, `vt.tiktok.com/…`, `tiktok.com/t/…` | the mobile app's "Copy link" (most users) | **no** | `tiktok_video?url=<short link>`, read `video.id` | **1 call** |

- `tiktok_comments` rejects short links, but `tiktok_video` accepts them. It returns no comment text, so it resolves links but doesn't replace the comments API. It also gives `author.username`, `duration` and `thumbnail`, which we store.
- `tiktok_video` doesn't accept short links to **photo (slideshow) posts**. If it rejects a link, the app asks the user to open the post in a browser and paste the full URL.
- We don't follow short-link redirects ourselves. That would hit TikTok directly from our server, which risks bot challenges and terms issues.

### 2. Filename of a downloaded video
**Unverified.** Whether a saved file's name contains the id depends on the platform. iOS camera-roll saves usually lose the original name.
- Look for `\b\d{18,20}\b` in the filename. If found, verify it against the owner's video list or `tiktok_video`.
- **When it fails** (no id, or no matching video), the API returns `422` with `{ "reason": "noIdInFilename" | "videoNotFound", "options": ["link", "usernameAndComments"] }`. The app tells the user and offers the backups: *"We couldn't identify this video from the file. Can you paste its share link instead?"*, or username + up to 3 comments (strategy 4).
- **Filename test (deferred to iteration 3):** save the same video on iPhone, Android and desktop web, and record the filenames the app actually receives.

### 3. File metadata
A forensic paper lists TikTok/Douyin container tags (`comment`, `vid_md5`, `encoder`, `aigc_info`). **Nobody has confirmed any of them holds the public video id.**
- **Metadata test (deferred to iteration 3):** run `ffprobe -show_format` on saved files and compare with the known ids. If a tag works, it beats the filename approach, because it survives renaming.

### 4. Narrowing with pasted comments (needs the username)
1. Get the owner's video list: stored, or 1–2 `tiktok_profile_videos` calls.
2. **Free pre-filter:** compare the upload's duration with each candidate's `duration`. Allow `+0…+5 s`, since downloads may have a TikTok end card added.
3. Fuzzy-match the pasted comments (normalise, then trigram similarity ≥ 0.8) against the stored comments for each remaining candidate. If we don't have a candidate's comments yet, fetch them (1 call each, which is why the duration filter comes first). A candidate matching ≥ 2 of 3 comments wins.

### 5. Perceptual hashing (iteration 2)
- **What it is:** a short fingerprint (e.g. 64 bits) of what an image *looks like*. Shrink the image to a tiny grey grid and record which areas are lighter or darker than average. Re-encoding, resizing or a watermark barely change it.
  - Compare two fingerprints by counting the bits that differ (the **Hamming distance**). Around ≤ 10 differing bits means the same image; around 32 means unrelated.
  - A SHA-256 hash, by contrast, changes completely if one pixel changes, so it can't match a re-encoded, watermarked download.
- **How we use it:** extract a few frames from the user's file with ffmpeg (0 s, 1 s, middle), hash them (`CoenM.ImageHash` + ImageSharp), and compare against the `thumbnail` hashes of the candidate videos from `tiktok_profile_videos`. We never download videos ourselves: one side is the user's file, the other is TikTok's cover image. 0 extra calls.
- Thumbnail hashes are cached on the video documents.

### 6. Visual embeddings (last resort)
If perceptual hashing is ambiguous: embed frames and thumbnails with a CLIP-class model (local, ONNX Runtime), and pick the highest cosine similarity above a threshold. Only build this if strategies 1–5 measurably fall short.

### Order in practice
Link → filename → (metadata, once tested) → duration filter + comments → perceptual hash → embeddings. The POC implements 1, 2 and 4.

## Part B: iterations

### Iteration 1: POC (dummy data, real logic)
Goal: every flow works end to end on dummy data. Scores are actually computed, and reports and links are real.

**In scope**
- All user-facing endpoints from [01](01-architecture.md#http-api): account lookup, audience report, video lookup + status polling, reports (JSON, CSV, `/r/{id}`), export upload.
- `FileSearchApiClient` reading `data/searchapi-mock/` in **SearchApi's exact JSON shapes**. Every mock "call" is counted in `budget.json`, so the budget logic is exercised too.
- `JsonFileDocumentStore` with the rules from doc 01 (crash-safe writes, per-key locks, name validation, schema version).
- **Full scoring from [03](03-scoring.md):** profile, behaviour (lexicon inflammatory classifier, spam/duplicate detection via the comment index) and association factors, with leave-one-out, the red-needs-behaviour rule, and `IOptionsMonitor` weights.
- **Profile queue, processed immediately** (mock calls are free). This exercises the "updating → complete" flow with a short artificial delay.
- The daily recompute as a callable job (manually triggered in the POC; since the hosting work it also runs on a daily timer, see [05](05-hosting.md)).
- Video resolver strategies 1 (link, incl. a mock short link), 2 (filename) and 4 (comments + duration).
- **Export:** on-device extraction in the app, plus server validation, tested against a **hand-made fixture with fake values** in the real export's structure ([02](02-data-sources-and-rate-limits.md#what-the-export-actually-looks-like)).
- Report builder, CSV writer, random 12-character ids, `/r/{id}` page, `PublicBaseUrl` config.
- Expo app: the single screen from doc 01, **tested in Expo Go on a real iPhone and Android phone**.
- xUnit tests: every factor's normalisation, combining rules (incl. the low-confidence and red-cap cases, and the sanity-check table in doc 03 as test cases), botShare, association overwrite + leave-one-out, recompute idempotency (scoring twice gives the same result), CSV, link/filename parsing, export extraction.

**Mock dataset.** **Fictional usernames only** (`demo_green_creator`, `demo_yellow_creator`, `demo_red_creator`, ~80 commenters such as `demo_fan_maya` and bot-style `demo_user4819275530`, all prefixed `demo_`), with comment texts designed to trigger each factor (friendly, inflammatory, copy-paste spam shared across accounts). This rule is about dummy data only: the ratings are invented, so the repo and screenshots must not show something like "@khaby.lame: red". The real app *will* show real usernames with ratings computed from real data, since that's the product. Generated by `backend/BotReport.MockData` (fixed seed, fixed "today" of 2026-12-09) into `data/searchapi-mock/<engine>/…` — profiles as `tiktok_profile/<user>.json`, video lists as `tiktok_profile_videos/<user>.popular.json` / `.latest.json`, comments as `tiktok_comments/<videoId>.json`, short links as `tiktok_video/<code>.json` — plus test files in `data/sample-uploads/`.

**Out of scope:** real HTTP calls, pacing and retries, the background crawler loop, disputes and the admin page, perceptual hashing, embeddings, the toxicity model, hosting.

**Done when**
- [ ] An account lookup shows the account rating with its reasons, and a report link that opens in a browser and a CSV that downloads.
- [ ] "Get audience report" on `demo_red_creator` goes from "updating" to a red audience rating.
- [ ] A video lookup by full link and by mock short link shows "updating…" and then a computed rating.
- [ ] A file named with an id resolves. A file without one shows the backup options, and the username + comments route resolves.
- [ ] Looking up the same video twice doesn't change any commenter's score (idempotency).
- [ ] An export upload (fixture) returns a rating, and the server never receives the raw file.
- [ ] Every flow works in Expo Go on a real iPhone and Android phone.
- [ ] `dotnet test` passes.

### Iteration 1.5: live SearchApi connection (started 2026-12-13)
- `HttpSearchApiClient` behind a `Mock`/`Live` switch: Bearer auth, retries, concurrency limit, budget lanes, not-found handling ([02](02-data-sources-and-rate-limits.md#live-client-httpsearchapiclient-built-2026-12-13)).
- Live data in its own doc store; raw responses recorded in Development; a 300-credit test cap.
- Progress bars (commenters checked of total), work that finishes when the app is closed or the server restarts, an optional smaller commenter sample for cheaper tests, and a dev log file.
- "Out of searches" 429s stop lookups instead of being retried (first live test, 2026-12-13: the trial plan's 100 searches ran out mid-report).
- Notifications when an audience report or video check finishes after the app was closed (Expo push service, development build; [01](01-architecture.md#notifications-when-a-report-is-ready)).
- A probe command to check every engine's real response shape before relying on it. Use it to measure `tiktok_profile_videos` page size and spot-check `created_at`.
- Manual integration testing on the phone against real accounts (about 100 credits).

### Iteration 2: real data, background service, disputes
- Background-volume controls on `HttpSearchApiClient`: pacing by what's left, hourly limiter, circuit breaker ([02](02-data-sources-and-rate-limits.md#pricing-limits-and-our-budget)).
- **Background service:** seeds → pull → rank → discover (popular video → comments) → daily recompute, plus stale-and-needed re-pulls.
- Local open-source toxicity model via ONNX Runtime, replacing the lexicon.
- Perceptual hashing for file lookups.
- **Disputes:** bio-code verification (check now + one recheck after 24 h), "in dispute" on the disputer's device, SES email, `/admin` review page, overrides and do-not-crawl.
- **AWS hosting:** EC2 + a separate EBS volume for `data/docstore`, daily snapshots, secrets for the API key and admin password, HTTPS.

### Iteration 3: make it trustworthy and public
- Calibration with labelled data, and possibly logistic-regression weights (doc 03, deferred to here).
- Filename and file-metadata id tests on real downloads (Part A §2–3, deferred to here).
- Rate limits on our own API, abuse protection, report expiry.
- Privacy policy, terms review.
