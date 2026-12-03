# Snapmaker U1 Phase 3A

The owner selected layout C for the initial Developer Overview rollout. Provider collection and contextual presentation use separate host settings.

## Review locally

Run from the HomeOps repository root with Node.js 22 or later.

```powershell
node tools/U1Preview/preview.mjs
```

Open the loopback URL printed by the tool. Use **Layout** and **Scenario** to keep the same board open while changing its fixture. **Open board** shows the Developer Overview without review controls. **Open receiver** uses the physical display wrapper and its fit, compatibility, and heartbeat scripts. Both follow the same fixture selection. An ordinary board poll may take up to 10 seconds to pick up a change. Stop the fixture server with Ctrl+C.

The fixtures supply representative developer data and printer samples to the actual Developer Overview page. Their model PNG is an original synthetic fixture. The live provider obtains its preview from the current job's Moonraker file metadata.

To reproduce the browser check with Microsoft Edge installed, run:

```powershell
node tools/U1Preview/browser.mjs
```

Set `HOMEOPS_EDGE_PATH` if Edge is installed elsewhere. The script runs an ephemeral loopback server and a disposable browser profile. An optional output-directory argument changes where it writes the PNGs and verification metrics.

## Provider and estimates

- HomeOps uses its Operations Center collector to read only the applicable Moonraker status fields. Polling defaults to 25 seconds while idle and 5 seconds during a job. Source health and observation age are available under `sources.snapmakerU1` in the Operations Center snapshot when enabled. Printer outages do not age either of the Developer Overview feeds.
- Positive layer evidence marks model printing when preparation evidence has cleared. Job clocks, status, SD file activity and position help keep successive runs distinct. Unobserved transitions can remain unknown. In-job calibration selections, observed actions, and the layer basis are independent values. The physical tool state is taken from each print head.
- Job elapsed time is the printer's wall clock from dispatch. Preparation elapsed is shown only when there is an observed anchor. A bed probe or soak fraction applies to that activity. The panel separately labels the slicer plan, inferred slicer progress, and progress by layer.
- `IU1Estimator` returns the scope, source, confidence and observation time for each available value. The provisional slicer remaining can appear during model printing when known Orca metadata, nominal speed and distinguishable M73-like progress agree. Total job remaining and estimated finish are currently unavailable. Later replay can replace the estimator through dependency injection.
- Metadata and validated PNGs live in bounded memory. The browser requests an opaque same-origin token. Media failure leaves job telemetry available. The physical gateway applies its existing receiver and exact request-target checks to the media route.
- Two matching active observations open the contextual slot. A stale slot can remain visible for up to 60 seconds after the last good observation, with countdowns and current heater readings withdrawn. Completion and cancellation are held for up to 90 seconds from the first observed outcome. Errors can stay for up to three minutes. A fresh idle baseline uses the original seven panels.

The hardware context comes from the Phase 1 owner-device checks and the published Snapmaker firmware. Relevant fields are documented in the vendor's [task configuration](https://github.com/Snapmaker/u1-klipper/blob/7ac453b/klippy/extras/print_task_config.py#L394-L469), [bed mesh status](https://github.com/Snapmaker/u1-klipper/blob/7ac453b/klippy/extras/bed_mesh.py#L1144-L1249), and [head status](https://github.com/Snapmaker/u1-klipper/blob/7ac453b/klippy/kinematics/extruder.py).

## Layout review

All three use the existing clock, weather and HomeOps connectivity bar. Existing capacity and data-quality indications remain on their respective panels. The physical delivery contract allows seven visible panels for the idle board and A. B and C report eight while contextual content is present, including one explicitly marked contextual panel. Returning to the base layout uses the same browser document and receiver session.

