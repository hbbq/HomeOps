# BQ World Context · Phase 0 discovery

17 December 2026 · Proposal for owner review · No implementation or recurring jobs

## Decision in brief

**Choose C, a small BQWorld process with one SQLite database and a read-only loopback API.** Start with deterministic selection. Add shared synthesis only if a comparison shows that it improves compression and preserves evidence. A public observation should exist once, independently of any project, simulated world, character, or artwork. Consumers decide what matters and whether to remember it.

The incremental operational cost over using HomeOps is one registry entry, process, port and state directory. In return, the collector needs no access to household data, repository scans or another project's model key. It can stop without stopping its consumers. If minimizing process count outweighs isolation, A is the practical alternative. Keep the same contract and a separate store in that case.

## Local evidence and alternatives

Paths below are relative to `D:\SC\BQ`. Inspection covered source, documentation and registry configuration only.

| Decision | A · HomeOps | B · BQ Intelligence | C · BQWorld |
|---|---|---|---|
| Responsibility | Already owns time series and external weather. Global editorial selection extends that remit. | Already understands claims and revisions. Public events would mix with private project evidence and plans. | Owns public evidence, time, corrections and projections. Consumers own interpretation. |
| Storage and scheduling | EF Core / SQL Server, hosted ingestion and independent Operations source loops. Reuse polling patterns, add durable tables and migrations. | Project-owned SQLite, locked worker, 30-minute scans, five-minute coalescing, automatic synthesis limited to one eligible batch per 24 h. Requires a separate queue and cadence. | Follow the existing Python + SQLite single-worker pattern. One bounded due queue and independent database. |
| API and reuse | Add a direct-loopback route on the existing host (54110). Available to all, shares a dashboard process. | Add routes on 54112. Separate evidence permissions and prevent project context from reaching public adapters. | Same GETs for all clients. No database sharing, mandatory client dependency or callbacks. |
| Deployment and maintenance | Fewest moving parts. Collector updates restart home monitoring and share SQL availability. | No new process. Public parsing and private catalog changes share releases, worker contention and failure modes. | Additional packaging, backup, readiness and schema ownership. Independent upgrades and failure isolation. |
| Cost accounting | New dedicated AI ledger and credential needed. | Existing reservations are useful precedent. A sublimit in the existing $10 pilot would compete with local jobs. | Dedicated key, ledger and $5 ceiling. No charge to Intelligence or Art for producing snapshots. |

Evidence and reuse points

- [HomeOps startup](../src/HomeOps.Api/Program.cs), [collector](../src/HomeOps.Api/Operations/OperationsCollector.cs), [activity history](activity-history.md) and [Operations Center](OPERATIONS_CENTER.md). SQL is suitable for durable indexed history. The six-item dashboard view and local device checkpoints cannot substitute for a revision log. Follow the direct-loopback request checks from activity history.
- `BQIntelligence/README.md`, `bqintelligence/{store,web,engine}.py` under that project document or implement private state, one worker, operations, readiness and reserve-before-dispatch. Reuse conventions without importing its private schema or changing its budget.
- `bq.ps1` and `bq.services.json` already manage both hosts. Later register `bqworld` using the existing Python executable pattern, `-B -X utf8 -m bqworld serve --port <free-port>`, working directory, required files, precise command match, loopback ready URL, startup and stop timeouts. Check port availability at deployment. Use the existing credential provisioning mechanism with a dedicated allowlist entry if AI is approved.
- Normal operation from the BQ root uses `.\bq.ps1 start bqworld`, `.\bq.ps1 status bqworld -Json`, `.\bq.ps1 stop bqworld` and existing all/snapshot/restore behavior. No extra supervisor, scheduler service, framework or hard dependency from another service. The manager does not install, build or continually restart services. These commands are prospective.

## Public source verification

One-off unauthenticated HTTPS GETs on 2026-12-17 returned **200 with the indicated payload** for every endpoint in the catalog below. Checks used Python or Windows curl with certificate validation. Windows curl succeeded for NASA and Wikipedia where the Python TLS path reported expired certificates. Recheck with the deployed runtime and trust store before enabling. Never disable verification. Results are observations from one network, not uptime measurements. Dates in query strings are reproducible examples. Only substitute validated public calendar dates.

All catalog entries were free to read without a key at this volume. **Unspecified** means no numerical quota established in the referenced material. Use one in-flight request per host, honor response limits and back off. Cadences are publication patterns or data refresh rates followed by proposed polling intervals. Reliability is an engineering estimate of suitability, independent of factual certainty. URLs in the first column are the exact probes.

