# Bot Report

Bot Report rates how much suspected bot activity surrounds TikTok accounts and videos.

- **Account lookup.** Enter a username to get a red/yellow/green rating for the account itself, and a report of its already-scored videos (shareable link + CSV). **"Get audience report"** scores 10 of its videos (7 most popular + 3 most recent) on demand.
- **Video lookup.** Paste a share link (or upload the downloaded file + username) to get a single red/yellow/green rating for how bot-heavy its comments are.
- **Rate my account.** Pick your TikTok data export. The app extracts only your profile numbers and comments **on your phone**, and rates your account from your full comment history.
- **Disputes** (iteration 2). Owners prove ownership with a code in their TikTok bio, and an admin reviews the dispute.

> **Status:** design phase. Nothing is implemented yet. Iteration 1 (the POC) runs entirely on dummy data, but computes real scores and produces real reports and links.

## How it works, in short

- **Account scores are cheap:** one `tiktok_profile` call. A background service keeps pulling accounts at a paced ~250 a day, and discovers new ones from the comments under popular accounts' most popular videos.
- **Video and audience scores happen on demand,** when users ask. Each video costs one `tiktok_comments` call (50 comments). Its commenters' stored account scores are aggregated, and unknown commenters are pulled straight away ("updating…").
- **Users' lookups feed account scores.** Every comment we see is stored under its author, which drives the inflammatory and spam factors. Every scored video or audience updates its commenters' association factors.
- **Scores are always recomputed from stored evidence, never incremented.** Repeat lookups can't double-count anything.

## Stack

