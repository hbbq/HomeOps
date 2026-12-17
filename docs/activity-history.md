# Activity and environmental history

## Discovery and scope

HomeOps stores raw and exposed measurements in SQL Server. The existing latest endpoint reads exposed values, including temperature stabilization. The per-point history endpoint reads raw observations. SmartThings records changed values, while SMHI records distinct observation times. SMHI forecasts are cached separately. The operations feed already retains deduplicated events, including AgentController work and BQ service transitions. Its dashboard snapshot has only six recent items. Other operational stores include Git, capacity, attention and resource history with different semantics and private metadata.

The U1 and S5 pollers previously tracked jobs in memory for live displays. Their counters and status could disappear on restart. The new collectors reuse those polls, request bounded read-only device history and keep local checkpoints. The context endpoint reads those checkpoints, the existing operations feed and raw SQL measurements. No dashboard, consumer, SQL schema or existing route needs to change.

## HTTP contract

Direct loopback GET only. Use localhost or a loopback IP as the host without forwarding headers. Responses use JSON and Cache-Control no-store. Rejected origins receive 403. Invalid, duplicate or combined parameters receive 400 with an error string.

| Request | Window |
| --- | --- |
| `/api/context/history` or `?window=24h` | Previous 24 hours |
| `/api/context/history?window=7d` | Previous 168 hours |
| `/api/context/history?since=2026-12-16T18:00:00Z` | Supplied instant through request time |
| `/api/context/history?start=2026-12-15T00:00:00Z&end=2026-12-16T00:00:00Z` | Explicit interval |

Use ISO 8601 date-times with seconds and Z or a numeric offset. Encode plus as %2B. Up to seven fractional digits are accepted. Every interval includes start and excludes end. The maximum span is 31 days and end cannot be in the future. Successful responses have UTC start, end, generatedAt and four objects named print, cleaning, operations and environment.

### Print and cleaning

Both objects have the following shape. This example shows a delayed device record that confirmed a cleaning before a dock observation. Times and identifiers in examples are synthetic.

```json
{
  "coverage": "partial",
  "lastRecordCheck": {"at":"2026-12-16T10:25:00Z","state":"available"},
  "sampleCount": 2,
  "firstSampleAt": "2026-12-16T10:01:00Z",
  "lastSampleAt": "2026-12-16T10:24:00Z",
  "inactiveSamples": 1,
  "lastInactiveAt": "2026-12-16T10:24:00Z",
  "current": {"at":"2026-12-16T10:24:00Z","state":"docked"},
  "counts": [
    {"type":"started","evidence":"confirmed","count":1},
    {"type":"completed","evidence":"confirmed","count":1},
    {"type":"docked","evidence":"confirmed","count":1}
  ],
  "runs": [{
    "id":"a8c84140-0c1e-49f6-b653-f93ad45f2768",
    "events":[
      {"type":"started","at":"2026-12-16T10:00:00Z","evidence":"confirmed","timeBasis":"device"},
      {"type":"completed","at":"2026-12-16T10:23:00Z","evidence":"confirmed","timeBasis":"device"},
      {"type":"docked","at":"2026-12-16T10:24:00Z","evidence":"confirmed","timeBasis":"observed"}
    ],
    "metrics":{"at":"2026-12-16T10:23:00Z","durationSeconds":1360,"areaM2":17.4,"filamentMm":null},
    "materialTypes":[],
    "materialColors":[]
  }]
}
```

- Coverage is missing without samples or relevant runs, partial with evidence, or unavailable on a checkpoint read failure. In the last case the object contains only coverage. Sample counts refer to retained observations, including changes, periodic samples and the latest observation. First and last times can be null. Inactive samples confirm absence of active work at specific idle or docked observations. Polling cannot establish continuous absence across a window. An empty counts array alone proves nothing about activity between polls.
- Current is independent of the window. It is null after two minutes without fresh evidence. States are printing, cleaning, paused, returning, docked, idle, completed, cancelled, failed, interrupted or unknown. A terminal printer state can persist on the device. LastRecordCheck is the most recent device history retrieval result in this process, available or unavailable with its check time, or null before a check. Availability does not imply a complete archive.
- Runs intersect the interval or have a related dock or return observation. Only events inside the window contribute to counts. A spanning run can have an empty events array. Metrics are the latest known counters, nullable individually, and the metrics object is null if its timestamp falls outside the window. Duration is from the device. Area is square metres. Filament is measured length in millimetres. Materials are job descriptors from the active tools or slicer metadata and do not prove consumption of a particular color. Types and colors are separate sets.
- Events use started, completed, failed, cancelled, interrupted, incomplete, returning or docked. A device record confirms its start and end. Otherwise started is inferred at firstObserved. An explicit matching printer terminal state is confirmed at observed time. Shutdown or vacuum error transitions are inferred interruptions. Returning and docking are observed independently. Idle, docking, changing file or a counter reset can close unresolved work as inferred incomplete. Offline polls produce no completion. Unknown observations preserve an open run.

### Persistence and recovery

One writer per HomeOps instance maintains `App_Data/operations/{print,cleaning}-history-v1.json` relative to the content root. Preserve this private directory across deployments. A temporary file replaces the checkpoint on transitions, newly imported records and at five-minute intervals during unchanged polling. A crash can lose recent counter progress. Failed writes are retried on later observations. Each file retains up to 2,048 runs for 180 days and up to 4,096 state points for 32 days, trimmed on writes. State points are sampled every 15 minutes and on changes. Existing SQL retention is unchanged.

