# Environmental baselines v1 — implementation and owner review

Deployed 18 December 2026 on the existing HomeOps host. This implements the [Phase 0 design](environmental-baselines-phase-0.md) with the approved Git and WakaTime additions. There are eight metrics and sixteen items. Indoor readings, precipitation, separate subagent activity and OpenAI API usage remain outside the allowlist. No changes to BQArt, persistent storage, background collectors or service configuration.

## Inspect locally

Open the [live report](https://localhost:54109/api/context/environmental-baselines/v1) on the HomeOps computer. The JSON is indented. The [weather replay](https://localhost:54109/api/context/environmental-baselines/v1?source=weather&asOf=2026-12-18T13:00:00Z) and [Codex replay](https://localhost:54109/api/context/environmental-baselines/v1?source=codex&asOf=2026-12-18T14:00:00Z) use the discovery cutoffs. The host uses its existing local HTTPS certificate. Use the same trusted setup as Codex Analytics.

With a trusted local certificate, this PowerShell example lists the observations and opens one calculation.

```powershell
$base = 'https://localhost:54109/api/context/environmental-baselines/v1'
$report = Invoke-RestMethod $base
$report.items | Format-Table metric, window, status, observed, delta, observation -Wrap
$item = $report.items | Where-Object { $_.metric -eq 'codex.tokens' -and $_.window -eq '4h' }
$proof = Invoke-RestMethod "$base/evidence/$($item.evidence)"
$proof.input.reference.blocks | Format-Table start, end, value, weight, exclusion
```

- Both GET routes apply the existing Codex direct-loopback HTTPS policy to the entire response, including weather. They require the configured monitor port, a matching loopback host and local peer. Forwarded or foreign-origin access returns 403. Responses use `Cache-Control: no-store`. No additional plaintext route or credential is introduced.
- Optional `source` selects `all` (default), `weather`, `codex`, `git` or `wakatime`. Optional `asOf` takes ISO date and time with seconds and Z or explicit offset, from Unix epoch through request time. Encode a plus sign as %2B. Invalid, duplicated or unknown parameters return 400. A busy calculation gate can return 503. Unsupported data returns item statuses within a successful report.
- The envelope gives `schemaVersion`, `asOf`, `generatedAt`, `zone` and `items`. Each item carries `metric`, `unit`, `window`, point `at` or interval `start` and exclusive `end`, plus `watermark`. Use these actual bounds. Different sources can lag by different amounts. A watermark after a historical cutoff means the source was inspected later. Replays use currently retained, potentially corrected data.
- Display `observation` when available. `observed` and `baseline.median` are in the same unit. `delta` is observed minus median, `absoluteDelta` its magnitude, `relativeDelta` a fraction and `percentile` a 0–100 midrank. Humidity differences are percentage points. Q1–Q3 describe the middle half. MAD is median absolute deviation. Digital `activeFraction` is the weighted share of windows with positive activity. Numbers are rounded to six decimal places after calculation.
- `available` means supported, with `limited` or `moderate` confidence. `insufficientHistory` retains a valid target. `missing`, `partial` and `stale` withhold comparisons and text. A stale weather point can still identify the last known reading. Never convert null to zero. A complete window with no events is a genuine zero within that source's scope.
- `quality` exposes contributing blocks, possible blocks, in-history count, slots, expected slots, effective support, confidence and reason codes. Inspect `baseline.type` and `version` before describing a comparison. Only use the proposed model as a comparison when the item is available. Trend and shift are independent signed changes. No anomaly severity, productivity inference, artistic directive or action is generated.

## How v1 calculates the references

[Weather](../src/HomeOps.Api/History/Baselines/WeatherBaselines.cs) uses raw SQL values for the enabled, configured SMHI station with exact point key, kind and unit. The target is the latest timestamp at or before the cutoff, fresh for two hours. Identical duplicates collapse. A conflicting target is partial and conflicting history cannot contribute that slot. Reads use a bounded 170-hour slice ending at the observation and reject over 4,096 rows per metric. No forward filling.

| Metric | Reference | Support |
|---|---|---|
| `outdoor.temperature` °C and `outdoor.humidity` % | `localTime7d`, equal-weight medians for the seven previous Stockholm dates at the same clock position, ±1 h | At least two of three aligned hourly readings per date. Irregular windows use medians of occupied 15-minute slots, at least six of eight spanning both sides. |
| `wind.speed` m/s and `pressure.seaLevel` hPa | `allHours7d`, seven preceding 24-hour blocks ending before the target, equal mass per block divided among its valid hours | At least 18 aligned hours per block. Measured calm hours remain zero. |

Require five valid blocks and 75% observed slots across the selected positions. All seven blocks, ≥90% slots and no conflicting history give moderate confidence. Other supported cases are limited. Equally weighted physical observations use interpolation at (n−1)p. Unequal block sizes use weighted quantiles. The three-hour trend requires the target and all three previous aligned hours. The shift compares the median of the latest three daily representatives with that of the previous four when all seven are supported. Wind and pressure use block medians for this shift. These are recent conditions. They do not establish climatological norms.

[Digital windows](../src/HomeOps.Api/History/Baselines/DigitalBaselines.cs) share one algorithm. T is the earlier of the requested cutoff and source watermark. Rolling windows cover exactly 3,600 or 14,400 elapsed seconds. Today spans Stockholm midnight to T. At midnight there is no elapsed-day value. Match historical endpoints on the local calendar including minutes and seconds. Skip spring gaps, match repeated autumn hours by offset, and reject today comparisons with different elapsed lengths. Never include a historical interval ending after the current window starts.

Use exact endpoints without smoothing. Each complete candidate of age d local dates has weight 2^(−d/28). [Statistics](../src/HomeOps.Api/History/Baselines/Stats.cs) take the first sorted value reaching the desired cumulative fraction. Effective support is (Σw)²/Σw² across dates or weeks. Correlated observations remain correlated. Coverage excludes genuine prehistory from its denominator but includes in-history gaps.

1. Try `weekly12w` on days 7, 14, …, 84. Require six complete weeks, effective support ≥5 and coverage ≥75%. Eight complete weeks, coverage ≥90% and no source issue qualify for moderate confidence.
2. Otherwise try `daily12w` on all preceding 84 dates at that clock position. Require 14 complete dates, effective support ≥10 and coverage ≥75%. Confidence is limited. Every recalculation reevaluates both models, including after corrections and outages. No work schedule is assumed.
3. Trend compares the preceding adjacent rolling window or yesterday's equivalent elapsed period. Shift compares unweighted medians of the four most recent weekly matches versus eight older matches, or three versus four recent daily matches. Every shift cohort must be complete.
4. Only publish a midrank when effective support reaches 20 and MAD is positive. Ties contribute half weight. Even twelve fully covered weekly matches yield only 8.999 effective weeks. For a conservative digital ratio, require positive MAD, Q1 ≥10 reported units and the middle half within a factor of two of the median. This keeps one unit at or below 10% even at Q1. This numerical guard is a v1 implementation choice. It does not establish practical significance. Physical ratios are suppressed. No strong labels until metric-specific significance thresholds have been evaluated.

## Source coverage and limits

**Codex.** [UsageReader](../src/HomeOps.Api/History/Baselines/UsageReader.cs) uses a read-only SQLite transaction on the enabled analytics store. The local inventory started Nov 26 at 06:17Z during discovery. Detail retention is 90 days. The reader bounds the scan to 85 preceding days, 250,000 entries and 40,000 coverage issues. It excludes clipped sealed UTC days, missing or incomplete files affecting a window, invalid records, conflicting IDs and stale inventory (more than two minutes behind the requested cutoff). Whole archived UTC days can only serve whole-day queries. A live import in progress can temporarily withhold a result.

`codex.tokens` sums verified input plus output once per attributed response. Cached input and reasoning are already included. The store deduplicates response IDs. `codex.sessions` rebuilds a distinct responding thread set for each complete window, including child sessions. Neither legacy cumulative counters nor quota resets add usage. `mixedLegacyRollout` flags that legacy prefixes could lack responses. Comparisons describe verified responses only, with limited confidence. Local rollout coverage cannot vouch for other machines or deleted history.

**Git.** [GitBaselineReader](../src/HomeOps.Api/Operations/Git/GitBaselineReader.cs) uses the configured local workspace, its immediate checkouts, local branches and live detached worktree tips. The default workspace had 18 immediate checkout candidates at review. Shared Git directories collapse before scanning. Globally distinct reachable object IDs collapse duplicate mirrors and shared ancestry. Merges count. Timestamps are committer epoch seconds. Remote-only refs and GitHub events are excluded. There is no fetch. The graph is fixed for all candidates within a calculation. Rewrites or a different checkout set can revise retrospective counts. An absent unregistered clone cannot be discovered from the current filesystem.

An enabled registered direct checkout found missing, shallow or partial clone, unreadable repository or breached limit prevents a complete count. Limits are 128 checkouts, 250 tips and 2,500 commits per repository with overflow detection, four parallel scans and up to 15 seconds. The source caches one UTC-hour selection for 30 seconds. `git.commits` describes activity only. A commit count gives no measure of productivity or quality.

**WakaTime.** Existing OAuth permitted both [daily durations](https://wakatime.com/developers#durations) and 85 Stockholm summaries Sep 24–Dec 17 inclusive. The latter included two reported zero days. Intraday access was verified for Sep 24, Dec 17 and Dec 18. The [reader](../src/HomeOps.Api/History/Baselines/WakaBaselineReader.cs) requests only dates needed by the selected horizon using the existing named client. It validates timezone and returned day boundaries, clips reported intervals to the covered day and window, merges overlaps and duplicates, and converts milliseconds to `wakatime.seconds`. No hourly distribution is inferred from daily totals. The Dec 17 replay through 23:59:59 local gave 32,405.779 s, exactly the cached daily summary. Provider synchronization and timeout settings still affect what is recorded.

A cold request fetches at most eight dates, three at a time, prioritizing the current windows, recent days and then weekday matches. It may show `insufficientHistory` while the cache fills. Subsequent requests fill missing candidates within the budget and reevaluate eligibility. An empty successful duration day can contribute zero. A failed or unfetched date cannot. The 86-date in-memory cache expires after ten minutes for in-progress days and twelve hours for completed days. It honors provider retry delays. It holds intervals without project details. There is no scheduled collection or durable copy. Earlier history depends on continued account access.

## Evidence, caching and integration

[The endpoint](../src/HomeOps.Api/History/Baselines/BaselineEndpoints.cs) serializes report generation, waits up to three seconds for a free slot and applies a 40-second cooperative cancellation budget. Live reports are cached by source for 15 seconds. Explicit replays bypass that response cache. Git and WakaTime retain their source TTLs. SQL and SQLite are reread on recalculation. A source failure leaves the other items independently usable.

Each `evidence` key is the SHA-256 digest of a [versioned manifest](../src/HomeOps.Api/History/Baselines/BaselineProjection.cs). GET `/api/context/environmental-baselines/v1/evidence/{key}` shows the cutoff, scope, zone, method, source revision, target, trends, candidate bounds, values, slot counts, unnormalized weights and exclusions. For pooled hours divide the block weight by its valid slots. Alternatives are all-hours blocks for matched weather or the other digital profile. Check exclusions before using weights. Prehistory and unmatched clock positions never contribute. No private session IDs, repository names, provider payloads or credentials are required.

Corrections change the digest on recalculation. Old manifests stay inspectable until eviction, restart or 15 minutes. Reports and evidence share a bounded 256-entry memory cache. An expired or unknown key returns 404. Fetch a new report to inspect current evidence. The digest cannot recover overwritten inputs. A future consumer should read one versioned report locally, use the supplied text or structured values, handle nulls and source lags, and avoid recalculating statistics or polling during backoff. Access beyond local HTTPS requires a separate owner decision.

## Deployed replay against Phase 0

Results below were read from the deployed API on Dec 18. The station had all 168 preceding hours in each series. The weather cutoff was 13:00Z (14:00 Stockholm).

| Metric | Observed | Median [Q1, Q3] | Deviation | 3 h trend | Three vs four day shift |
|---|---:|---|---:|---:|---:|
| Temperature °C | 2.5 | −1.1 [−3.6, 4.7] | +3.6 | −0.2 | +8.3 |
| Humidity % | 94 | 93 [90, 99] | +1 | −4 | +9 |
| Wind m/s | 5 | 3 [2, 5] | +2 | 0 | +1.5 |
| Sea-level pressure hPa | 1007.4 | 1011.4 [1008.775, 1013.9] | −4 | −2.7 | −3.375 |

All four agree with the selected Phase 0 models, including the pressure quartile previously rounded to 1008.78. Temperature was above its same-time median while cooling slightly. Pressure was below its weekly median and falling.

Digital cutoff was 14:00Z (15:00 Stockholm). Each cell shows **observed / weighted median**. Git and WakaTime had 12 matching Fridays. Codex used 22 complete rolling matches and 21 elapsed-day matches across weekdays.

| Metric | Last hour | Last four hours | Since local midnight |
|---|---:|---:|---:|
| Verified tokens | 53,986,045 / 3,907,875 | 124,857,627 / 60,038,545 | 177,852,257 / 101,558,499 |
| Responding sessions | 6 / 2 | 25 / 13 | 49 / 31 |
| Local commits | 4 / 0 | 13 / 2 | 17 / 4 |
| Tracked seconds | 3,600 / 2,668.393 | 12,111.959 / 6,732.532 | 17,691.183 / 12,664.402 |

- The three token observations, elapsed-day median and 25 four-hour responding sessions match discovery. Phase 0 began at the first full local day on Nov 27. The new reader can also verify Nov 26 at 13:00–14:00Z (3,907,875 tokens) and 10:00–14:00Z (16,471,962). Its midnight is before available history. Including those two rolling windows changed the one-hour median from 4,423,098 and the four-hour median from 62,270,326. Four-hour rank moved from 68.7 to 69.82. Effective support rose from 20.54 to 21.47 for the rolling comparisons. The four-hour range remained 22,018,118–137,211,353.
- The Phase 0 Git control covered only HomeOps at a pinned tip and yielded 0, 1 and 1 commits. This deployment includes the workspace. Its one-hour median was still zero. It returned no percentage over zero.
- WakaTime had no intraday Phase 0 calculation. The first cold replay had seven prior days and withheld the comparison. The next had nine matching Fridays and automatically selected weekly references. A third reached all twelve. The four-hour observed time was about 80% above the median. No anomaly classification follows.

## Verification

The standard solution build completed with zero warnings and errors. All 785 .NET tests and 82 JavaScript checks passed, including the two Edge monitor fixtures on rerun outside the sandbox. Tests cover gaps, ties, actual zero, distinct counts, legacy counters, duplicate IDs, corrected data and cache expiry, irregular sampling, DST, cutoff isolation, repository limits and mirrors, WakaTime interval overlap and automatic weekly selection.

Used the existing `bq.ps1` workflow to stop managed HomeOps, build the solution and start it again. The manager reported ready. Live checks verified sixteen available items in one warmed report, all sixteen evidence lookups, live cache reuse, rejected plaintext, forwarded and foreign-origin requests, 400 for bad selections or future cutoffs, and 404 for an unknown evidence key. HTTPS replay checks used a loopback-only certificate exception for this host's self-signed development certificate. No trust store or server TLS settings changed.
