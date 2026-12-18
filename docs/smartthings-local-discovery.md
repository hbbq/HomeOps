# SmartThings local discovery

18 December 2026 · HomeOps · Owner review · All times UTC unless marked CET

**Live telemetry works on the existing hub.** A standalone .NET 10 client received 23.42 °C and active motion from the office sensor over HTTPS on the LAN while the HomeOps cloud integration remained offline. The device UUID matched HomeOps device 8, points 17 and 1006. No paid API request was needed to receive the events.

**Two limits prevent a production cutover.** The hub required authentication and the working token came from a SmartThings CLI account session. A deliberately missed temperature event was not replayed. A collector can observe changes while connected, but cannot promise current state after startup or an outage.

## What failed

HomeOps uses an OAuth API Access App. Every 30 seconds it requests the device inventory, then full status per device and contact history where applicable. The [source](../src/HomeOps.Api/Acquisition/SmartThingsMeasurementSource.cs) stops the cycle if inventory fails. The [health monitor](../src/HomeOps.Api/Acquisition/AcquisitionHealthMonitor.cs) categorizes HTTP 402 as `upstream-unavailable`.

- Last successful poll was 08:29:29 UTC (09:29:29 CET). Last raw SmartThings observation was 08:28:09. The later exposed motion timestamp reflects the hold timer.
- SQL showed a successful token update at 08:30:00, expiry the next day and no reauthorization flag. The integration went offline at 08:30:04. A live .NET HTTP trace at 09:16:21 captured **402 Payment Required** on the SmartThings request. Polls continued failing during local testing. The independent weather integration remained online.
- [Samsung's error guide](https://developer.smartthings.com/docs/service-integrations/troubleshoot) associates 402 with plan eligibility, billing or exhausted usage and advises pausing repeated calls. The owner's Swedish subscription constraint is consistent with the [December access transition](https://blog.smartthings.com/smartthings-updates/smartthings-api-additional-details-for-developers-and-business-partners/). The status code alone cannot identify the account-specific reason. No billing change, reauthorization of HomeOps or polling change was attempted.

## Installation and identity

Official CLI 2.1.2 inventory identified **SmartThings v3 Hub**, hardware type V3_HUB, hardware ID 001F, firmware **000.063.00007**, Zigbee firmware 6.2.10. A local SSDP query yielded four responders without a usable hub match. A targeted check for the Edge service found one endpoint. Its private IPv4 address matched the CLI hub record. The address, radio addresses, full identifiers, certificates and credentials are omitted. The owner can recover the address from the hub record's `hub.hubData.localIP`.

The CLI's separate online inventory lookup was used for metadata. All **10** HomeOps SmartThings devices matched by full UUID, reported Zigbee, referenced this hub and reported local execution. SQL contained **24 points and 100,045 raw rows**. The first eight UUID characters below are for recognition only. The numeric IDs are existing SQL keys. Model families are from inventory. Individual manufacturer model numbers were absent from the returned Zigbee records.

| Device | UUID prefix | Label | Family | Temperature point | Battery point | Other point |
|---:|---|---|---|---:|---:|---|
| 3 | 33cf2c61 | Garage | Motion Sensor | 8 | 9 | Motion 1002 |
| 4 | 697e9ca5 | TV-rum | Motion Sensor | 10 | 11 | Motion 1003 |
| 5 | 678727a3 | Entre | Multipurpose Sensor | 12 | 13 | Contact 1004 |
| 6 | cbfed424 | Element Garage | SmartThings Outlet | — | — | Power 14 |
| 7 | 3e21b441 | TStuga | Multipurpose Sensor | 15 | 16 | Contact 1005 |
| 8 | d066aa3e | Kontor | Motion Sensor | 17 | 18 | Motion 1006 |
| 9 | 30ca6fcb | Element Dusch | SmartThings Outlet | — | — | Power 19 |
| 10 | cfa905d7 | Vardagsrum | Multipurpose Sensor | 20 | 21 | Contact 1007 |
| 11 | fc6cda0d | Outlet TV-rum | SmartThings Outlet | — | — | Power 22 |
| 12 | 5d66af1b | Dusch | Motion Sensor | 23 | 24 | Motion 1008 |

The three installed driver families are Zigbee Motion Sensor (d620900d), Zigbee Contact (408981c2) and Zigbee Switch (f2e891c6). Multipurpose sensors also advertise three-axis and acceleration. Outlets advertise switch and power. All ten advertise refresh and firmware update. None advertises humidity or energy. Other account entries were a LAN air conditioner, seven VIPER cloud switches and a virtual switch. They have no existing SmartThings points here.

History is change-based. Each outlet has just one power row. Garage motion and temperature last changed December 13 and shower motion and temperature October 3. These predate the 402. Silence alone cannot distinguish unchanged values from a device problem.

## Wire protocol and authentication

The [CLI logcat source](https://github.com/SmartThingsCommunity/smartthings-cli/blob/main/src/commands/edge/drivers/logcat.ts), [certificate handling](https://github.com/SmartThingsCommunity/smartthings-cli/blob/main/src/lib/command/util/hub-drivers.ts) and [formatter](https://github.com/SmartThingsCommunity/smartthings-cli/blob/main/src/lib/live-logging.ts) explain the observed behavior. [Samsung describes Edge live logging](https://developer.smartthings.com/docs/devices/hub-connected/edge-architecture) as a debugging facility.

1. With no hub address, the CLI selects a hub and looks up its local IP. Supplying `smartthings edge:drivers:logcat --all --hub-address <private-ip>` skips that lookup. Authentication still runs. This session required CLI login because its earlier token had expired. The certificate fingerprint matched a separate TLS handshake before CLI trust was accepted. The CLI stored that trust in its local known-hubs file.
2. The hub negotiated TLS 1.3 on TCP 9495. Anonymous GETs to both `/drivers` and `/drivers/logs` returned **401** with an authentication-required error. With the CLI session bearer both returned **200**. The former listed 15 installed drivers. The latter served `text/event-stream` (Server-Sent Events). No WebSocket or polling loop is needed. The CLI supports `?driver_id=<uuid>` for one driver. Omitting it yielded multiple drivers concurrently. Log-level filtering occurs client-side.
3. The [isolated probe](../tools/SmartThingsLocalProbe/Program.cs) uses HttpClient and SseParser, pins the SHA-256 leaf certificate before sending a bearer, disables proxies and redirects, and accepts a bounded run time. It uses no CLI process, cloud HTTP requests, database library or token renewal. The experiment supplied the current CLI access token and a read-only SQL identity map by redirected input. The account session had approximately 24 hours of validity. Do not copy the CLI token store into a service or assume unattended renewal rights.
4. The hub reports local API availability and 604800 seconds of offline JWK retention. That metadata does not establish token lifetime, offline authorization or an accessible device-state API. WAN disconnection, token expiry during an open stream and an independent credential issuer were not tested. No credential-free access was demonstrated.

## Evidence from the LAN

| UTC | Receiver | HomeOps device / point | Observed value |
|---|---|---|---|
| 09:51:09.550 | CLI | 8 / 1006 | motion active |
| 09:51:24.778 | CLI | 8 / 1006 | motion inactive |
| 09:52:08.702 | CLI | 7 / 1005 | contact closed |
| 09:52:28.159 | CLI | 5 / 12 | 18.03 °C |
| 09:53:21.812 | CLI and .NET | 9 / unmapped switch | off, no wattage inferred |
| 09:53:53.290 | CLI and .NET | 7 / 15 | 19.63 °C |
| 09:54:26.299 | CLI during .NET gap | 10 / 20 | 19.34 °C |
| 09:54:54.869 | CLI and .NET | 8 / 17 | 23.42 °C |
| 09:55:07.249 and .296 | CLI and .NET | 8 / 1006 | two active reports 47 ms apart |
| 09:55:16.920 | CLI and .NET | 4 / 10 | 24.82 °C |
| 09:55:36.767 | revised .NET | 5 / 1004 | contact closed |
| 09:57:11.370 | CLI and revised .NET | 7 / 1005 | contact closed |
| 09:57:31.360 | CLI and revised .NET | 5 / 12 | 18.01 °C |

No battery, wattage, humidity, energy, acceleration or three-axis reading was observed during this capture. Only temperature, motion, contact state and switch state were verified. No physical contact transition was induced.

The JSON log envelope contains timestamp, driver name, level and a text message. Representative message with identifier removed:

```text
hub emitting event <uuid>: {"component_id":"main","capability_id":"temperatureMeasurement","attribute_id":"temperature","state":{"value":23.42,"unit":"C"}}
```

The contact driver also emitted `<ZigbeeDevice: <uuid> [short-address] (label)> emitting event: {…}`. The first parser missed this variant. The revised parser captured it while the earlier reader skipped it. It also distinguishes a seven-character CONTROL_EVENT from data. A closed report establishes state, not the time of a physical transition. Raw radio frames, debug lines and repeated reports are not independent measurements.

## Continuity and cost

The CLI ran continuously across two separate .NET sessions. Session one ended at 09:54:23.032 and session two opened at 09:54:44.121. The living-room measurement in between never arrived on reconnect. Neither connection produced an inventory snapshot or nonempty SSE event IDs. Authenticated GETs to `/devices` and `/v1/devices` on the same local listener both returned 404. This is evidence against relying on automatic replay or these paths, not proof that every firmware lacks a state interface.

| Reader | Seconds | SSE frames | Parsed emits | UTF-8 data bytes | Event IDs |
|---|---:|---:|---:|---:|---:|
| Initial | 110 | 14 | 2 | 3,708 | 0 |
| Reconnected | 100 | 38 | 8 | 10,557 | 0 |
| Revised parser, overlapping | 150 | 55 | 13 | 15,723 | 0 |

The revised run had one control frame, 40 motion-driver messages, 14 contact-driver messages and zero parse errors. The CLI and two direct clients overlapped for about 68 seconds. Counts across readers are not unique events. The CLI was stopped after roughly seven minutes and all bounded readers exited.

Both early runs counted one unparsed frame apiece, consistent with the control frame identified on the revised connection. Payload rates varied from 34 to 106 bytes/s in those windows, excluding TLS, HTTP and SSE framing. Client-side filtering reduces processing and storage only. Hub CPU, radio load and peak traffic were not measured. The test lasted minutes, with no unsolicited disconnect observed. Multi-day stability remains unknown.

## Other approaches

| Candidate | Evidence and decision |
|---|---|
| Community WebSocket | [smartthings-go source](https://github.com/tj-smith47/smartthings-go/blob/v1.0.7/hublocal.go) proposes a local bearer, port 39500, `ws://<hub>:39500/events` and subscriptions. This hub refused TCP before the WebSocket handshake. No credential was sent. No working local token flow or implementation on this firmware was established. |
| CLI inventory or status | A CLI cloud inventory read succeeded with its separate session. [Status queries](https://developer.smartthings.com/docs/service-integrations/query-and-list-devices) use the cloud. They cannot establish local operation, and CLI credentials are for development. |
| Edge LAN sockets or forwarding | [Edge LAN documentation](https://developer.smartthings.com/docs/devices/hub-connected/lan/) describes drivers communicating with network devices. It does not provide an external subscription to existing Zigbee state. Adding a forwarding driver, changing routines or moving devices is outside the experiment. No installed forwarding path was identified. |
| Direct sensor access | All mapped devices are Zigbee children. No per-sensor IP interface was identified. A second coordinator or changing pairings violates the constraints. The separate LAN appliance cannot supply those sensors' state. |

## Recommendation for owner review

Approve only a **read-only shadow trial** if a permitted, renewable authentication mechanism can be established. Confirm with Samsung whether an unattended local log consumer is supported and what credentials it may use. A native client is technically viable with a valid token. Treat reliance on the CLI's private credential cache or parsing debug text as an unresolved maintenance risk. Separately consider pausing the failing cloud source while 402 persists.

1. Run 24–72 hours in isolation across expiry, recording counters and sanitized structured events. Confirm battery, power, actual open/close transitions, quiet devices and driver-specific formats. Test certificate rotation and token expiry handling without touching the hub configuration. Compare a continuous reader to controlled reconnects. Require a recovery plan for gaps before relying on occupancy or contact history.
2. Maintain source `smartthings`, full `SourceDeviceId` and exact `component/capability/attribute` key. Match existing points only. Never join on label, radio short address or UUID prefix. Preserve UTC event and receipt times separately. Keep unknown mappings out of production. Switch off is not a power reading.
3. Normalize active/open to 1 and inactive/closed to 0. Keep raw value-change history, configured 180-second motion hold and 0.5 °C temperature deadband. Distinguish repeated active observations from replay. Retain the prior value as stale after reconnect until reconfirmed. Never fabricate missing transitions or overwrite existing contact-history maxima from a repeated closed state.
4. Track stream health separately from per-point freshness. Bound buffers, back off reconnects with jitter and stop on authorization or pin failure. Alert on unknown formats. Keep raw logs out of normal storage because they include device labels and radio metadata.

## Reproducing the bounded collector

Build `dotnet build tools/SmartThingsLocalProbe` at the repository root. Invoke the resulting DLL with three arguments, the verified private hub IPv4, its independently verified leaf certificate SHA-256 digest (64 hex characters without separators), and duration in seconds (1–1800). Redirect standard input from a trusted process. Supply a bearer on the first line and optional `<full-uuid> <numeric-device-id>` lines, then close input. A blank token tests anonymous access. Device 0 means no match. Never put tokens on the command line, in the repository or in reports. The utility reports potentially sensitive device activity to its local console. It does not write logs, run migrations, refresh credentials or start HomeOps.

The probe is outside the solution. The regular solution build encountered the running API executable lock. Building with a separate artifacts path succeeded and 52 existing SmartThings and acquisition-health tests passed. These tests cover existing behavior. The probe was checked against live traffic. No production integration, database rows, hub settings, drivers, pairings or routines were changed by this experiment.
