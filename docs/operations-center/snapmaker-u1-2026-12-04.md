# Snapmaker U1 combined preparation replay

The 4 December 2026 run calibrated **one physical head, T1**, and completed bed leveling at **121 of 121 points**. The first model layer arrived **15:28.2 after dispatch**, within two seconds of the **15:30** combined allowance. The owner saw HomeOps finish estimates of **13:44–13:45** throughout preparation and printing. The native touchscreen showed its first countdown after printing began.

## Run and completion

The closed recording is `985ac4323eb74fa9a27508a31ada6cdf`, Moonraker job `0001FF`, file `Faltbaum_Teelicht_PLA_45m16s.gcode`. The archived source matches the checkpoint hash. The one WebSocket overflow dropped 30 events at soak entry. HTTP snapshots establish the soak action and countdown. All clock times below are Swedish local time, CET (UTC+01:00).

| Event | Local time | Evidence |
| --- | --- | --- |
| Dispatch | 12:43:13.343 | First matching replay edge |
| Flow calibration | 12:45:08.130–12:48:40.496 | Action 320, physical index 0 |
| Priming | 12:48:57.032–12:49:10.066 | Action 134, pre-extrusion |
| Bed soak | 12:51:39.987–12:52:40.126 | Action 257, 60-second timer |
| Bed prescan | 12:52:40.126–12:53:13.206 | Action 258, point index static at 1 |
| Bed probing | 12:53:13.206–12:58:05.233 | Action 256, 11 × 11 mesh |
| First positive model layer | 12:58:41.561 | WebSocket layer 1 of 344, HTTP confirmed at 12:58:43.580 |
| End macro | 13:44:30.582 | Cursor reaches `PRINT_END` at byte 2,693,482 |
| Model completion | 13:44:32 | Owner observation |
| Successful terminal state | 13:44:42.361 | First matching WebSocket `print_stats` completion, HTTP confirmed at 13:44:42.382 |
| Full completion | 13:44:44 | Owner observation |

Finalization lasted 11.8 seconds from macro entry to firmware completion. The macro anchor, physical observation, successful state, and recorder close at 13:44:54.405 are separate events. The [owner dataset](u1-owner-observations-2026-12-04.csv) preserves the display readings and both owner finish observations. The analysis uses the firmware terminal for replay scoring and the two owner finish observations for display scoring.

## Preparation allowance

At dispatch, flow and bed leveling were enabled, input shaping was off, and the used-head mask was `[true,false,false,false]`. Automatic replenishment was enabled with identity routing. The file calls the stock flow wrapper for all four zero-based inputs, and the all-true calibration mask allows each used head to calibrate. Only index 0 passed both masks. The recording corroborates execution with action 320, active `extruder`, a flow-start message for that extruder, a pressure-advance result at 12:48:03, and the head's heating and extrusion sequence. HomeOps calls physical index 0 **T1**.

| Component | Configured | Recorded wall time | Configured minus recorded |
| --- | ---: | ---: | ---: |
| Ordinary prep, residual | 315 s | 330.6 s | −15.6 s |
| One flow head | 210 s | 212.4 s | −2.4 s |
| Bed leveling, soak through probing | 405 s | 385.2 s | +19.8 s |
| Combined to first positive layer | **930 s** | **928.2 s** | **+1.8 s** |

The HTTP-only boundary gives about 930.2 seconds on the printer clock, within one polling interval of the earlier WebSocket layer observation. Bed leveling comprised 60.1 s of soaking, 33.1 s of prescan and 292.0 s of probing. Initial bed heat-up overlapped ordinary startup and the bed approached its 65 °C target around 12:44:14, well before soaking. The additional preparation after probing lasted about 36.3 seconds.

This independent combined run supports keeping the existing settings. The component errors partly offset. Earlier observations include a 390.5 s bed-only sequence and 204.3 s for a single T3 flow run. A separate same-day flow-only recording, `49b94a496ae34d1b8770c5338e4b69fc`, provides a secondary check with 205.6 s on T3 and approximately 316 s of ordinary prep. That recording has an HTTP gap and is excluded from replay scoring. The available flow samples cover individual heads and leave multi-head scaling untested. [Earlier allowance analysis](snapmaker-u1-phase3b.md)

## ETA comparison

HomeOps rounds its clock ETA to the nearest minute. **13:44** means an underlying estimate in **[13:43:30, 13:44:30)**, 74 to 14 seconds early against the owner's full completion. **13:45** means **[13:44:30, 13:45:30)**, from 14 seconds early to 46 seconds late. Against the 13:44:32 model finish those bands shift 12 seconds later. The displayed clock reading has rounding error independent of when the owner wrote it down.

