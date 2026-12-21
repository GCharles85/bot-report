# 05 · Hosting (production)

The API runs on **one small always-on AWS Lightsail server** behind **Caddy** (HTTPS). Decided December 2026 for the first release, when traffic is expected to be light and uneven.

## Why one server and not serverless

Serverless (Lambda) would cost about the same at launch traffic, but the API isn't built for it:

| The API relies on | On Lambda |
|---|---|
| The background queue finishing reports after the request returns and after the app is closed | Frozen as soon as the response is sent: reports would stall |
| The JSON-file document store on local disk | Disk is temporary and not shared between copies: data lost |
| In-process locks, the budget counter, queue state | Many parallel copies, each with its own: double scoring, wrong counts |

Moving would mean DynamoDB (behind the existing `IDocumentStore`), SQS for the queue, conditional writes instead of locks, atomic counters for the budget, and EventBridge for the daily job. That's worth doing when one server is no longer enough, with real usage data, not before launch.

**Run exactly one instance.** The design assumes a single process; never put two behind a load balancer.

## Layout

```
Phone (Bot Report app) ── HTTPS ──▶ Caddy :443 (api.botreport.app, Let's Encrypt cert)
                                      │ X-Forwarded-For / -Proto
                                      ▼
                                   API on 127.0.0.1:5080 (systemd: botreport)
                                      │
                                      ▼
                                   /var/lib/botreport/  (document store)
```

| What | Where |
|---|---|
| Server | Lightsail, Ubuntu 24.04, 2 GB RAM plan, static IP |
| Firewall (Lightsail) | 80 and 443 open; 22 (SSH) only from your IP; nothing else |
| App binaries | `/opt/botreport/` (self-contained Linux build, no .NET install needed); previous version kept in `/opt/botreport.old/` |
| Data | `/var/lib/botreport/docstore-live/`, owned by the `botreport` user, mode 700 |
| Secrets | `/etc/botreport/secrets.env` (`SearchApi__ApiKey`, `Push__ExpoAccessToken`), root + `botreport` group only, mode 640. Never in the repo or the build. |
| Config | `appsettings.Production.json` (in the repo): Live mode, data paths, `PublicBaseUrl`, commenter sample, rate limits |
| Logs | `journalctl -u botreport` (systemd journal; no log file in production) |
| OS updates | `unattended-upgrades` (security updates applied automatically) |

Files in [`deploy/`](../deploy): `setup-server.sh` (one-time server setup), `botreport.service` (systemd unit, hardened: the API can only write its data folder), `Caddyfile`, `secrets.env.example`, `deploy.ps1` (build, upload, restart, health check, from Windows).

## Why a domain is required

Even with no website:

- **Encryption.** Free HTTPS certificates are issued for names, not bare IPs. Without HTTPS, usernames, links and push tokens travel in the clear.
- **Android and the Play Store.** Release builds block plain HTTP by default, and the Data safety form asks whether data is encrypted in transit.
- **Share links open in a browser.** `https://api.botreport.app/r/<id>` instead of `http://<ip>:5080/r/<id>` (looks like phishing, breaks if the IP changes).

Domain: **`botreport.app`** (Namecheap), API at **`api.botreport.app`**. DNS: one `A` record, host `api`, value = the server's static IP.

## Production settings

| Setting | Value | Why |
|---|---|---|
| `SearchApi:Mode` | `Live` | |
| `Scoring:AudienceSamplePerVideo` / `VideoCommenterLimit` | **10** | Up to ~100 searches per audience report instead of ~200 at 20. Doubles how many reports a month's searches cover; raise it if the budget allows. |
| `Scoring:MinScoredCommenters` | **6** | 60% of the sample, as in testing (3 of 5) |
| `Budget:HardStop` | 9,800 (base `appsettings.json`) | Assumes a 10,000-searches/month SearchApi plan: check it matches your plan |
| `Reports:PublicBaseUrl` | `https://api.botreport.app` | The API refuses to start outside Development while it's still `localhost` or the `YOUR-DOMAIN` placeholder |
| `DailyRecompute:HourUtc` | 9 | Rescores every stored account once a day (free, no searches), ~4–5 AM US Eastern |

## Rate limits

The API has no login, so without limits one script could spend the month's searches and lock every real user out until the budget resets. Only the requests that can spend searches are limited (status polls, report links and exports are not):

| Request | Per app (per hour) | Per IP (per hour) |
|---|---|---|
| Account lookup (`POST /api/accounts/lookup`) | 30 | 150 |
| Audience report (`POST /api/accounts/{username}/audience-report`) | 5 | 25 |
| Video check (`POST /api/videos/lookup`) | 10 | 50 |

