# Operations Center physical display implementation

HomeOps owns the display configuration, cached dashboard data and operational policy. The first deployment uses the existing Overview C2 composition on the office Chromecast and Andersson TV. Device and sensor identities belong in installation configuration. The profile registry selects a presentation route, its required assets and its data projection independently of the network transport. See the [accepted hardware investigation](../../../investigations/operations-center/chromecast-display/RESULTS.md).

## Phase 1 — Display delivery

- Add an opt-in, dedicated HTTP listener bound to one configured LAN address. Keep its request pipeline isolated from the HomeOps API. Require the exact receiver socket address and HTTP Host. Allow only the registered profile page, assets, reduced JSON feeds and bounded same-origin heartbeat. Read the cache in process, without a proxy or additional source collection.
- Reuse the C2 layout and modules. Apply Chrome 90 shims and targeted CSS fallbacks on the receiver only. Fit the existing 1920 × 1080 layout inside the receiver viewport. Track clock advancement after a real render, widget failures, clipping measurements, and independent Overview and Claude feed freshness.
- Accept once regression tests cover route, method, peer, host and heartbeat validation, data minimization, freshness expiry and desktop behavior. On the provisioned Chromecast, open the delivery URL in a temporary owned session and confirm the clock, widgets and viewport on the TV. Record production-path evidence separately from the original proof of concept. Stop at this phase boundary for owner review.

## Phase 2 — Display Controller

- Use a small HomeOps-owned helper around the verified PyChromecast transport. Keep HomeOps in charge of desired behavior and supervision. Reuse its process lifecycle and bounded, typed IPC. Discover using mDNS, verify the configured stable identity and confirm that the discovered endpoint matches the configured delivery peer before launching.
- Use the verified DashCast app and namespace with forced navigation. Bind ownership to the exact Cast session ID and fresh document evidence for the launch. Recheck ownership before an exact-session stop. Leave other apps and ambiguous sessions alone, including after a HomeOps restart.
- Treat fresh render and feed evidence as healthy. On an unexpected exit or stale owned session, allow a grace period, then use capped retries with cooldown and backoff. Separate a failed feed from a failed receiver and avoid repeated relaunches during a data outage.
- Accept once an isolated smoke test launches from idle, a targeted failure recovers to a fresh document within the retry budget, a healthy session stays stable, and another app is left alone. Exercise helper exit and reconnection without touching neighboring BQ services.

## Phase 3 — Power Controller

- Put power commands behind a replaceable provider. A fresh local Cast launch wakes the TV and selects its HDMI input. A repeat launch on an existing session does not wake this setup. Use the verified English Google Assistant off request with the configured target and supported locale.
- Reuse Desktop OAuth with PKCE and Windows CurrentUser DPAPI, provisioning outside the repository under the display helper's Windows account. Refresh unattended, preserve refresh rotation atomically and distinguish reauthorization, service rejection, timeout and completion. Keep Assistant response content and credentials out of status and logs.
- Expose desired power, inferred state with evidence and actual power as separate fields. Actual power stays unknown without independent readback. A live Cast session, moving clock, missing Cast fields or successful Assistant RPC cannot confirm TV power.
- Accept once supervised invocations observe a physical wake and off, a fresh process refreshes silently, and failure cases leave actionable redacted diagnostics. Assistant is an experimental internet-dependent capability. OAuth grant longevity beyond the initial tests remains unverified. Collect evidence during normal use and keep the provider independently disableable.

## Phase 4 — Presence Policy

- Reuse SmartThings acquisition and its per-point confirmation timestamps. Resolve the office sensor by configured source, stable device ID and component key. Check whether provider event history or polling is needed to distinguish successive motion events. The stabilized public value alone can collapse successive events. Measure detection latency against the existing SmartThings poll cadence.
- Request activation immediately when motion reaches HomeOps. In Auto use one cancellable deadline at the latest accepted motion time plus a configurable 30 minutes. Extend it for each new event, guard against duplicate or out-of-order observations and suppress recovery during intentional inactivity. Treat missing or stale input as unknown and suspend automatic off until fresh evidence returns. Defer automation while an unrelated session or unclear ownership makes a power transition unsafe.
- Keep Auto, Always On, Always Off and manual hold/resume in the policy layer. Serialize transitions. If motion arrives during off, cancel when possible and reconcile to the latest desired state after the request settles, issuing at most one fresh wake when needed.
- Accept once deterministic policy tests cover deadlines, overlapping commands, restart, stale input and overrides. Confirm the office sensor wakes the display and a short configured test delay turns it off. Collect evidence with the 30-minute delay during use.

