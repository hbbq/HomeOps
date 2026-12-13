import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { basename, dirname, join, resolve } from "node:path";
import { setTimeout as wait } from "node:timers/promises";
import { overviewSnapshot, thumbnailPath } from "../tools/U1Preview/fixtures.mjs";

const assets = new URL("../src/HomeOps.Api/wwwroot/", import.meta.url);
const profilePath = "/operations/developer-overview";
const receiverPath = "/operations/physical-display";
const overviewPath = "/api/operations/developer-overview";
const vacuumMapPath = "/api/operations/roborock-s5/map/" + "a".repeat(32);
const failedMapPath = vacuumMapPath.replace(/a{32}$/, "b".repeat(32));
const refreshedMapPath = vacuumMapPath.replace(/a{32}$/, "c".repeat(32));
const vacuumMap = `<svg xmlns="http://www.w3.org/2000/svg" width="520" height="320" viewBox="0 0 520 320">
  <path d="M22 28h201v123h-42v143H22z" fill="#244b60"/>
  <path d="M223 28h80v266H181V151h42z" fill="#4c5267"/>
  <path d="M303 28h193v171H303z" fill="#275b59"/>
  <path d="M303 199h193v95H303z" fill="#4f4267"/>
  <path d="M22 28h474v266H22z M223 28v50m0 38v35h-42v55m0 40v48M303 28v27m0 41v105m0 40v53m0-95h193" fill="none" stroke="#a0bac8" stroke-width="6" stroke-linejoin="round"/>
  <path d="M263 271V78h160v72h-89V114h123v48H323V61h151v119H315V75H186V48H43v220h108V62H59v192h77V76H74v165h46V91H88v133h16V107h85v-7" fill="none" stroke="#86e6dc" stroke-width="3" stroke-linejoin="round" stroke-linecap="round"/>
  <rect x="250" y="267" width="26" height="16" rx="4" fill="#c9def0"/>
  <circle cx="189" cy="100" r="11" fill="#83e7dc" stroke="#1c4955" stroke-width="4"/>
</svg>`;
const artifacts = resolve(process.argv[2] ?? ".artifacts/developer-overview");
const edge = process.env.HOMEOPS_EDGE_PATH ?? "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe";
const temp = await realpath(tmpdir());
const profile = await mkdtemp(join(temp, "homeops-developer-browser-"));
const browser = spawn(edge, ["--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--remote-debugging-port=0", "--user-data-dir=" + profile, "about:blank"], { windowsHide: true, stdio: "ignore" });
const browserClosed = new Promise(done => browser.once("close", done));
let startupError;
browser.on("error", error => { startupError = error; });

const stamp = milliseconds => new Date(milliseconds).toISOString();
const days = length => Array.from({ length }, (_, i) => ({ date: stamp(Date.UTC(2026, 10, i + 1)).slice(0, 10), value: null }));
const activity = Object.fromEntries(["codex", "wakaTime", "localCommits", "githubCommits"].map(key => [key, { days: days(14) }]));
let receiver = false;
let heartbeat;
let offline;
let summary;
let officeWeather;
let contextualLayout;
let printerActive;
let waitingSessions;
let vacuumPanel;
let fableReset;
let mapRequests = 0;
const server = createServer(async (req, res) => {
  const path = new URL(req.url, "http://localhost").pathname;
  const json = (data, status = 200) => res.writeHead(status, { "Content-Type": "application/json", "Cache-Control": "no-store" }).end(JSON.stringify(data));
  if (path === overviewPath) {
    const now = Date.now();
    const overview = overviewSnapshot(now, contextualLayout, "mid-print", now);
    const contextualPanels = printerActive ? overview.contextualPanels ?? [] : [];
    if (waitingSessions?.length) contextualPanels.push({
      kind: "codex-waiting-for-input", priority: 75, freshness: "fresh",
      freshUntil: stamp(now + 60_000), expiresAt: stamp(now + 120_000),
      content: { count: waitingSessions.length, sessions: waitingSessions },
    });
    if (vacuumPanel) contextualPanels.push(vacuumPanel);
    return json({
      ...(waitingSessions || vacuumPanel ? overview : { activity, openAi: { days: days(30) } }),
      serverTime: stamp(now),
      status: officeWeather,
      codexMonitor: summary, contextualLayout, contextualPanels,
    }, offline ? 503 : 200);
  }
  if (path === thumbnailPath) {
    const thumbnail = await readFile(new URL("../tools/U1Preview/fixture-enclosure.png", import.meta.url));
    return res.writeHead(200, { "Content-Type": "image/png" }).end(thumbnail);
  }
  if ([vacuumMapPath, refreshedMapPath].includes(path)) {
    mapRequests++;
    return res.writeHead(200, { "Content-Type": "image/svg+xml", "Cache-Control": "no-store" }).end(vacuumMap);
  }
  if (path === "/api/operations/claude-capacity") {
    if (!fableReset) return json({ source: { status: "disabled" } });
    const now = Date.now();
    const window = { id: "seven_day_fable", modelScope: "Fable", usedPercent: 0, remainingPercent: 100,
      windowMinutes: 10080, resetsAt: stamp(fableReset), status: "active" };
    return json({ source: { status: "ready", lastObservationAt: stamp(now), data: { windows: [window],
      history: [{ windowId: window.id, usedPercent: 0, timestamp: stamp(now), resetsAt: window.resetsAt, segment: 0 }] } } });
  }
  if (path === "/render-heartbeat" && req.method === "POST") {
    let body = "";
    for await (const chunk of req) body += chunk;
    heartbeat = JSON.parse(body);
    return res.writeHead(204).end();
  }
  try {
    let body;
    let type = "text/html";
    if (path === "/display") {
      body = (await readFile(new URL(receiverPath.slice(1) + "/index.html", assets), "utf8"))
        .replace("__PROFILE_PATH__", profilePath);
    } else if (path === profilePath) {
      body = await readFile(new URL(profilePath.slice(1) + "/index.html", assets), "utf8");
      if (receiver) body = body.replace("<!-- physical display hooks -->",
        '<script src="' + receiverPath + '/compat.js"></script><script src="' + receiverPath + '/heartbeat.js"></script>');
    } else {
      const file = new URL(path.slice(1), assets);
      if (!file.href.startsWith(assets.href)) return res.writeHead(404).end();
      type = path.endsWith(".js") ? "text/javascript" : "text/css";
      body = await readFile(file);
    }
    res.writeHead(200, { "Content-Type": type, "Cache-Control": "no-store" }).end(body);
  } catch {
    res.writeHead(404).end();
  }
});