The native countdown was absent in all six preparation observations and showed 0% there. In the nine print observations, nominal observation time plus displayed minutes implies **13:43–13:48**, with a nominal median of **13:45**. Relative to the owner's full completion the nominal errors span **−104 to +196 seconds**, with an 89-second mean absolute error. Against model finish the range is **−92 to +208 seconds**, with a 96-second mean absolute error. Using the displayed HomeOps clock minute as-is gives nominal MAEs of 32 s against full completion and 30 s against model finish on the same nine observations. The 13:37 native reading of 11 minutes implies the latest nominal finish at 13:48. Allowing ±30 seconds for the observation and ±30 seconds for nearest-minute display rounding puts that one at **13:47–13:49**, still late by **2:16–4:16** against full completion. The native rounding rule is unresolved. A floor or ceiling rule can move the estimate within the adjacent minute, so exact errors and small differences between displays are uncertain.

With the file's 2,716-second slicer plan, P0 at the initial layer marker and 930 seconds of prep, the reconstructed forecast anchored to dispatch is **13:43:59**, about **43 seconds early** against firmware completion. The recorded file receipt arrived about 1.4 seconds after dispatch. Layer 1 to firmware completion took 2,760.8 seconds. The extra 44.8 seconds after the prep boundary explains the early dispatch forecast. On the fixed five-second replay grid, the current verified M73 print formula produced a model-phase MAE of **25.8 seconds** against firmware completion and an error range of approximately **−64.5 to +13.1 seconds**. This replay uses recorder samples and the verified file plan. The exact deployed collector timestamps behind the owner's readings are unavailable.

## What HomeOps displays today

During preparation the UI draws a bar only when the provider supplies a valid preparation fraction. After a positive model layer it prefers the file's last fully passed **M73 P** checkpoint for supported Orca files at nominal speed. On this run the archived file and nominal speed support that path. Sampled P values agree with the owner's print percentages to within one point at the nominal times. The fallback is `display_status.progress` when Orca reports a distinct whole-percent value at least 0.5 points from virtual SD progress, otherwise valid current/total layer counts. M73 and the fallback are shown as approximate **Slicer progress** or **By layer**. The bar is model scoped. Paused model jobs can retain a model reading, while preparation pause loses its subphase bar. Finalizing and terminal states can still show a model fallback when valid positive-layer evidence remains. The renderer caps non-success model progress at 99% and a completed job can show 100% if the model fraction supplies it. A success state alone currently does not generate a percentage. The contextual panel can show the last progress with a stale warning until its lease expires. [Provider formulas](../../src/HomeOps.Api/Operations/Printers/U1FullJobEstimator.cs) · [Fallbacks](../../src/HomeOps.Api/Operations/Printers/U1Telemetry.cs) · [Phase classification](../../src/HomeOps.Api/Operations/Printers/U1OperationsSource.cs) · [Panel renderer](../../src/HomeOps.Api/wwwroot/operations/developer-overview/contextual.js)

| Activity | Current HomeOps bar | Defensible activity signal |
| --- | --- | --- |
| Homing | None | `toolhead.homed_axes` changes corroborate homing even though this capture began with action 0. Axis flags can already be set, clear or reappear during the sequence, and axes take different amounts of time. Show the activity when known. |
| Heating | None | Measured actual and target temperatures and an at-target status for a known heater. Several heaters and changing targets can overlap other actions. The temperature gap supplies no activity percentage or finish time. |
| Flow calibration | None | Action codes 320–323 identify the active physical head. Start/result messages and heater cycles are milestones. With verified routing, head identity and a result can support a discrete head milestone. There is no reliable work denominator or countdown within a head, and the 210 s/head prior estimates prep overall. |
| Priming | None | Action 134 and extrusion telemetry show activity. In this run the cursor held at the macro while cumulative filament rose 19.5 mm and the macro continued. No reliable total extrusion or work for this phase is reported. |
| Bed soaking | **Bed soak**, `1 − remaining / duration` | Measured firmware timer fraction. The 27 HTTP polls recorded a 60 s timer and remaining values from 59 s to 1 s. The timer estimates progress through the wait. |
| Bed prescan | None | Action 258 and a stationary point index. The observed 33 s is a retrospective measurement. |
| Bed probing | **Mesh probe points**, `current_point / total_points` | Measured mesh point index, gated to active probing. The 129 probing snapshots covered 120 distinct indices and reached 121/121. Point index measures scan position, and time per point can vary. |
| Other preparation | None | Build plate checks, obstruction detection, tool checks and generic layer-zero startup can expose actions or transitions. The cursor may wait inside a macro. The total prep allowance estimates time across activities. |
| Model printing | **Slicer progress** or **By layer** | Verified M73 P is an estimated slicer work fraction. Layer count is measured, but layers vary in work and duration. |
| Finalization | No finalization-specific bar. A model value may still appear. | End macro and supported action/terminal transitions identify the phase. The 11.8 s measured here supplies no live work fraction. |