| Part | Tech |
|---|---|
| App | Expo (React Native), a mobile app for iOS and Android, tested on real phones via Expo Go |
| API | ASP.NET Core minimal APIs, .NET 10, a single monolith with a background service |
| Data source | [SearchApi.io](https://www.searchapi.io) TikTok engines (iteration 2+): `tiktok_profile`, `tiktok_comments`, `tiktok_profile_videos`, `tiktok_video` |
| Storage | JSON files in `data/docstore/` via `System.Text.Json`, with no database server ([why](docs/01-architecture.md#storage-json-files)) |
| Hosting | AWS: EC2, with the doc store on a separate EBS volume |

## Docs

1. [Architecture](docs/01-architecture.md): components, repo layout, storage, HTTP API, report format, links, app screen
2. [Data sources, budget, background service & disputes](docs/02-data-sources-and-rate-limits.md): SearchApi engines, budget lanes and pacing, crawl loop, lookup costs, export structure, dispute flow
3. [Scoring](docs/03-scoring.md): account factors, combining rules, sanity checks, video/audience botShare, associations, recalculation
4. [Video lookup & iteration plan](docs/04-video-lookup-and-iterations.md): finding a video's id; POC scope and done criteria; iterations 2–3
5. [Hosting](docs/05-hosting.md): Lightsail server, HTTPS, deploy script, production settings, rate limits, costs

## Running it (iteration 1 POC, mock data)

```bash
# API
cd backend
dotnet run --project BotReport.MockData     # (re)generates data/searchapi-mock — already committed
dotnet run --project BotReport.Api          # http://0.0.0.0:5080, reads the mock files, no SearchApi calls
dotnet test                                 # unit + end-to-end tests over freshly generated mock data

# App
cd mobile
npm install
cp .env.example .env     # then set EXPO_PUBLIC_API_URL=http://<your-LAN-IP>:5080 (ipconfig → IPv4)
npx expo start           # scan the QR code with Expo Go (same Wi-Fi)
```
Set `Reports:PublicBaseUrl` in `backend/BotReport.Api/appsettings.Development.json` to `http://<your-LAN-IP>:5080` so report links open from a phone. Allow port 5080 through the Windows firewall.

**Live mode (real SearchApi data):**
```powershell
cd backend/BotReport.Api
dotnet user-secrets set "SearchApi:ApiKey" "<your key>"            # once; stored outside the repo
cd ..
dotnet run --project BotReport.Api -- probe --SearchApi:Mode=Live   # ~5 credits: checks every engine, then exits
dotnet run --project BotReport.Api -- --SearchApi:Mode=Live         # run the API against real data
```
Live mode keeps its data in `data/docstore-live/` and records raw responses in `data/searchapi-recorded/` (both git-ignored). In Development, a test cap stops it after 300 calls a month; `GET /api/dev/budget` shows the count.

- **Cheaper test reports:** `--SearchApi:TestCommenterSample=5` checks 5 commenters per video instead of 20 (audience) / 50 (video lookup), so an audience report costs about 60 searches instead of about 210. A video then needs 60% of its sample rated (3 of 5) instead of 10 commenters. Ratings are rougher. Leave it unset for real results.
- **Log file:** in Development the API also writes its log to `data/logs/api-YYYYMMDD.log` (git-ignored), so it can be read after the fact.

**Things to try (all fictional mock accounts):**
- Account: `demo_green_creator`, `demo_yellow_creator`, `demo_red_creator`, `demo_private_creator` (no audience report), `demo_nobody` (404). Then tap **Get audience report** and watch it fill in.
- Video links: `https://vm.tiktok.com/ZMdemoRed1/`, `https://vm.tiktok.com/ZMdemoGreen1/`, `https://vm.tiktok.com/ZMdemoYellow1/`.
- Video files: copy `data/sample-uploads/*.mp4` to the phone. `demo_red_creator_7993….mp4` is matched by its file name; `my_saved_tiktok.mp4` isn't, so the app asks for comments (paste the ones from `data/sample-uploads/README.md`, username `demo_green_creator`).
- Your own export: pick `user_data_tiktok.json`. Only the extracted fields are uploaded.

## Notifications (development build)

The app can notify you when an audience report or video check finishes after you've closed it ([docs/01](docs/01-architecture.md#notifications-when-a-report-is-ready)). **Expo Go can't receive these on Android**, so this needs a development build: your own copy of the app, built once in the cloud with EAS (Expo Application Services), then used instead of Expo Go. Everything else still works in Expo Go; it just never asks for notifications.

One-time setup (Android):
1. `npm install --global eas-cli`, then `eas login` (your Expo account).
2. In `mobile/`: `eas init`. This creates the Expo project and writes its id into `app.json` (`extra.eas.projectId`).
3. **Firebase** (Android delivers pushes through Firebase Cloud Messaging), at console.firebase.google.com:
   - Create a project (Analytics not needed).
   - Add an **Android app** with package name `com.botreport.app` (from `app.json`). Download `google-services.json` into `mobile/`. It isn't secret; the cloud build needs it, so it's committed.
   - Project settings → **Service accounts** → **Generate new private key**. This JSON **is** secret: don't put it in the repo (`.gitignore` covers `*firebase-adminsdk*.json`).
   - In `mobile/`: `eas credentials` → Android → development (or production) → Google Service Account → *Manage your Google Service Account Key for Push Notifications (FCM V1)* → *Set up* → upload that key file. Then delete your local copy or keep it outside the repo.
4. Build: `eas build --profile development --platform android` (about 15 minutes in the cloud). Open the link it prints on your phone, install the APK, allow "install unknown apps" if asked.
5. Run: `npx expo start` in `mobile/` as usual, and open the project from the **Bot Report** app instead of Expo Go.

Rebuild (step 4) only when native settings change: a new native package, `app.json` plugins or the Expo SDK. JavaScript changes reload as usual.

Server side, nothing to set up: pushes go to Expo's free push service. If you turn on "enhanced security for push notifications" in the Expo dashboard, store the access token like the SearchApi key: `dotnet user-secrets set "Push:ExpoAccessToken" "<token>"` in `backend/BotReport.Api`.

## Decisions

| Topic | Decision |
|---|---|
| Score architecture (2026-12-09) | Profile-only account scores in the background (1 call each). Video and audience scores only on demand. Account lookups never compute an audience score |
| Weights (reviewed 2026-12-09) | age 0.15, posts 0.10, follow ratio 0.10, inflammatory 0.30, spam 0.25, video assoc. 0.08, audience assoc. 0.07 |
| Account factors | Profile: age, post count (stand-in for repost ratio), follow ratio. Behaviour: inflammatory, spam/low variation. Association: bad videos/audiences commented on (capped, leave-one-out, own audience excluded). Profile alone can't produce red ([03](docs/03-scoring.md)) |
| Recalculation | Daily from stored data (free). Re-pull a profile only when stale (> 30 days) *and* needed. Old scores kept in `history` |
| Audience report | 7 most popular + 3 most recent videos, 20 sampled commenters each |
| Video lookup input | Share link first: full URL parsed for free, short links resolved via `tiktok_video` (1 call). File + username as fallback, with backup options offered when the file can't be identified |
| Unknown commenters | Fetched immediately (charged to the background lane); the result shows "updating…" until done |
| SearchApi plan & budget | Developer ($40, 10k/month): background 8,000 (guard at 7,600), user lookups 2,000, hard stop at 9,800. Background paced by what's left (~1 call / 5.7 min) |
| Discovery | Rank = 3·log10(followers+1) + 2·log10(hearts+1); mine the top unmined account's most popular video |
| Seeds | Wikipedia top 50, brand accounts dropped |
| Export upload | Extracted on the device (profile numbers + comments only); returns the uploader's own rating |
| Disputes (iteration 2) | Bio-code ownership check (now + once after 24 h), "in dispute" shown only on the disputer's device, admin review via `/admin` + SES email; affects the account score only; rate-limited per device and IP |
| Toxicity classifier (iteration 2) | Local open-source model via ONNX Runtime |
| Storage | JSON files through `IDocumentStore`; move to LiteDB/SQLite (not MongoDB) only if outgrown |
| App testing | Real iPhone + Android via Expo Go, not web |
| Deferred to iteration 3 | Calibration and labelling; filename and file-metadata tests |
| `tiktok_transcripts` | Kept in reserve (possible "comment relevance" signal) |

## Known limitations

- **Ratings are uncalibrated** until iteration 3. The app header says ratings are estimates; the shared report page doesn't.
- **Video scores reflect the first 50 comments** (TikTok's ranked order). Bots may be over- or under-represented there.
- **A bio code proves control of an account, not innocence.** Bot operators control their bots' bios, so the human review step matters.
- **Coverage depends on usage.** Video and audience scores exist only where users (or discovery) have looked.
