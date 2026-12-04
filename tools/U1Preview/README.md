# Developer Overview U1 fixture preview

## Offline two-indicator design prototype

Open [progress-prototype.html](progress-prototype.html) directly in a browser. It contains the actual 1920 × 1080 layout C board, embedded styles and thumbnail, and ten selectable fixture snapshots. It makes no network requests and scales the whole board to the window width. The controls sit outside the board.

The large **Estimated total job** indicator uses job elapsed / (job elapsed + fresh full-job remaining). It can decrease when an estimate changes; the revised-estimate fixture demonstrates this. It stays below 100% until successful completion. The indicator disappears for paused, finalizing, stale, and unavailable estimates. A smaller independent current-activity indicator appears only for supported timed soak, measured probe counts, or model M73 checkpoints. Model progress is never substituted for total job progress. Existing ETA, elapsed, layers, temperatures, and surrounding board typography are retained.

These are **illustrative design fixtures**, anchored to the 4 December 2026 run (12:43:13–13:44:44), roughly 15 minutes of preparation, a 60-second soak, and 121 probe points during roughly 12:53–12:58. Remaining budgets and intermediate fractions are not reconstructed recorder measurements. Elapsed represents active job time including preparation, excluding known pauses; the pause snapshot freezes its illustrative elapsed reading.

For the opt-in live fixture preview, run `node tools/U1Preview/prototype-preview.mjs`. Regenerate the standalone HTML and two preview PNGs using `node tools/U1Preview/export-prototype.mjs`; this starts a disposable headless Edge instance and a short-lived loopback fixture server, then closes both. Verification checks the two indicators across ten states, estimate revisions, text fit, panel overflow, and zero HTTP resources in the standalone file. Results are saved in `screenshots/prototype-verification.json`. The normal preview below retains the product renderer.

From the repository root, run `node tools/U1Preview/preview.mjs` with Node.js 22 or later. Open the loopback address printed by the command. An optional port argument selects a fixed port.

The preview opens on the selected horizontal layout C. Use **Layout** and **Scenario** to update the existing board in place. The display fetches changes on its usual 10-second poll. **Open board** shows the 1920 × 1080 layout without the controls. **Open receiver** uses the actual receiver iframe fit and compatibility scripts. With a 1280 × 720 browser viewport the receiver scales its 1920 × 1080 board by 2/3. Use **Idle** or **Extended printer offline** to see how each alternative returns to Developer Overview. Stop the fixture server with Ctrl+C.

The preview uses deterministic observations and a fixed simulated start time. The thumbnail is an original fixture illustration rendered into a 480 × 360 PNG from geometry in [render-thumbnail.ps1](render-thumbnail.ps1). The browser reads it through the same URL shape as the production cache endpoint. Fixture images and data stay in this tooling directory.

## Browser verification

Run `node tools/U1Preview/browser.mjs` to launch a disposable headless Edge instance, run the checks, and save PNGs and a JSON report in [screenshots](screenshots/). An optional path argument writes the output elsewhere. Set `HOMEOPS_EDGE_PATH` when Edge is installed outside its default Windows location.

The test reads the same product assets, overview and capacity endpoints, receiver fitting code, and heartbeat script as Developer Overview. It shortens fixture polling in DevTools for the state sweep. It checks the receiver separately at 1280 × 720 CSS pixels and 1.5 device pixel ratio, where the generated PNG is still 1920 × 1080. The receiver check exercises the removed built-ins and their existing compatibility shims in Edge. It uses no HomeOps instance and sends no traffic to the printer or TV.