A run receives a random persistent UUID. Within a device, an exact start timestamp deduplicates replayed history. A matching local filename when present and first active observation inside the device interval associate delayed records to a provisional run. The same UUID survives reconciliation. Live counters, file identity and reset signals distinguish consecutive runs. The records assume one device per kind and reasonably synchronized clocks. Identical jobs across outages, clock skew and missing device records can leave ambiguous or incomplete runs.

- Snapmaker U1 polls the latest 16 [Moonraker jobs](https://github.com/Snapmaker/u1-moonraker/blob/main/moonraker/components/history.py) when the request budget permits, normally once per minute and on a terminal edge. It skips records without a usable local filename, start, end or recognized outcome. Status provides a fallback. The filename remains local. There is no object description beyond available local metadata.
- Roborock S5 uses the installed python-miio last cleaning details reader. Its separate worker can issue get_clean_summary and get_clean_record, retrieving only the latest record. The collector checks at startup, about every two minutes and on end/reset transitions. Repeated failures back off to 32 minutes. A valid complete flag supplies the outcome. A charging state alone never confirms success. Short or multiple cycles missed during an outage can remain unavailable.

### Operations and environment

Operations includes coverage (disabled, missing or partial) and counts. Each count gives type, evidence, count, firstAt and lastAt. The retained feed is limited to 30 days or 4,096 events across all types. Only implement_started, investigate_started, implementation_delivered, verification_failed, review_completed, investigate_completed, serviceRestarted, serviceStopped and serviceRecovered are selected. Producer events are confirmed and observed transitions inferred. Time uses source time when present, otherwise observation time.

```json
{"coverage":"partial","counts":[{"type":"serviceRestarted","evidence":"confirmed","count":1,"firstAt":"2026-12-16T12:00:00Z","lastAt":"2026-12-16T12:00:00Z"}]}
```

Environment repeats start and end and supplies truncated and metrics. Each metric has metric, unit, status, summary and days. Each days entry has day (UTC YYYY-MM-DD) and summary. The example below is one metric with no collected observations by design.

```json
{
  "metric":"weather-condition","unit":null,"status":"not-collected",
  "summary":{"sampleCount":0,"minimum":null,"maximum":null,"average":null,
    "observedCounterIncrease":null,"counterIntervals":0,"observedPrecipitationTotal":null,
    "firstObservedAt":null,"lastObservedAt":null},
  "days":[]
}
```

Metric keys are indoor-temperature, outdoor-temperature, precipitation, weather-condition, outdoor-humidity, air-pressure-sea-level, wind-speed, power and energy. See [units, source selection, status and aggregate rules](environment-history.md). Compare daily ranges and averages for trends, accounting for partial days and change-only reporting. Hourly rainfall comes from [SMHI observed precipitation](https://www.smhi.se/data/nederbord-och-fuktighet/nederbord/precipitationHourlySum) where the station supports parameter 7. Missing precipitation is different from zero. No forecast symbol or estimated rain enters history.

## Consumer guidance and privacy

Use a local trusted reader for BQArt, Resident or other consumers. Fetch a seven-day baseline, then refresh a rolling day or use since with overlap and periodically refresh older days. Deduplicate by kind and run UUID, replacing revised observations for that run and window. Do not add overlapping counts. Preserve evidence, time basis, coverage and nulls. Split truncated windows. Avoid using the API to infer who is home.

For external AI context prefer daily environmental summaries, coarse times, counts by evidence, duration, area, filament length, allowlisted polymer types and RGB colors. Drop exact timestamps and UUIDs when unnecessary. Activity times and usage patterns can still be sensitive. The route excludes source identifiers, project names, messages, file paths, station coordinates, maps, room labels, presence, credentials and arbitrary operational text. Keep raw checkpoints and existing administrative, dashboard and measurement payloads local. No downstream consumer was changed.

## Deployment and verification on 2026-12-17

The shared BQ controller snapshotted HomeOps, stopped only its managed process, and restored it after the required solution build. After a follow-up deployment for history availability and retry handling, BQ reported managed, running and ready. The root, operations, latest measurements and context routes responded. No physical job was initiated.

- `dotnet build HomeOps.sln` succeeded. NuGet vulnerability metadata was unreachable (NU1900). Both Release and deployed Debug test runs passed all 705 tests. Simulated tests exercised observation timing, repeated polls, recovery from disk, reconciliation, counters, redaction and missing data.
- The deployed endpoint returned 200 for 24h, 7d, since and explicit windows. It rejected an invalid window with 400 and a forwarded request with 403.
- The seven-day query at 12:35 UTC returned 3,835 indoor temperature changes and 168 observations each for outdoor temperature, humidity, pressure and wind. It also returned selected AgentController and service counts. The query did not truncate. SMHI and SmartThings reported online. No observed precipitation, power or energy appeared in this window. A separate query for 2026-09-14 UTC returned a stored power reading. No weather condition series is collected.
- The U1 was offline, so live print history retrieval could not be verified. The S5 was online and docked. Its LAN summary request timed out even after a successful status read and with a longer timeout. The API reported an unavailable history check and no confirmed cycle. Live S5 observations remain enabled. The device-record path for both integrations was verified with simulated data only.
