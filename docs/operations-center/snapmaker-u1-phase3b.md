# Snapmaker U1 provisional full-job ETA

## Provisional settings

The provider binds these optional values under `Operations:SnapmakerU1`.

| Setting | Initial value |
| --- | ---: |
| `NormalPreparationSeconds` | 315 |
| `FlowPreparationSecondsPerHead` | 210 |
| `BedLevelingPreparationSeconds` | 405 |

The original development runs were `88aba3abc09040f2bb6f486a7eb394d1`, `9201531a018a44a3a58bb03e230336db`, and `be5219886ed8459aa3e99871c5e5165e`. The per-head calibration allowance comes from one physical head and scaling beyond one remains provisional. The fourth recording, `5a52b5eff77b4f61a3f5ee1d99e23922`, was held out from the original settings and now supplies the single calibration sample for the bed leveling allowance. A future independent capture is needed to validate that allowance.

`BedLevelingPreparationSeconds` adds wall-clock time only when the job reports that optional bed leveling was selected. Override it through the usual HomeOps configuration, for example `Operations__SnapmakerU1__BedLevelingPreparationSeconds`. Use `0` to withhold the full preparation forecast for bed-leveling jobs. Positive settings up to 3,600 seconds enable it. The fixed allowance includes the measured soak, prescan and probe sequence. Initial bed heat-up is already covered by ordinary preparation.

## Accounting and provenance

- During preparation, remaining allowance is configured preparation minus the printer's wall clock since dispatch. Add the slicer budget remaining at the first positive layer marker. This replaces the startup already represented in the slicer plan. If the startup portion, selected options, prep clock, or required allowance is unresolved, the panel can display the scoped slicer estimate. Overrides, an observed preparation pause, and overruns prevent a full preparation ETA.
- For a verified file calling the stock flow wrapper for all four physical inputs before the first positive layer, HomeOps applies the reported physical replenish routing, deduplicates targets, and checks the physical used and calibration masks. This supplies a provisional count of applicable heads. A default all-true mask alone still leaves the owner's per-head selection unconfirmed. Missing or unsupported routing and custom flow calls leave the allowance unavailable. [Firmware wrapper](https://github.com/Snapmaker/u1-klipper/blob/7ac453b/klippy/extras/print_stats.py#L255-L297)
- During model printing, remaining is `estimated_time × (1 − M73 P / 100)`. The verified profile uses the last P checkpoint whose complete line has passed the file cursor, including its line terminator. It requires a supported Orca slicer, positive model-layer evidence and nominal speed. The previous display-only heuristic stays available as slicer-scoped remaining when file provenance is unavailable. It supplies no full-job completion time.
- The plan uses bounded same-origin, read-only G-code retrieval with exact file length and matching metadata before and after the read. The job drops the plan across detected identity or telemetry continuity breaks. No adaptive or learned factor is applied. Pausing suppresses completion time. The end macro or supported printer finalization signals withdraw the countdown. Completion is reported on a terminal printer state.

## Fourth recording

Times are UTC on 3 December 2026. Dispatch at 11:18:31.708 and the first positive model layer at 11:30:29.423 bound preparation at 717.7 seconds. `print_task_config` reported `auto_bed_leveling=true`, `flow_calibrate=false` and `shaper_calibrate=false`, consistent with the owner's confirmation. The file specified `BED_MESH_CALIBRATE PROBE_COUNT=11,11`. During the leveling sequence, the file cursor held at byte 26130, layer remained zero, and the reported mesh reached `completed` at 121 of 121 points.

| From dispatch | Recorder evidence |
| --- | --- |
| 0:00–1:07 | Bed target 65 °C from dispatch, actual 32 °C initially, 64 °C at about 1:00 and first observed at 65 °C at 1:07. Heat-up overlapped the obstruction check. |
| 1:07–4:50 | Bed held around 65 °C while priming, build plate check and other ordinary startup ran. |
| 4:50–5:50 | Action 257, `preheating`, with the bed already at 65 °C. The 60-second soak counted down from 59 to 1 in HTTP snapshots. |
| 5:50–6:28 | Action 258, `prescanning`, for 38 seconds. The point count stayed at 1 of 121. |
| 6:28–11:20 | Action 256, `probing`, for 292 seconds. All 121 point indices were observed in order. |
| 11:20–11:58 | Mesh complete, nozzle reheated from 125 °C toward 215 °C, and purge and startup moves preceded layer 1 of 415. |

The contiguous leveling block occupied 390.5 seconds. The remaining 327.2 seconds compare with 316.2, 315.9 and 319.1 ordinary seconds in the prior jobs. The third prior job took 523.4 seconds in total, including 204.3 seconds of observed T3 flow calibration. Comparing total preparation with those ordinary baselines puts the added time at about 399–402 seconds. The files and physical heads differ, so the precise net penalty is unknown without a matched repeat. The 405-second setting is a rounded initial allowance for the roughly 6½–7 minutes of added wall time.

The soak timer tracked the action transition to within about 1.3 seconds across 27 HTTP polls and supports a countdown during that action. The 121 mesh point indices support progress during probing. The point counter is static during prescan and stays at 121 after completion. These fields describe current activity and supply no remaining time for the rest of preparation. A WebSocket overflow dropped 13 events near soak entry, while HTTP snapshots confirmed the soak state and countdown.

With the original setting unset, the prep estimator provided the 3,010-second after-preparation slicer budget and withheld the full ETA. The verified file's startup checkpoint was P0. With 405 added to the existing 315 seconds, the projected layer boundary is at 720 seconds, about two seconds late on this sample. Starting from dispatch, the combined projection is 3,730 seconds versus 3,784 seconds to observed completion, about 54 seconds early. Those are retrospective results on the sample used to choose the allowance. Future accuracy is unmeasured.

## Validation

Compare later captures through the Phase 2C replay tool. Track model ETA error, coverage, finish stability, preparation and calibration duration, transition behavior, and finalization separately. Validate bed leveling on an independent repeat, preferably using the same slice and build plate with leveling on and off. Independent touchscreen observations are needed for native parity.

The [4 December 2026 combined preparation replay](snapmaker-u1-2026-12-04.md) covers a subsequent flow-plus-leveling run, paired owner observations, and a proposed progress presentation.