[HomeOps activity gating](../../src/HomeOps.Api/Operations/Printers/U1Status.cs) · [Klipper status fields](https://www.klipper3d.org/Status_Reference.html)

## Native touchscreen percentage

Pairing the nine native readings with the nearest merged telemetry sample to each nominal time gives **0.48 percentage points MAE** for relative G-code bytes, **0.50** for whole-file bytes, **2.89** for M73 P and `display_status.progress`, and **5.37** for layers. Both byte candidates can match all nine native integer readings within ±30 seconds under nearest-integer rounding. M73 P and the display field match three in that window. For example, at 13:37 the touchscreen read 77%, relative bytes were 77.46%, whole-file bytes 76.84%, and M73 P 83%.

The strongest supported explanation is **file-position-based progress**, with relative bytes the numerical leader by 0.02 points at the nominal times. Relative bytes normalize the cursor between metadata's start byte 23,570 and end byte 2,693,633. Whole-file progress divides by the full 2,722,265 bytes. This file's small difference between those bounds and the approximate observation times leave the two byte formulas indistinguishable. During preparation, the native 0% despite a nonzero file position suggests a phase gate. The open firmware display field can expose M73 P or fall back to virtual SD progress. The touchscreen application's own percentage and countdown formulas remain unverified. [Snapmaker display status source](https://github.com/Snapmaker/u1-klipper/blob/main/klippy/extras/display_status.py) · [U1 Print Hub relative-byte precedent](https://github.com/dlgambill/u1hub)

## Recommended horizontal panel

- Keep the large number and primary bar labeled **Job progress**. Compute it from `elapsed / (elapsed + remaining)` using fresh same-job elapsed and a valid full-job estimate from the same observation. Start the elapsed clock at dispatch, including preparation and optional calibrations. Mark it approximate. At the preparation-to-model boundary this job would read about **25% job progress** via that formula, with model progress around **0–1%**.
- Exclude known paused time from elapsed when it can be tracked continuously. Suppress the percentage during a pause, stale telemetry, an unreliable elapsed interval, or any unavailable full-job estimate. Resume with fresh progress using the same elapsed policy. If pause accounting becomes uncertain after reconnect, withhold the percentage until a reliable elapsed value is available. The finalization state currently has no full-job estimate, so show the existing **Finalizing** status and omit the percentage.
- Cap the active bar and number below 100%, including rounding. Show **100%** on successful completion, and use the explicit **Cancelled** or **Error** state for unsuccessful endings. Allow downward revisions from a valid increased remaining estimate.
- Use a compact secondary line beside or below the main bar for an available activity quantity such as **Bed soak · 30 s left**, **Probing · point 61 / 121**, or **Model print · ≈ 68%**. The stage text remains available for activity without an accepted number. Keep the existing large ETA and job remaining values, and retain the thermal and layer columns. Use one dominant bar and a restrained secondary treatment to preserve the reading order at TV distance.

The [offline prototype](../../tools/U1Preview/progress-prototype.html) uses the existing horizontal printer panel and illustrative fixtures. The live printer, recorder, production estimator and preparation values were left untouched.

## Offline replay

The regenerated `bin/u1-2026-12-04/report.html` includes the owner observations, sample matches, ETA comparison, and the existing replay charts. Its companion `analysis.json` includes the individual owner observations and comparisons under the run's `owner_review`. `metrics.csv` retains the general replay scorecard. The original Phase 2C `HomeOps` series represents the older slicer-scoped rule. The separate current full-job replay table in the report uses the configured allowances and verified M73 path.

Regenerate locally from the HomeOps root with the archived recorder directory and the existing offline replay tools.

```powershell
$u1Captures = '../investigations/operations-center/snapmaker-u1-integration/phase2a-recorder/captures'
$u1Output = 'bin/u1-2026-12-04'
python bin/phase2c-analysis/analyze.py --captures $u1Captures --out $u1Output
python bin/phase2c-analysis/review_dec04.py --captures $u1Captures --out $u1Output `
  --observations docs/operations-center/u1-owner-observations-2026-12-04.csv `
  --findings bin/phase2c-analysis/findings-dec04.html
```
