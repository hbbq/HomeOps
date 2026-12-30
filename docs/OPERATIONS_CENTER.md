# Operations Center 1.0

Open **[Operations Center Overview](http://localhost:54110/operations/overview)** on the BQ host for the recommended 1920 × 1080 wall display. It gives the owner a continuously updated, read-only view of the home, workspace, development work, AI usage, local services and operational problems. The display uses Stockholm time, with Swedish and English labels. The server collects data and tracks problems while the screen is off.

| Display | Use |
| --- | --- |
| [Overview](http://localhost:54110/operations/overview) | Default fixed 1920 × 1080 wallboard. Uses the `overview-c2` profile. |
| [Overview C2](http://localhost:54110/operations/overview-c2) | Explicit link to the default wallboard. |
| [Developer Overview](http://localhost:54110/operations/developer-overview) | Fixed Full HD preview of the office display profile for AI capacity, AI consumption and development activity. |
| [Overview D](http://localhost:54110/operations/overview-d) | Previous layout, with full Codex and development analytics. Existing bookmarks continue to work. |
| [Overview A](http://localhost:54110/operations/overview-a) | Alternative with three thematic columns and the information selected for A. |
| [Overview C](http://localhost:54110/operations/overview-c) | Alternative with current state above history and the information selected for C. |
| [Hybrid](http://localhost:54110/operations/hybrid) | Rotating Development, Quant Lab and Infrastructure scenes with fixed status and overview regions. |
| [Original dashboard](http://localhost:54110/operations) | Original responsive wallboard, including the combined weather/forecast, shared activity, development, home and infrastructure cards. |

### Reading the recommended screen

| Permanent area | What to read |
| --- | --- |
| Global status | Stockholm clock, outdoor station temperature and wind, forecast condition, local connection, internet and BQ status, and the count of confirmed, profile-relevant problems. |
| Home | Indoor temperature by room and its recent trend. Battery and sensor warnings use confirmed problems. |
| Workspace | State of the primary worktree in each tracked repository. |
| Development | Coding time, project distribution and Git/GitHub activity for their respective reporting windows. |
| Codex Capacity | Remaining quota, window progress, resets and the age and origin of the capacity sample. |
| OpenAI API | Organization costs today, over seven days and this month (UTC), per-project costs, daily history and reported tokens. The project list links to the full report. |
| Codex Activity | Observed local coding sessions and tokens, with account statistics when available. |
| AgentController | Verified active work, pipeline and completed steps or deliveries. |
| Resident | Runtime and enabled instances, recent wakes and observed work. |
| Oddmint | Business operating mode, staff, work and genuine operational activity. Quant Lab belongs to Hybrid's dedicated scene. |
| BQ | Registered services, running state, expectations and available readiness evidence. |
| Activity Feed | Selected recent source events and verified problem transitions, grouped and bounded for the wall display. |
| Attention | Active episodes, severity, observed age, coverage and the number beyond the visible rows. |

## Hybrid wallboard

Open [Hybrid](http://localhost:54110/operations/hybrid) on the 1920 × 1080 wall display. The existing [wallboard](http://localhost:54110/operations) remains available. Hybrid continuously cycles through Development (40 s), Quant Lab (40 s) and Infrastructure (30 s). A URL such as [Hybrid with Quant Lab fixed](http://localhost:54110/operations/hybrid?scene=quant-lab) fixes one configured scene. Use the route without a query for ordinary rotation. An optional profile query selects a configured profile by ID. An unknown ID uses the configured default.

### Display profile and widgets

The front end uses native browser modules in [operations/hybrid](../src/HomeOps.Api/wwwroot/operations/hybrid/). [The version 1 profile](../src/HomeOps.Api/wwwroot/operations/hybrid/display-profiles.v1.json) describes the region dimensions, ordered widget lists, instances, weights, scene durations and scene grids. At the primary resolution the main columns take 33% and 67% of the grid width. The full-width status and activity bands use 82 and 104 px respectively. The AI strip is 112 px high above the detail region. Gutters are 11 px. A smaller viewport uses automatic height and can scroll.

- The fixed regions contain the status band, the left overview, the AI strip and shared activity. The overview contains indoor temperatures, the primary BQ workspace, AgentController, Oddmint and enabled Resident instances.
- Scene widgets use a bounded grid with explicit positions and spans. The profiles use the array order for rotation. v1 reserves null fields for future conditions and event priority. Rotation depends only on configured durations. The detail region uses a short crossfade and respects reduced motion.
- To move or reuse a widget, reference its registered type, give it a unique instance ID, and choose the variant and relative weight for a fixed region or placement for a scene. Development mounts the same Workspace Status renderer with a linked scope. Each instance owns its DOM. The fixed widget roots survive scene changes and incoming data. The controller disposes only the outgoing scene.
- Widgets render from the snapshot and current clock through the same small adapter interface. Add a type to the registry in the matching module and supply a renderer that returns its own DOM content. Use text nodes for source strings. Profiles support only known types and typed options. Invalid versions, widget references, coordinates, overlaps and dimensions produce a controlled error page with a link to the existing wallboard.
- The browser holds one snapshot feed shared by all widgets and scenes. It reads the existing API every 10 s after the previous request completes. Outages retain the last valid snapshot with visible stale or offline states. The API serves its existing server cache and loopback policy. Profile configuration governs display composition. It carries no source addresses, credentials or additional access.

### Information selection and definitions

The [Hybrid information manifest](operations-center/information-manifest.v1.json) gives stable IDs to its approved A items and references the phase 7 data catalogue groups. Its selection model predates Overview. The Overview manifest uses P for permanent information, V for conditional information with an explicit triggering rule or event, and R for reserve. In Overview, anything outside the explicit P/V scope is reserved, including unselected subfields and events from otherwise visible sources. The Hybrid Quant Lab scene has its own selection.

- Workspace Status uses each repo's primary worktree projection. The table shows uncommitted files, added and deleted tracked lines compared directly to HEAD, separate untracked files, and commits ahead of known local tracking. Zero, unavailable status, no upstream, access failures and conflicts have different representations. The production set of ten primary repos fits. The linked pilot table shows a bounded selection and its overflow count.
- AgentController presents only process-correlated work as verified active. Autonomous queue items, owner decisions, blockers and requests for more information have distinct labels. Completed flow steps and implementations delivered to PR use the separate history aggregates.
- The weather station supplies the outdoor temperature. The nearest forecast period supplies the symbol and condition with a forecast timestamp. OpenAI cost windows are UTC and report upstream coverage instead of treating expected reporting delay as an outage. WakaTime's day is Stockholm time. Known Codex window duration and reset permit a uniform elapsed-time reference for current App Server data. The reference is a comparison baseline. Reset countdowns and event ages update in place.
- Oddmint keeps the source's Oddtime format. Only real activity is used for employee work states. The Operations counts show decisions and all listed owner actions separately. Their intersection is absent from the API, so disjoint remaining actions cannot be derived. Completed real jobs are UTC and the Quant Lab values represent simulated portfolios and backtests.
- Hybrid's status band counts verified BQ service issues and shows partial coverage where applicable. Its Infrastructure scene includes current hardware statistics, disk and the full service list. The fixed Overview profiles use the shared server Attention projection for their own count and include internet probe status in their status row.

### Verification

Run `node --test tests/operations-hybrid.test.mjs` using Node 22 or newer from the repository. The optional Windows [browser check](../tests/operations-hybrid.browser.mjs) uses the installed Edge browser with a temporary profile. Pass synthetic for isolated failure, layout and rotation checks seeded from the local read-only snapshot. Pass live and an output directory for one 1920 × 1080 screenshot per configured pilot. Use HYBRID_EDGE_PATH if Edge is installed at a different path. Screenshot data are visible wallboard fields. Keep live artifacts in a suitable local location.

## Static Overview profiles

The default Overview uses C2 at 1920 × 1080. Its center contains aligned, independent Codex, Claude five-hour and Claude seven-day capacity charts above OpenAI API and compact Codex Activity. Runtime Operations groups AgentController, Resident and BQ Services. Attention sits on the lower left and Activity Feed fills the remainder. The status bar links to Overview D for the previous arrangement and full analytics. D keeps the previous profile and pairs Codex Capacity and OpenAI API above a full-width Codex Activity panel.

[Display profiles](../src/HomeOps.Api/wwwroot/operations/overview/display-profiles.v1.json) define grid tracks, regions, widget placements, weights and variants. [The Overview information manifest](operations-center/overview-information-manifest.v1.json) defines permanent, conditional and reserve data, plus thresholds and an allowlist of event types. The manifest is embedded at build time. The original Operations Center and Hybrid keep their own presentation and information selection.

Each profile uses one ten-second snapshot feed per tab. `GET /api/operations/overview` reads the existing collector cache and selects up to 128 relevant candidates from retained activity within the 72-hour display window. It uses the extended home view with all configured exposed temperatures and battery points. Overview temperature and battery readings include a local device identifier for verified room attribution. The original `GET /api/operations` retains its home projection and six-item feed. Cache reads have no upstream effects. The Overview pages, assets and cache route require direct loopback. Use `Operations:Internet` and `Operations:SmhiWarnings` to configure the shared server-side probes and geographic warning source.

The display profile file includes common presentation options. `wakaTimeProjects` sets the number of individually displayed projects (1–12, default 6). Other sums the remaining reported project durations, and a coverage note marks missing or unreconciled data. `activityGroupMinutes` sets the repeat window (0–180, default 45). Grouping is limited to implementation starts with a known project and restarts of the same service, with matching event type, text, severity and time provenance. Current snapshots resolve names from the organization project catalog. The `openAiProjectAliases` option provides display labels for legacy snapshots. D uses `activityImplementationLimit` and `activityRestartLimit` (0–8, default 2 each) for visible routine rows after grouping. Significant events get first selection for `activityPriorityHours` (0–72, default 24), then compete by recency. The resulting rows are ordered newest first. `capacityLowPercent` (default 10) and `capacityPaceTolerance` (default 5 percentage points) control visual quota color independently of Attention. [Phase 9.5 results](../../investigations/operations-center/phase9-overview-refinement/SUMMARY.md) · [Phase 9.4 baseline](../../investigations/operations-center/phase9-overview-d/SUMMARY.md)

HomeOps evaluates Attention after each collector result. A single persisted episode supplies its identity, age and transitions to every Overview client. Collection continues while all displays are closed. The Overview response adds `attention.issues`, `total`, `complete`, per-rule `coverage`, `transitions` and the combined `activity` feed under `attention`. Displayed duration starts at the first independent abnormal observation in the confirmed episode. Loss of evidence changes its coverage. Recovery requires verified observations.

The default checkpoint is `App_Data/operations/attention-v1.json` relative to the content root. Configure `Operations:AttentionPath` and `Operations:AttentionRetentionDays` (default 90). Only closed episodes expire from history. State and transition evidence share an atomic checkpoint. A persistence failure limits coverage while the collector retries. A confirmed episode with stale evidence remains counted and is labelled accordingly. The panel says **No active issues** when relevant rules have sufficient coverage. **No detected issues** with **Limited coverage** means that no confirmed episode is visible and at least one relevant rule has insufficient evidence. The global count uses the same profile-filtered set, including issues beyond the visible rows. Missing verified API balance or Oddmint business evidence can keep live coverage limited. [Rule inventory](../../investigations/operations-center/phase9-server-attention/RULE_INVENTORY.md) · [State model](../../investigations/operations-center/phase9-server-attention/STATE_MODEL.md) · [Architecture and API](../../investigations/operations-center/phase9-server-attention/ARCHITECTURE.md) · [Browser QA](../../investigations/operations-center/phase9-server-attention/VISUAL_QA.md)

The [Snapmaker U1 Phase 3A review](operations-center/snapmaker-u1-phase3a.md) includes Developer Overview fixture previews and optional provider settings.

Developer Overview layout C shows estimated **Job progress** from the printer's job elapsed divided by job elapsed plus full-job remaining. The printer clock includes preparation, calibration, and any time spent paused. Progress can resume after HomeOps restarts during a print when both readings are fresh. The primary bar is unavailable during pauses and finalization, with stale data or without a full-job forecast. A successful terminal state displays 100%. A separate activity bar appears for the bed soak timer, probe points or supported print progress. The diagnostics retain the timing and activity sources.

## Architecture and API

The module lives in `HomeOps.Api/Operations`. Each source has its own server-side polling loop, timeout and cache entry. `GET /api/operations` reads these entries without contacting any source. The response has `serverTime`, `sources` and the six newest retained `activity` events. The presentation API remains read-only and restricted to direct loopback by default. A reverse proxy can make external requests appear local. Expose this projection only through a trusted, access-controlled route if needed.

Each source reports `status`, `availability`, `freshness`, `lastAttemptAt`, `lastSuccessAt`, `lastObservationAt` and `lastChangeAt` as applicable. An unavailable source may retain its previous reading with an offline mark. Retrieve time and observation time can differ. A successful file read can find old data. A missing number remains unknown. The HomeOps observation projections, upstream collection and SMHI forecast have independent health evidence. Temperature charts use existing HomeOps SQL data. Windows charts use bounded recent samples and the API also carries persistent hourly aggregates.

### Collector reference

The 20 cache keys below map to independent collector loops. Intervals are the default delay after each acquisition finishes. “Stale after” is the default age of producer evidence, separate from request timeout. Override source settings under `Operations:<Source>` for the deployment. The browser reads one shared snapshot every ten seconds, irrespective of these cadences. [Collector defaults](../src/HomeOps.Api/Operations/OperationsOptions.cs) · [Registration](../src/HomeOps.Api/Operations/OperationsCenterExtensions.cs)

| Cache key | Interval | Stale after | Read boundary and setup |
| --- | ---: | ---: | --- |
| `home` | 30 s | 6 h | Enabled SmartThings points in HomeOps SQL, bounded temperature history and provider confirmation metadata. Optional configured point IDs. |
| `weather` | 5 min | 3 h | Existing SMHI station measurements from HomeOps SQL and the station acquisition configuration. |
| `forecast` | 15 min | 8 h | Existing HomeOps SMHI forecast service and its configured coordinates. |
| `acquisition` | 15 s | 60 s | In-process SmartThings and SMHI collector health, including per-provider attempts and confirmations. |
| `smhiWarnings` | 2 min | 4 min | SMHI public HTTPS warnings. Uses configured location or forecast coordinates and requires a supported 60–240 s interval. |
| `internet` | 2 min | 6 min | Configured independent HTTPS DNS probes. The shipped settings provide public endpoints. |
| `gitLocal` | 90 s | 270 s | Read-only Git commands in the configured workspace and AgentController worktree inventory. Requires local Git and read permission. |
| `gitHub` | 10 min | 30 min | GitHub REST for configured/discovered repositories. Requires a dedicated read token with the repository permissions described below. |
| `gitComparison` | 90 s | 270 s | Compares compatible cached local/GitHub repository and branch evidence. No separate network access. |
| `agentController` | 60 s | 4 min | Schema 1 dashboard JSON written by AgentController. |
| `agentHistory` | 15 s | 90 s | Incremental controller-runs JSONL, cursor checkpoint and read-only managed runner evidence. An idle but successfully scanned log can still verify rule coverage. |
| `codexCapacity` | 2 min | 10 min | Signed-in local Codex App Server or timestamped AgentController quota file. Requires access as the configured BQ user. |
| `codexActivity` | 2 min | 10 min | Local rollout logs, configured workspace/worktree roots and optional account usage read. |
| `openAiUsage` | 30 min | 2 h | OpenAI organization costs and usage endpoints. Requires a dedicated admin key. Authenticated retrieval and billing coverage have separate times. |
| `wakaTime` | 10 min | 1 h | WakaTime summaries with a read-scoped OAuth token. |
| `oddmint` | 20 s | 90 s | Loopback HQ State JSON. Oddmint supplies Oddtime and the live business mode. Demo job/activity fields are excluded. |
| `oddmintBusiness` | 90 s | 6 min | Cached loopback schema 1 business export. Oddmint refreshes its own projection every 120 s by default. |
| `resident` | 20 s | 95 s | Resident-owned schema 1 status export, normally published every 30 s. |
| `windows` | 15 s | 60 s | Windows host and managed process-tree counters. Rate counters need two valid samples. |
| `services` | 60 s | 3 min | BQ registry, local process/listener inventory, runtime records and permitted loopback readiness checks. Its configuration section is `Operations:BqServices`. |

## AgentController measures

The snapshot contains open workflow issues and open PRs from the producer's bounded GitHub collection. Counts partition the published state codes. **Ideas** are open issues in `queued_triage`. **Awaiting investigation decision** and **awaiting implementation decision** are distinct. Queue, blocked and claimed statuses come from workflow labels. Verified current invocations appear separately using independent evidence.

| History measure | Definition |
| --- | --- |
| Runs | One non-skipped terminal success or error summary per `run_id`. Successful sweeps can count here even when they contain no confirmed useful step. |
| Completed steps | Useful, confirmed item completions recorded in successful triage, investigation, implementation and rejection summaries, confirmed single-PR review completions and positive ideation repo results. Skipped, no-idea and ambiguous multi-PR review results do not count. |
| Implementations delivered to PR | One successful implementation per repository and issue in retained history. The producer reports this outcome after verification and PR creation. Later review, other steps and retries do not increment it. Merge and release status are outside this measure. |
| Failures | One terminal error per run. The verification label requires explicit producer evidence. A recurring problem is a repeat within the same stage, attributable project and error category. It does not establish a common root cause. |
| Current work | A recent unmatched start must correlate with a uniquely matching live Python process under the verified BQ runner. The timeout bounds eligibility. A project appears only when fresh claim evidence can identify one. Unmatched starts remain unresolved and ambiguity never establishes active work. |

Today and the seven-day window use Stockholm calendar dates, with today included in both. Completed project rows refer to the same seven-day window. The projection includes earliest continuous coverage and flags partial windows, such as after a gap from an unavailable rotation archive. The last few confirmed outcomes include their original time.

The JSONL reader commits offsets only for complete lines. It keeps the open file available to the writer, validates file identity on Windows and checks markers around the cursor. Unfinished lines are retried, malformed complete rows are skipped, and the cursor and allowlisted run projection are written atomically. After rotation the reader can drain matching uncompressed sibling archives. When an archive is missing the restarted coverage marker reflects the gap. A cold start indexes the existing log, then subsequent reads advance from the checkpoint. The checkpoint retains at most 30 days of run evidence. `run_id` and stable subjects deduplicate retries and correlate started, summary and repository records. Only projected statuses, stages, repository names and times are used on screen. [AgentController snapshot contract](../../AgentController/agent_controller/dashboard.py) · [Run log producer](../../AgentController/agent_controller/operations.py) · [Implementation workflow](../../AgentController/agent_controller/implementation.py)

## Activity history

Activity is a bounded local read model, implemented without an event bus. An event contains `id`, `source`, optional `project`, `type`, optional `sourceTime`, `observedAt`, `severity`, `text` and `origin`. Actual source events use `event` and preserve the original timestamp. Derived states use `transition` and display when HomeOps observed the change. Historical imported events are sorted and displayed by their actual event time rather than import time.

AgentController contributes selected starts, confirmed progress, errors and delivery to PR. The two decision-gate states also supply observed changes after the first fresh snapshot establishes a silent baseline. Oddmint HQ contributes typed real job starts, completions and failures from its most recent entries. The separate business projection contributes selected durable milestones. Routine dispatch and raw messages are filtered. Transitions may be missed while a source is offline or when state changes between polls.

The original feed uses a per-source availability baseline and debounces repeated errors. Overview uses persistent server Attention for overlapping problem and recovery transitions. An unavailable source cannot verify recovery of any affected rule. Acquisition episodes use actual per-provider cycle markers. A restart restores candidate progress, active IDs, prior evidence and completed episodes. Source history deduplicates on event ID, and closely repeated error notifications from the same source, project and category within 15 minutes can collapse without changing the run counts. The atomic activity file keeps the newest 30 days and at most 4,096 entries. If persistence is unavailable, the in-memory feed continues and the service logs the storage failure.

## HomeOps collection health

A working HomeOps API proves the host answered. SmartThings and SMHI track upstream separately. **Last contact** is verified provider contact. **Last successful cycle** requires a complete read and successful persistence. A source can report partial when it is reachable but returned incomplete data, a device or parameter request failed, or the batch could not be saved. Provider observation time, HomeOps-confirmed API state, last published measurement time and last known value change are separate fields.

`lastConfirmedAt` records when a successful upstream read confirmed a point's state. It can keep an unchanged SmartThings temperature current, including a reading inside the existing deadband. It is not a new physical sensor observation. `lastSourceReportedAt` is absent when no trustworthy provider timestamp is known. Power and energy need a recent provider timestamp before they are shown as current. The comparison also distinguishes an absent device in the current authorized inventory, an absent point on a returned device and a failed read. A device absent from the inventory may be removed, offline from discovery or no longer authorized. The system cannot infer why from absence alone. Collection health is in-memory and becomes known on the next cycle after a HomeOps restart. The underlying SQL history and existing APIs retain their change-only or provider-timestamp semantics.

Before Phase 2, each of the three old SmartThings watt points had a single stored 0 W row. That history alone cannot distinguish continued unchanged readings from missing observations. The wallboard now shows per-point confirmation evidence without adding records or manufacturing sensor timestamps. The first live Phase 2 check on 2026-11-26 confirmed that SmartThings still returned all three points at 0 W. One provider timestamp was current and two were older than the configured freshness threshold. All six displayed temperature points were confirmed. This shows ongoing retrieval of those states. Actual meter use and physical measurement time depend on what the provider reports.

## Configuration

Use the `Operations` settings section or double-underscore environment variables. Relative paths resolve from the ASP.NET Core content root. Keep the two history files in a writable directory outside public web assets. For containers, mount durable storage and provide source paths as appropriate. The one-process BQ setup uses the defaults below.

| Setting | Default or role |
| --- | --- |
| `Operations:Enabled` | `true`. Set false to disable module polling and API mapping. |
| `Operations:AllowRemoteAccess` | `false` |
| `Operations:ActivityPath` | `App_Data/operations/activity-v1.json` |
| `Operations:AgentController:Path` | `../../../AgentController/output/dashboard.json` |
| `Operations:AgentHistory:Path` | `../../../AgentController/logs/controller-runs.jsonl` |
| `Operations:AgentHistory:CheckpointPath` | `App_Data/operations/agent-controller-v1.json` |
| `Operations:AgentHistory:RunnerStatePath` | `../../../.bq/runner.json`. Read-only evidence for matching a live runner. |
| `Operations:Oddmint:Url` | `http://127.0.0.1:5188/?handler=State`. Redirects and cookies are disabled. |
| `Operations:Home:PointIds` | Optional enabled SmartThings point IDs |
| `Operations:Windows:Drives` | `C:` and `D:` |
| `Operations:<Source>:Enabled / IntervalSeconds / TimeoutSeconds / StaleAfterSeconds` | Per-source switch, polling delay, cancellation timeout and projection age threshold |

### Where to change a setting

| Change | Authoritative file or setting |
| --- | --- |
| Overview layout, widget variants, sizes and weights | [Overview display profiles](../src/HomeOps.Api/wwwroot/operations/overview/display-profiles.v1.json), with validation in [profile.js](../src/HomeOps.Api/wwwroot/operations/overview/profile.js). The `overview-c2` entry serves both default routes. `overview-d` remains independent. |
| Overview panel content and charts | [Widget registry](../src/HomeOps.Api/wwwroot/operations/overview/widgets.js), `widgets-left.js`, `widgets-ai.js`, `widgets-right.js`, `widgets-charts.js` and their adjacent styles. The [screen controller](../src/HomeOps.Api/wwwroot/operations/overview/main.js) mounts the widgets and renders Activity Feed and Attention. |
| Permanent, conditional and reserve selection | [Overview information manifest](operations-center/overview-information-manifest.v1.json). Its entries select Attention rules and its events select permitted sources, types, prefixes and projects. HomeOps embeds this file when built. |
| Attention thresholds and confirmation | The manifest's `settings` holds battery, quota, CPU, RAM, disk, recurrence and grace windows. Internet confirmation uses `Operations:Internet:UnhealthySamples/RecoverySamples`. API cost alerts use `Operations:OpenAiUsage:MonthToDateAlertAmount` and `AlertCurrency`. New predicates belong in [server normalization](../src/HomeOps.Api/Operations/AttentionRules.cs) and the adjacent domain-specific rule files. |
| Display-only quota colors, project aliases and Activity Feed row limits | The shared `presentation` object in the Overview display profiles. `openAiProjectAliases` maps exact API project IDs to display names. [Activity grouping and selection](../src/HomeOps.Api/wwwroot/operations/overview/activity-groups.js) consumes the repetition limits, priority hours and grouping interval. |
| Hybrid fixed bands, scenes and rotation | [Hybrid display profiles](../src/HomeOps.Api/wwwroot/operations/hybrid/display-profiles.v1.json), [Hybrid modules](../src/HomeOps.Api/wwwroot/operations/hybrid/) and its separate [information manifest](operations-center/information-manifest.v1.json). |
| Cache sources, collection interval, stale age, timeout and external configuration | [Collector defaults](../src/HomeOps.Api/Operations/OperationsOptions.cs), [application settings](../src/HomeOps.Api/appsettings.json) and the relevant `Operations:<Source>` section. Protected user/service configuration supplies credentials. The sections below cover Codex, OpenAI, WakaTime, GitHub, BQ, Resident and other source prerequisites. |
| Read-only routes, projections and feed events | [Overview routes](../src/HomeOps.Api/Operations/OverviewEndpoints.cs), [source registration and original routes](../src/HomeOps.Api/Operations/OperationsCenterExtensions.cs), [collector projection](../src/HomeOps.Api/Operations/OperationsCollector.cs), [event retention](../src/HomeOps.Api/Operations/OperationsActivity.cs) and [Overview selection](../src/HomeOps.Api/Operations/OverviewSelection.cs). |
| Persistence and retention | `Operations:AttentionPath`, `Operations:AttentionRetentionDays` and `Operations:ActivityPath`. [Engine](../src/HomeOps.Api/Operations/AttentionEngine.cs) · [Atomic checkpoint](../src/HomeOps.Api/Operations/AttentionStore.cs) |

The payload is an allowlisted presentation projection. Keep credentials in the service owner's protected configuration and use the local origin for the screen. Overview enforces direct-loopback access to pages, its assets and its cache endpoint. `Operations:AllowRemoteAccess` controls the legacy snapshot endpoint. The Operations cache endpoints support GET; reading them performs no upstream fetch, acknowledgement or repair.

The optional physical display listener serves an isolated C2 presentation to a configured LAN receiver. Setup, rollback and the implementation phases are in the [physical display guide](operations-center/physical-display.md).

### BQ operation

From the workspace root, inspect the **homeops** service and its configured readiness URL. Status exits zero even when a service is stopped. Read the reported managed state and readiness. Start HomeOps through BQ when the operator wants it running. Configuration and the service command live in the [BQ service registry](../../bq.services.json). [Workspace service rules](../../AGENTS.md)

```powershell
Set-Location D:\SC\BQ
.\bq.ps1 status homeops -Json
(Invoke-WebRequest http://localhost:54110/ -UseBasicParsing).StatusCode
```

When deploying server code or an embedded manifest, snapshot the affected service before a necessary interruption, check the result of each operation and restore its previous managed state. Choose a unique state file for each deployment. The normal running service should be ready after restoration. A previously stopped service stays stopped. [HomeOps run guide](../README.md)

```powershell
$stateFile = Join-Path (Resolve-Path .bq) ("homeops-before-" + [guid]::NewGuid() + ".json")
.\bq.ps1 snapshot homeops -StateFile $stateFile
if ($LASTEXITCODE -ne 0) { throw 'HomeOps snapshot failed' }
try {
    .\bq.ps1 stop homeops
    if ($LASTEXITCODE -ne 0) { throw 'HomeOps stop failed' }
    dotnet build .\HomeOps\HomeOps.sln
    if ($LASTEXITCODE -ne 0) { throw 'HomeOps build failed' }
} finally {
    .\bq.ps1 restore homeops -StateFile $stateFile
    if ($LASTEXITCODE -ne 0) { throw 'HomeOps restore failed; inspect BQ status' }
}
.\bq.ps1 status homeops -Json
```

Reload existing wallboard tabs after deploying updated JavaScript or display profiles so they execute the current modules. Verify that the recommended URL opens the D layout. Reloading a tab preserves its server-owned issue IDs, age, history and source collection cadence.

### Troubleshooting

| Symptom | Check |
| --- | --- |
| Page opens but shows disconnected or last-received data | Check BQ readiness and read the cache locally. The tab retains its last snapshot during transport failure. Recovery of its connection appears after the next successful fetch. |
| HTTP 403 on Overview | Open `http://localhost:54110/operations/overview` on the service host. Check the actual remote peer and avoid forwarding Overview through a proxy. |
| Unknown values after startup | Inspect `sources.<key>.status`, `availability`, `freshness`, `lastAttemptAt`, `lastSuccessAt` and `lastObservationAt`. A cold source must finish its first acquisition. A rate-limited source follows its own backoff. |
| Limited coverage with no detected issues | Inspect `attention.coverage` by rule, source and entity, then the corresponding producer requirement. Missing verified API balance or an unobservable Oddmint condition remains a documented gap. |
| Active issue persists after a source goes offline | Inspect coverage, last observation and the rule's required recovery evidence. The server preserves the episode while waiting for independent valid observations. |
| Persistently limited evidence after restart | Check service-owner read/write access, free space and HomeOps storage warnings for the configured Attention path. The server retries failed loads or saves; removing the checkpoint discards episode continuity. |
| Unexpected layout or missing module | Check the URL/profile, reload the tab and validate the display-profile schema. For changes to the embedded manifest, verify the running build and use the BQ deployment procedure. |

### Reproducing checks

Run these commands on the BQ host with the solution's .NET SDK, Node 22 or newer and Microsoft Edge. The browser drivers use disposable Edge profiles at 1920 × 1080. They accept `HYBRID_EDGE_PATH` for a different Edge executable. Use a local artifact directory for captures of live wallboard data. Run live/snapshot checks after the configured collectors have populated their caches. [Overview browser driver](../tests/operations-overview.browser.mjs) · [Hybrid browser driver](../tests/operations-hybrid.browser.mjs)

```powershell
Set-Location D:\SC\BQ\HomeOps
dotnet test HomeOps.sln -c Release
$uiTests = Get-ChildItem .\tests\operations-*.test.mjs | ForEach-Object FullName
node --test $uiTests
$qa = Join-Path $env:TEMP ("homeops-qa-" + [guid]::NewGuid())
node tests/operations-overview.browser.mjs "$qa/overview" http://localhost:54110
node tests/operations-hybrid.browser.mjs live "$qa/hybrid" http://localhost:54110
node tests/operations-hybrid.browser.mjs synthetic "$qa/hybrid-fixtures" http://localhost:54110
```

The Overview driver exercises the recommended URL, named variants, live layout and isolated synthetic scenarios. For repeatable synthetic coverage with a saved Overview cache snapshot, use `node tests/operations-overview.browser.mjs "$qa/frozen" http://localhost:54110 fixtures "<snapshot-file>"`. A repeated HTTP GET is a cache read and has no effect on problem confirmation. To check the contract interactively, inspect the selected fields in a fresh PowerShell console.

```powershell
$view = Invoke-RestMethod http://localhost:54110/api/operations/overview
$view.attention | Select-Object complete,total
$view.attention.issues | Select-Object id,episodeId,rule,firstObservedAt,lastObservedAt,coverage
$view.attention.coverage | Where-Object status -NotIn 'fresh','notApplicable'
```

## Security dependency update

The vulnerable transitive chain was `Microsoft.EntityFrameworkCore.SqlServer 10.0.12 → Microsoft.Data.SqlClient 6.1.6 → System.Security.Cryptography.Pkcs 9.0.11`. HomeOps now explicitly references the serviced .NET 10 package `10.0.15`, avoiding a broader SQL provider update. For both reported advisories, Microsoft identifies `10.0.13` as the first patched .NET 10 package. The .NET host trace selected the corrected app-local Windows DLL, and the NuGet vulnerability audit reported no vulnerable packages in either solution project. The machine-installed .NET shared framework requires separate servicing for other processes. [CVE-2026-70162](https://github.com/advisories/GHSA-2fmv-rv2c-59x7) · [CVE-2026-84008](https://github.com/advisories/GHSA-846f-f764-76mx) · [PKCS package](https://www.nuget.org/packages/System.Security.Cryptography.Pkcs/10.0.15)

## AI and development telemetry

The four telemetry sources are independent. The wallboard shows signed-in Codex capacity, token activity, reported OpenAI API costs, and WakaTime's observed duration as different measures. Latest successful retrieval and age are part of each source snapshot. A missing credential appears as `Ej konfigurerad` and produces no availability event. Credentials enter only server-side request headers. The OpenAI and WakaTime HTTP clients use fixed service origins, skip redirects and cookies, and have client logging removed.

### Codex capacity

The collector opens a short-lived local Codex App Server connection over stdio. It initializes the connection and uses the documented `account/rateLimits/read`. The same client supports `account/usage/read` for the separate activity source. These are account reads. The client sends no thread, turn, login, entitlement change or reset requests and only closes the child it created. A fresh child's loaded threads describe that child and cannot establish how many sessions are active in other processes. The installed CLI 0.171.0 and desktop 0.157.0 binaries were probed successfully with the read methods under the local user's sign-in.

Capacity windows come from the returned limit buckets and duration/reset fields. The wallboard calculates percent remaining from the used percentage and displays provider reset time and countdown in Stockholm time. Credit or earned-reset fields appear only when the provider supplies them. Those fields belong to signed-in Codex. Scheduled API credit grants are separate. If the live call fails, the most recent valid AgentController quota sample can supply fallback data with its original timestamp. The fallback is labelled and ages independently. The bounded history uses sanitized window samples. Live threshold crossings and resets can produce sparse events after a silent initial sample. [Codex App Server](https://learn.chatgpt.com/docs/app-server) · [AgentController quota collector](../../AgentController/agent_controller/quota.py)

### Claude capacity

Claude Capacity is a separate, disabled-by-default source. Enable `Operations:ClaudeCapacity:Enabled` only after the owner confirms that applicable employer policy permits recurring collection, retention and display. The source runs under the HomeOps process account. It uses that Windows user's existing native Claude Code first-party Team login. `ExecutablePath` can specify an absolute path to the native executable. With no override, HomeOps looks under the process user's `.local/bin`. `ExpectedVersion` defaults to the version tested against the experimental control protocol, `2.1.358`.

The normal interval is 900 seconds and the attempt timeout is 25 seconds. Each poll sends a single promptless `get_usage` control to an unclaimed process. It disables conversation persistence and behavior scans. It verifies the native login and live-response marker, validates bounded output, and publishes only numeric meters, fixed labels and sanitized source health. Failed reads back off. A protocol or version safety fault halts upstream reads until restart. Investigate the cause before restarting an enabled source.

The supported configuration uses native first-party routing. If the HomeOps process has Anthropic, Claude Code execution or HTTP proxy environment overrides, the source stops with `native_environment_override`. It passes only the host settings needed for native execution and leaves company settings enforcement to Claude Code.

The read-only cache is at `/api/operations/claude-capacity`. It requires a direct loopback request with a local host header. Keep it out of reverse-proxy routes. General Operations and Overview snapshots, feeds and attention rules do not expose the Claude values. C2 reads the separate cache and labels each slot's availability. A disabled or missing source supplies no values and no history. When enabled with permission, each history begins at its first accepted observation. The charts use separate reset cycles, preserve interruptions, and label stale values as last known.

While collection is enabled, the separate checkpoint at `App_Data/operations/claude-capacity-v1.json` stores accepted capacity observations for up to 30 days by default. Its projection keeps separate series and continuity segments per window. Invalid and stale readings do not create points. Extra usage is exposed as the last accepted current amount and cap in currency minor units. It is not persisted in the checkpoint. A cleared `HistoryPath` disables checkpoint writes. When changing the approved native sign-in, archive or clear that account's history according to policy before collecting into a new checkpoint.

### Codex activity

The wallboard's local totals use Stockholm calendar dates. Today and the seven-day window include today's observations. Developer Overview uses up to 14 local calendar days. A session count is a distinct local session created or with verified usage in the window. Codex Activity reads attributed, deduplicated responses from the same SQLite history as Codex Analytics in `Shared` mode. Cached input belongs to input and reasoning output belongs to output. Both occurrences of the repeated Stockholm autumn hour contribute to the existing hourly bucket. A covered interval without usage can report zero. An unobserved interval remains unknown, and a verified subtotal may still appear for an incomplete interval.

`Operations:CodexActivity:LocalMode` selects `Legacy`, `Shadow` or `Shared`. `Legacy` uses the former cumulative counter reader and its own checkpoint. `Shadow` serves the legacy result, runs the shared projection at the same cutoff, and atomically saves the private comparison at `Operations:CodexActivity:ShadowReportPath`. The report holds day, project and token-category comparisons for 14 days. `Shared` leaves the old rollout scanner and checkpoint writes inactive. The BQ deployment selects `Shared`. To roll back, set `LocalMode` to `Legacy` in HomeOps configuration and restart only HomeOps using the BQ service procedure. The old checkpoint can resume from its existing offsets. The shared store remains available to Analytics. Either non-legacy mode runs the shared importer when the Analytics page is disabled.

The phase 3E shadow comparison for the 14 Stockholm dates through 2026-12-04 found 3,615,465,683 legacy tokens and 4,291,051,794 tokens from verified responses at the same cutoff. The legacy counter omitted some subagent and fork responses, used older cumulative snapshot frontiers, and did not scan archived rollouts. Dates with no retained source evidence remain unknown. The independent 24-hour reference matched 5,837 verified responses and 885,029,387 tokens in shared history. In a six-poll isolated test, median CPU fell from 46.9 to 31.3 ms and checkpoint writes fell from 443 kB to zero per poll. Process-level logical reads rose from 0.34 to 3.90 MB per poll, and the covering index added 3.06 MB to the test database.

Shared import uses `Operations:CodexAnalytics:CodexHome`, with the configured Agent Monitor home or the local profile as fallback. It covers the approved sessions and archive roots. `CodexActivity:SessionsPath` selects the local scan directory for the legacy reader. An explicit legacy directory can therefore make shadow coverage differ. BQ root sessions, BQ projects, known AgentController worktrees, multiple explicitly observed projects, external sessions and unknown paths retain their existing labels. Working directory evidence can miss projects touched from the workspace root. Raw paths, prompts and credentials are excluded from the projection.

The V4 migration updates wallboard project and origin labels through the bounded shared importer. Verified token rows retain their existing coverage during metadata replay. Cumulative-only log evidence marks the relevant periods incomplete and contributes no estimated tokens to the verified total. If SQLite is unavailable, the local result remains unknown and the account read can still succeed. Account usage from `account/usage/read`, including its own calendar buckets, and quota observations remain separate provider projections. Machine-wide active session counts remain unknown. [Codex App Server token usage](https://learn.chatgpt.com/docs/app-server#7-token-usage-chatgpt) · [AgentController repository registry](../../AgentController/config/repos.json)

### Codex Analytics

Open `https://localhost:54109/operations/codex-analytics/` from the HomeOps computer. The page and its API use the same direct local HTTPS policy as Agent Monitor. Enable the optional feature with `Operations:CodexAnalytics:Enabled`. The importer uses the Monitor's configured Codex home or the local profile by default. `Operations:CodexAnalytics:CodexHome` selects a different home with its own database.

The page shows imported history, progress and coverage, with persistent pause and resume. Select a period, measure and filters to view the same cohort in both comparison periods. Session details use opaque IDs and link to Agent Monitor while the thread is visible there. Date inputs use Stockholm time. Stored day aggregates and their chart boundaries use UTC. Comparisons show daily rates for fully covered periods.

The default SQLite location is `App_Data/operations/codex-analytics.sqlite`. It holds 90 days of verified response details and up to 24 months of daily aggregates. Files remain on the Codex side. The importer checkpoints whole records, verifies original ownership and uses a default read budget of 1 MiB/s. Complete coverage refers to the discovered local rollout scope for the selected period. Windows with incomplete sources can show verified subtotals. A late response for a compacted day is flagged for a future rebuild.

The API is under `/api/codex-telemetry/v1/analytics`. Individual measures count unique responses with verified usage. Cached input is part of input, and reasoning is part of output. Histories and results use UTC instants, with an inclusive `from` and exclusive `to`. A compacted day is available as a whole UTC day. The history database can also retain sampled App Server state changes already observed by Agent Monitor. Their scope is the monitored daemon.

The credit measure applies a versioned OpenAI purchased-credit rate card to uncached input, cached input and all output. Missing speed can produce a Standard-speed estimate and is counted separately. Unknown rates remain unpriced. The page shows the publication snapshot, applicable periods and the number of priced responses. These figures describe modeled credit consumption. The account measures come from the provider's recorded usage percentages and balances. [OpenAI Codex credit rates](https://learn.chatgpt.com/docs/pricing?codex-pricing-plans=individual#token-rates)

The quota view keeps up to 24 months of observations in `App_Data/operations/codex-analytics-quota.sqlite` by default. It reuses the HomeOps capacity collector and imports saved HomeOps and AgentController observations. Window duration and bucket identifiers carry their source provenance. A line break denotes missing or incompatible observations. A reset marker spans the interval between samples. Reset labels require evidence of the scheduled rollover or an early rollover with a corroborating bank decrease. Global cause remains unknown when provider evidence is absent.

The quota view compares local credit estimates with measured percentage changes over matching intervals. The ratios describe the sampled intervals and may vary across periods. Forecasts use alternative observed rates from the latest window and compare projected exhaustion with the next reported reset. A banked-reset illustration assumes that each reset would restore the full weekly window and reports conditional additional active time. Local activity may cover only part of the account usage.

The Activity tab retains 90 days of allowlisted rollout boundaries and uses App Server states already collected by Agent Monitor. Reconstructed intervals require matched start and end evidence. An ownerless boundary in an inherited or paginated log needs a verified response with the same turn ID in the owning thread. Observed intervals use status at the start of a bounded sampling interval inside one Monitor generation. A missing heartbeat or unknown observation breaks that interval.

Reconstructed concurrency is the time-weighted mean and peak of overlapping bounded turns. Its denominator is the union of covered turn time. The observed denominator is the time covered by the available Monitor samples. Time in a turn can include waiting and tool execution. Explicit paired waits are shown separately. Verified replies count completions, and model duration requires its own paired start and end evidence. Slot utilization requires a historically effective limit for the same root turn.

The delegation matrix joins a request to its result and uses the child's own observed settings when available. It retains explicit requested settings independently. Selected-period token and credit totals are attributed once to each spawned child's own usage. Follow-up and repeated assignments use a separate count. The per-session timeline shows parallel intervals and has page and per-track limits.

Known coverage issue for older mixed-format logs. If a single log contains both response records and legacy cumulative counters, the presence of verified responses can conceal earlier counter-only usage in the coverage class. Verified totals still include only deduplicated, attributed response records.

### OpenAI API costs and usage

The server uses the existing organization Admin API key. Each collection refreshes the paginated project catalog with `GET /v1/organization/projects?include_archived=true&limit=100` and follows the provider's `after` cursor. New projects and renames appear after a successful poll (normally every 30 minutes). HomeOps replaces its in-memory catalog only after the final page. A catalog failure keeps the last complete set of names and its timestamp, marks metadata stale, and allows cost and usage reporting to continue. A cold start without a successful catalog can show reported IDs and unattributed activity, but cannot enumerate idle projects. [Organization project catalog](https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/projects/methods/list)

`GET /v1/organization/costs` returns daily provider-reported charges grouped by `project_id`. Periods begin at 00:00 UTC and run through the collection cut-off. Today starts at today's UTC midnight, seven and thirty days start six and twenty-nine dates earlier respectively, and month-to-date starts on the first of the current UTC month. Each currency has its own totals and share denominator. Complete bucket coverage with no charges confirms zero. A missing or short bucket leaves the period incomplete, so a reported amount is a subtotal and an empty amount is unknown. Each project’s monthly share uses the organization’s reported month-to-date subtotal in the same currency. A partial month can still show an observed share. A zero denominator or an unreported numerator during incomplete coverage leaves the share unknown. The details view retains the decimal amount supplied by the server, including very small charges and credits. Recently reported buckets can be revised.

Active projects appear even with no usage. Archived projects and the catalog entry named `Default project` appear when a covered window contains reported nonzero costs or usage. The API supplies the project name and status without a dedicated default flag. Unrecognized IDs and rows lacking a project ID have separate representations. Organization totals include every cost row before filtering, sorting or limiting the visible project rows.

The default Overview shows organization totals and a bounded project table. The link and remaining-project count lead to the full list, including rows beyond the wallboard's capacity. The [OpenAI API project details](http://localhost:54110/operations/openai-projects.html) also show each currency and seven-day usage. The collector reads organization usage for `completions`, `images`, `audio_speeches`, `audio_transcriptions` and `embeddings`, grouped by project and model. Organization, model and project totals are different views of the same rows. Requests, input/output tokens, cached input (a subset), images, speech characters and transcription seconds retain their own units. A modality that failed completely and one that returned incomplete daily coverage have separate labels. Existing snapshot clients can still read the original `projects`, `monthProjects`, `models` and `usage` fields. [Organization costs and usage](https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/usage)

Retry deadlines and per-source caching prevent a failing request from blocking other sources. A configured monthly threshold can add one observed crossing event, with the rule and reporting currency supplied by the owner. It has no effect on spending. Reported API cost and cash paid after credits can differ. The public reference does not document a supported API for actual credit balance, grant amounts, expiration or free-versus-purchased allocation. The linked organization owner can inspect grants in the API Platform billing UI. The wallboard leaves the actual balance unavailable. [Organization costs and usage](https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/usage) · [API credit benefit and grants](https://developers.openai.com/api/docs/guides/chatgpt-api-credits)

### WakaTime

The source reads WakaTime summaries with a bearer OAuth access token, requesting Europe/Stockholm dates. It shows today's and the latest seven calendar days of observed duration, daily series, project and editor breakdowns. Optional AI sessions and AI/human changed-line counters describe the provider's recorded activity and do not split working time. Plan history limits, delayed data and missing days can reduce coverage. Durations reflect recorded heartbeats and WakaTime aggregation rules.

The local computer has the WakaTime CLI, offline queue and VS Code plugin. The local log and the AI parsing cache contain Codex references. A metadata scan found no WakaTime project overrides in BQ or under the AgentController worktree root. These files cannot demonstrate that all events arrived at the WakaTime account or that Codex automation and worktrees are mapped as intended. No plugin or global Codex configuration change was needed. Confirm Codex/project labels in returned summaries after authorizing a read token. [WakaTime authentication and summaries](https://wakatime.com/developers#authentication) · [WakaTime Codex CLI plugin](https://wakatime.com/codex-cli-plugin)

### Configuration and activation

| Setting | Default or purpose |
| --- | --- |
| `Operations:CodexCapacity:ExecutablePath` | Blank to use a known locally installed native Codex executable. Set explicitly if the BQ user has a different installation. |
| `Operations:CodexCapacity:UseAppServer` | `true` to read locally signed-in capacity |
| `Operations:CodexCapacity:FallbackPath` | `../../../AgentController/output/codex-quota-history.jsonl` |
| `Operations:CodexCapacity:HistoryPath` | `App_Data/operations/codex-capacity-v1.json` |
| `Operations:CodexActivity:LocalMode` | `Legacy` by default, `Shared` on BQ. `Shadow` publishes legacy results while recording the parallel comparison. |
| `Operations:CodexActivity:SessionsPath` | Legacy scan only. Blank uses the BQ user's Codex sessions folder under `CODEX_HOME` or their user profile. |
| `Operations:CodexActivity:ShadowReportPath` | `App_Data/operations/codex-activity-shadow-v1.json`. Blank disables the private report file. |
| `Operations:CodexActivity:WorkspacePath` / `WorktreesPath` | BQ root and AgentController worktree root |
| `Operations:CodexActivity:CheckpointPath` | `App_Data/operations/codex-activity-v1.json` |
| `Operations:CodexActivity:IncludeAccountUsage` | `true` to request optional account-scope usage |
| `Operations:OpenAiUsage:AdminApiKey` | Organization Admin API Key for the organization associated with the desired API usage |
| `Operations:OpenAiUsage:MonthToDateAlertAmount` / `AlertCurrency` | Optional reporting threshold. Currency defaults to USD. |
| `Operations:WakaTime:OAuthAccessToken` | WakaTime read OAuth token |
| `Operations:<Source>:IntervalSeconds` | Capacity 120, activity 120, OpenAI API 1800, WakaTime 600 |

To activate OpenAI API, an organization owner provides an Admin API Key for the linked API organization. To activate WakaTime, use the provider's personal OAuth token or authorize an app with the authorization-code flow and read-only `read_summaries.projects` and `read_summaries.editors` scopes. The WakaTime plugin API key is for write operations and the integration will not send it. [OpenAI Admin keys](https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/admin_api_keys) · [WakaTime OAuth authorization](https://wakatime.com/developers#authentication)

For the standard BQ HomeOps Development profile, run the following from the HomeOps repository as the service owner. Choose the setting name and enter the credential only at the masked prompt. User Secrets is a local development store under the service owner's profile. The production equivalent is a protected per-process secret store. Use ordinary secret management for other deployment profiles, for example the corresponding `Operations__OpenAiUsage__AdminApiKey` and `Operations__WakaTime__OAuthAccessToken` environment variables. Apply the configuration through the usual BQ HomeOps deployment routine.

```powershell
$setting = 'Operations:OpenAiUsage:AdminApiKey'
# For WakaTime instead, set $setting to 'Operations:WakaTime:OAuthAccessToken'.
$secure = Read-Host 'Credential' -AsSecureString
try {
    $secretValue = [System.Net.NetworkCredential]::new('', $secure).Password
    @{ ($setting) = $secretValue } | ConvertTo-Json -Compress | dotnet user-secrets set --project .\src\HomeOps.Api
} finally {
    Remove-Variable -Name secretValue,secure -ErrorAction SilentlyContinue
}
```

After activation, verify source status and last successful retrieval at `/api/operations`. Empty or delayed data is separate from a rejected credential. Replace a revoked or expired credential in the same configuration store. The local deployment had no configured OpenAI Admin or WakaTime OAuth credentials during the Phase 3 verification.

## BQ services and Windows infrastructure

The BQ adapter reads [the registry](../../bq.services.json) and the same local management records used by [the manager](../../bq.ps1). It does not invoke lifecycle commands. Process inventory is one local Windows CIM collection per poll. A managed root requires matching PID, creation time, executable and command line. Descendant and listener ownership checks use the same inventory. The API keeps registry membership, expected state and its evidence, observed process state, management, readiness, latest observed restart and process uptime separate. A living process alone leaves a missing readiness check unverified.

A retained management record suggests an expected running service. BQ removes that record on a clean managed stop. With neither a record nor an explicit setting the expected state is unknown, including for a stopped service. Set `Operations:BqServices:Expected:<service-id>` to `running` or `stopped` to record an explicit expectation. Absence can be classified as unexpected when there is affirmative running expectation. The monitor never enforces the setting. Unreadable evidence remains unknown. Overview D uses a neutral indicator for a running service without a configured readiness check. A malformed, incomplete or unsupported check remains unknown. Loopback GET and MCP initialize readiness checks require a verified listener. The MCP check used by PrivateMailMCP sends an initialize request and verifies the matching JSON-RPC result before reporting readiness. Oddmint is registered in BQ on standard Live deployments. Its management, readiness and uptime follow the same rules as the other registered services. The external loopback observation is a fallback for installations without that registry entry. Resident is one BQ service and Gambit is one Resident instance.

The Windows source uses kernel CPU time, physical RAM, local fixed-drive capacity, IP-interface byte differences and native Performance Data Helper (PDH) counters. The physical disk rate sums local disk reads and writes in bytes per second. Network rates sum currently up, non-loopback and non-tunnel interfaces with a stable baseline. Virtual adapters may carry the same traffic as another interface and the result is adapter traffic, not distinct internet traffic. An interface change or reset yields an unknown rate for that sample. GPU utilization is the busiest observed hardware engine across adapters, formed by combining process contributions to each engine when instance names can be interpreted. Dedicated GPU bytes sum reported adapter usage. These counters depend on the installed providers and graphics drivers. A missing value remains unknown. [Windows PDH counters](https://learn.microsoft.com/en-us/windows/win32/api/pdh/nf-pdh-pdhaddenglishcounterw)

Service resource groups use a fresh BQ-validated root, recheck start time and walk parent links with creation-time checks. Nested independently managed roots are assigned their own group. Private bytes measure committed process-private memory, separate from physical RAM. CPU measures the percentage of all host logical-processor capacity. It is left unknown when the tree membership or process identity changes between samples or a child cannot be read. Short-lived processes can pass between samples. AgentController dashboard and runner are separate groups. Codex subprocesses observed under a managed root belong to that root. Managed Oddmint uses its BQ process tree. An installation without the registry entry can attribute only the verified external web listener and its descendants. Standalone Codex and jobs detached from their observed tree have no reliable resource attribution. The API reports group and coverage fields; the wallboard keeps the system-level view.

Recent CPU, RAM and network samples are capped at 48 each. `resourceHistory` keeps seven days of UTC hourly averages with sample counts per measure and the latest available fixed-drive spaces in each retained hour. Missing data is excluded from averages. The atomic history file is checkpointed about every five minutes, so an abrupt stop can lose the current uncommitted samples. Uptime comes from the Windows monotonic boot clock. `bootTime` is estimated from uptime and wall time. `bootHistory` covers up to 30 days of observed uptime resets. It has no pre-instrumentation history and may miss a reboot between widely spaced observations. Actual Windows Event Log boot history is outside this projection.

New activity includes verified BQ restart observations, sustained service readiness losses and recoveries, and Windows boot observations. CPU at 95% for five minutes, RAM at 95% for three minutes or a drive below 3% free for three minutes can produce a resource warning after a silent baseline. Thresholds have hysteresis and require consecutive samples. Individual polls, counter changes and short peaks do not generate events. Service and resource history files follow the existing local wallboard storage model.

## Resident runtime and activity

Resident publishes an atomic schema 1 operational projection under its configured data directory. The standard BQ instance publishes `.resident/runtime/status-v1.json`. HomeOps reads the file and validates schema, observation time and bounded fields. It never opens Resident's databases. A stale heartbeat retains the previous data with a stale/offline indication. The separate BQ process/readiness fields still report their own evidence. See [Resident operational status](../../Resident/README.md#operational-status-snapshot).

The display shows runtime health and instance health separately from activity. Enabled and running count host-managed instance tasks. An idle instance is healthy when its runtime components are healthy. The API includes latest wake, latest successful wake, next known scheduled wake, queued wake count, pending scheduled wakes, outstanding output deliveries and local-calendar daily wake totals. Wake windows count starts in those days and distinguish successes, failures and unfinished rows. Duration, model calls and reported input, output and cached-input counters are carried in the daily projection where present. Cached input is a subset of input. These totals describe recorded local model responses, with missing usage when the provider did not supply it. Connector status records evidence and age, including startup-only checks and available continuous poll evidence. A configured connector without current evidence stays unknown.

The activity stream selects meaningful wake outcomes and delivery failures with their source timestamps, and observed instance status changes after a quiet baseline. Routine wakes remain available through aggregates. The compact widget shows current health and activity, timing and recent wake totals. The API retains daily aggregates, connector evidence and additional execution/delivery counts for future detail views. The projection excludes private task contents, prompts, journal messages, connector payloads and credentials.

| Setting | Default or purpose |
| --- | --- |
| `Operations:BqServices:RegistryPath` | `../../../bq.services.json` relative to the HomeOps content root |
| `Operations:BqServices:StateDirectory` | `../../../.bq` |
| `Operations:BqServices:Expected:<service-id>` | Optional explicit `running` or `stopped` intent |
| `Operations:BqServices:ObserveOddmint` | `true` for an external probe using the configured local Oddmint URL |
| `Operations:BqServices:OddmintProcessDirectory` | `../../../Oddmint`, optional known binary directory for external process attribution |
| `Operations:BqServices:HistoryPath` | `App_Data/operations/bq-services-v1.json` |
| `Operations:Resident:Path` | `../../../Resident/.resident/runtime/status-v1.json` |
| `Operations:Windows:HistoryPath` | `App_Data/operations/windows-v1.json` |
| `Operations:Windows:Drives` | `C:` and `D:` |
| `Operations:<Source>:IntervalSeconds` | BQ services 60, Resident 20, Windows 15 |

### Display and API detail

The 1920 × 1080 screen shows up to nine BQ registrations, two external service entries, four Resident instances and five recent events. The API retains all observed service and instance rows, six recent events, service restart and expectation evidence, external process uptime, disk I/O, GPU counters, per-process-tree utilization, hourly resource aggregates, observed boot history, and the deeper Resident wake, queue and connector fields. The static widgets consume cached projections independently so these fields can be reused in later display profiles.

## Oddmint business telemetry

The wallboard keeps the existing `sources.oddmint` HQ read for the live clock, drift mode, schedule and actual staff activity. Oddmint owns the fictional clock. Client continuation uses the existing Oddtime format and UTC anchor. The business polling loop reads `GET /api/telemetry/v1/business` independently. Oddmint computes this cached read model from its own HQ, case-merging rules and read-only SQLite observations. The HomeOps consumer validates schema/version and observation time and projects allowlisted fields into `sources.oddmintBusiness`. The adapters and activity cache have no dependency on Oddmint's database schema. [Oddmint wire contract](../../Oddmint/docs/business-telemetry.md)

| Section in `sources.oddmintBusiness.data` | Evidence and interpretation |
| --- | --- |
| `hq` | Oddtime, work period, mode, virtual office state and separately recorded working/idle/queued states, real run starts and terminal outcomes, the last observed activity and meeting presence. Mona's owner work has its own busy evidence. The daily series describes the latest 30 UTC calendar dates and held run records. |
| `operations` | Canonical cases from Operations Board, grouped by area and column. Ready is eligible work. In progress is the board's working stage. Blocked is the subset of waiting with operational blockers. Pending actions and board matters describe owner decisions and are separate measures from case counts. Waiting age is derived from the oldest available case update. Counts across HQ, board and product stages overlap. |
| `commercial` | Discovery, evaluation and dispositions, separate analysis and product stages and distinct product transitions in the 30-calendar-day window. Lead times use recorded linked discovery-to-decision and Go-to-delivery pairs, with sample counts. |
| `sources` | Registry counts and statuses, approved verified role-eligible sources, measured source observations with last collection time, source-related board waits and configured discovery cadence in Odd days. |
| `content` | Ideas, production stage, prepared packages, deliveries, owner acceptance and recorded publication. Latest manual statistics retain observation date and provenance per opaque publication. The integration makes no YouTube or VideoStudio calls. |
| `finance` | Latest owner-reported real revenue and operating cost observations per currency. Provider-reported AI costs, observed AI run/token totals and internal automation budget are separate. Monetary values are unknown when absent. The projection is scoped to Oddmint and overlaps other telemetry for some underlying model usage. |
| `quant` | Paper trading and historical backtests use separate records. Equity and capital are virtual, and fees, fills, P&L and returns are simulated per experiment or test period. Market observations distinguish stored observed, synthetic, mixed and unknown provenance. Review state, valuation, exposure, drawdown and saved equity series use existing persisted evidence. Currency and market context stay with each record. No external market fetch is triggered. [Quant Lab definitions](../../Oddmint/docs/quant-telemetry.md) |

The compact Oddmint panel shows ready and blocked cases, pending owner decisions, today's completed runs in UTC and the number of active paper experiments. It retains the HQ clock and staff display. Further details stay in the API, including category counts, ages, coverage, economics, experiment valuation and per-source history. No rotating views are needed to consume these projections.

Hourly queue snapshots are the latest successful observation within each UTC hour and are retained for 14 days. They describe stock, while run totals count timestamped outcomes. They are stored atomically at the configured history path and checkpointed about every five minutes. A cold or interrupted collector has gaps. Backtest and experiment time series come from the producer's bounded history. The business activity list uses stable producer identities and true UTC source time for initiatives, board and product decisions, content delivery/acceptance/publication and selected Quant milestones. Chronology and deduplication use the existing 30-day persistent activity mechanism. Business availability changes are debounced. A reachable old cache remains stale, with its original observation time. An unavailable endpoint retains the last good view with an offline mark. Stale and Demo snapshots do not contribute live history or events.

| Setting | Default |
| --- | --- |
| `Operations:OddmintBusiness:Url` | `http://127.0.0.1:5188/api/telemetry/v1/business` |
| `Operations:OddmintBusiness:IntervalSeconds` | 90 seconds |
| `Operations:OddmintBusiness:StaleAfterSeconds` | 360 seconds |
| `Operations:OddmintBusiness:HistoryPath` | `App_Data/operations/oddmint-business-v1.json` |
| `Oddmint:Telemetry:IntervalSeconds` | Producer refresh every 120 seconds |

The export accepts loopback reads. HomeOps additionally restricts its source address to loopback and bounds the response. No raw conversations, private work or report content, credentials or source URLs are included. Producer and consumer are separately versioned, and consumer field masks must explicitly adopt additions. [Oddmint service and development instructions](../../Oddmint/README.md#starta-live-på-windows)

## Local Git, workspace status and GitHub

Operations Center discovers first-level Git repositories from the BQ workspace. Repositories share one identity across their registered worktrees. Git worktree inventory includes the primary checkout, registrations inside the configured AgentController worktree root, and other linked worktrees. Registration describes where a checkout belongs for inventory. It does not attribute the commits or work to an agent. The local remote identifies GitHub only when it is a canonical github.com remote or a trusted association from the AgentController registry. Non-Git directories such as McpProbe are skipped. Repo and worktree identities are kept separate, and raw remote URLs stay inside the collector.

### Workspace status

The Development card prioritizes current uncommitted work. `sources.gitLocal` carries the per-repository and per-worktree details. A path with both staged and unstaged changes counts once in the changed-file total for that checkout. Per-repository unique paths are deduplicated across its observed worktrees. A file in different repositories represents separate work. Staged compares index to HEAD. Unstaged compares checkout to index. Net tracked compares checkout to HEAD. These figures answer different questions, so staged and unstaged line counts should not be added as the net value. Untracked files have a separate count, with no file content or line count read. Binary changes have a file count and no line delta. Tracked change counts and line deltas reflect each worktree independently. Repository-wide line totals represent the sampled worktrees, with separate coverage evidence.

The collector uses Git porcelain status and bounded numstat commands. Optional index refresh writes, fsmonitor, external diff, text conversion and lazy object fetch are disabled for these reads. Git's repository ownership checks remain in effect. Configured clean and process filter commands are disabled for worktree reads. Delta coverage for affected paths can differ from a user-configured Git client. Ref names and worktree identifiers in the API are safe summaries. AgentController branch title slugs are removed from the public projection. Raw paths, commit messages, diff text, file names, contributors and credentials stay outside the projection. A partial, raced or inaccessible checkout can leave some totals unknown. The first observed dirty time belongs to a sequence of successful observations and is a lower bound on the known duration. A clean or ambiguous observation breaks the sequence. Changes that start and end between polls can be missed. Conflict events require repeated evidence. [Git status porcelain and optional locking](https://git-scm.com/docs/git-status) · [Git diff and numstat](https://git-scm.com/docs/git-diff)

Ahead/behind uses the branch's configured local upstream ref. A missing upstream, detached HEAD or missing tracking data leaves synchronization unknown. Ahead means absent from that one locally stored upstream history. The collector does no fetch. Uncommitted changes and committed changes ahead of upstream are independent.

Uncommitted history stores the latest successful workspace aggregate per UTC hour for 14 days and the continuity state for dirty checkouts and repositories. A gap larger than three polling intervals breaks continuity. The workspace grouped file total uses repository path unions. Rename detection is disabled, so the old and new path can count separately. Submodule checkout changes are outside worktree status. Numeric line totals add independent observations of separate worktrees, even if they change the same relative path. The workspace net subtotal marks partial coverage and reports how many worktrees contributed. Changes that exceed the per-tree bound, unresolved conflicts, racing indexes or failed diffs leave line figures unknown for that tree. A relocated common Git directory gets a new local identifier and starts a new dirty observation sequence.

| Setting | Default or purpose |
| --- | --- |
| `Operations:GitLocal:WorkspacePath` | BQ root, relative to the HomeOps content root |
| `Operations:GitLocal:AgentWorkPath` | `D:/SC/AgentWork`. Registry worktree roots are also considered. |
| `Operations:GitLocal:AgentRegistryPath` | `AgentController/config/repos.json`, relative to the workspace |
| `Operations:GitLocal:GitExecutable` | `git` from the service process environment |
| `Operations:GitLocal:CheckpointPath` | `App_Data/operations/git-local-v1.json` |
| `Operations:GitLocal:ExcludeCommitPaths` | Simple glob exclusions for committed line and file statistics |
| `Operations:GitLocal:IntervalSeconds` | 90 seconds. Unchanged commit refs reuse cached history. |
| `Operations:GitHub:Repositories` | Optional canonical owner/repo entries to add to local and registry discovery |
| `Operations:GitHub:IntervalSeconds` | 600 seconds |
| `Operations:GitHub:HistoryPath` | `App_Data/operations/github-v1.json` |
| `Operations:GitHub:MaximumPagesPerCollection` / `MaximumRequestsPerPoll` | Default 6 pages per collection and 160 requests per poll |
| `Operations:GitComparison:IntervalSeconds` | 90 seconds. Comparison uses the cached observations only. |

### Commit activity and exact comparison

Today, seven days and thirty days refer to Stockholm calendar dates including today. Local activity uses committer timestamps. Exact object IDs count once within a repository across observed local refs. The local default branch is projected separately, with its evidence. Branch comparisons distinguish a history reachable from the branch from a commit found only on a non-default ref. Local and remote-tracking refs are separate. Shallow history or a collection bound may make a window partial.

An ordinary merge adds a merge commit and can make previously unseen branch commits reachable on the default branch. Squash and rebase create different IDs, as can cherry-pick. Identical patches with different IDs remain distinct. A history rewrite changes the current reachable set. Merge commits contribute to counts but have no ordinary single-parent line change in the history projection. Text line deltas come from bounded numstat. Binary files have no line counts. Generated assets or vendored code can dominate these totals. The optional exclusion paths apply to file and line measures only. Git measures change volume and history, with no inferred measure of productivity.

`sources.gitComparison` pairs fresh observations for the same GitHub repository and default branch. Equal tips confirm equality at the observed instant. GitHub's default tip can match or differ from the local remote-tracking ref. An observed SHA in the other recent reachable history proves that exact identity was present. A bounded overlap is a lower bound on shared commits. Differences are emitted only for comparable complete windows, and refer to those observed default-branch windows. They cannot establish absence from all GitHub branches. No force-push, synchronization or push time is inferred from commit time or a missing match.

AgentController run evidence keeps its existing distinction between steps and implementations delivered to PR. The durable implementation summary retains repository and issue number. The implementation result contains a PR number in transient output, with no durable exact issue-to-produced-PR or commit identity in the run summary. GitHub's merged-PR evidence and AgentController's delivery evidence therefore remain separate milestones. Branch names or contributor identity cannot establish whether a change was made manually, with AI assistance, or by AgentController. Exact future attribution would require a durable implementation-result record with the repository identity, issue, PR number, commit SHA and verification timestamps. [Run metadata producer](../../AgentController/agent_controller/operations.py) · [Implementation result](../../AgentController/agent_controller/implementation.py)

### GitHub read access

`sources.gitHub` reads GitHub REST over HTTPS using a dedicated read token. It presents default-branch commit windows and recent activity, issues and PRs counted separately, merge times, published releases and observed workflow results where endpoints are accessible. A successful Actions run is observed CI evidence. The collector cannot establish that an arbitrary workflow represents verification for a particular delivery. Window coverage and section errors are exposed per repository. Missing permissions and incomplete pages keep partial or unknown values distinct from known zero. GitHub release tags describe recorded release versions. The separate local tag inventory describes locally reachable tags. The GitHub PR endpoint reports merge time and PR identity. GitHub API version 2026-03-10 omits the historical merge SHA field, and no merge SHA is inferred. GitHub and local commit observations can overlap and are kept as separate series.

GET requests follow bounded same-origin pagination, use conditional requests where supported, and back off after rate limits and transient failures. Readable sections can remain useful when another section lacks permission. The cache is shared across browsers. Thirty-day GitHub aggregates and safe repo metadata survive HomeOps restart in a versioned checkpoint. Authentication, raw replies and conditional-request cache keys are never persisted there. A GitHub 404 can represent an unavailable, renamed, removed or inaccessible repository. Merges, published releases and notable workflow failures contribute sparse events with source times. Local conflict events and GitHub outages use the shared 30-day event retention and deduplication. [GitHub REST best practices](https://docs.github.com/en/rest/using-the-rest-api/best-practices-for-using-the-rest-api)

Create a **fine-grained personal access token** in GitHub **Settings → Developer settings → Personal access tokens → Fine-grained tokens**. Select the effective resource owner and only the repositories the wallboard should read. Give these repository permissions.

| Permission | Access | Used for |
| --- | --- | --- |
| Metadata | Read, included automatically | Repo identity and default branch |
| Contents | Read | Commits and releases with their version tags |
| Issues | Read | Issue counts and history |
| Pull requests | Read | PR lifecycle and time to merge |
| Actions | Read | Workflow runs and conclusions |

An organization can require approval for the token. AgentController credentials, the gh CLI session and Git credential helpers stay separate. The token is optional. Missing configuration leaves GitHub as **Ej konfigurerad**, and local Git remains independent. [GitHub fine-grained token setup](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens#creating-a-fine-grained-personal-access-token) · [GitHub REST permissions](https://docs.github.com/en/rest/authentication/permissions-required-for-fine-grained-personal-access-tokens)

Enter the token through a masked prompt in the HomeOps repository as the BQ service owner, then reload HomeOps through the normal BQ procedure. User Secrets are read by the standard Development profile.

```powershell
$phase6Secure = Read-Host 'GitHub read token' -AsSecureString
try {
    $phase6Value = [System.Net.NetworkCredential]::new('', $phase6Secure).Password
    @{ 'Operations:GitHub:ReadToken' = $phase6Value } |
        ConvertTo-Json -Compress |
        dotnet user-secrets set --project .\src\HomeOps.Api
} finally {
    Remove-Variable phase6Value,phase6Secure -ErrorAction SilentlyContinue
}
```

The token goes only to the GitHub API origin, and HTTP logging is disabled for this client. Never put the value in a command argument, appsettings, source control or a screenshot. For another deployment profile, provide `Operations__GitHub__ReadToken` through that profile's protected process configuration. The presentation endpoint retains the existing read-only loopback access.

## BQ Mobile

HomeOps publishes from cached Operations readings and the Codex monitor to `http://127.0.0.1:54136/local/`. Codex input requests and completed U1 prints trigger push by default. Active printing and cleaning appear on Overview. Cleaning completions and Codex or Claude quota resets appear silently in Events. Roborock completion uses a return to the dock after cleaning with the cleaning flag cleared.

Change `Operations.Mobile.Push` in `src/HomeOps.Api/appsettings.json` and restart HomeOps to adjust alerts. Set `Operations.Mobile.Enabled` to false to disable publication. Gateway outages leave collection running. HomeOps retries the latest live state and up to an hour of events in memory. Startup never replays history.

Phone reporting is independent of the Operations publisher. BQ Gateway forwards signed device reports to the loopback-only `POST /api/mobile/telemetry`. The first report registers a `bqmobile` device keyed by a hash of the installation fingerprint. Use the existing device and history APIs for battery percentage, charging, battery temperature, free storage (GiB) and battery saver. Local `GET /api/mobile/telemetry` returns the latest snapshot, including observation and receipt times. Missing values are null. Older reports cannot overwrite newer observations. Sensor Lab streams stay on the phone.

## Adding a widget

1. Reuse an existing bounded projection when possible. Register one `IOperationsSource` per new independent source. Publish optional source times, a bounded typed payload and a meaningful change key.
2. Publish only selected, allowlisted events with stable identifiers. Use source time for facts and observation time for derived state. Keep routine polls and private source text out of the display model.
3. Add the widget markup and renderer under `wwwroot/operations` and place it in the CSS grid. Retain visible status and layout as the values change.
4. Verify 1920 × 1080 plus a smaller viewport, source isolation, unknown values, stale data and recovery. Additional screens should share cached source reads.
