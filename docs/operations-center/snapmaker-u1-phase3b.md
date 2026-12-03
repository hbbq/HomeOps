# Snapmaker U1 provisional full-job ETA

## Frozen settings

The provider binds these optional values under `Operations:SnapmakerU1`.

| Setting | Initial value |
| --- | ---: |
| `NormalPreparationSeconds` | 315 |
| `FlowPreparationSecondsPerHead` | 210 |
| `BedLevelingPreparationSeconds` | Unset |

The development evidence is limited to recorder runs `88aba3abc09040f2bb6f486a7eb394d1`, `9201531a018a44a3a58bb03e230336db`, and `be5219886ed8459aa3e99871c5e5165e`. Later runs are validation data. The per-head calibration allowance comes from one physical head and scaling beyond one remains provisional.

## Accounting and provenance

- During preparation, remaining allowance is configured preparation minus the printer's wall clock since dispatch. Add the slicer budget remaining at the first positive layer marker. This replaces the startup already represented in the slicer plan. If the startup portion, selected options, prep clock, or required allowance is unresolved, the panel can display the scoped slicer estimate. Overrides, an observed preparation pause, and overruns prevent a full preparation ETA.
- For a verified file calling the stock flow wrapper for all four physical inputs before the first positive layer, HomeOps applies the reported physical replenish routing, deduplicates targets, and checks the physical used and calibration masks. This supplies a provisional count of applicable heads. A default all-true mask alone still leaves the owner's per-head selection unconfirmed. Missing or unsupported routing and custom flow calls leave the allowance unavailable. [Firmware wrapper](https://github.com/Snapmaker/u1-klipper/blob/7ac453b/klippy/extras/print_stats.py#L255-L297)
- During model printing, remaining is `estimated_time × (1 − M73 P / 100)`. The verified profile uses the last P checkpoint whose complete line has passed the file cursor, including its line terminator. It requires a supported Orca slicer, positive model-layer evidence and nominal speed. The previous display-only heuristic stays available as slicer-scoped remaining when file provenance is unavailable. It supplies no full-job completion time.
- The plan uses bounded same-origin, read-only G-code retrieval with exact file length and matching metadata before and after the read. The job drops the plan across detected identity or telemetry continuity breaks. No adaptive or learned factor is applied. Pausing suppresses completion time. The end macro or supported printer finalization signals withdraw the countdown. Completion is reported on a terminal printer state.

## Validation

Compare later captures through the Phase 2C replay tool. Track actual model ETA error and coverage, finish stability, preparation and calibration duration, transition behavior, and finalization separately. Continue the held-out comparison with plain M73 P, adaptive P and relative bytes before adjusting the defaults. A new bed-leveling capture is useful for calibration, and a matched repeat is useful for validating its allowance. Independent touchscreen observations are needed for native parity.
