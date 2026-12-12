# 03 — Scoring

Status: draft v2 (redesigned 2026-12-09: profile-first account scores, on-demand video/audience scores, association factors). All weights and thresholds are **uncalibrated placeholders** (calibration is deferred to iteration 3).

## The three scores

| Score | Range | What it means | Computed when |
|---|---|---|---|
| **Account `score`** | 0–1 → rating | how bot-like *one account* looks. 0 = no warning signs | the background service pulls a profile, an account lookup runs, or its stored evidence changes |
| **Video `botShare`** | 0–1 → rating | share of a video's commenters who look like bots (0.31 = "31%") | a user looks up the video, an audience report runs, or the background discovery loop mines it |
| **Audience `botShare`** | 0–1 → rating | the same, across a page's scored videos | whenever one of that page's videos is (re)scored |

Ratings are `green | yellow | red | unknown`. Every score carries `factors`, a `reasons[]` list (e.g. `"account created 12 days ago"`), a `confidence` (`high`/`low`), `computedAt`, and `scoringVersion`.

## Core principle: recompute from stored evidence, never increment

Scores are **never bumped up or down**. Every score is a pure function of the evidence we've stored. Recomputing it 100 times gives the same answer, so a repeated lookup of the same video can't keep hurting anyone.

| Evidence | Stored as | Repeat sightings |
|---|---|---|
| a comment | `account.comments[]`, keyed by **comment id** | same id → no change |
| a video's verdict on its commenters | `account.videoAssociations[videoId] = latest botShare` | overwritten, not added |
| a page's verdict on its commenters | `account.audienceAssociations[page] = latest botShare` | overwritten, not added |
| profile numbers | `account.profile` (+ `fetchedAt`) | replaced on re-pull |

## Account score

Seven factors in three groups, each a **risk** in `[0,1]` (higher = more bot-like).

### Profile factors (from one `tiktok_profile` call)

**Age**, from `profile.created_at`. If that's missing (e.g. an export upload whose profile can't be pulled), age counts as **no risk** (0), the reason says "account age unknown", and confidence is low (decided 2026-12-12). An account is `unknown` only when we have no profile at all.

| age | < 30 d | 30–90 d | 90 d–1 y | 1–2 y | > 2 y |
|---|---|---|---|---|---|
| risk | 1.00 | 0.70 | 0.40 | 0.15 | 0.00 |

Age is recomputed every day from the stored `created_at`, with no API call.

**Low content** (the agreed stand-in for the repost ratio), from `profile.posts`:

| posts | 0 | 1–2 | 3–9 | ≥ 10 |
|---|---|---|---|---|
| risk | 1.00 | 0.60 | 0.30 | 0.00 |

**Follow ratio**: `r = (following + 1) / (followers + 1)`. The +1s stop a zero from breaking the division. It only counts when `following ≥ 50`, because new real users follow a handful of creators and have no followers, and that shouldn't look suspicious.

| r | < 2 | 2–10 | 10–50 | ≥ 50 |
|---|---|---|---|---|
| risk | 0.00 | 0.30 | 0.60 | 1.00 |

### Behaviour factors (from the account's stored comments)
Both need **≥ 3 stored comments**. Below that they're unknown.

**Inflammatory**: risk = 1 if **more than half** of the stored comments are classified inflammatory, else 0.
- Classifier behind `IInflammatoryClassifier`. **POC:** a lexicon + heuristics (insult list, ALL-CAPS ratio, `!!!` runs, "you are …" attacks). **Iteration 2:** a local open-source toxicity model through ONNX Runtime (candidates: Detoxify `unitary/toxic-bert`, `unitary/multilingual-toxic-xlm-roberta`; check licences first). A comment counts as inflammatory at toxicity ≥ 0.7 (configurable). The result is cached per comment id.

**Spam / low variation**: catches bots that post friendly or generic comments, which the inflammatory factor misses.
- *Self-repetition* = the fraction of the account's comments that are near-duplicates of another of its own comments. Normalise case, whitespace and emoji, then trigram similarity ≥ 0.9.
- *Cross-account duplication* = the fraction of its comments (normalised length ≥ 10 characters) whose text also appears from **≥ 3 other accounts**. That's a strong coordination signal. Looked up in the comment-text index ([01](01-architecture.md#storage-json-files)).
- `risk = min(1, 2 × max(selfRepetition, crossAccountDup))`. Half the comments being duplicates is maximum risk.

