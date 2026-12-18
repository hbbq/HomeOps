# Environmental rhythms and anomalies — Phase 0

Owner review • 18 December 2026 • HomeOps at `7ce5d2a` • discovery only

## Recommendation

Start with **outdoor temperature, relative humidity, wind speed and sea-level pressure** from one SMHI station. All four have seven complete recent days. Add **local Codex verified response tokens and distinct responding sessions** behind a coverage check, initially compared with recent days. Only three earlier Fridays are available. Calling that a learned weekly routine would overstate the evidence.

Keep indoor temperature conditional on confirmed placement and continuity. Test Git commit counts and successful subagent spawns separately before publishing comparisons. Defer indoor humidity, precipitation, intraday WakaTime and OpenAI API usage. Missing evidence is a useful result in its own right.

This is recent context for consumers such as BQArt. No climatological claim, prediction, alert, artistic instruction or automated action follows from it.

## What was measured

Read-only snapshot of the running host around 14:24–14:27 UTC. Dates below are in 2026 unless specified. The inventory covers enabled points and accessible local histories. It cannot establish the contents of disabled devices, deleted logs or other accounts. Replays use data available at inspection time, so later imports may have revised earlier periods. No synthetic observations, model calls or production changes.

### Physical history

[Point history](../src/HomeOps.Api/Endpoints/HomeOpsEndpoints.cs) reads SQL Server raw measurements newest first. I enumerated `/api/measurements/latest`, then paged `/api/measurement-points/{id}/history?limit=5000&to=…` through **18 Dec 13:00Z inclusive**, retaining the repeated page boundary once. The endpoint includes both bounds. Latest values can be stabilized separately. [Context history](activity-history.md) uses half-open UTC intervals up to 31 days. Its [environment summaries](environment-history.md) combine points, weight rows equally and can truncate at 200,000 candidates. Neither UTC day summaries nor exposed temperatures suffice for these calculations.

[SMHI acquisition](../src/HomeOps.Api/Acquisition/SmhiWeatherMeasurementSource.cs) polls latest-hour by parameter, every 15 minutes by default. It takes the latest provider Unix millisecond timestamp. Equal values at new timestamps survive. A second poll at the same timestamp does not repair a correction. The four series below span **14 Sep 05:00Z to 18 Dec 13:00Z**, 2,289 possible hourly positions each. No duplicate instants were found. Each had a one-hour median spacing, a longest spacing of 43 hours and 168/168 preceding hours at the cutoff.

| Station observation | Rows | Missing hours | Spacings over 1 h | Advertised start of station record (UTC) |
|---|---:|---:|---:|---|
| Air temperature, °C (1) | 2,192 | 97 | 13 | 1977-10-01 |
| Relative humidity, % (6) | 2,179 | 110 | 14 | 1977-11-01 |
| Sea-level pressure, hPa (9) | 2,192 | 97 | 13 | 1977-10-03 |
| Wind speed, m/s (4) | 2,192 | 97 | 13 | 1977-10-03 |

