# Developer Overview U1 fixture preview

From the repository root, run `node tools/U1Preview/preview.mjs` with Node.js 22 or later. Open the loopback address printed by the command. An optional port argument selects a fixed port.

The preview opens on the selected horizontal layout C. Use **Layout** and **Scenario** to update the existing board in place. The display fetches changes on its usual 10-second poll. **Open board** shows the 1920 × 1080 layout without the controls. **Open receiver** uses the actual receiver iframe fit and compatibility scripts. With a 1280 × 720 browser viewport the receiver scales its 1920 × 1080 board by 2/3. Use **Idle** or **Extended printer offline** to see how each alternative returns to Developer Overview. Stop the fixture server with Ctrl+C.

The preview uses deterministic observations and a fixed simulated start time. The thumbnail is an original fixture illustration rendered into a 480 × 360 PNG from geometry in [render-thumbnail.ps1](render-thumbnail.ps1). The browser reads it through the same URL shape as the production cache endpoint. Fixture images and data stay in this tooling directory.

## Browser verification

Run `node tools/U1Preview/browser.mjs` to launch a disposable headless Edge instance, run the checks, and save PNGs and a JSON report in [screenshots](screenshots/). An optional path argument writes the output elsewhere. Set `HOMEOPS_EDGE_PATH` when Edge is installed outside its default Windows location.

The test reads the same product assets, overview and capacity endpoints, receiver fitting code, and heartbeat script as Developer Overview. It shortens fixture polling in DevTools for the state sweep. It checks the receiver separately at 1280 × 720 CSS pixels and 1.5 device pixel ratio, where the generated PNG is still 1920 × 1080. The receiver check exercises the removed built-ins and their existing compatibility shims in Edge. It uses no HomeOps instance and sends no traffic to the printer or TV.