### Association factors (from the videos and pages the account comments on)
- **Video association** = the fraction of the account's associated videos with `botShare ≥ 0.25` (red). Counts only once the account is associated with **≥ 3 distinct videos**.
- **Audience association** = the fraction of associated pages whose audience `botShare ≥ 0.25`. Counts only with **≥ 3 distinct pages**.
- **Never** counted: the account's own videos, or its own audience.
- **Leave-one-out:** when computing video V's botShare, each commenter's account score is computed **without V's own entry** (and without V's page's audience entry). Otherwise a bot-heavy video would lower its commenters' scores, which would make the video look worse next time, and so on in a loop.
- Together they can add at most **0.15** to the score (see weights), so association alone never makes anyone red.

### Combining

```
weights   profile:     age 0.15   lowContent 0.10   followRatio 0.10      (max 0.35)
          behaviour:   inflammatory 0.30   spam 0.25                      (max 0.55)
          association: video 0.08   audience 0.07                         (max 0.15)

profile part   = 0.15·age + 0.10·lowContent + 0.10·followRatio
if behaviour is KNOWN and CLEAN (≥ 3 comments, inflammatory = 0, spam < 0.2):
    profile part × 0.5        ← enough normal comments discount the profile signals

score  = min(1, profile part + 0.30·inflammatory + 0.25·spam + 0.08·videoAssoc + 0.07·audienceAssoc)
         (unknown behaviour/association factors add 0, i.e. no evidence, and set confidence = low)

rating = green   if score < 0.25
         yellow  if score < 0.50
         red     otherwise
         BUT red requires behaviour evidence (inflammatory > 0 or spam > 0), else capped at yellow
unknown if there is no profile at all (a missing age alone counts as 0 risk, confidence low)
```

Consequences, by design:
- **Profile alone tops out at 0.35, so yellow at worst.** A profile-only score can be green or yellow, never red (agreed 2026-12-09).
- **Red needs bad behaviour.** That means inflammatory comments or spammy repetition, optionally pushed higher by bad associations.
- **Friendly new users end up green** once we've seen ≥ 3 normal comments from them.

### Sanity checks

| # | account | profile part | infl. | spam | assoc. | score | rating |
|---|---|---|---|---|---|---|---|
| 1 | 5-year-old creator, 200 posts, normal ratio, normal comments | 0 | 0 | 0 | 0 | 0.00 | green |
| 2 | 2-week-old, 0 posts, follows 200 / 3 followers, **1 comment seen** | 0.35 | ? | ? | ? | 0.35 | yellow, low confidence |
| 3 | same as 2, but **5 friendly comments** seen | 0.35 × 0.5 = 0.175 | 0 | 0 | 0 | 0.18 | **green** |
| 4 | 2-week-old, 15 posts, follows 100 / 80 followers | 0.15 | ? | ? | ? | 0.15 | green, low confidence |
| 5 | 3-year-old lurker, 0 posts, follows 300 / 20 followers | 0.10 + 0.06 = 0.16 | ? | ? | ? | 0.16 | green, low confidence |
| 6 | 5-year-old creator, mostly inflammatory comments | 0 | 1 | 0 | 0 | 0.30 | yellow (troll, likely human) |
| 7 | 6-month-old, 0 posts, follows 900 / 20, inflammatory | 0.06 + 0.10 + 0.06 = 0.22 | 1 | 0 | 0 | 0.52 | red |
| 8 | 2-week-old, 0 posts, follow ratio fine, **"🔥 nice!" copy-paste spam** (60% duplicates) | 0.25 | 0 | 1 | 0 | 0.50 | **red** |
| 9 | same as 8, plus bad video associations (4 of 5 videos red) | 0.25 | 0 | 1 | 0.8 × 0.08 = 0.064 | 0.56 | red |
| 10 | 2-week-old, 0 posts, follows 2,000 / 5, inflammatory **and** spam | 0.35 | 1 | 1 | 0 | 0.90 | red |
| 11 | old account, clean comments, but comments under many botted videos/pages | 0 | 0 | 0 | 0.15 | 0.15 | green (real fan of a botted creator) |
| 12 | new account (profile 0.35), 1 comment seen, full bad associations | 0.35 | ? | ? | 0.15 | 0.50 | **yellow** (red needs behaviour evidence) |

Reviewed 2026-12-09: spam raised from 0.20 to 0.25, so copy-paste spam alone (row 8) is red. Even from a real person, that's bot-like behaviour. The weights now add up to 1.05, so the score is capped at 1.