let ws;
try {
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  const port = await until(async () => {
    if (startupError) throw startupError;
    return readFile(join(profile, "DevToolsActivePort"), "utf8").catch(() => undefined);
  }, "Edge debugger");
  const targets = await fetch("http://127.0.0.1:" + port.split(/\r?\n/)[0] + "/json/list").then(r => r.json());
  ws = new WebSocket(targets.find(row => row.type === "page").webSocketDebuggerUrl);
  await new Promise((resolve, reject) => {
    ws.addEventListener("open", resolve, { once: true });
    ws.addEventListener("error", reject, { once: true });
  });
  const pending = new Map();
  let next = 0;
  ws.addEventListener("message", event => {
    const message = JSON.parse(event.data);
    const request = pending.get(message.id);
    if (!request) return;
    pending.delete(message.id);
    if (message.error) request.reject(new Error(message.error.message));
    else request.resolve(message.result);
  });
  const call = (method, params = {}) => new Promise((resolve, reject) => {
    const id = ++next;
    pending.set(id, { resolve, reject });
    ws.send(JSON.stringify({ id, method, params }));
  });
  const inspect = async () => {
    const result = await call("Runtime.evaluate", {
      expression: "(" + readLayout.toString() + ")(" + JSON.stringify(receiver) + ")",
      returnByValue: true,
    });
    return result.result.value;
  };
  await call("Page.enable");
  await call("Page.addScriptToEvaluateOnNewDocument", {
    source: "(" + function () {
      const set = window.setTimeout.bind(window);
      window.setTimeout = (handler, delay, ...args) => set(handler, delay === 10000 && handler?.name === "poll" ? 45 : delay, ...args);
      if (parent !== window) {
        delete Object.hasOwn;
        delete Array.prototype.at;
        delete Array.prototype.toSorted;
      }
    }.toString() + ")()",
  });
  await mkdir(artifacts, { recursive: true });

  for (const [mode, width, height, dpr] of [["desktop", 1440, 900, 1], ["receiver", 1280, 720, 1.5]]) {
    receiver = mode === "receiver";
    offline = false;
    summary = counts([0, 0, 0]);
    const initialContextualLayout = receiver ? "c" : null;
    contextualLayout = initialContextualLayout;
    printerActive = receiver;
    officeWeather = { indoorTemperature: 22.4, outdoorTemperature: 3.8, weatherSymbol: 2 };
    await call("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: dpr, mobile: false });
    if (receiver) await call("Emulation.setUserAgentOverride", {
      userAgent: "Mozilla/5.0 (Linux; Android 10; Chromecast) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/90.0.4430.0 Safari/537.36",
    });
    await call("Page.navigate", { url: "http://127.0.0.1:" + server.address().port + (receiver ? "/display" : profilePath) });
    const baseline = await until(async () => {
      const layout = await inspect();
      return layout?.counts.join() === "0,0,—" && layout.contextualLayout === initialContextualLayout && layout;
    }, mode + " zero counts");
    assert.equal(baseline.inputVisible, false);
    assert.deepEqual(baseline.metricStates.slice(0, 2), ["zero", "zero"]);
    assert.equal(baseline.panelCount, receiver ? 8 : 7);
    assert.ok(baseline.noOverlap);
    assert.equal(baseline.boardWidth, 1920);
    assert.equal(baseline.boardHeight, 1080);
    assert.equal(baseline.headerHeight, 80);
    assert.deepEqual(baseline.fonts, ["50px", "35px", "38px"]);
    assert.equal(baseline.hasScroll, false);
    assert.ok(baseline.weatherPath);

    const change = async (data, expected, inputVisible) => {
      summary = data;
      const layout = await until(async () => {
        const value = await inspect();
        return value?.counts.join() === expected.join() && value.inputVisible === inputVisible && value;
      }, mode + " " + expected.join());
      assert.ok(layout.noOverlap);
      assert.deepEqual(layout.positions, baseline.positions, "Slots and existing status geometry stay fixed");
      return layout;
    };
    await change(counts([1, 0, 0]), ["1", "0", "—"], false);
    const large = await change(counts([34, 128, 12], "partial"), ["34", "128", "12"], true);
    assert.equal(large.partialCount, 3);
    assert.equal(large.coverageDots, 3);
    assert.ok(large.labels.every(label => label.includes("Partial coverage")));
    assert.equal(large.inputColor, "rgb(245, 203, 107)");
    const { data } = await call("Page.captureScreenshot", { format: "png", clip: { ...large.header, scale: 1 } });
    await writeFile(join(artifacts, mode + "-topbar.png"), Buffer.from(data, "base64"));
    const full = await call("Page.captureScreenshot", { format: "png" });
    await writeFile(join(artifacts, mode + "-board.png"), Buffer.from(full.data, "base64"));

    for (const [value, label, outside] of [[7, "Fog", -19.8], [24, "Heavy sleet", -1.5], [null, "Weather unavailable", 19.8]]) {
      officeWeather = { ...officeWeather, weatherSymbol: value, outdoorTemperature: outside };
      const weatherLayout = await until(async () => {
        const layout = await inspect();
        return layout?.weatherLabel === label && layout;
      }, mode + " " + label);
      assert.ok(weatherLayout.weatherPath && weatherLayout.weatherPath !== baseline.weatherPath);
      assert.ok(weatherLayout.noOverlap);
      assert.deepEqual(weatherLayout.positions, baseline.positions);
    }

    printerActive = true;
    for (const layout of ["a", "b", "c", null, initialContextualLayout]) {
      contextualLayout = layout;
      const view = await until(async () => {
        const value = await inspect();
        return value?.contextualLayout === layout && value;
      }, mode + " contextual layout " + layout);
      assert.equal(view.headerHeight, 80);
      assert.equal(view.panelCount, layout === "b" || layout === "c" ? 8 : 7);
      assert.equal(view.hasScroll, false);
      assert.ok(view.panelsFit);
      assert.deepEqual(view.positions, baseline.positions);
    }

    await change(counts([999, 999, 999]), ["999", "999", "999"], true);
    await change(counts([20, 107, 0]), ["20", "107", "—"], false);
    await change(counts([0, 3, 0], "partial"), ["—", "3", "—"], false);
    await change(null, ["—", "—", "—"], false);
    await change(counts([2, 5, 1], "observedScope", Date.now() + 2000), ["2", "5", "1"], true);
    offline = true;
    const stale = await until(async () => {
      const layout = await inspect();
      return layout?.labels[0].includes("Stale telemetry") && layout;
    }, mode + " expired cached values");
    assert.deepEqual(stale.counts, ["—", "—", "—"]);
    assert.equal(stale.inputVisible, false);
    assert.deepEqual(stale.positions, baseline.positions);
    if (receiver) {
      const missing = await until(() => heartbeat?.panels === 8 && heartbeat?.developerTopbar?.weatherCode === null && heartbeat,
        "receiver heartbeat records missing weather");
      assert.deepEqual(missing.developerTopbar, {
        height: 80, chromiumMajor: 90, weatherCode: null, weatherDrawable: true,
      });

      offline = false;
      officeWeather = { ...officeWeather, weatherSymbol: 7 };
      await until(() => heartbeat?.developerTopbar?.weatherCode === 7, "receiver heartbeat records fog");
      assert.deepEqual(heartbeat.developerTopbar, {
        height: 80, chromiumMajor: 90, weatherCode: 7, weatherDrawable: true,
      });
      assert.deepEqual([heartbeat.viewportWidth, heartbeat.viewportHeight, heartbeat.documentHeight], [1920, 1080, 1080]);
      assert.equal(heartbeat.failedWidgets, 0);
      assert.deepEqual([heartbeat.fit.width, heartbeat.fit.height, heartbeat.fit.pixelRatio, heartbeat.fit.scale], [1280, 720, 1.5, 0.6667]);
      const weather = await call("Runtime.evaluate", {
        expression: "(" + checkWeatherSymbols.toString() + ")(" + JSON.stringify(profilePath) + ")",
        awaitPromise: true, returnByValue: true,
      });
      assert.deepEqual(weather.result.value, [], "All 27 weather paths and the fallback draw within the SVG viewBox");
      contextualLayout = "b";
      fableReset = Date.now() + 2 * 86400_000;
      const withFable = await until(async () => {
        const layout = await inspect();
        return layout?.fable && layout.contextualLayout === "b" && layout;
      }, "Fable occupies a separate quota panel alongside the contextual panel");
      assert.equal(withFable.panelCount, 9);
      assert.ok(withFable.panelsFit);
      assert.deepEqual(withFable.fable, { percent: "100%", hasReset: true, chart: true, fits: true });
      await until(() => heartbeat?.panels === 9 && heartbeat.scopedQuotaPanels === 1 && heartbeat.contextualPanels === 1,
        "receiver heartbeat counts both additional panels");
      fableReset = Date.now() - 1;
      contextualLayout = initialContextualLayout;
      await until(async () => {
        const layout = await inspect();
        return !layout?.fable && layout?.panelCount === 8 && layout.contextualLayout === initialContextualLayout;
      }, "expired Fable panel disappears");
      fableReset = null;
      await verifyContextualPanels(inspect, call, baseline);
      await verifyVacuumPanel(inspect, call, baseline);
    }
    console.log("Verified " + mode + " topbar with a " + width + "×" + height + " viewport");
  }
  await Promise.race([call("Browser.close").catch(() => {}), wait(750)]);
} finally {
  ws?.close();
  server.close();
  if (browser.exitCode === null) browser.kill();
  await browserClosed;
  assert.equal(dirname(profile), temp);
  assert.ok(basename(profile).startsWith("homeops-developer-browser-"));
  await rm(profile, { recursive: true, force: true, maxRetries: 4, retryDelay: 200 });
}

function counts([activeSessions, activeAgents, inputSessions], coverage = "observedScope", expires = Date.now() + 120_000) {
  return { activeSessions, activeAgents, inputSessions, coverage, observedAt: stamp(Date.now()), freshUntil: stamp(expires) };
}

async function verifyContextualPanels(inspect, call, baseline) {
  const printerKind = "snapmaker-u1";
  const waitingKind = "codex-waiting-for-input";
  const awaitPanel = async (kind, rotating, description, matches = () => true, timeout) => {
    const layout = await until(async () => {
      const current = await inspect();
      return current?.contextual.kind === kind && current.contextual.rotating === rotating && matches(current) && current;
    }, description, timeout);
    assert.ok(layout.noOverlap && layout.panelsFit);
    assert.equal(layout.hasScroll, false);
    assert.deepEqual(layout.positions, baseline.positions);
    return layout.contextual;
  };
  const screenshot = async kind => {
    const { data } = await call("Page.captureScreenshot", { format: "png" });
    await writeFile(join(artifacts, "receiver-" + kind + ".png"), Buffer.from(data, "base64"));
  };
  const assertDualProgress = printer => assert.deepEqual(printer.progress, [["Job progress", "49"], ["Print progress", "46"]]);
  const assertRotationDelay = (started, description) => {
    const elapsed = Date.now() - started;
    assert.ok(elapsed >= 9_750 && elapsed <= 12_500, `${description} took ${elapsed} ms`);
  };

  const printerOnly = await awaitPanel(printerKind, false, "printer without rotation");
  assertDualProgress(printerOnly);
  printerActive = false;
  const empty = await awaitPanel(null, false, "base board restored without contextual panels", layout =>
    layout.contextualLayout === null && layout.panelCount === 7);
  assert.deepEqual(empty.mountedKinds, []);

  const now = Date.now();
  const sessions = [
    ["HomeOps", "Review backup alert routing for the workshop and upstairs sensors before the winter maintenance window, including verification for an offline gateway, recovered sensor readings, delayed notifications, and the final handoff to the monitoring dashboard"],
    ["Resident display layout and room occupancy diagnostics for the shared workshop and upstairs rooms", "Choose a room status layout"],
    ["ProjectDelve", "Confirm the migration window"],
    ["AgentController", "Review the updated release checklist"],
    ["Robot", "Choose a battery charging limit"],
    ["TinyConsole", "Review serial port detection"],
    ["Realm", "Approve the export destination"],
  ].map(([project, title], index) => ({ project, title, waitingSince: stamp(now - (48 - index * 6) * 60_000) }));
  summary = counts([9, 17, 0]);
  waitingSessions = sessions;
  const first = await awaitPanel(waitingKind, false, "Codex without rotation and with independent topbar counts", layout =>
    layout.counts[0] === "9" && layout.counts[1] === "17" && !layout.inputVisible);
  const firstShown = Date.now();
  const assertPage = (panel, page, entries) => {
    assert.deepEqual(panel.rows.map(({ title, project }) => ({ title, project })),
      entries.map(({ title, project }) => ({ title, project })));
    assert.deepEqual(panel.page?.match(/\d+/g), [String(page), "3"]);
    assert.match(panel.count, /\b7\b/);
    assert.ok(panel.rows.every(row => row.fits && /\d/.test(row.elapsed)));
    assert.deepEqual(panel.bounds, printerOnly.bounds, "Both contextual views use the same receiver slot");
  };
  assertPage(first, 1, sessions.slice(0, 3));
  assert.ok(first.rows[0].titleClipped, "Long titles clip within the first row");
  assert.ok(first.rows[1].projectClipped, "Long project names clip within the second row");

  const second = await awaitPanel(waitingKind, false, "second Codex page with no other panel", layout =>
    layout.contextual.rows[0]?.title === sessions[3].title, 13_000);
  assertRotationDelay(firstShown, "Paging a single Codex panel");
  assertPage(second, 2, sessions.slice(3, 6));
  waitingSessions = sessions.map((session, index) => index === 3 ? { ...session, title: "Review the approved release checklist" } : session);
  await awaitPanel(waitingKind, false, "updated session stays on the current Codex page", layout =>
    layout.contextual.rows[0]?.title === waitingSessions[3].title);

  summary = counts([9, 17, 7]);
  printerActive = true;
  const printerRotating = await awaitPanel(printerKind, true, "newly activated printer in the shared slot", layout =>
    layout.inputVisible && layout.counts[2] === "7");
  const printerShown = Date.now();
  assert.deepEqual(printerRotating.mountedKinds.toSorted(), [waitingKind, printerKind]);
  assertDualProgress(printerRotating);
  await screenshot(printerKind);

  const third = await awaitPanel(waitingKind, true, "Codex returns on its next page", () => true, 13_000);
  const waitingShown = Date.now();
  assertRotationDelay(printerShown, "Switching from the printer to Codex with recurring feed updates");
  assertPage(third, 3, sessions.slice(6));

  const returnedPrinter = await awaitPanel(printerKind, true, "automatic rotation back to the printer", () => true, 13_000);
  assertRotationDelay(waitingShown, "Switching from Codex to the printer");
  assertDualProgress(returnedPrinter);

  const returnedWaiting = await awaitPanel(waitingKind, true, "Codex pages wrap on its next appearance", () => true, 13_000);
  assertPage(returnedWaiting, 1, sessions.slice(0, 3));
  await screenshot(waitingKind);

  printerActive = false;
  const soleWaiting = await awaitPanel(waitingKind, false, "inactive hidden printer removed from the rotation");
  assertPage(soleWaiting, 1, sessions.slice(0, 3));
  assert.deepEqual(soleWaiting.mountedKinds, [waitingKind]);
  waitingSessions = null;
  await awaitPanel(null, false, "both panels deactivated", layout => layout.contextualLayout === null && layout.panelCount === 7);

  printerActive = true;
  waitingSessions = sessions;
  await awaitPanel(printerKind, true, "simultaneously activated panels show the higher priority printer first");
  waitingSessions = null;
  await awaitPanel(printerKind, false, "printer remains visible after hidden Codex deactivates");
  waitingSessions = sessions.slice(0, 1);
  const newWaiting = await awaitPanel(waitingKind, true, "newly waiting session takes over from the printer");
  assert.deepEqual(newWaiting.rows.map(row => row.title), [sessions[0].title]);
  assert.match(newWaiting.count, /\b1\b/);
  assert.equal(newWaiting.page, "");
  waitingSessions = null;
  assertDualProgress(await awaitPanel(printerKind, false, "printer resumes when the visible Codex panel deactivates"));
}

async function verifyVacuumPanel(inspect, call, baseline) {
  const vacuumKind = "roborock-s5";
  const printerKind = "snapmaker-u1";
  const waitingKind = "codex-waiting-for-input";
  const awaitPanel = async (kind, description, matches = () => true, timeout) => {
    const layout = await until(async () => {
      const current = await inspect();
      return current?.contextual.kind === kind && matches(current) && current;
    }, description, timeout);
    assert.ok(layout.noOverlap && layout.panelsFit);
    assert.equal(layout.hasScroll, false);
    assert.deepEqual(layout.positions, baseline.positions);
    if (kind === vacuumKind) assert.deepEqual(layout.contextual.vacuum.overflow, [], "Map and metrics fit in their contextual slot");
    return layout.contextual;
  };
  const showVacuum = (description, matches, timeout) => awaitPanel(vacuumKind, description,
    layout => matches(layout.contextual.vacuum, layout), timeout);
  const screenshot = async variant => {
    const { data } = await call("Page.captureScreenshot", { format: "png" });
    await writeFile(join(artifacts, "receiver-roborock-s5-" + variant + ".png"), Buffer.from(data, "base64"));
  };
  const now = Date.now();
  const map = { url: vacuumMapPath, fetchedAt: stamp(now - 12_000), freshUntil: stamp(now + 60_000) };
  const envelope = { kind: vacuumKind, freshness: "fresh",
    freshUntil: stamp(now + 60_000), expiresAt: stamp(now + 120_000) };
  const cleaning = { state: "cleaning", batteryPercent: 79, cleaningSeconds: 1014, cleanedAreaM2: 28.4,
    suctionMode: "Balanced", errorCode: null, error: null, observedAt: stamp(now - 2000), map };
  const change = (content = {}, metadata = {}) => {
    vacuumPanel = { ...envelope, priority: content.state === "error" ? 100 : 50, ...metadata,
      content: { ...cleaning, ...content } };
  };

  printerActive = false;
  change();
  const fresh = await showVacuum("fresh Roborock cleaning map", (vacuum, layout) =>
    vacuum.mapFreshness === "fresh" && !layout.contextual.rotating);
  assert.equal(fresh.vacuum.state, "Cleaning");
  assert.match(fresh.vacuum.observation, /^Status updated \d+ s ago$/);
  assert.match(fresh.vacuum.caption, /^Map updated \d+ s ago$/);
  assert.equal(fresh.vacuum.image, vacuumMapPath);
  assert.equal(fresh.vacuum.imageFit, "contain");
  assert.deepEqual(fresh.vacuum.imageSize, [520, 320]);
  assert.deepEqual(fresh.vacuum.metrics, [["Battery", "79%"], ["Cleaning time", "16 min"], ["Area cleaned", "28.4 m²"], ["Suction", "Balanced"]]);
  await screenshot("cleaning");

  const previousMapRequests = mapRequests;
  change({ batteryPercent: 78, cleanedAreaM2: 29 });
  await showVacuum("Roborock metrics refresh without reloading the same image", vacuum => vacuum.metrics[0][1] === "78%");
  assert.equal(mapRequests, previousMapRequests);

  for (const layout of ["a", "b", "c"]) {
    contextualLayout = layout;
    await showVacuum("Roborock map in layout " + layout, (vacuum, current) =>
      current.contextualLayout === layout && vacuum.mapFreshness === "fresh");
  }

  const geometry = {
    image: { x: 0, y: 0, width: 520, height: 320 },
    roomLabel: "Vardagsrum, matsalsdel",
    robot: { x: 189, y: 100 },
    room: { x: 22, y: 28, width: 201, height: 123 },
    recentPath: { x: 88, y: 90, width: 103, height: 134 },
  };
  const requestsBeforeFocus = mapRequests;
  change({ map: { ...map, run: 1, geometry } });
  const focused = await showVacuum("adaptive Roborock canvas paints a cached image", vacuum => vacuum.focused);
  assert.equal(focused.vacuum.image, null);
  assert.ok(focused.vacuum.frame.height >= focused.bounds.height * 0.85);
  assert.ok(focused.vacuum.frame.left > focused.vacuum.readings.right);
  assert.match(focused.vacuum.caption, /^Vardagsrum, matsalsdel/);
  assert.equal(mapRequests, requestsBeforeFocus, "Geometry on an existing cache key does not reload the image");
  await screenshot("focused");
  change({ map: { ...map, run: 1, geometry, freshUntil: stamp(now - 1000) } });
  const lastKnown = await showVacuum("stale map retains the last known room", vacuum => vacuum.mapFreshness === "stale");
  assert.match(lastKnown.vacuum.caption, /^Vardagsrum, matsalsdelLast known · \d+ s ago$/);
  await screenshot("last-known");
  change({ map: { ...map, run: 1, geometry: { ...geometry, robot: null } } });
  await showVacuum("Roborock falls back to the full map without a valid robot position", vacuum =>
    vacuum.image === vacuumMapPath && !vacuum.focused);

  change({ state: "returning", map: { ...map, url: refreshedMapPath, fetchedAt: stamp(now), freshUntil: stamp(now + 65_000) } });
  const returned = await showVacuum("Roborock returning and fresh map replacement", vacuum => vacuum.image === refreshedMapPath);
  assert.equal(returned.vacuum.state, "Returning to dock");
  change({ state: "paused", map: { ...map, url: refreshedMapPath, freshUntil: stamp(now - 1000) } });
  const staleMap = await showVacuum("Roborock paused with a stale cached map", vacuum => vacuum.mapFreshness === "stale");
  assert.equal(staleMap.vacuum.state, "Paused");
  assert.equal(staleMap.vacuum.image, refreshedMapPath);
  assert.match(staleMap.vacuum.caption, /^Map stale · \d+ s ago$/);
  assert.match(staleMap.vacuum.observation, /^Status updated /);
  await screenshot("stale-map");

  change({ state: "error", batteryPercent: 0, cleaningSeconds: 0, cleanedAreaM2: 0, suctionMode: null,
    errorCode: 5, error: "Main brush jammed", map: null });
  const error = await showVacuum("Roborock error with no map", vacuum => vacuum.state === "Error" && vacuum.mapFreshness === "unavailable");
  assert.equal(error.vacuum.error, "Main brush jammed · Error code 5");
  assert.deepEqual(error.vacuum.metrics.map(([, value]) => value), ["0%", "0 min", "0 m²", "Unavailable"]);
  assert.equal(error.vacuum.image, null);
  assert.equal(error.vacuum.placeholder, "Map unavailable");
  await screenshot("unavailable-map");

  change({ state: "paused", map: { ...map, url: failedMapPath } }, { freshness: "stale" });
  const failed = await showVacuum("Roborock map request failure falls back to unavailable", vacuum =>
    vacuum.state === "Paused" && vacuum.mapFreshness === "unavailable");
  assert.match(failed.vacuum.observation, /^Status data stale/);
  assert.equal(failed.vacuum.image, null);
  assert.equal(failed.vacuum.placeholder, "Map unavailable");

  change({ state: "docked" });
  await awaitPanel(null, "docked Roborock restores the normal board", layout => layout.panelCount === 7);
  printerActive = true;
  await awaitPanel(printerKind, "printer without the docked vacuum");
  change();
  const printerAndVacuum = await showVacuum("newly active Roborock shares the slot with the printer", (vacuum, layout) =>
    vacuum.mapFreshness === "fresh" && layout.contextual.rotating);
  assert.deepEqual(printerAndVacuum.mountedKinds, [vacuumKind, printerKind]);
  assert.deepEqual(printerAndVacuum.bounds, fresh.bounds);

  printerActive = false;
  waitingSessions = [{ project: "HomeOps", title: "Review the operations checklist", waitingSince: stamp(now - 60_000) }];
  const waitingAndVacuum = await awaitPanel(waitingKind, "newly waiting Codex shares the slot with Roborock",
    layout => layout.contextual.rotating);
  assert.deepEqual(waitingAndVacuum.mountedKinds, [waitingKind, vacuumKind]);
  assert.deepEqual(waitingAndVacuum.bounds, fresh.bounds);

  printerActive = true;
  const all = await awaitPanel(printerKind, "all three contextual panels share one slot", layout => layout.contextual.rotating);
  assert.deepEqual(all.mountedKinds, [printerKind, waitingKind, vacuumKind]);
  await showVacuum("Roborock returns during automatic three-panel rotation", (vacuum, layout) =>
    vacuum.mapFreshness === "fresh" && layout.contextual.rotating, 13_000);
  const next = await awaitPanel(waitingKind, "Codex follows Roborock in the rotation", layout => layout.contextual.rotating, 13_000);
  assert.deepEqual(next.bounds, fresh.bounds);

  vacuumPanel = null;
  waitingSessions = null;
  const restored = await awaitPanel(printerKind, "printer remains when Roborock and Codex deactivate",
    layout => !layout.contextual.rotating);
  assert.deepEqual(restored.mountedKinds, [printerKind]);
  printerActive = false;
  await awaitPanel(null, "normal board restored after the shared slot is empty", layout => layout.panelCount === 7);
}

async function until(read, description, timeout = 9_000) {
  const deadline = Date.now() + timeout;
  while (Date.now() < deadline) {
    const value = await read();
    if (value) return value;
    await wait(35);
  }
  throw new Error("Timed out waiting for " + description);
}

function readLayout(receiver) {
  const frame = receiver ? document.querySelector("iframe") : null;
  const doc = frame?.contentDocument ?? (!receiver ? document : null);
  const board = doc?.getElementById("board");
  const metrics = Array.from(doc?.querySelectorAll(".codex-monitor-count") ?? []);
  if (!board || metrics.length !== 3) return null;
  const rect = node => node.getBoundingClientRect();
  const header = rect(doc.querySelector(".status-bar"));
  const frameRect = frame ? rect(frame) : { x: 0, y: 0 };
  const frameScale = frame ? frameRect.width / frame.offsetWidth : 1;
  const bounds = node => [rect(node).left, rect(node).width];
  const positions = ["#clock", ".office-weather", "#connection", ".codex-monitor-counts"]
    .map(selector => bounds(doc.querySelector(selector))).concat(metrics.map(bounds));
  const noOverlap = metrics.every((node, i) => {
    const icon = rect(node.querySelector("svg"));
    const text = rect(node.querySelector("strong"));
    const previous = i === 0 ? rect(doc.querySelector("#weather-symbol")) : rect(metrics[i - 1]);
    return icon.left >= previous.right && icon.right <= text.left && text.right <= rect(node).right;
  }) && rect(metrics[2]).right <= rect(doc.querySelector("#connection")).left;
  const style = (...args) => doc.defaultView.getComputedStyle(...args);
  const inputStyle = style(metrics[2]);
  const weather = doc.getElementById("weather-symbol");
  const elements = Array.from(doc.querySelectorAll(".panel:not([hidden])"));
  const panels = elements.map(rect);
  const boardBounds = rect(board);
  const tolerance = 0.05;
  const panelsFit = panels.every((panel, index) =>
    panel.top + tolerance >= header.bottom && panel.left + tolerance >= boardBounds.left &&
    panel.right <= boardBounds.right + tolerance && panel.bottom <= boardBounds.bottom + tolerance &&
    panels.slice(index + 1).every(other => panel.right <= other.left + tolerance || other.right <= panel.left + tolerance ||
      panel.bottom <= other.top + tolerance || other.bottom <= panel.top + tolerance));
  const panel = doc.getElementById("contextual-panel");
  const shown = node => Boolean(node?.getClientRects().length) && style(node).visibility === "visible";
  const contains = (outer, inner) => inner.top + tolerance >= outer.top && inner.left + tolerance >= outer.left &&
    inner.right <= outer.right + tolerance && inner.bottom <= outer.bottom + tolerance;
  const clipped = node => node.scrollWidth > node.clientWidth || node.scrollHeight > node.clientHeight;
  const fable = doc.querySelector("#claude-fable:not([hidden])");
  const rows = Array.from(panel?.querySelectorAll(".codex-waiting-row") ?? []).filter(shown);
  const map = panel?.querySelector(".vacuum-map");
  const image = map?.querySelector(".vacuum-map-image");
  const viewport = map?.querySelector(".vacuum-map-viewport");
  const placeholder = map?.querySelector(".vacuum-map-frame span");
  const error = panel?.querySelector(".vacuum-error");
  const vacuumFields = Array.from(panel?.querySelectorAll(".vacuum-header > *, .vacuum-map-frame, .vacuum-map-caption, .vacuum-room, .vacuum-metric > *, .vacuum-error") ?? [])
    .filter(shown);
  const contextual = {
    kind: panel?.dataset.contextualKind ?? null,
    rotating: shown(doc.querySelector(".contextual-rotation")),
    mountedKinds: Array.from(doc.querySelectorAll("[data-contextual-kind]"), node => node.dataset.contextualKind),
    progress: Array.from(panel?.querySelectorAll("[role=progressbar]") ?? [], node =>
      [node.getAttribute("aria-label"), node.getAttribute("aria-valuenow")]),
    count: panel?.querySelector(".codex-waiting-count")?.textContent,
    page: panel?.querySelector(".codex-waiting-page")?.textContent,
    bounds: panel ? rect(panel).toJSON() : null,
    vacuum: map ? {
      frame: rect(map.querySelector(".vacuum-map-frame")).toJSON(),
      readings: rect(panel.querySelector(".vacuum-readings")).toJSON(),
      state: panel.querySelector(".vacuum-state").textContent,
      observation: panel.querySelector(".vacuum-observation").textContent,
      metrics: Array.from(panel.querySelectorAll(".vacuum-metric"), metric =>
        [metric.querySelector("dt").textContent, metric.querySelector("dd").textContent]),
      error: shown(error) ? error.textContent : null,
      mapFreshness: map.dataset.freshness,
      caption: map.querySelector("figcaption").textContent,
      placeholder: shown(placeholder) ? placeholder.textContent : null,
      image: shown(image) ? image.getAttribute("src") : null,
      imageSize: shown(image) ? [image.naturalWidth, image.naturalHeight] : null,
      imageFit: shown(image) ? style(image).objectFit : null,
      focused: shown(viewport) && viewport.width > 300 && viewport.height > 100 &&
        viewport.getContext("2d").getImageData(0, 0, viewport.width, viewport.height).data.some((value, i) => i % 4 === 3 && value > 0),
      overflow: vacuumFields.filter(node => !contains(rect(panel), rect(node)) ||
        node.scrollWidth > node.clientWidth || node.scrollHeight > node.clientHeight + 1)
        .map(node => [node.tagName, node.className, node.clientWidth, node.scrollWidth, node.clientHeight, node.scrollHeight])
        .concat([image, viewport].filter(node => shown(node) &&
          !contains(rect(map.querySelector(".vacuum-map-frame")), rect(node))).map(node => [node.className])),
    } : null,
    rows: rows.map((row, index) => {
      const title = row.querySelector(".codex-waiting-title");
      const project = row.querySelector(".codex-waiting-project");
      const elapsed = row.querySelector(".codex-waiting-elapsed");
      const bounds = rect(row);
      const cells = [project, title, elapsed].map(rect);
      return {
        title: title.textContent, project: project.textContent, elapsed: elapsed.textContent,
        titleClipped: clipped(title), projectClipped: clipped(project),
        fits: contains(rect(panel), bounds) && cells.every(cell => contains(bounds, cell)) &&
          cells[0].right <= cells[1].left + tolerance && cells[1].right <= cells[2].left + tolerance &&
          (index === 0 || rect(rows[index - 1]).bottom <= bounds.top + tolerance),
      };
    }),
  };
  return {
    counts: metrics.map((node, i) => i === 2 && inputStyle.visibility !== "visible" ? "—" : node.querySelector("strong").textContent),
    labels: metrics.map(node => node.getAttribute("aria-label")),
    partialCount: metrics.filter(node => node.dataset.coverage === "partial").length,
    metricStates: metrics.map(node => node.dataset.state),
    inputVisible: inputStyle.visibility === "visible", inputColor: inputStyle.color,
    positions, noOverlap, boardWidth: board.offsetWidth, boardHeight: board.offsetHeight,
    panelCount: elements.length, panelsFit,
    fable: fable && {
      percent: fable.querySelector(".capacity-percent").textContent,
      hasReset: fable.querySelector(".capacity-reset").dataset.known === "true",
      chart: Boolean(fable.querySelector(".capacity-plot .ow-teal")),
      fits: Array.from(fable.querySelectorAll(".capacity-values > *, .capacity-plot"), node =>
        contains(rect(fable.querySelector(".capacity-body")), rect(node))).every(Boolean),
    },
    contextualLayout: board.dataset.contextualLayout ?? null, contextual,
    headerHeight: doc.querySelector(".status-bar").offsetHeight,
    fonts: ["#clock", "#indoor strong", ".codex-monitor-count strong"].map(selector => style(doc.querySelector(selector)).fontSize),
    hasScroll: doc.documentElement.scrollHeight > doc.defaultView.innerHeight || doc.documentElement.scrollWidth > doc.defaultView.innerWidth,
    weatherLabel: weather.getAttribute("aria-label"),
    weatherPath: weather.querySelector("svg path")?.getAttribute("d"),
    coverageDots: metrics.filter(node => style(node, "::after").width === "6px" && style(node).borderBottomWidth === "0px").length,
    header: {
      x: frameRect.x + header.x * frameScale, y: frameRect.y + header.y * frameScale,
      width: header.width * frameScale, height: header.height * frameScale,
    },
  };
}
async function checkWeatherSymbols(profilePath) {
  const view = document.querySelector("iframe").contentWindow;
  const { renderWeatherSymbol } = await view.eval("import(" + JSON.stringify(profilePath + "/app.js") + ")");
  const clone = view.document.getElementById("weather-symbol").cloneNode(true);
  clone.removeAttribute("id");
  clone.setAttribute("aria-hidden", "true");
  clone.style.position = "absolute";
  clone.style.left = "-1000px";
  view.document.body.append(clone);
  try {
    const path = clone.querySelector("path");
    const codes = [null, ...Array.from({ length: 27 }, (_, i) => i + 1)];
    return codes.filter(code => {
      renderWeatherSymbol(clone, code);
      const ink = path.getBBox();
      const style = view.getComputedStyle(path);
      const strokeRadius = parseFloat(style.strokeWidth) / 2;
      return !(ink.width > 0 || ink.height > 0) || style.stroke === "none" || !(strokeRadius > 0) ||
        ink.x - strokeRadius < 0 || ink.y - strokeRadius < 0 ||
        ink.x + ink.width + strokeRadius > 24 || ink.y + ink.height + strokeRadius > 24;
    });
  } finally {
    clone.remove();
  }
}