| Prototype | Existing information | Glance readability and transitions |
| --- | --- | --- |
| [A · Replace WakaTime](../../tools/U1Preview/screenshots/layout-a-mid-print.png) | WakaTime is hidden for the contextual lease. The other six panels keep their positions and sizes. | The printer status and progress fit the existing slot. Head and material details and the thumbnail are smallest. This makes the smallest spatial change for future compact context. |
| [B · Vertical region](../../tools/U1Preview/screenshots/layout-b-mid-print.png) | All seven panels remain. The capacity and activity plots keep their height and share a narrower dashboard. | The printer gets a dedicated portrait region with room for two-column head details. Commit and cost summaries use narrower text columns. Activation shifts and narrows the existing grid. |
| [C · Horizontal region](../../tools/U1Preview/screenshots/layout-c-mid-print.png) | All seven panels retain their widths and ordering. The capacity and activity plots are shorter. | The state, job, time and tool values have room to remain readable. Activation moves the lower dashboard row up and adds a full-width band suitable for similar passive context. |

Layout C keeps all current information and text columns. The refined band uses its full height for a larger thumbnail, a prominent progress reading and timing, and a high-contrast active head label with larger filament swatches. Preparation leads with machine activity and shows progress only when a subphase reports it. The displayed job name omits the G-code extension.

## Verification

- `dotnet build HomeOps.sln` passed with zero warnings and errors using isolated build output. All 501 .NET tests, 68 JavaScript tests and 34 display helper tests passed.
- Edge captured all three alternatives and representative job states at 1920 × 1080. The suite exercised 33 desktop fixture checks, including idle geometry, job-state transitions, thumbnail failure and recovery, connection loss, and local lease expiry. [Capture folder](../../tools/U1Preview/screenshots/) · [Browser verification report](../../tools/U1Preview/screenshots/verification.json)
- The receiver check used the measured 1280 × 720 viewport, 1.5 device pixel ratio, and 0.6667 iframe scale with the product compatibility shims. Heartbeat sequences advanced in one receiver document. A, B, and C reported 7, 8, and 8 panels respectively with zero failed widgets. [Receiver view of C](../../tools/U1Preview/screenshots/receiver-c-mid-print.png)
- The refined C fixture sweep checked preparation, bed leveling, flow calibration, printing, pause, finalization, completion, error, and stale data at the measured receiver fit. All seven existing widgets kept their original widths. The receiver stayed in the same document throughout this sweep.

## Kontor rollout

On 3 December 2026, BQ restored managed HomeOps after enabling the U1 source and selecting C within the existing Developer Overview profile. Kontor kept its Developer Overview profile and Auto presence policy. Neighboring BQ services retained their processes and readiness. The standalone recorder retained its process and continued writing an owner-initiated job capture during the rollout.

One owned dashboard refresh loaded the new client. The first launch was unconfirmed and the controller recovered automatically. The new receiver document reported eight panels, zero widget failures, the measured receiver fit, and fresh Overview and Claude feeds. HomeOps observed preparation, model printing, and completion of an owner-initiated 89-layer job. It served the job's cached 300 × 300 PNG from the same-origin thumbnail endpoint and showed slicer-scoped remaining only when supported during printing.

Kontor returned to seven panels after the terminal lease expired, in the same receiver document with its heartbeat advancing. The independent recorder closed the same print as complete and continued running. Brief finalization and stale printer data were exercised with receiver fixtures.

## Rollout settings

Use the trusted HomeOps host's existing configuration or secret mechanism. Set the origin to the verified Moonraker LAN origin for your printer. The optional key is only needed if Moonraker requires it.

```json
{
  "Operations": {
    "SnapmakerU1": {
      "Enabled": true,
      "Origin": "http://PRINTER-LAN-ADDRESS:7125"
    }
  },
  "PhysicalDisplay": {
    "DeveloperOverview": {
      "ContextualLayout": "c"
    }
  }
}
```

The layout setting applies to Developer Overview desktop and physical projections. Layout C is the selected installation setting. See [physical display operations](physical-display.md) for the gateway and receiver setup.