### Changing weights without a restart
Weights and thresholds live in `appsettings.json` (`Scoring`). ASP.NET Core reloads the file when it changes, and the scorers read it through `IOptionsMonitor<ScoringOptions>`, so a saved edit applies to the next score computed. Settings from environment variables (e.g. on AWS) are only read at startup. Each score records the `scoringVersion` (a hash of the settings), and the daily recompute picks up the change everywhere. Reports are snapshots and keep their original numbers.

## Video score

1. **Get one page of comments**: `tiktok_comments`, 1 call, up to 50 comments. The page is cached for 24 h, so a repeat lookup inside that window costs 0.
2. **Store every comment** under its author's account document (creating a stub account if needed), then refresh their behaviour factors.
3. **Commenters** = unique authors on that page, excluding the video's owner. For audience reports, sample 20 of them per video.
4. **Known commenters** (profile already pulled) use their stored account score, computed leave-one-out for this video.
5. **Unknown commenters** go to the front of the profile queue, charged to the background budget but fetched immediately ([02](02-data-sources-and-rate-limits.md#user-lookups-and-what-they-cost)). The video is returned with `status: "updating"`, and recomputed as their profiles arrive. At full speed, 50 profiles take about 2 minutes.
6. **Aggregate**:
   ```
   botShare = (count(red) + 0.5 · count(yellow)) / count(scored)      // unknowns excluded
   unknown  if count(scored) < 10
   rating   = green if botShare < 0.10, yellow if < 0.25, red otherwise
   ```
7. **Update associations:** every commenter on that page (except the owner) gets `videoAssociations[videoId] = botShare`, which overwrites any previous entry. Their account scores are then recomputed, at no API cost.

### Why this botShare formula
- **It answers the user's question directly** ("what share of commenters look like bots?"), and percentages are easy to read and to compare.
- **Yellow counts as half.** Yellow means "maybe", so treating it as a coin flip gives roughly the *expected* share.
- **Unknown accounts are left out** rather than counted as 0 or 1, because we have no evidence either way. That's why a video needs ≥ 10 scored commenters to get a colour at all.
- **Dividing by the number scored** makes videos with different sample sizes comparable.
- **It counts ratings rather than averaging raw scores**, so many mildly suspicious accounts (0.2 each) can't add up to look like a bot problem.
- **The 10% / 25% thresholds are guesses.** Some bot noise is normal on large accounts.

## Audience score (a page)

```
botShare(page) = mean of botShare over the page's scored videos (any source: user lookups,
                 audience reports, background discovery); stale videos (> 30 days) excluded
unknown if fewer than 3 videos scored
same thresholds as the video score
```
It's recomputed whenever one of the page's videos is (re)scored. Then every commenter seen on any of the page's videos gets `audienceAssociations[page] = botShare` (except the page itself).

An account lookup does **not** compute an audience score. It shows the stored one if it exists. A full computation happens only through **"Get audience report"** ([02](02-data-sources-and-rate-limits.md#user-lookups-and-what-they-cost)).

## Recalculation and history

- **Daily, free:** a background pass recomputes every stored score from stored evidence. This covers age moving on, new comments, new associations and new weights.
- **Re-pulling a profile (1 call)** happens only when it's **stale (> 30 days) *and* needed**: the account is looked up, or it shows up as a commenter in a lookup. Optionally, stale red/yellow accounts are re-pulled in the background at low priority, because those ratings matter most.
- **History:** each account and video keeps a `history[]` of past scores (`computedAt`, score, rating, `scoringVersion`), for analytics. A new entry is added only when the rating changes, the score moves by ≥ 0.05, or the profile is re-pulled. That way the daily pass doesn't bloat the files.

## Disputes and overrides (iteration 2)

When an admin approves a dispute ([02](02-data-sources-and-rate-limits.md#disputes-iteration-2)), only the **account score** shown to users changes:
- **green**: displayed as "green (reviewed)".
- **removed**: hidden, and the account is never crawled again.

The **computed** score is kept internally and still feeds video and audience botShares. One approved dispute can't clean up a whole comment section.

## Calibration (deferred to iteration 3)

Until then, ratings are uncalibrated estimates. The app header says ratings are estimates, but the shared report page doesn't carry that wording (user decision, 2026-12-12).
1. Hand-label ~200 accounts (obvious bots, obvious humans, unclear).
2. Pick thresholds that keep false reds low, since calling a real person a bot is the costlier mistake.
3. Consider replacing the hand weights with a small logistic regression over the same factors, plus extras we already store at no extra cost: `hearts`, and username patterns like `user8273649201`.