## Phase 5 — Display Management

- Add administration on the existing trusted HomeOps management boundary. Manage receiver configuration and profile selection, modes and manual actions. Include sensor freshness, next transition, Cast ownership, rendering and feed state, power command outcomes and authentication state. Retain a bounded history of transitions and recovery attempts.
- Accept once configuration and controls work through the management UI and API, inputs are validated, permissions are enforced and rollback is exercised. Keep administration off the receiver listener.

## Phase 6 — Dedicated profile

Developer Overview implements the owner's 1920 × 1080 layout for viewing AI capacity, API cost and development activity from a distance. Accept the first iteration after review on the 22-inch TV. Keep desktop C2 available as a separate profile.

The Developer Overview topbar reads the cached Codex Monitor counts from its regular display feed. A main session is active while its own thread or one of its spawned agents has an active turn. Active subagents include agents waiting within an active turn. The yellow hand counts distinct main sessions with at least one thread waiting for user input or approval. Waiting on another agent contributes only to active agents. Codex 0.174 handles skipped asynchronous questions inside the CLI, so the feed has no reliable pending count for those questions.

Counts apply to the observed local daemon and its known thread identities. Partial observations expose confirmed positive counts. Zero appears only with complete coverage of the observed scope, and a dash represents an unknown count. The feed carries counts and observation times without any thread details.

## Phase 1 setup and rollback

By default the display listener is disabled. Configure the following under `PhysicalDisplay` through the usual HomeOps host configuration. These addresses are the example installation from the investigation. Use distinct private IPv4 addresses for the listener and receiver. Confirm the current LAN interface and reserve the receiver address before enabling it.

```json
{
  "PhysicalDisplay": {
    "Enabled": true,
    "ListenAddress": "192.168.1.25",
    "Port": 54119,
    "ReceiverAddress": "192.168.1.33",
    "Profile": "overview-c2"
  }
}
```

Allow inbound TCP on the display port only from the reserved receiver address on the private network. Keep the port out of public ingress and port forwarding. The LAN transport uses HTTP and its address restriction is network-level evidence. The receiver receives a minimized presentation feed, which still contains data intended to appear on the screen.