- **Per app**: the app sends a random `X-Client-Id` that's new each time it starts (not stored, not tied to the user). Many phones can share one IP on mobile networks, so each gets its own allowance.
- **Per IP**: 5× the per-app limit (`RateLimits:PerIpMultiplier`), so one machine can't pose as many apps.
- Sliding one-hour window in 10-minute steps. Over the limit → `429` with `reason: "rateLimited"`, a plain message for the app to show, and `Retry-After: 600`. (The monthly-budget 429 has `reason: "budgetExhausted"`.)
- The client's IP comes from Caddy's `X-Forwarded-For`, trusted only from localhost.
- Off in Development (`appsettings.Development.json`), so local testing isn't limited.

## Costs (monthly, estimates: check current Lightsail prices)

| Item | Cost |
|---|---|
| Lightsail 2 GB | ~$12 |
| Automatic snapshots | ~$1–2 |
| Domain | ~$1 (annual ÷ 12) |
| Caddy, HTTPS certificate, uptime monitor | free |
| **Hosting total** | **~$15** |
| SearchApi plan | separate, the largest cost |

## Setting it up (once)

1. **AWS account**: sign up at aws.amazon.com. Right away: turn on **MFA** for the root login, and create a **budget alert** (AWS Budgets, e.g. email at $25/month).
2. **Domain**: buy it at Namecheap.
3. **Lightsail server**: Lightsail console → Create instance → Linux/Unix, **OS only → Ubuntu 24.04 LTS**, the **2 GB** plan. Download the SSH key (`.pem`) and keep it outside the repo, e.g. `%USERPROFILE%\.ssh\lightsail-botreport.pem`.
   - On Windows, OpenSSH refuses keys other users can read: `icacls $HOME\.ssh\lightsail-botreport.pem /inheritance:r /grant:r "$($env:USERNAME):R"`.
4. **Static IP**: Networking → Create static IP → attach it to the instance.
5. **Firewall** (instance → Networking): allow HTTP (80) and HTTPS (443); restrict SSH (22) to your IP.
6. **DNS**: Namecheap → Advanced DNS → `A` record, host `api`, value = static IP. Wait until `nslookup api.botreport.app` returns it.
7. **Domain in the repo**: done. `botreport.app` is set in `backend/BotReport.Api/appsettings.Production.json` and `mobile/eas.json` (production profile).
8. **Server setup + first deploy** (from the repo root on your PC):
   ```powershell
   .\deploy\deploy.ps1 -Server <static IP> -KeyFile $HOME\.ssh\lightsail-botreport.pem -Setup -Domain api.botreport.app
   ```
   The first run stops at the health check because the secrets aren't filled in yet. Then:
   ```powershell
   ssh -i $HOME\.ssh\lightsail-botreport.pem ubuntu@<static IP>
   sudo nano /etc/botreport/secrets.env     # paste the SearchApi key and Expo token, save
   sudo systemctl restart botreport
   ```
9. **Check**: `https://api.botreport.app/` shows "Bot Report API is running." with a padlock.
10. **Backups**: instance → Snapshots → enable **automatic snapshots** (daily).
11. **Uptime monitor**: a free monitor (e.g. UptimeRobot) on `https://api.botreport.app/` every 5 minutes, emailing you when it's down.

## Deploying an update

```powershell
.\deploy\deploy.ps1 -Server <static IP> -KeyFile $HOME\.ssh\lightsail-botreport.pem
```

Builds a self-contained Linux release, uploads it, swaps it in, restarts, and checks the API answers. About 5 seconds of downtime; unfinished reports resume on start. If it doesn't come up, the script prints the last log lines and the one-line rollback to `/opt/botreport.old`.

## Day-to-day

| Task | Command (on the server) |
|---|---|
| Logs (live) | `journalctl -u botreport -f` |
| Restart | `sudo systemctl restart botreport` |
| Status | `systemctl status botreport` |
| Change a secret | `sudo nano /etc/botreport/secrets.env`, then restart |
| Caddy / certificate problems | `journalctl -u caddy -n 50` |

## Privacy policy

Served by the API at **`https://api.botreport.app/privacy`**: the URL for Play Console's privacy policy field, and linked at the bottom of the app's screen. The page is `backend/BotReport.Api/Reports/PrivacyPolicy.html`, built into the dll, so it ships with every deploy; edit it and redeploy to change it, and update its effective date. Contact address: `privacy@botreport.app`, forwarded to the developer's inbox with Namecheap's free email forwarding. **Keep it accurate**: when the app starts collecting something new (accounts, analytics, crash reporting, disputes with device ids), update the page and Play Console's Data safety form before releasing.

## The app

The `production` profile in `mobile/eas.json` builds an Android App Bundle (the Play Store format) pointing at `https://api.botreport.app`, with the version code bumped automatically:

```
eas build --profile production --platform android
```

The development build keeps using `.env` (your PC's API). `.env` is git-ignored, so EAS never uploads it.