| Source and domain | Observed shape and time semantics | Coverage, quality and automation | Cadence, quota and reuse |
|---|---|---|---|
| [Research RSS](https://news.mit.edu/rss/research) · MIT News Office · science, engineering, materials | 50 items, GUID, link, offset pubDate, ETag and Last-Modified. Experiment date often unknown. | English, MIT-led international work. Good institutional reporting, selective and sometimes preliminary. High feed suitability. | Irregular, often weekdays / 1 h. Unspecified. [MIT terms](https://news.mit.edu/terms-of-use) allow syndication with republication conditions including byline and links. Keep factual metadata and attribution only. |
| [Computers RSS](https://news.mit.edu/rss/topic/computers) and [AI RSS](https://news.mit.edu/rss/topic/artificial-intelligence2) · MIT News Office · computing and AI | RSS title, link and pubDate. Identical lead story in both feeds, a personnel announcement. | English, MIT-centric. Reliable transport, mixed relevance. Treat as one editorial family with Research. | As published / 6 h if needed. Unspecified. Same [MIT terms](https://news.mit.edu/terms-of-use). Defer both to limit overlap. |
| [NIST News RSS](https://www.nist.gov/news-events/news/rss.xml) · US National Institute of Standards and Technology · technology, manufacturing, standards | RSS link, title, pubDate. A draft consultation appeared in the sample. Preserve draft status. | US, English. Strong for its own releases, uneven for industry developments. High automation fit. | Irregular / 6 h. Unspecified. [NIST guidance](https://www.nist.gov/nist-research-library/library-faqs) generally places federal work in the US public domain. Credit NIST and exclude third-party material. |
| [Works JSON](https://api.crossref.org/works?rows=1&filter=type:journal-article&sort=published&order=desc) · Crossref · scholarly records | DOI, indexed timestamp and partial print date. Probe returned **October 2203** for the print date. | Worldwide, multilingual publisher deposits. Strong identity, variable dates. Useful for reconciliation, poor global novelty ranking. | Ongoing deposits / defer, later daily bounded subject queries. [Public pool](https://community.crossref.org/t/updates-to-rest-api-rate-limits/14872) 5/s, concurrency 1, check headers. [Factual metadata generally CC0](https://www.crossref.org/documentation/retrieve-metadata/rest-api/rest-api-metadata-license-information/), omit abstracts. |
| [Main RSS](https://www.nasa.gov/feed/) and [Earth RSS](https://www.nasa.gov/earth/feed/) · NASA · missions, astronomy, Earth observation and wildlife | RSS links and UTC pubDate. Main included Perseverance and Geminids. Earth included Punjab fires and an egret. Publication can follow image acquisition. | US agency, global and extraterrestrial, English. Strong first-party mission information. High fit, overlap and image-heavy entries. | Multiple releases on active days / 1 h each, stagger. Unspecified. [NASA guidance](https://www.nasa.gov/nasa-brand-center/images-and-media/) supports informational use subject to exceptions. Credit NASA, omit images, logos and third-party work. |
| [M4.5+ past day GeoJSON](https://earthquake.usgs.gov/earthquakes/feed/v1.0/summary/4.5_day.geojson) · USGS Earthquake Hazards Program · geology | Eight features, ID, origin time, updated and feed generated in Unix ms, review status, Last-Modified. | Worldwide, English place labels. High, revisable measurements. Threshold excludes smaller events. | [Every minute](https://earthquake.usgs.gov/earthquakes/feed/v1.0/geojson.php) / 1 h. Unspecified. [USGS-produced data are US public domain](https://www.usgs.gov/faqs/are-usgs-reportspublications-copyrighted). Credit network. |
| [Upcoming launches JSON](https://ll.thespacedevs.com/2.3.0/launches/upcoming/?limit=5&mode=list) · The Space Devs, Launch Library 2 · space plans | UUID, status, last_updated and net (no earlier than). Two of five already completed. [Full probe](https://ll.thespacedevs.com/2.3.0/launches/upcoming/?limit=2) also exposed precision. | Worldwide, English, community aggregation. Medium, useful after status and time checks. Recheck against agency releases. | Changes as maintained / 1 h. [15/hour anonymous](https://thespacedevs.com/llapi). Free access, no clear redistribution grant established. Hold for rights review, omit descriptions and media. |
| [Moon phases JSON](https://aa.usno.navy.mil/api/moon/phases/date?date=2026-12-17&nump=4) · US Naval Observatory · astronomy | Four phase dates and times in Universal Time, no publication date. [Table](https://aa.usno.navy.mil/calculated/moon/phases?date=2026-12-01&format=p&nump=8&submit=Get+Data) agrees. | Global, English labels. High for computed instants, says nothing about local visibility. | [Computed on request](https://aa.usno.navy.mil/data/api) / weekly rolling window. Unspecified. [Public information and general use](https://aa.usno.navy.mil/faq/lawyers), cite USNO. |
| [Linked Events JSON](https://api.hel.fi/linkedevents/v1/event/?language=en&start=today&sort=-last_modified_time&page_size=10) · City of Helsinki · culture, library and museum events | IDs, localized names, start/end, last_modified_time, status. English filter can return untranslated names. [Start-sorted probe](https://api.hel.fi/linkedevents/v1/event/?language=en&start=2026-12-18&sort=start_time&page_size=10) included exhibitions dating from 2001. | Helsinki area, Finnish/Swedish/English availability varies. Good official calendar, medium completeness. Recurring sessions can dominate a page. | Organizer edits / 6 h. Unspecified. [CC BY 4.0 dataset](https://avoindata.suomi.fi/data/en_GB/dataset/linked-events-tapahtumarajapinta), credit Helsingin kaupunginkanslia, link license, mark adaptations, omit images. |
| [UN News RSS](https://news.un.org/feed/subscribe/en/news/all/rss.xml) · United Nations · society and international developments | 30 GUIDs/links with pubDate. Multiple noon timestamps, no assumption of exact event time. | Global, English edition. Reliable for UN statements, single institutional lens. Attribute claims, especially disputed counts. High technical fit. | Multiple stories on active days / 1 h. Unspecified. [RSS directory](https://www.ungeneva.org/en/news-media/rss) and [UN copyright](https://www.un.org/en/node/133488) require attention to credit and advising the UN for news use. Hold pending resolution. |
| [On this day JSON](https://en.wikipedia.org/api/rest_v1/feed/onthisday/events/12/17) · English Wikipedia contributors / Wikimedia · history | Event year plus requested month/day, related pages and Wikidata IDs. 1903 aviation entry present. Page revisions are separate from historical dates. | International, English editorial bias. Medium, excellent discovery, corroborate contentious or ambiguous facts. | Calendar changes daily, edits ongoing / daily. [Limits](https://www.mediawiki.org/wiki/Wikimedia_APIs/Rate_limits) per minute, 10 unidentified, 200 for compliant User-Agent-only bots at review. Use a compliant public bot identity. [Terms](https://foundation.wikimedia.org/wiki/Policy:Terms_of_Use/en) include attribution and share-alike for reused text, generally CC BY-SA 4.0. Use facts and page references, no copied prose. |

**First selection.** Start with MIT Research, NIST, NASA main and Earth, USGS, Helsinki, USNO and Wikipedia. Add UN News as the first society feed once the notice and rights question is resolved. Add Launch Library after separate review. Until then show society and launch coverage as missing or partial. Never silently treat the pilot as global coverage. The most useful next additions would be independent non-US research, international cultural calendars, ecology and climate series, non-English reporting and a second independent international desk. RSS and JSON already cover the pilot. Support Atom IDs and published/updated semantics when a reviewed Atom source warrants it.

**Excluded probes.** [Art Institute of Chicago](https://api.artic.edu/api/v1/exhibitions?limit=2&fields=id,title,aic_start_at,aic_end_at,updated_at) and [Library of Congress](https://www.loc.gov/item/today-in-history/december-17/?fo=json) returned 403 challenges. The [World Bank indicator probe](https://api.worldbank.org/v2/country/WLD/indicator/IT.NET.USER.ZS?format=json&mrnev=3) timed out. These are local results. Do not circumvent challenges, scrape replacement pages or rely on undocumented guesses.

## Evidence and editorial rules

Keep the reported assertion, its source and its time together. Use open domain tags with one primary tag for counting. Separate evidence status (observed, confirmed, reported, preliminary, disputed, historical) from timing (past, ongoing, announced, scheduled, predicted, postponed, cancelled, unknown). An announcement can be confirmed while its outcome remains uncertain. Record a basis for confirmation such as a primary result or independent corroboration. A reviewed magnitude can still change. Preserve disagreements as attributed alternatives. No inferred casualties, causes, consensus or emotional labels.

Select on material change, specificity, evidence, relevance to the requested dates and diversity of independent sources. Round-robin across available domains after ranking within each, normally one slot per event and two per editorial family in eight slots. Allow a documented exception for a major correction or significant development. Rotate equally ranked items deterministically by date. Include routine scientific observations and creation alongside consequential disruptions. Do not score sentiment, reward alarm words, reserve a quota for good news or fill missing domains with guesses. Show counts before and after selection, regions, languages and omissions. One source repeated by several outlets counts once.

### Normalized examples

Source values below came from the probes. Local IDs, revision numbers and rounded collection times are illustrative. Store UTC instants, original offset and precision when available. Preserve partial dates as civil dates with precision, calendar and optional zone. Never fabricate midnight or a publication time.

```json
[
  {
    "id": "e41", "revision": 101, "source": "usgs", "sourceKey": "us7000u6s0",
    "url": "https://earthquake.usgs.gov/earthquakes/eventpage/us7000u6s0",
    "domains": ["earth"], "language": "en", "evidence": "observed",
    "basis": "USGS reviewed", "timing": "past", "publishedAt": null,
    "eventStart": "2026-12-17T10:25:11.042Z", "precision": "millisecond",
    "sourceUpdatedAt": "2026-12-17T11:00:38.040Z",
    "firstSeenAt": "2026-12-17T13:00:00Z",
    "facts": {"magnitude": 4.8, "place": "167 km SSE of King Cove, Alaska"}
  },
  {
    "id": "e42", "revision": 102, "source": "ll2",
    "sourceKey": "22e117bf-041c-49d5-9d09-7b180036e143",
    "url": "https://ll.thespacedevs.com/2.3.0/launches/22e117bf-041c-49d5-9d09-7b180036e143/",
    "domains": ["space"], "language": "en", "evidence": "reported",
    "timing": "scheduled", "publishedAt": null, "eventStart": null,
    "noEarlierThan": "2026-12-18T00:36:00Z",
    "sourceUpdatedAt": "2026-12-15T00:36:06Z",
    "firstSeenAt": "2026-12-17T13:00:00Z",
    "facts": {"vehicle": "Ariane 62", "payload": "Metop-SG B1"}
  }
]
```

### Compact snapshot from the public checks

Hand-assembled **as of 2026-12-17**, including a conditional source and three NASA entries for illustration to illustrate schedule semantics. No model call. The text below is the compact consumer payload. The immediately following references belong to the same snapshot and can be resolved locally using its revision. The times of publications are not observation times.

```text
World / 2026-12-17 13:00 UTC / example r108 / partial, English-heavy
Research [M] MIT reported work on building materials grown from seaweed on Dec 17. This is a research report. The feed gives no date for the experiments.
Technology [T] On Dec 9 the US National Institute of Standards and Technology sought public comment on a draft update to its risk management framework for super intelligence. The proposal remains a draft in that announcement.
Space [N] NASA published a photograph of the Geminid meteor shower framed by winter walnut trees on Dec 17. The publication date alone does not date the meteors.
Mars [P] A Dec 16 Perseverance mission update described work by 30 scientists on two maps of a crater rim. The update appeared at 23:03 UTC, independently of when the team made the maps.
Earth [E] On Dec 16 NASA published an Aqua satellite view of fires in Punjab. The feed entry does not establish whether the fires are still burning.
Geology [G] USGS recorded a magnitude 4.8 earthquake 167 km south-southeast of King Cove, Alaska, at 10:25 UTC on Dec 17. The reviewed estimate was updated at 11:00 UTC.
Culture [H] Helsinki's calendar lists a multilingual book club for Jan 19, 2027 at 16:00 UTC. The listing changed on Dec 17. The meeting is scheduled.
History [W] On Dec 17, 1903, the Wright brothers flew the powered Wright Flyer in North Carolina. Today is the 123rd anniversary.
Launch [L] The Space Devs lists Ariane 62 carrying Metop-SG B1 for no earlier than Dec 18 at 00:36 UTC. The schedule can change.
Astronomy [U] The US Naval Observatory calculates the next full moon for Dec 24 at 01:28 Universal Time. Local viewing conditions are unknown.
Coverage gaps include international affairs and much of the world's cultural activity.
```

| Ref | Evidence link and attribution |
|---|---|
| M | [MIT News, materials research](https://news.mit.edu/2026/waste-walls-growing-buildings-out-seaweed-1217) |
| T | [NIST News, Dec 9 draft announcement](https://www.nist.gov/news-events/news/2026/12/nist-drafts-updated-super-intelligence-risk-management-framework-seeks) |
| P | [NASA, Perseverance mission update](https://science.nasa.gov/blog/perseverance-update-thirty-scientists-two-maps-one-crater-rim/) |
| N | [NASA, Geminids publication](https://science.nasa.gov/image-article/apod-2026-december-17-geminids-between-winter-walnut-trees/) |
| E | [NASA Earth Observatory, Punjab](https://science.nasa.gov/earth/earth-observatory/aqua-satellite-eyes-punjab-fires/) |
| G | [USGS, reviewed event](https://earthquake.usgs.gov/earthquakes/eventpage/us7000u6s0) |
| H | [Helsingin kaupunginkanslia, Linked Events](https://api.hel.fi/linkedevents/v1/event/helsinki:agriidivfm/), [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/), condensed and time rendered in UTC |
| W | [English Wikipedia contributors, December 17](https://en.wikipedia.org/wiki/December_17), [day feed](https://en.wikipedia.org/api/rest_v1/feed/onthisday/events/12/17) |
| L | [The Space Devs, flight record](https://ll.thespacedevs.com/2.3.0/launches/22e117bf-041c-49d5-9d09-7b180036e143/) |
| U | [USNO, dated prediction](https://aa.usno.navy.mil/api/moon/phases/date?date=2026-12-17&nump=4) |

## Persistence and collection

Use an owner-only `%LOCALAPPDATA%\BQ\World` directory, SQLite WAL, foreign keys, busy timeout, transactional migrations, one writer and short read transactions. Use SQLite online backup and test restoration before upgrades. Config is versioned locally, secrets are separate. At 200 new records/day × 90 days × 3 KiB per normalized record, base data is about 53 MiB. Allow several times that for indexes, revisions and snapshots. Measure actual growth. Start with a 512 MiB soft limit, alert, prune eligible data and suspend writes before disk exhaustion.

| Logical store | Keys and behavior |
|---|---|
| Registry and checkpoints | Immutable source ID, provider family, approved HTTPS template and parameter types, parser/version, owner, domains, language, zone, cadence, stale threshold, limits, rights evidence, permitted fields and AI eligibility. Per exact request keep validators, due time, result, last check/success/change, newest publication and failure count. |
| Evidence and versions | Unique (source ID, native key), original safe URL, attribution, rights version, bounded factual fields, evidence status, precision, publication, source update, event interval, first/last seen, content hash. Append immutable material versions. Index publication, domain/time, event range and month/day. |
| Events and memberships | Stable opaque event ID, many evidence versions, grouping rationale, confidence and reversible aliases for splits/merges. Preserve dissent and cancellations. |
| Changes and snapshots | Monotonic commit sequence with per-change ordinal, commit time, operation, before/after tags, evidence version IDs. Immutable snapshot ID, covered sequence, inputs hash, selected IDs, projection version, creation/expiry, model if any, compact and expanded text plus citation map. |
| Jobs and spend | Unique job key, lease, attempts, next due, policy and price version, reservations, actual usage and unresolved dispatches. Keep accounting independent of content pruning. |

1. On start, take the instance lock, migrate, recover leases, serve last good state, then stagger due work over five minutes. Coalesce missed periods into one fetch per source. Never replay a backlog of paid jobs. First fetch seeds a baseline, flag older entries as backfill. Graceful stop cancels HTTP, completes or rolls back transactions and releases the lock.
2. Run a due check each minute, hourly for active feeds with jitter, slower as cataloged. Send If-None-Match and/or If-Modified-Since only for the same representation. A 304 refreshes health without a new story. A malformed 200 never advances validators. Stream parse only permitted fields, discard bodies including embedded full RSS articles, never fetch linked pages or enclosures. Cap two concurrent hosts, 15 seconds per request, 2 MiB compressed and decompressed each, 100 items/page, two pages/source/run and 50 requests/hour globally including retries. Build page parameters locally. Surface truncation and gaps.
3. Prefer native ID, DOI or stable GUID, then canonical link with known tracking keys removed, finally a versioned digest of provider, normalized title and original date. Flag weak IDs for possible collisions. A changed schedule under the same ID is a revision. Compare semantic fields excluding fetch times and cosmetic changes. Commit versions, memberships, changes and checkpoint atomically. Duplicate polls and restarts are idempotent.
4. Join exact identifiers first. Otherwise suggest a group only with matching entities, compatible location and overlapping event times under domain-specific tolerances. Leave ambiguous pairs separate. A model may suggest links but cannot overwrite evidence. Missing from a rolling feed does not mean cancelled. Hide elapsed plans from upcoming, mark unconfirmed outcomes unknown, retain explicit withdrawals and invalidate misleading snapshots immediately.
5. For developments prefer actual event time, otherwise label publication time explicitly. Separate new reporting about older events from new occurrences. Updates use correction time and reference the original event. Unknown dates stay out of chronological highlights. Quarantine implausible dates by type. Changes since a cursor include newly discovered old facts with a backfill flag.
6. Retain recent evidence and changes for 90 days after material change, with recent queries still bounded by real dates. Expire snapshots after 30 days, pin their evidence until then except for required removals. Store anniversary facts by original year/month/day and calendar, refresh annually, review after two cycles, show Feb 29 only on that date by default. Keep schedules up to 180 days ahead through 30 days after end/cancellation, then retain a minimal change tombstone for cursor continuity. Recheck undated postponements weekly and retire unresolved ones after 90 days. Daily bounded pruning, configurable per rights policy. Never let repeated sightings extend retention forever.

## Read contract

Proposed direct-loopback JSON GETs under `/api/world/v1`. No read initiates network collection, model work or a state change. Compact returns short attributed facts and stable reference IDs. Expanded includes normalized evidence, original dates, safe links, status basis, conflicts and rights notices. Always return required credits or omit the affected item. Local filtering can only remove complete units. Do not mix a snapshot's text with later evidence.

| GET example | Semantics |
|---|---|
| `/snapshot?projection=compact&maxBytes=4096&domains=earth,science` | Latest shared selection, filtered and packed locally. Return fewer facts if necessary. Resolve a particular version via `/snapshots/{id}` including its reference map. |
| `/developments?from=2026-12-10T00:00:00Z&to=2026-12-17T00:00:00Z&limit=12` | Default past 48 h, maximum 90 days. Sort by effective event/publication time then ID, expose date basis and precision. |
| `/changes?afterRevision=102&limit=20` or `/changes?since=2026-12-16T00:00:00Z` | Exclusive commit watermark or commit instant, never both. Upserts, corrections, removals, merges and backfills. Match old and new domains to convey exits. |
| `/anniversaries?date=2026-12-17&limit=5` | Match civil month/day in requested date, default today UTC. Include original date and elapsed years. Missing cache is a coverage gap. |
| `/upcoming?days=14&domains=space,culture` | Default 30, maximum 180 days. Separate predicted, announced and scheduled, show windows and precision. Omit cancelled, undated and elapsed entries. |
| `/events/{id}?projection=expanded` | Group with attributed evidence and revision history, paged. Allow an exact retained evidence version via `version`. |
| `/sources` | Last check, last successful validation, newest content, next due, stale reason, gaps, rights mode and coverage counts by domain, region and language. No credentials or raw errors. |

Example abbreviated response with illustrative local fields

```json
{
  "schema": 1, "snapshotId": "s108", "contextRevision": 108,
  "latestRevision": 110, "asOf": "2026-12-17T13:00:00Z",
  "generatedAt": "2026-12-17T13:01:00Z", "mode": "rules",
  "freshness": {"state": "partial", "lastValidatedAt": "2026-12-17T13:00:00Z"},
  "coverage": {"requested": ["earth"], "available": 8, "selected": 1, "gaps": ["below M4.5"]},
  "items": [{"id": "e41", "time": "2026-12-17T10:25:11.042Z", "basis": "event",
             "status": "observed", "text": "USGS recorded M4.8 southeast of King Cove.", "refs": ["G"]}],
  "references": {"G": {"source": "USGS", "event": "e41", "version": 101}},
  "truncated": true, "nextCursor": null
}
```

- UTC windows are half-open [from, to). Reject unknown or duplicate parameters, invalid ranges, over eight tags, limits outside 1–50 (default 10) and byte budgets outside 1,024–65,536 (default 8,192). Count the entire serialized UTF-8 response including metadata. Never split text or strip uncertainty to fit. Return 422 if the minimum envelope cannot fit. Snapshot omission is explicit, use developments for exhaustive paging.
- Freeze a high watermark on page one. Opaque authenticated cursors bind filters, sort key, sequence/ordinal and watermark. Advance the consumer watermark only after the final page. Prefer revisions over timestamps for ties. Reject expired history with 410 and a rebaseline link. Use 400 for malformed requests, 404 for unknown IDs, 429 for per-client limits and 503 with retry guidance on cold start with no usable data. A successful empty window is 200 with coverage. ETags cover projection, freshness and content, including clock-driven expiry.
- Bind loopback only, validate peer and Host, reject forwarding headers and foreign origins, disable cross-origin access. Bound query time and concurrency, e.g. 1 s and four readers. Loopback assumes a trusted local machine. Use separate read credentials if unrelated local principals can connect. Any future remote access needs a separate authenticated gateway decision.

## Shared synthesis and costs

**Start with rules.** At each material change or date boundary rebuild a cheap attributed selection. After a baseline evaluation, consider one shared low-effort summarizer. At most once per rolling six hours, including manual attempts, consider up to 40 rights-cleared candidates. Use an input digest excluding poll timestamps. Skip unchanged batches, fewer than three material updates across two domains unless there is a significant correction, insufficient evidence, missing key or unavailable budget. Never delay a cancellation or correction for the model. Invalidate affected lines immediately and use rules.

Provide only bounded public fact fields with opaque evidence IDs. Ask for grouped factual sentences and evidence IDs under a strict schema. No tools, browsing, memory, private context or external links generated by the model. Check IDs against the supplied versions, numbers, dates, status and length against evidence. Reject unsupported combinations and changes of certainty. Prefer templates for measurements, forecasts and contested claims. These checks cannot prove entailment. Audit samples against originals and fall back to rules on any doubt. Commit one immutable validated result, derive both sizes locally, retire on material contradiction or expiry. Test whether the model adds value by comparing duplication, attribution, missed corrections and domain coverage on the same captured metadata.

### Monthly estimate in USD

[OpenAI standard text pricing](https://developers.openai.com/api/docs/pricing) at review, uncached short context, no tools, discounts, surcharges or taxes. Allow 40 × 200 input tokens plus 2,000 for instructions, schema and prior public context. Budget 1,500 billable output tokens including reasoning. Four calls per day is a ceiling, two a planning scenario.

| Model | Input / output per million | Per call | 60 calls | 120 calls | 124 calls |
|---|---:|---:|---:|---:|---:|
| Rules only | 0 / 0 | $0 | $0 | $0 | $0 |
| GPT-6 Luna | $0.10 / $0.50 | $0.00175 | $0.105 | $0.21 | $0.217 |
| GPT-6.1 Terra | $1 / $5 | $0.0175 | $1.05 | $2.10 | $2.17 |

Trial Luna first if enabled. Terra is a quality comparison, never an automatic paid retry. At hard ceilings of 16,000 input and 2,000 output, Terra costs $0.026 per attempt or $3.224 for 124. Existing hardware and free feeds imply no new hosting subscription. Power, storage and operator time remain unpriced.

Reserve in integer microdollars transactionally **before dispatch**, using a conservative input bound including framing and the full output cap. Reject calls over $0.04, spent plus outstanding plus proposed over $5 per UTC calendar month, stale or unknown pricing, or unverified model availability. Recheck account prices and applicable premiums before enabling. Use a separate project key and owner-only protected credential. Reconcile actual usage, keep ambiguous dispatches reserved in their original month until reconciled, never auto-retry them. Alert at 80% and stop paid work at the cap. No rollover. Fail closed on ledger errors. Collection and cached reads remain available.

### BQArt fit, for a later opt-in only

The supplied Hybrid Director-v3 configuration uses persistent memory, GPT-5.4 mini low effort and GPT Image 2.6 Flare every two hours. `BQArt/docs/phase-2.5-environmental-activity.md` records 45,566 non-image bytes. **48,000 − 45,566 = 2,434 bytes** of normal headroom. The 64,000 hard maximum is not a target.

- Explore 500–1,000 tokens, starting near 500. At roughly four English bytes/token this means 2,000–4,000 bytes before wrapping. The upper end generally exceeds this preview. The worked ASCII block above, without trailing newline, measures **1,756 bytes**, **1,779** as minified JSON with a single `world` field including escaped newlines. That leaves 655 bytes before further framing. This is a byte measurement, not a tokenizer measurement.
- Fetch the read envelope locally. Keep full references and licensing metadata in the audit record, include required attribution in the projection or omit the item. Start with at most 2,000 incremental serialized bytes including IDs, delimiters and trust labels. Count the final director request with its actual serializer. Drop whole lower-ranked items first, then omit World Context if needed. Do not displace artistic memory, raise limits or block generation. Prefer a few changed items over routinely sending the entire example. No artistic advice or depiction instructions.
- At [GPT-5.4 mini input pricing](https://developers.openai.com/api/docs/models/gpt-5.4-mini) of $0.75/M, 360 requests × 500–1,000 extra tokens cost **$0.135–$0.27** uncached per 30 days. With unchanged output and rendering, $14.46–$18.24 becomes about **$14.60–$18.51** against $20. This is separate from shared synthesis and excludes any change in output, retry behavior or reservation pressure. Verify with a future offline preview before integration.

## Operations, trust and recovery

- **Freshness.** Track last attempt, last valid response (including 304), latest publication, observation time and snapshot age separately. Mark transport stale after three missed intervals. Flag a quiet publisher separately using its normal cadence. Show stale sources on every affected result. After 12 hours without a valid synthesis use current rules if available. A quiet but validated feed needs no new synthesis. Suppress stale schedules from compact results, never imply that silence means nothing happened. Preserve dated history through outages.
- **Failures.** Each adapter has independent cancellation, parse validation and backoff with jitter (5 min, 15 min, 1 h, then up to 24 h). Honor longer Retry-After. Pause on repeated schema, certificate or authorization failures and request owner inspection. Keep last good data, never overwrite with an error page. Record missed rolling windows explicitly, especially USGS after 24 hours down. Do not fetch unlimited catch-up pages.
- **Observation.** `/health` checks process responsiveness. `/ready` checks schema, database and worker heartbeat independently of upstream availability. A local inspection page shows per-source health, accepted/rejected counts, lag, group evidence, exclusions, latest revisions, spend and reservations. Rotate size-limited structured logs with source ID, safe error class, status, duration, bytes and counts only. Avoid payloads, query strings, local paths and secrets.
- **Manual control.** Separate owner-only operations surface, authenticated POST with origin and CSRF checks. Queue refresh by configured source ID only, coalesce concurrent jobs, honor the same quotas and cooldowns. Offer pause and deterministic rebuild. Manual synthesis, if enabled, obeys the same timing and ledger. No arbitrary URL, prompt or consumer refresh route.
- **Network isolation.** Only reviewed HTTPS host, port, path and typed query templates. Reject credentials, IP literals, ambiguous encodings and redirects. Validate all resolved IPv4/IPv6 addresses, including mapped addresses, block non-public ranges and metadata services, pin the validated destination through connection while checking TLS for the original hostname. Use an outbound firewall where available. No ambient credentials, cookies, proxy inheritance or referrers. Treat source links as display-only validated HTTPS references. Never dereference embedded URLs, pagination links or XML resources. See [OWASP SSRF guidance](https://cheatsheetseries.owasp.org/cheatsheets/Server_Side_Request_Forgery_Prevention_Cheat_Sheet.html).
- **Parsing and AI boundary.** Reject unexpected types, decompression excess, invalid Unicode, extreme nesting, DTDs, external entities and malformed dates. Bound field length, remove active markup and misleading controls, escape output for its destination. Treat every string, including model output, as untrusted data in a separate typed block, never a trusted instruction. Reject suspicious directives, but rely on capability isolation even if filtering fails. Consumers must enforce the same separation. No tool execution, configuration changes or access to local evidence. See [OWASP prompt injection guidance](https://cheatsheetseries.owasp.org/cheatsheets/LLM_Prompt_Injection_Prevention_Cheat_Sheet.html).
- **Privacy and rights.** Public endpoints receive only fixed public requests, public dates and an approved generic client identity. No personal contact details, consumer queries, home coordinates, projects, user data or observations. Use a public information page for bot identification where required or leave that feed disabled. Only the synthesis client receives its own credential. Do not pass publisher text, user details or third-party media to a model. Keep a field-level rights decision for storage, display, external processing and attribution. Unknown permission defaults to exclusion from that use. Reassess terms periodically and support purge of derived snapshots and evidence on withdrawal. Public access alone does not establish reuse rights.

## Incremental plan and owner decisions

1. **Approve the boundary.** Confirm C and the existing BQ manager, loopback trust assumption, owner-only state, 90-day history and UTC calendar. Decide whether Stockholm civil dates should instead drive anniversaries. Approve the limited initial geography and language, rights matrix and whether to pursue UN notice and launch terms. No notification has been sent.
2. **Offline pilot.** Build parser fixtures from permitted minimal facts and synthetic failures. Prove deduplication, corrections, partial dates, leap days, stale schedules, hostile input, byte limits, cursor continuity, restart and retention. Verify TLS and feed terms on the chosen host. No paid processing.
3. **Managed read-only pilot.** After deployment approval, register through BQ, enable reviewed feeds gradually, inspect a week of coverage and failure counts, and test stop/restore, backup recovery and disconnected clients. Require every selected assertion to resolve to retained evidence. Publish coverage gaps before expanding sources.
4. **Optional synthesis.** Owner decides whether public fact fields may leave the machine for inference and whether to authorize a dedicated $5/month ceiling. Compare a bounded sample with rules, test unknown outcomes and budget exhaustion, retain rules alone if quality does not improve.
5. **Independent consumer trials.** Validate incremental reads with a test client. Separately approve any Resident, Intelligence, ProjectSim or BQArt changes. For Art, compare actual serialized previews and reservation headroom first. No consumer should require World Context to run.

**Review boundary.** This report proposes interfaces and operating defaults. No service, registry, credential, database, consumer or scheduled task was changed. No paid inference or continuous monitoring was performed.