Treat these as timestamped levels, including the reported wind speed, never as counters or gust maxima. The [SMHI station metadata](https://opendata-download-metobs.smhi.se/api/version/1.0/parameter/1/station/72420.json) was checked for parameters 1, 6, 9, 4 and 7. The first four advertised latest-hour, latest-day, latest-months and corrected-archive. Their metadata ended at 13:00Z for temperature and 14:00Z for the others. Those bounds do not prove uninterrupted archives. Recovery looks feasible by matching station, parameter, unit and instant, checking quality and recording revision and retrieval time. No backfill was applied.

**Precipitation** is optional parameter 7, an hourly amount in mm associated with an interval ending at the observation time. No enabled series appeared and this station's parameter 7 metadata returned HTTP 404. There is no verified dry hour or local period to report. Confirm interval boundaries and a suitable gauge before collecting. A nearby station would be a distinct series.

**Indoor candidates.** [SmartThings](../src/HomeOps.Api/Acquisition/SmartThingsMeasurementSource.cs) supports temperature and relative humidity. Raw history records numeric changes at provider time or collection time if absent. Gaps may mean unchanged values, offline sensors or missed events. The latest temperature deadband can hide recent raw changes. Seven temperature points began on 14 Sep. Placement is absent from history and current point units can change. A separate battery temperature was excluded.

| Raw °C point, local ID | Rows through cutoff | Last raw date UTC | Median spacing, minutes | Longest spacing, hours | Rows in preceding 168 h |
|---|---:|---|---:|---:|---:|
| 8 | 680 | Dec 13 | 40.4 | 776.3 | 60 |
| 10 | 10,000 | Dec 18 | 10.1 | 43.4 | 579 |
| 12 | 7,594 | Dec 18 | 10.1 | 44.6 | 482 |
| 15 | 7,138 | Dec 18 | 10.1 | 60.9 | 609 |
| 17 | 5,411 | Dec 18 | 15.2 | 45.0 | 529 |
| 20 | 16,377 | Dec 18 | 4.9 | 43.7 | 1,559 |
| 23 | 1,010 | Oct 3 | 10.1 | 24.5 | 0 |

Point 23's final silence lies outside its inter-row statistics. Pooling would give point 20 over three times point 12's weight last week. No enabled indoor humidity series was visible. The context reader maps humidity only from SMHI. Neither level resets. Split on replacement, relocation or uncertain units, flag conflicting duplicates and retain corrections separately. The [SmartThings history probe](../tools/SmartThingsHistoryProbe/README.md) addresses contacts only. Temperature/humidity event retention and recoverability remain unverified. Event history alone cannot prove unbroken sensor health.

### Digital history

The [operations overview](OPERATIONS_CENTER.md) at `/api/operations/overview` is a cached projection. The operations feed in `/api/context/history` is a selection of events, unsuitable as a usage ledger. Collector refresh cadence is distinct from historical resolution.

**Codex.** Read the existing direct local HTTPS analytics routes on port 54109 under `/api/codex-telemetry/v1/analytics` (`coverage`, `usage`, `sessions`, `activity`). The local certificate was self-signed and verification was disabled for these loopback reads only. [SQLite analytics](../src/HomeOps.Api/Operations/Telemetry/Codex/Analytics/CodexAnalyticsStore.cs) reported 326/326 discovered files caught up, earliest 26 Nov 06:17:01.689Z and latest 18 Dec 14:25:11.427Z. The 12-week request extending back to September returned partial coverage. Detail lasts 90 days, usage aggregates up to 24 months in whole UTC days. A compacted day cannot answer a partial-day query.

- **Tokens.** Sum input plus output once per owned, unique response at UTC millisecond event time. Cached input and reasoning are subsets. The [rollout reader](../src/HomeOps.Api/Operations/Telemetry/Codex/CodexHistoryRollout.cs) and importer can recover retained sessions and archived sessions. Check file gaps, ownership, replay and late sealed-day issues. Mixed legacy and response logs can conceal counter-only prefixes even when reported complete. The [legacy reader](../src/HomeOps.Api/Operations/Telemetry/CodexActivityRollout.cs) accepts an initial cumulative amount only with matching last usage and ignores non-increases. Never bridge resets, add those deltas to verified responses or infer consumption from quota rollovers.
- **Sessions.** Count distinct session IDs with verified responses inside the exact window, including children in the declared all-session scope. Use the same coverage and event horizon as tokens. Recompute distinct counts across the window. Summing hours double counts returning sessions. The overview's seven Stockholm days (12–18 Dec) include creation or activity, a different definition. Neither measure establishes time spent working.
- **Subagents.** Use successful spawn events from linked requests and results, separating follow-ups. For concurrency keep reconstructed paired turns distinct from sampled daemon status. The former can include waits and the latter requires bounded heartbeats within a monitor generation. [Activity analysis](../src/HomeOps.Api/Operations/Telemetry/Codex/Analytics/CodexAgentActivityAnalysis.cs) has 90-day detail. A broad request hit `activityQueryLimit`. Seven consecutive three-day requests from 26 Nov 23:00Z to 17 Dec 23:00Z were complete for rollout activity. Observed seconds first appeared on Dec 4 in these buckets, with further gaps Dec 9–12. A roughly two-second live cycle cannot reconstruct missed status from logs. Reconcile replayed event IDs and incomplete pairs before counting.

| Other metric | Evidence on this host | Recovery and statistical use |
|---|---|---|
| [Local Git](../src/HomeOps.Api/Operations/Git/LocalGitHistory.cs) | 30 Stockholm dates Nov 19–Dec 18, historyComplete true, zero commits Nov 21 and Dec 12, current day partial. Committer epoch seconds, distinct hashes within repository, merges included. Hourly workspace samples describe dirty files. | Rewalk reachable history for fixed repositories and refs. HomeOps alone had 84 reachable commits since Sep 11, non-shallow. Verify the 2,500 commit bound, missing repos and shallow clones. Rewrites, clock skew and changed tips revise past counts. Pin tips and recompute. Avoid adding GitHub mirrors. |
| [WakaTime](../src/HomeOps.Api/Operations/Telemetry/WakaTimeSource.cs) | 14 Stockholm daily summaries requested, seven exposed Dec 12–18, all populated, complete true through 14:17:37Z Dec 18. Default refresh 600 s. Tracked seconds accumulate within each date. | Re-read and replace revised days after late sync. Accept explicit reported zero only. No verified intraday archive or proof of older account access. Check authorized duration history before expanding. Daily totals support completed-day descriptions only. |
| [OpenAI API](../src/HomeOps.Api/Operations/Telemetry/OpenAiUsageSource.cs) | Default refresh 1,800 s. Seven UTC dates of daily usage requests Dec 12–18, aggregated by kind in cache. No missing/incomplete usage sections reported, todayTokensComplete true. Separate cost series Nov 19–Dec 18, 29 reported days, Dec 18 unreported, stale snapshot with cost through 00:00Z. | Requests and tokens are interval sums. Replace revised buckets by scope, kind and time. Today's running total restarts at UTC midnight. Cost cannot substitute for usage. Per-hour completeness and longer retrieval unverified. Only cached data inspected, no provider requests. |

Git, responses and spawns are events without counter resets. For all sources, a poll of a running total replaces the earlier snapshot. Never sum polls. A complete empty query means zero only within its declared observable scope. Partial positive amounts are subtotals. Timeouts, unreported buckets, missing monitors, unknown ownership, truncation and prehistory give unknown activity, even if a chart displays zero.

## Physical method and replay

Use the last fresh raw point as the target, with its own observation time. For temperature and humidity take the seven prior local dates at that clock position. For hourly data take the median of the center and its two neighbors (±1 hour inclusive), requiring at least two valid positions per date. This allows the oldest neighbor one hour beyond 168 hours. Give each date one vote. For irregular sensors first collapse changes into equal 15-minute slots, one median per occupied slot. Require coverage on both sides and at least 6 of 8 slots in the two-hour interval. Leave unsupported slots empty. Consider duration weighting only with independent liveness and a bounded hold. Never interpolate an outage.

At **Dec 18 13:00Z (14:00 Stockholm)** all seven SMHI triplets were present. The following uses ordinary medians and linearly interpolated quartiles at index `(n−1)p`. SD is sample standard deviation across dates. The all-hours comparison uses the preceding 168 hours excluding the target.

| Metric | Observed | Matched median [Q1, Q3] | Matched mean ± SD | All-hours median [Q1, Q3] |
|---|---:|---|---|---|
| Temperature °C | 2.5 | −1.1 [−3.6, 4.7] | 0.36 ± 5.14 | −1.3 [−5.8, 4.63] |
| Humidity % | 94 | 93 [90, 99] | 92.86 ± 7.10 | 95 [91.75, 99] |
| Pressure hPa | 1007.4 | 1010.2 [1007.45, 1013.15] | 1010.61 ± 4.81 | 1011.4 [1008.78, 1013.9] |
| Wind m/s | 5 | 3 [2.5, 4] | 3.14 ± 1.35 | 3 [2, 5] |

Temperature daily representatives, oldest first, were −1.1, −3.8, −5.9, −3.4, 4.7, 7.3 and 4.7 °C. The observation was 3.6 °C above the median but below all three recent days. Four of seven were lower. Reporting an extreme percentile here would be misleading. Humidity changes sign against the alternative reference by just one percentage point each way.

**Walk-forward check.** For each stored hourly target from Nov 20 13:00Z through Dec 18 13:00Z require all 169 preceding hourly instants. Mean absolute errors below use the metric's native units. Only complete periods enter, adjacent errors overlap and this small winter sample does not settle seasonal performance.

| Metric | Targets | Matched median | Matched mean | All-hours median | All-hours mean | Previous hour |
|---|---:|---:|---:|---:|---:|---:|
| Temperature | 287 | 5.45 | 4.96 | 4.98 | 4.55 | 0.47 |
| Humidity | 120 | 6.37 | 6.72 | 4.85 | 6.04 | 0.77 |
| Pressure | 287 | 14.10 | 12.47 | 12.61 | 11.46 | 0.40 |
| Wind | 287 | 1.75 | 1.69 | 1.60 | 1.60 | 0.69 |

The previous hour tracks weather persistence best but loses the comparison with last week. Keep the matched median for the explicit same-time question and track the all-hours alternative during evaluation. The matched profile showed no consistent error advantage. Use means and SD for diagnostics only. A skewed distribution, bounded humidity and abrupt temperature shifts make Gaussian tail labels unreliable.

- **Pressure** compares the level with seven elapsed days and reports the three-hour change separately (−2.7 hPa here, from 1010.1). Compare changes only with earlier complete three-hour changes, excluding overlapping intervals.
- **Wind** uses all-hours quartiles. The target lies at Q3 despite exceeding the matched Q3. Keep the 17 measured calm hours. Consider a separate upper quantile only with more independent periods.
- **Both** require at least 18 hourly positions per consecutive 24-hour block and five good blocks. Give blocks equal weight, then equal weight to valid hours within each. Compute support by block. For complete equal-size blocks use the ordinary pooled quartiles above.
- **Rain**, once available, needs complete, aligned hourly intervals. Separate wet-hour frequency from median positive amount. Compare fixed, non-overlapping accumulations of equal duration. Report missing subtotals as partial and withhold intensity ranks for few wet episodes. Never split an hourly amount across a boundary or pool gauges.

## Digital method and replay

Choose a common complete end instant T for each metric and disclose any lag. Use UTC half-open intervals [T−1 h,T), [T−4 h,T) and [Stockholm midnight,T). Match the local weekday and ending clock position across up to 12 prior weeks, retaining minutes and seconds. Use identical elapsed duration for rolling windows. For today match elapsed time since each historical local midnight. At midnight there is no elapsed evidence. Never scale a completed day or fractionally allocate daily counts.

Resolve dates with `Europe/Stockholm` rules, recording UTC bounds and offsets. Skip nonexistent local positions. Match repeated hours by offset where possible, otherwise skip ambiguous candidates. Do not double vote. For elapsed-day comparisons reject days where the end spills into another date or maps to a different clock position because of a transition. A rolling hour always lasts 3,600 seconds. Apply the same clock policy to physical matches. Require every reference interval, including smoothing neighbors, to finish by the target start. Exclude the target point and its raw inputs from its own reference.

1. Build one value per valid historical window from events or aligned complete buckets. Weight a date of age d calendar days by `2^(−d/28)`. Compute the weighted empirical distribution. A quantile is the first value reaching the requested fraction of sorted weight.
2. Trial smoothing for rolling windows with endpoints −1, 0, +1 clock hour around each historical match and weights 1:2:1. Require the center and renormalize available neighbors within its date. Keep the date's total weight unchanged. Do not smooth today across different elapsed lengths. Default to exact endpoints until smoothing improves repeat replays.
3. Build a second reference across all available prior dates at the same time, with the same duration, horizon and decay. Use it when weekly support is weak. Label the fallback explicitly. Prefer this switch to averaging medians. A later blend could mix empirical distributions while consolidating weights for shared dates. No working-hour or weekend assumptions.
4. Retain zero mass and report the fraction active alongside the unconditional median. For sparse series compare positive magnitudes only when supported and label them conditional. Heavy tails warrant quartiles and a median absolute deviation (MAD). A zero MAD is common and cannot be a divisor.

**Replay at Friday Dec 18 14:00Z, 15:00 local.** Two hourly `usage` reads covering [Nov 26 23:00Z, Dec 8 23:00Z) and [Dec 8 23:00Z, Dec 18 14:00Z) returned complete local rollout coverage. The API limits hourly selection to 14 days within recent detail. There were 290 populated hours among 519. Empty hours count as zero verified responses within that scope only. The 21 previous local dates include three Fridays. Values below are millions of verified tokens, rounded after aggregation.

| Window | Actual | Prior Fridays newest first | Friday weighted mean / median | All dates weighted median [Q1, Q3] | All dates weighted mean |
|---|---:|---|---|---|---:|
| Last hour | 53.99 | 0, 99.41, 1.54 | 33.22 / 1.54 | 4.42 [0.17, 21.82] | 18.02 |
| Last four hours | 124.86 | 0.93, 813.55, 49.25 | 282.52 / 49.25 | 62.27 [22.02, 137.21] | 124.44 |
| Midnight to 15:00 | 177.85 | 13.83, 1121.54, 85.61 | 399.32 / 85.61 | 101.56 [41.27, 186.10] | 196.13 |

Four-hour activity looks low against the Friday mean, about twice the all-date median and almost identical to the all-date weighted mean. The unweighted Friday mean was 287.91 M. Recency weighting alone barely addressed the extreme Dec 4 value. Smoothing left both rolling Friday medians unchanged. Weight-based effective counts were 2.94 Fridays and 20.54 dates. Use the daily fallback. Its four-hour weighted midrank was 68.7%, well short of compelling tail evidence. Four of 21 previous one-hour windows had zero verified tokens.

For the same 10:00–14:00Z interval, `sessions?limit=100` had no remaining cursor and `activity` reported complete rollout coverage.

| Dec date | Responding sessions | Spawns | Observed daemon seconds / 14,400 |
|---|---:|---:|---:|
| 4 | 83 | 66 | 8,326.819 |
| 11 | 4 | 0 | 14,400 |
| 18 | 25 | 17 | 14,221.266 |

A reported zero spawns on Dec 11 coexists with four responding sessions. Dec 4 has extensive rollout activity despite missing monitor time. Do not divide observed concurrency by four full hours.

**Sparse control.** Using `git log 7ce5d2a --format=%ct` on HomeOps only, including merges, count commits reachable from that fixed tip at each local Friday endpoint. The current hour, four hours and elapsed day had 0, 1 and 1 commits. Respectively 11, 10 and 9 of 12 past Friday windows had zero. Four-hour weighted Q1/median/Q3 were 0/0/1 and effective weeks 9.00. A single commit is within that range. A percentage over zero is undefined. These are retrospective counts on one graph, distinct from the host's multi-repository totals.

## Interpretation and quality gates

These are proposed v1 defaults for evaluation. Confidence describes evidence quality, never the probability that a condition is anomalous.

- Expose observed and expected median, signed difference, absolute magnitude, Q1–Q3 and optional midrank `100 × (weight below + 0.5 × tied weight) / total weight`. The middle half is a descriptive range. Falling outside it alone does not establish an anomaly. Use percentage points for humidity. Suppress ratios for Celsius, pressure levels and whenever the reference is below a versioned meaningful denominator or zero. Default ratios off until floors are calibrated.
- Return raw support, eligible versus expected blocks, excluded reasons, covered duration or slots and `nEff = (Σw)² / Σ(w²)` after combining weights by date or week. This measures weight concentration only. Weather systems, overlapping windows and adjacent workdays remain correlated. Do not compute independent-sample significance from these counts.
- Withhold comparison for stale or incomplete targets, conflicts, failed coverage or fewer than five of seven physical blocks. Start with a two-hour freshness limit for hourly SMHI. Digital weekly needs at least six covered weeks and nEff ≥ 5. Otherwise require 14 covered dates and nEff ≥ 10 for daily fallback. Require at least 75% of candidate positions within known history, and show full-horizon coverage separately. Mark minimum support or fallback as limited, full physical weeks or ≥8 covered weeks with ≥90% in-history coverage as moderate. Cap confidence for unresolved source issues. Never label insufficient evidence typical.
- Publish percentiles only with nEff ≥ 20 and adequate variation. Seven physical days and twelve weekly positions cannot support detailed tail ranks. Initially use factual comparisons only. Evaluate stronger wording only outside weighted P10–P90 with both a meaningful native-unit difference and a robust spread check such as `|delta| > max(metric floor, 1.5 × MAD)`. Calibrate floors against sensor precision and replayed small changes before enabling any strong labels. For zero spread or highly tied samples describe occurrence and magnitude instead.
- Trend compares equal adjacent complete windows (three-hour level change for weather, preceding equal duration for rolling activity, previous equivalent day for today). Persistence counts consecutive same-direction qualifying windows with fresh data and separate historical references. Advance by one new hourly observation or a full non-overlapping digital window. Break on gaps. Repeated requests add no evidence. Track a longer shift separately by comparing the latest three daily representatives with the preceding four, or the latest four weekly matches with the preceding eight when complete. The rolling seven-day cutoff and four-week half-life gradually absorb lasting change. Reset the cohort on scope or measurement changes.

## Proposed consumer contract

Add a bounded GET on the existing HomeOps host, e.g. `/api/context/environmental-baselines/v1?asOf=2026-12-18T13:00:00Z`. No route exists yet. Require direct loopback and no-store, reject future instants and unknown selections. Preserve existing Codex access restrictions. Keep restricted statistics on the protected HTTPS surface unless an aggregate release policy is approved. Use shared in-process readers and calculation code. Consumers render returned values and optional deterministic text.

Example for the real temperature replay. The three-hour change uses 2.7 °C at 10:00Z. The provenance key is a proposed logical alias, not a deployed identifier.

```json
{
  "schemaVersion": 1,
  "asOf": "2026-12-18T13:00:00Z",
  "zone": "Europe/Stockholm",
  "items": [{
    "metric": "outdoor.temperature",
    "unit": "°C",
    "at": "2026-12-18T13:00:00Z",
    "observed": 2.5,
    "status": "available",
    "baseline": {"type": "localTime7d", "version": 1, "median": -1.1, "q1": -3.6, "q3": 4.7},
    "delta": 3.6, "absoluteDelta": 3.6, "relativeDelta": null, "percentile": null,
    "trend": {"duration": "PT3H", "delta": -0.2},
    "persistence": null,
    "quality": {"blocks": 7, "possible": 7, "nEff": 7, "slots": 21, "expectedSlots": 21,
                "confidence": "moderate", "reasons": ["fewBlocksForRank"]},
    "evidence": "outdoor-temperature-20261218T13",
    "observation": "Outdoor temperature was 3.6 °C above the median for this time over the previous seven days."
  }]
}
```

For interval metrics replace `at` with `start` and exclusive `end`. Include source watermark and generation time in live responses. Distinguish `missing`, `partial`, `stale`, `insufficientHistory` and `available`. Keep verified observations when only history fails and return null for unsupported statistics with reasons. Name the actual comparison, including daily fallback. A suitable second template is “Codex used 124.86 million tokens in four hours. The median for those hours over the previous 21 days was 62.27 million.” Use fixed rounding, stable ordering and no text for unsupported comparisons.

Resolve the opaque evidence key locally under source permissions to a manifest containing reader and method versions, source scope and revision, unit conversions, UTC boundaries, local offsets and zone rules, selection parameters, included block values and weights, rejected intervals and reasons, coverage snapshot and a digest of ordered inputs. Bind it to the target and calculation cutoff. Keep private device identities, paths, prompts, repository and session names out of consumer responses. Recalculate on corrections and issue a new key. A digest alone cannot restore overwritten data. Exact historic replay would require retained versioned inputs or manifests subject to owner approval.

## Incremental plan after review

1. Confirm station and indoor placement, digital scope, access policy and release thresholds. Document which sources can prove a zero and how revisions affect caches.
2. Build small read-only adapters inside HomeOps for raw SMHI and verified Codex responses. Reuse snapshot coverage checks. Test cutoff isolation, gaps, duplicate timestamps, revised rows, resets, sparse ties, midnight and both Stockholm clock transitions.
3. Replay the seven-day comparisons and daily fallback over more seasons and complete weeks. Compare absolute errors, coverage, label stability, persistence and sensitivity to smoothing and floors. Hold out each target. Review examples before enabling stronger wording.
4. Expose the versioned allowlist with deterministic templates and protected evidence inspection. Gate weekly comparison on actual support. Evaluate responding sessions, spawns and fixed-scope Git against the same windows before expanding.
5. Seek separate approval for any new collection or retention. Priorities are indoor liveness and humidity, a compatible rain gauge, longer Codex coverage and verifiable subdaily WakaTime and OpenAI buckets. Leave consumers unchanged pending review.