Deploy HomeOps using the [existing BQ procedure](../OPERATIONS_CENTER.md#bq-operation). The Cast URL is `http://<listen-address>:<port>/display`. Use a temporary, operator-owned Cast session for the Phase 1 smoke test. Verify all C2 panels and the advancing clock, then check `GET /api/operations/physical-display` directly on the HomeOps loopback origin. Inspect listener state, last rendered document, logical dimensions, failed widgets and both feed states. A render report ages to stale after 20 seconds and each feed after 35 seconds. Fresh HTTP feeds indicate successful delivery from the cache. Individual source statuses continue to reflect stale, disabled or unavailable source data. The physical HDMI timing, overscan and distance readability are best checked on the TV.

To roll back, remove or disable `PhysicalDisplay`, restart HomeOps through the same procedure and remove any display-only firewall rule. Retire only the operator-owned test session. Record heartbeat gaps, feed failures and later recovery outcomes during normal operation. No overnight or multi-day run is a blocking gate.


### Verification on Kontor

On 2 December 2026 at 19:45–19:46 CET, a temporary host ran the production gateway and C2 assets against a fixture cache. The verified Kontor Chromecast 3 rendered all 10 panels and sent three advancing-clock heartbeats from the same document. It reported a 1920 × 1080 layout, a document height of 1080 and zero failed widgets. Overview and Claude both polled successfully. Claude collection was intentionally disabled in the fixture, and the feed reported that state. The gateway rejected requests from the BQ host's LAN address, including a request carrying the receiver address in a forwarding header.

The smoke test stopped its owned Cast session and closed the temporary listener. The existing HomeOps loopback C2 returned HTTP 200 after cleanup. This run verified rendering and feed delivery on the receiver. Physical overscan and viewing-distance readability remain visual checks for the TV. The original investigation records the Chrome 90 version and the owner-observed TV result.

The isolated solution build and all 323 .NET tests passed. All 62 JavaScript tests passed.


## Phase 2 operation

Install the helper's pinned dependencies in an isolated Python 3.11 environment on the HomeOps host. HomeOps packages the helper with its application and starts it under the same account. BQ continues to supervise `homeops` as one service.

```powershell
Set-Location D:\SC\BQ\HomeOps
python -m venv .\tools\PhysicalDisplayCast\.venv
.\tools\PhysicalDisplayCast\.venv\Scripts\python.exe -m pip install -r .\tools\PhysicalDisplayCast\requirements.txt
```

Set `PhysicalDisplay:Controller` alongside the Phase 1 settings in the HomeOps host configuration. Set `PythonPath` to the absolute path of the environment's interpreter, `ReceiverId` to the verified Cast UUID and `ReceiverName` to the verified name. Enable both delivery and controller. The BQ Development profile can use the service owner's HomeOps User Secrets for these host-specific settings.

```json
{
  "PhysicalDisplay": {
    "Enabled": true,
    "ListenAddress": "192.168.1.25",
    "Port": 54119,
    "ReceiverAddress": "192.168.1.33",
    "Profile": "overview-c2",
    "Controller": {
      "Enabled": true,
      "PythonPath": "D:/SC/BQ/HomeOps/tools/PhysicalDisplayCast/.venv/Scripts/python.exe",
      "ReceiverId": "7afbb6a3-152a-75b6-9f21-f0b36ae54ad9",
      "ReceiverName": "Kontor"
    }
  }
}
```

HomeOps discovers the configured UUID on the listener's LAN interface, checks the advertised peer and checks the receiver identity at that address before using Cast. Reserve the receiver's address. A changed address or name requires a configuration update and HomeOps restart. Diagnostic outcomes include `not-discovered`, `peer-mismatch`, `identity-mismatch`, `dependency-error` and helper timeouts or exits.

Use the existing BQ snapshot, stop, build and restore procedure for HomeOps. Read the status directly on its management origin.

```powershell
$display = "http://127.0.0.1:54110/api/operations/physical-display"
Invoke-RestMethod $display | ConvertTo-Json -Depth 8
```

The status shows render and separate feed evidence alongside the observed Cast app and session, ownership, the retry deadline and most recent command outcome, and helper PID and generation. Useful states include the following.

| State | Meaning |
| --- | --- |
| `healthy` | Exact owned session with a current render and both HTTP feeds. HomeOps leaves the session running. |
| `data-unavailable` | Feed delivery is stale or the local cache projection cannot be served. HomeOps waits for data. A disabled Claude collector still returns its normal HTTP envelope. |
| `render-degraded` | A fresh document reported widget failures or clipping. Review its render report. |
| `busy` / `ambiguous` | An unrelated app, unowned DashCast session or unclear ownership. HomeOps waits for the receiver to become idle. |
| `receiver-grace` / `backoff` | HomeOps is waiting before another observation or recovery. |
| `retry-exhausted` | The automatic retry budget was used. Resolve the cause and use pause then resume to clear the budget. |
| `paused` | An operator hold is active for this HomeOps process. |

HomeOps allows eight seconds of grace after an unexpected owned session exit or after a heartbeat becomes stale. It waits 30 seconds after an unrelated or ambiguous session exits. There are four consecutive recovery attempts, with 4, 8, 16 and 32 second backoff intervals. Sixty seconds of continuous healthy evidence clears the budget. Status reads and projection checks never trigger provider collection.

Pause before intentionally ending the Cast session or switching the TV away for an extended period. The remote control's standby and input changes can be invisible to Cast. A pause suppresses new launch and recovery commands and leaves the current session on screen. An already-sent command can finish. Resume returns control to HomeOps.

```powershell
$headers = @{ "X-HomeOps-Display-Control" = "1" }
Invoke-RestMethod -Method Post "$display/pause" -Headers $headers
Invoke-RestMethod -Method Post "$display/resume" -Headers $headers
```

A helper exit is recoverable while HomeOps retains ownership. Phase 2 conservatively treated an existing session as unowned after a full restart. Phase 3 provides receipt-based recognition for sessions it launches. For rollback, disable `PhysicalDisplay:Controller:Enabled` and restart only HomeOps using BQ. Delivery can remain enabled for manual casting. To roll back delivery too, end the known dashboard session and disable `PhysicalDisplay:Enabled`. Power-off and presence automation are reserved for later phases. The status has no actual TV power readback.



### Phase 2 verification on Kontor

On 2 December 2026 at 19:58–19:59 CET, an isolated HomeOps host ran the controller and delivery against a fixture cache. The controller discovered and verified Kontor, then preserved an active Default Media Receiver test session. After that session ended, HomeOps waited through its manual-use grace interval and launched C2 from idle. It recorded fresh render and feed evidence and marked the new Cast session owned.

Terminating the fixture's Python helper caused HomeOps to start a new generation of the helper. The Cast session and rendered document stayed the same. Deliberately ending that exact owned Cast session produced a different owned session and a different fresh document about 20 seconds later. The fixture and its last owned session were closed before deployment.

The isolated solution build and all 351 .NET tests passed. All 62 JavaScript tests and 15 Python helper tests passed.


### BQ deployment

On 2 December 2026 at 20:03 CET, BQ restored the managed HomeOps service after enabling delivery and the controller for Kontor on `overview-c2`. The live board reported 10 panels, zero failed widgets and advancing heartbeats from the same owned session. Both production feed routes were fresh. The desktop C2 endpoint returned HTTP 200. C2 was left running on Kontor for normal use.


## Phase 3 operation

Install the Assistant dependencies into the existing HomeOps helper environment. The helper uses the same Windows account as HomeOps and the existing CurrentUser DPAPI grant at `%LOCALAPPDATA%\BQ\ChromecastAssistant\credentials.dpapi`. Other HomeOps integrations keep their own credentials.

```powershell
Set-Location D:\SC\BQ\HomeOps
.\tools\PhysicalDisplayCast\.venv\Scripts\python.exe -m pip install -r .\tools\PhysicalDisplayCast\assistant-requirements.txt
```

Add the following to the existing host-specific `PhysicalDisplay` configuration. Enable delivery and the controller as in Phase 2. `Language` accepts `en-GB` or `en-US`, and the configured Cast receiver name supplies the target of the fixed Assistant off command.

```json
{
  "PhysicalDisplay": {
    "Power": {
      "Enabled": true,
      "Language": "en-GB"
    }
  }
}
```

Use the same direct-loopback control header as pause and resume. Each request returns a command outcome. Inspect the `power` section of the normal display status for intent, evidence and authentication.

```powershell
$display = "http://127.0.0.1:54110/api/operations/physical-display"
$headers = @{ "X-HomeOps-Display-Control" = "1" }
Invoke-RestMethod -Method Post "$display/power/check-auth" -Headers $headers
Invoke-RestMethod -Method Post "$display/power/off" -Headers $headers
Invoke-RestMethod -Method Post "$display/power/on" -Headers $headers
Invoke-RestMethod $display | ConvertTo-Json -Depth 8
```

- **Off** requires a confirmed owned session. HomeOps suspends recovery, refreshes the grant, then rechecks the exact session and matching fresh render evidence. It saves the off intent before sending one Assistant RPC. A result of `request-completed` confirms RPC completion. If dispatch may have occurred, the off hold persists through timeout, cancellation and full HomeOps restart. Phase 2 resume clears only the operator pause.
- **On** initiates a fresh local Cast launch from idle. On a confirmed owned active dashboard, the explicit command stops that exact session and checks for idle before relaunching. An unrelated or ambiguous session blocks the action. The Cast outcome describes the launch attempt. Use render and feed evidence to confirm dashboard readiness.
- **Retry** is manual for Assistant. One off request can submit one RPC, and consecutive requests are spaced by at least 10 seconds. An overlapping manual command receives `power-command-in-progress`. Cast supervision keeps the Phase 2 retry budget. A new on request can clear an intentional off hold once Cast ownership or idle status is safe.
- **Authentication** is refreshed without a browser. `credential-missing` and `credential-unreadable` identify profile or DPAPI issues. `reauthorization-required` identifies a rejected grant. `refresh-failed`, `timeout` and `service-rejected` identify other failure stages. To reauthorize, use the same Windows account and the original Desktop OAuth client JSON outside the BQ workspace.

```powershell
.\tools\PhysicalDisplayCast\.venv\Scripts\python.exe -I -u .\tools\PhysicalDisplayCast\assistant_power.py authorize --client "C:\private\google-desktop-client.json"
```

`power.desired` is the requested state. `power.inferred` can briefly show `likely-on` after a fresh Cast launch and render, or `likely-off` after Assistant completion and observed Cast idle. The current hardware supplies no independent power telemetry, so `power.actual` stays `unknown`. An active dashboard can continue rendering in TV standby. Cast ownership also cannot establish the selected physical input. A user starting another session after the final check can race a cloud command already in flight.

HomeOps stores the power intent and a bounded Cast receipt in the service owner's private local application data under `BQ\HomeOps\PhysicalDisplay\<receiver UUID without hyphens>`. A full restart restores Cast ownership only when the verified receiver reports the exact stored session and the same tagged document sends a new advancing heartbeat within 25 seconds. Scope mismatches, missing or invalid receipts and conflicting evidence leave the app untouched. Phase 2 sessions have no receipt until a fresh Phase 3 launch.

For rollback, use the explicit on command first if an intentional off hold is active and normal display supervision should resume. Then disable `PhysicalDisplay:Power:Enabled` and restart only HomeOps using BQ. A stored off hold survives provider disablement so rollback cannot unexpectedly wake the screen. The existing grant can stay protected in its current location. Assistant remains internet-dependent and experimental. The verification establishes short-term unattended refresh. Longer-term grant validity remains an operational observation. Phase 4 owns automatic presence control.


### Phase 3 verification on Kontor

On 2 December 2026 at 20:17–20:19 CET, the production code ran these checks in an isolated HomeOps host. A fresh helper refreshed the existing DPAPI grant without browser consent. Two Assistant off calls returned completed. Kontor stayed idle for at least 13 seconds during each intentional hold, then each explicit on produced a new owned session and a fresh C2 document. The owner observed the Andersson TV go into standby and wake back to C2 on both cycles. HomeOps reported actual power as unknown throughout.

A full restart of the isolated host recognized the exact second Cast session and document on a newer heartbeat and issued no Cast command. An unavailable profile returned a redacted credential failure without disturbing the live grant. Automated fault tests covered grant rejection, rotation, ownership changes before dispatch, cooldown, ambiguous submission and recovery by a separate on command. The solution build passed with zero warnings and errors, along with 391 .NET, 62 JavaScript and 34 Python tests.


### Phase 3 BQ deployment

On 2 December 2026 at 20:21 CET, BQ restored managed HomeOps after enabling manual power control for Kontor. The live controller reported an owned C2 session, fresh rendering with zero failed widgets, and both production feeds fresh. The production helper refreshed the existing Assistant authorization unattended. A Cast receipt was present in the service owner's local state directory. Desktop C2 returned HTTP 200. C2 was left running with desired power on and actual power unknown. Presence automation remains disabled.


## Phase 4 operation

Configure the SmartThings motion point under `PhysicalDisplay:Presence` in the HomeOps host configuration. These values select Kontor's office sensor without changing the general HomeOps motion hold or polling schedule.

```json
{
  "PhysicalDisplay": {
    "Presence": {
      "Enabled": true,
      "SensorDeviceId": "d066aa3e-24c8-471f-ae48-9be1004e99fb",
      "SensorPointKey": "main/motionSensor/motion",
      "OffDelaySeconds": 1800,
      "SensorStaleAfterSeconds": 120,
      "Mode": "auto"
    }
  }
}
```

The existing SmartThings acquisition waits 30 seconds after each cycle completes. The observed start-to-start intervals were about 31 seconds. The public HomeOps motion measurement has a separate 180-second stabilization hold. For display control, HomeOps uses the configured sensor's raw status and a bounded newest-first SmartThings history page on that same acquisition cycle. A positive raw event reaches the policy as soon as HomeOps parses it. History can recover motion pulses between status polls. The probe observed a 200 ms inactive-to-active transition, and one transition differed by 41 ms between its status and history timestamps. The two sources are paired within 100 ms while distinct history events are retained.

The deadline is the latest accepted SmartThings event timestamp plus the configured off-delay. Duplicate polls and older events leave that deadline in place. Continued active motion inhibits standby even after the timer expires. Once the deadline passes, Auto requires a recent inactive status and enough history coverage before calling the existing owned-session power-off path. Missing, stale or incomplete evidence defers absence decisions. A cloud status and a completed history request describe available SmartThings evidence. Cloud delivery delays and physical-device reachability can remain uncertain.

The policy holds dashboard recovery during intentional inactivity. It rechecks current presence demand before Assistant submission. If a new event supersedes an off command that may already have been submitted, it reconciles after that command settles and requests a fresh wake when needed. A healthy dashboard continues without relaunch during presence. Actual TV power remains unknown in HomeOps.

Read `presence` and `power` on the existing direct-loopback display status. The presence status includes the selected mode and hold, accepted motion and deadline, raw sensor confirmation and event receipt times, sensor freshness and reason, next transition and latest command outcome.

```powershell
$display = "http://127.0.0.1:54110/api/operations/physical-display"
$headers = @{ "X-HomeOps-Display-Control" = "1" }
(Invoke-RestMethod $display).presence | ConvertTo-Json -Depth 7
Invoke-RestMethod -Method Post "$display/presence/auto" -Headers $headers
Invoke-RestMethod -Method Post "$display/presence/always-on" -Headers $headers
Invoke-RestMethod -Method Post "$display/presence/always-off" -Headers $headers
Invoke-RestMethod -Method Post "$display/presence/hold" -Headers $headers
Invoke-RestMethod -Method Post "$display/presence/resume" -Headers $headers
```

- **Auto** follows timestamped motion and inactivity. **Always On** keeps the display available. **Always Off** holds recovery and powers off an owned display when safe. All modes defer to unrelated Cast apps or ambiguous ownership.
- **Hold** suspends presence transitions and recovery while still collecting motion evidence. **Resume** immediately re-evaluates the selected mode. A direct manual power request enters the same persisted hold first. The Phase 2 recovery pause is independent.
- HomeOps saves the mode, hold, latest motion and deadline in the existing private display state directory. Normal restarts preserve the deadline. The deadline is recalculated from the saved motion if the configured delay changes.
- For rollback, select Always On or explicitly request on during a hold if C2 should stay running. Then disable `PhysicalDisplay:Presence:Enabled` and restart only HomeOps using BQ. Keep the saved presence state for a later re-enable. Phase 3 manual controls remain available. Administration UI and the dedicated TV layout are deferred.


### Phase 4 verification on Kontor

On 2 December 2026, the live policy was qualified with a 90-second off-delay and the configured office sensor. A second motion event extended the deadline while the healthy C2 session stayed unchanged. With the sensor covered, HomeOps received a fresh inactive status and waited until the deadline. The Assistant request completed 4.1 seconds after that deadline and recovery remained held with Cast idle.

After uncovering the sensor, the new SmartThings event reached HomeOps 12.6 seconds after its provider timestamp. The activation request was visible within 0.41 seconds of that receipt, and a fresh owned C2 document was reported 7.8 seconds after receipt. The owner confirmed physical standby and the subsequent wake back to C2. HomeOps continued to report actual TV power as unknown throughout.

The solution build passed with zero warnings and errors. All 419 .NET, 62 JavaScript and 34 Python tests passed. Deterministic cases include repeated, duplicate and late motion, interval and restart persistence, unknown sensor data, mode overrides, Cast ownership, and motion before and during off submission.


### Phase 4 BQ deployment

On 2 December 2026 at 20:36 CET, BQ restored managed HomeOps with Auto enabled and an off-delay of 1,800 seconds. HomeOps retained the last accepted motion, recalculated its deadline from that same event and recovered ownership of the exact healthy C2 session without a Cast command. A normal acquisition at 20:36:33 CET confirmed the sensor again. The same document's heartbeat advanced, both delivery feeds were fresh and desktop C2 returned HTTP 200. Kontor was left running under Auto for normal-use observation.



## Phase 5 operation

Open [Physical displays](http://127.0.0.1:54110/admin/displays/) on the HomeOps host. The local measurements dashboard links to the same page. Its status and command requests use the established direct-loopback management boundary. The Chromecast listener serves only delivery, feed and heartbeat routes.

The active display shows its running profile, presence mode, manual hold, latest motion, sensor freshness, next transition, desired power and actual TV power. Cast ownership, rendering and feed evidence remain separate. Use **Check authentication** to refresh the existing Assistant grant without sending a power command. The **Reauthorize Assistant** disclosure points to the owner-run helper if the grant is rejected. Actual power stays unknown on Kontor.

- **Auto**, **Always On**, **Always Off**, **Hold** and **Resume** call the existing presence controls. **Wake** and **Power off** enter the persisted manual hold first. Resume returns to the selected mode.
- **Restart dashboard** restarts the exact owned dashboard. It preserves desired power and presence mode and respects any recovery hold. It requires verified ownership, including for a stale render. Restarting the dashboard does not apply saved configuration.
- **Save configuration** stages changes to receiver identity, listener and receiver IPv4 addresses, port, profile, motion sensor or off-delay. Pending changes appear alongside the running values. The physical display catalog includes Overview C2 and Developer Overview. Apply saved changes during the usual BQ HomeOps restart. To roll back a pending or applied edit, save the previous values and restart HomeOps if needed.
- **Recent activity** shows power and presence results, authentication changes, Cast recovery attempts and helper replacements. The host retains at most 40 redacted events per receiver in its private local display state directory.

The original `PhysicalDisplay` settings populate the default display. Additional named definitions can be configured under `PhysicalDisplay:Devices:<id>`, using the same profile, network, `Controller` identity and `Presence` sensor fields. Only the slot selected by the trusted host setting `PhysicalDisplay:ActiveDisplayId` runs the gateway and controller. Other slots can stage settings independently. The display picker selects the view and editor. It does not activate a receiver.

The owner-only state directory under `%LOCALAPPDATA%\BQ\HomeOps\PhysicalDisplay` contains the bounded management configuration file `configuration.v1.json`. Its settings overlay applies at startup. Existing User Secrets still govern enable flags, provider settings and credentials. If the management file is unreadable or corrupt, display actuation is inhibited. Preserve the file for troubleshooting, then restore a known-good copy or remove the overlay after verifying the trusted host settings. Restart only HomeOps using BQ.


### Phase 5 verification

Playwright drove Microsoft Edge 158 through the measurements dashboard's **Manage displays** link. It checked the inactive display slot, all three modes, hold and resume, C2 selection, the staged sensor and delay edit, application after restart and rollback. It also checked the Assistant diagnostic and reauthorization instructions. Forwarded requests for the page, its script and its configuration API were rejected.

On Kontor, the browser restarted the exact owned dashboard and observed a new owned render. The off control completed the Assistant request and held the receiver idle. Wake returned to a fresh owned C2 document. Resume restored normal Auto operation. Actual TV power stayed unknown in the status. The history captured these operations and remained bounded at 40 entries. The isolated settings and activity tests used a fixture cache and did not modify the live display configuration.

The solution build and all 447 .NET, 62 JavaScript and 34 Python tests passed.


### Phase 5 BQ deployment

On 2 December 2026 at 23:45 CET, BQ restored managed HomeOps after the Phase 5 build. Kontor retained the office motion sensor, the C2 profile, Auto mode and the 1,800-second off-delay. No configuration edits were pending. The controller recovered the same owned dashboard session, its render heartbeat advanced, and both feeds and the sensor were fresh. The measurements dashboard, desktop C2 and the management page loaded successfully.

Playwright checked the live management page in Microsoft Edge, including the navigation from the measurements dashboard and the current mode, display settings and activity. Kontor was left in Auto for normal-use observation. Actual TV power remains unknown.


## Phase 6 operation

Open the [Developer Overview preview](http://127.0.0.1:54110/operations/developer-overview) on the HomeOps host. Choose **Developer Overview** in [Physical displays](http://127.0.0.1:54110/admin/displays/) to deliver it to a receiver. It uses the same restricted listener, viewport fitter and render reporting as C2. A render report can include the receiver's outer viewport, pixel ratio and measured iframe scale alongside the rendered board size and panel count.

The clock uses Stockholm time. The temperatures come from the cached SmartThings office temperature and configured SMHI weather station. The weather symbol uses the nearest valid SMHI forecast hour. For the office, HomeOps uses a uniquely identified temperature device named with `Office` or `Kontor`. A host can specify `PhysicalDisplay:DeveloperOverview:OfficeTemperaturePointId` for a different or ambiguous installation. This setting uses the measurement point's local numeric ID and is independent of the presence sensor. The HomeOps dot follows successful display feed communication.

- **Capacity** shows only the Codex seven-day and Claude five-hour and seven-day windows. It uses the existing warning thresholds and plots available observations within the current reset cycle. The dashed even-pace line and current-time marker are present when the cycle is known. Gaps in the observed curves remain visible.
- **Activity** uses 14 Stockholm calendar days including today. Codex reindexes existing rollout files within the existing scan budget after the history extension. The seven-day view remains available while extended coverage is being rebuilt. WakaTime uses one widened summaries request. The Commits chart keeps the existing Local and GitHub sources independent. A missing day is shown with a dashed baseline mark, and a confirmed zero with a solid mark. Partial observations can appear in charts. Exact totals require full coverage.
- **OpenAI API** uses the cached organization costs in UTC, including the provider's 7-day, 30-day and month-to-date windows. Asterisks mark reported totals with incomplete coverage. The chart and summaries use one currency, preferring USD when reported, with no conversion between currencies.

Cast session receipts are scoped to the running profile. For a live profile switch or rollback, stage the desired profile and let Auto reach its ordinary idle state, or retire the verified owned session before restoring HomeOps. The trusted **Power off** followed by **Resume** permits an owner-managed switch if standby is appropriate. Preserve unrelated or ambiguous Cast sessions. After restart, check the selected profile, the original presence mode and sensor settings, the owned Cast session, and advancing render and feed evidence. Choose **Overview C2** to roll back the profile through the same procedure.


### Phase 6 verification and BQ deployment

On 3 December 2026 at 00:37 CET, BQ restored managed HomeOps with Developer Overview selected for Kontor. The switch retired the exact owned C2 Cast session and let the existing Auto policy launch the new display. Kontor retained the office motion sensor and 1,800-second off-delay. No configuration edits were pending. Desktop C2 remained available.

Playwright in Microsoft Edge 158 verified the complete 1920 × 1080 desktop preview with live data and captured a screenshot. The panels had no clipping, overlaps or document scrolling. The browser test also simulated the Chromecast viewport and a feed failure. It verified that the connectivity indicator changed during the failure and recovered when successful responses resumed.

The actual Kontor receiver reported a 1,920 × 1,080 document, a 1,280 × 720 outer viewport, a 1.5 pixel ratio and 0.6667 iframe scale. The seven panels reported zero widget failures. The heartbeat advanced and both feed requests stayed fresh. Actual TV power remains unknown. Review of readability from the intended viewing distance remains with the owner.

The live preview had 14 of 14 local calendar days for Codex Activity, WakaTime, local commits and GitHub commits. OpenAI reported 29 of 30 UTC buckets in USD, with all three cost summaries marked partial while the provider had not reported the latest day. Claude's five-hour window reported its remaining percentage without a verified reset, so that panel omitted the countdown and pace reference. The two weekly windows rendered their verified cycles.

The solution build passed with zero warnings and errors. All 469 .NET, 66 JavaScript and 34 Python tests passed.

## Roborock S5 contextual panel

The Developer Overview can show the Xiaomi Home-paired S5 in the existing contextual slot. Cleaning, returning, a pause in an active run, and device faults make the panel eligible. Charging clears it. An active lease expires 35 seconds after the last successful observation. The panel retains the last valid time and area together through a return to the dock, where the firmware can keep or reset the previous run's counters.

On the Windows HomeOps host, use the same account that ran the Phase 1 Xiaomi sign-in. Run [the Roborock dependency installer](../../tools/RoborockS5/install.ps1) with a Windows Python 3.11 executable. In HomeOps configuration, set `Operations:RoborockS5:PythonPath` to the returned executable and `Operations:RoborockS5:Enabled` to `true`. Use the existing Developer Overview contextual layout (a, b, or c). The worker opens the existing `device.dpapi` and `cloud.dpapi` files in `%LOCALAPPDATA%\RoborockS5-Phase1` under that account.

Status uses MiIO on the LAN. While cleaning or returning to the dock, Xiaomi map requests use `Operations:RoborockS5:MapIntervalSeconds` (15–120 seconds, default 90). The last image carries its own freshness timestamp and is cached in memory. Map failures back off while status polling continues. The owner can renew the cloud session with the interactive Phase 1 setup under the same Windows account. Set `Operations:RoborockS5:MapEnabled` to `false` for telemetry-only operation.

The TV shows the room from the displayed map. When the map becomes stale, the room remains visible in amber with a last-known timestamp. Unnamed segments appear as `Room 16`, for example. To name them locally, set `Operations:RoborockS5:RoomNames:16` to the desired name and restart HomeOps. Check the IDs again after remapping the floor. HomeOps never writes names to Xiaomi.

For unsegmented or shared spaces, optional `Operations:RoborockS5:RoomZones` entries use `Name`, `X`, `Y`, `Width` and `Height` in the same coordinates as `map.geometry.robot` (25 mm per unit, increasing right and down before TV rotation). The first matching rectangle overrides the segment name. Without a zone or segment the room label stays hidden.
