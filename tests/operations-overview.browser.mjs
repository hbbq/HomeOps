import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { basename, dirname, join, resolve } from "node:path";
import { setTimeout as wait } from "node:timers/promises";

const [artifacts, live = "http://localhost:54110", mode] = process.argv.slice(2);
const ids = ["a", "c", "d"];
assert.ok(artifacts, "Specify a screenshot directory.");
await mkdir(resolve(artifacts), { recursive: true });
const sourceRoot = new URL("../src/HomeOps.Api/wwwroot/operations/", import.meta.url);
const manifest = await readFile(new URL("../docs/operations-center/overview-information-manifest.v1.json", import.meta.url), "utf8");
const fixture = await fetch(live + "/api/operations/overview").then(response => { assert.ok(response.ok); return response.json(); });
const edge = process.env.HYBRID_EDGE_PATH ?? "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe";
const tempRoot = await realpath(tmpdir());
const profile = await mkdtemp(join(tempRoot, "homeops-overview-browser-"));
const browser = spawn(edge, [
  "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--remote-debugging-port=0", "--user-data-dir=" + profile, "about:blank",
], { windowsHide: true, stdio: "ignore" });
const closed = new Promise(done => browser.once("close", done));
let startError;
browser.on("error", error => { startError = error; });

let state = fixture;
let updateAttempts = false;
let apiRequests = 0;
const server = createServer(async (req, res) => {
  const path = new URL(req.url, "http://localhost").pathname;
  if (path === "/api/operations/overview") {
    apiRequests++;
    if (!state) { res.writeHead(503).end(); return; }
    const payload = structuredClone(state);
    if (updateAttempts) for (const row of Object.values(payload.sources)) {
      row.lastAttemptAt = new Date().toISOString();
    }
    respond("application/json", JSON.stringify(payload));
    return;
  }
  if (path === "/operations/overview/information-manifest.v1.json") {
    respond("application/json", manifest);
    return;
  }
  const name = /^\/operations\/overview-[acd]$/.test(path) ? "overview/display.html" : path.slice("/operations/".length);
  if (!/^(overview|hybrid)\/[a-z.0-9-]+\.(html|js|css|json)$/.test(name)) { res.writeHead(404).end(); return; }
  const types = { html: "text/html", js: "text/javascript", css: "text/css", json: "application/json" };
  const content = await readFile(new URL(name, sourceRoot)).catch(() => undefined);
  if (!content) { res.writeHead(404).end(); return; }
  respond(types[name.split(".").at(-1)], content);

  function respond(type, payload) {
    res.writeHead(200, { "Content-Type": type + "; charset=utf-8", "Cache-Control": "no-store" }).end(payload);
  }
});

const reports = [];
let page;
try {
  const activePort = await eventually(async () => {
    if (startError) throw startError;
    if (browser.exitCode !== null) throw new Error("Edge exited before starting.");
    return readFile(join(profile, "DevToolsActivePort"), "utf8").catch(() => undefined);
  });
  await new Promise(done => server.listen(0, "127.0.0.1", done));
  const origin = "http://127.0.0.1:" + server.address().port;
  const targets = await fetch("http://127.0.0.1:" + activePort.split(/\r?\n/)[0] + "/json/list").then(response => response.json());
  page = await connect(targets.find(item => item.type === "page").webSocketDebuggerUrl);
  await page.send("Page.enable");
  await page.send("Emulation.setDeviceMetricsOverride", {
    width: 1920, height: 1080, deviceScaleFactor: 1, mobile: false,
  });
  if (mode !== "fixtures") {
    for (const id of ids) {
      await open(live, id);
      await assertInventory(fixture);
      await inspect(id, "live");
    }
  }
  for (const id of ids) {
    await open(origin, id);
    await assertInventory(fixture);
    assert.ok(await page.evaluate(`[
      "Mätserie · 24 h", "med ocommittat arbete", "Commits · 7 dagar", "Trend —",
      "Driftstatus", "Runtime igång", "Cloudflare", "Google"
    ].every(text => !document.getElementById("board").textContent.includes(text)) &&
      !document.querySelector('[data-widget=bq]').textContent.includes("registrerade")`));
    await inspect(id, id === "d" ? "comparison" : "refined");
  }

  state = groupedEvents(fixture);
  await open(origin, "d");
  const grouped = await page.evaluate(`Array.from(document.querySelectorAll(".activity-list li"), row => ({
    name: row.querySelector(".event-system")?.textContent,
    count: row.querySelector(".event-count")?.textContent,
    time: row.querySelector(".event-time")?.dateTime
  }))`);
  const anchor = Date.parse(fixture.serverTime);
  assert.deepEqual(grouped.slice(0, 3), [
    { name: "AgentController / QA Visible", count: "×3", time: new Date(anchor).toISOString() },
    { name: "BQ / QA service", count: "×2", time: new Date(anchor - 60000).toISOString() },
    { name: "AgentController / Different project", time: new Date(anchor - 120000).toISOString() }
  ]);
  assert.ok(await page.evaluate(`[...document.querySelectorAll(".activity-list .event-system")].slice(0, 3)
    .every(node => node.scrollWidth <= node.clientWidth + 1)`));
  await inspect("d", "grouping");

  await page.send("Page.addScriptToEvaluateOnNewDocument", {
    source: "const originalSetTimeout = window.setTimeout; window.setTimeout = (fn, ms, ...args) => originalSetTimeout(fn, ms === 10000 ? 280 : ms, ...args);"
  });
  state = stress(fixture);
  updateAttempts = true;
  for (const id of ids) {
    await open(origin, id);
    await eventually(() => page.evaluate("document.querySelector('[data-widget=attention]').textContent.includes('ytterligare')"));
    assert.ok(await page.evaluate("document.body.textContent.includes('QA ACTIVE')"));
    await assertInventory(state);
    assert.equal(await page.evaluate("document.querySelectorAll('.ow-capacity-list .ow-window').length"),
      state.sources.codexCapacity.data.windows.length);
    assert.ok(await page.evaluate("document.querySelector('[data-widget=codex]').textContent.includes('Övriga')"));
    assert.ok(await page.evaluate("!document.body.textContent.includes('QUANT HIDDEN') && !document.body.textContent.includes('ROUTINE HIDDEN')"));
    await inspect(id, "attention");
  }
  await page.evaluate(`window.overviewBefore = [...document.querySelectorAll(".panel")].map(node =>
    [node, JSON.stringify(node.getBoundingClientRect())]); true`);
  const before = apiRequests;
  state = null;
  await eventually(() => page.evaluate("document.querySelector('[data-connection=offline]')?.textContent.includes('Frånkopplad')"));
  assert.ok(await page.evaluate("document.body.textContent.includes('QA ACTIVE')"));
  state = missing(fixture);
  await eventually(() => page.evaluate("document.querySelector('[data-connection=online]') !== null"));
  assert.ok(await page.evaluate(`window.overviewBefore.every(([node, rect]) =>
    node.isConnected && JSON.stringify(node.getBoundingClientRect()) === rect)`));
  assert.ok(apiRequests - before < 8, "One feed requests the cache, shared by all panels.");
  for (const id of ids) {
    await open(origin, id);
    assert.ok(await page.evaluate("document.querySelector('[data-widget=codex]').textContent.includes('saknas')"));
    await inspect(id, "missing");
  }

  state = structuredClone(fixture);
  const wx = state.sources.smhiWarnings;
  wx.status = "ready";
  wx.freshness = "fresh";
  wx.data = { geographicCoverageComplete: true, retrievedAt: fixture.serverTime, warnings: [
    { id: "qa-smhi", level: "ORANGE", levelLabel: "Orange varning", title: "Snöfall i kombination med vind",
      area: "Syntetiskt område", publishedAt: fixture.serverTime, endsAt: null },
  ] };
  for (const id of ids) {
    await open(origin, id);
    assert.ok(await page.evaluate("document.querySelector('[data-widget=attention]').textContent.includes('Orange varning')"));
    assert.ok(await page.evaluate("document.querySelector('[data-widget=attention]').textContent.includes('Tidskillnad mellan')"));
    await inspect(id, "weather");
  }

  await writeFile(join(artifacts, "layout-metrics.json"),
    JSON.stringify({ comparisonSnapshotAt: fixture.serverTime, reports }, null, 2) + "\n");
  assert.ok(reports.every(report => report.width === 1920 && report.height === 1080 && report.overflow.length === 0 &&
    report.quotaOverlap === 0),
    "An Overview view overflows. See layout-metrics.json and the screenshots.");
} finally {
  if (page) {
    await Promise.race([page.send("Browser.close").catch(() => {}), wait(700)]);
    page.close();
  }
  server.close();
  if (browser.exitCode === null) {
    await Promise.race([closed, wait(2500)]);
    if (browser.exitCode === null) browser.kill();
  }
  await closed;
  assert.equal(dirname(profile), tempRoot);
  assert.ok(basename(profile).startsWith("homeops-overview-browser-"));
  await rm(profile, { recursive: true, force: true, maxRetries: 4, retryDelay: 200 });
}

async function open(origin, id) {
  await page.send("Page.navigate", { url: origin + "/operations/overview-" + id });
  await eventually(() => page.evaluate("document.getElementById('board')?.dataset.profile === 'overview-" + id +
    "' && document.querySelector('[data-connection=online]') !== null"));
  await page.evaluate("document.fonts.ready.then(() => true)");
}

async function assertInventory(snapshot) {
  const { home, gitLocal, services, resident } = snapshot.sources;
  const expected = [home.data.measurements.filter(row => row.kind === "temperature").length,
    gitLocal.data.repositories.length, services.data.services.length,
    resident.data.instances.filter(row => row.enabled).length];
  const actual = await page.evaluate(`[
    ".ow-home-grid > li", ".ow-repo-table tbody tr", ".ow-services > li", ".ow-resident-table tbody tr"
  ].map(selector => document.querySelectorAll(selector).length)`);
  assert.deepEqual(actual, expected);
}

async function inspect(id, scenario) {
  const metrics = await page.evaluate("(" + (() => {
    const round = value => Math.round(value * 10) / 10;
    const board = document.getElementById("board").getBoundingClientRect();
    const panels = [...document.querySelectorAll(".panel")].map(panel => {
      const body = panel.querySelector(".panel-body");
      const inner = body.getBoundingClientRect();
      const rect = panel.getBoundingClientRect();
      const last = Math.max(inner.y, ...Array.from(body.children, child => child.getBoundingClientRect().bottom));
      return {
        widget: panel.dataset.widget, x: round(rect.x), y: round(rect.y), width: round(rect.width), height: round(rect.height),
        overflowX: Math.max(0, body.scrollWidth - body.clientWidth),
        overflowY: Math.max(0, Math.round(last - inner.bottom), body.scrollHeight - body.clientHeight),
        failed: panel.dataset.failed === "true"
      };
    });
    const statusBar = document.querySelector(".overview-status");
    const header = statusBar.getBoundingClientRect();
    const overflows = statusBar.scrollWidth > statusBar.clientWidth + 1 || statusBar.scrollHeight > statusBar.clientHeight + 1;
    if (overflows) panels.push({ widget: "status", overflowX: statusBar.scrollWidth - statusBar.clientWidth,
      overflowY: statusBar.scrollHeight - statusBar.clientHeight, failed: false });
    const footer = document.querySelector(".ow-capacity-footer")?.getBoundingClientRect();
    const quotaOverlap = footer ? [...document.querySelectorAll(".ow-window")].filter(window => {
      const pane = window.getBoundingClientRect();
      const contentBottom = Math.max(...Array.from(window.children, child => child.getBoundingClientRect().bottom));
      return contentBottom > Math.min(pane.bottom, footer.top) + 1;
    }).length : 0;
    return { width: document.documentElement.scrollWidth, height: document.documentElement.scrollHeight,
      board: [board.width, board.height], header: { width: header.width, height: header.height }, panels, quotaOverlap,
      overflow: panels.filter(panel => panel.overflowX > 1 || panel.overflowY > 1 || panel.failed)
        .map(({ widget, overflowX, overflowY, failed }) => ({ widget, overflowX, overflowY, failed })) };
  }).toString() + ")()");
  reports.push({ id, scenario, ...metrics });
  console.log(JSON.stringify({ id, scenario, width: metrics.width, height: metrics.height,
    overflow: metrics.overflow, quotaOverlap: metrics.quotaOverlap }));
  const { data } = await page.send("Page.captureScreenshot", { format: "png", captureBeyondViewport: false, fromSurface: true });
  await writeFile(join(artifacts, "overview-" + id + "-" + scenario + ".png"), Buffer.from(data, "base64"));
}

function groupedEvents(snapshot) {
  const copy = structuredClone(snapshot);
  const base = Date.parse(snapshot.serverTime);
  function event(id, source, project, type, minutes, text) {
    return { id: "qa-" + id, source, project, type, sourceTime: new Date(base - minutes * 60000).toISOString(),
      observedAt: snapshot.serverTime, origin: "event", severity: "info", text };
  }
  const start = "Implementationskörning startade";
  const restart = "Tjänsten startades om.";
  copy.activity = [
    event(1, "agentController", "QA Visible", "implement_started", 0, start),
    event(2, "services", "QA service", "serviceRestarted", 1, restart),
    event(3, "agentController", "Different project", "implement_started", 2, start),
    event(4, "agentController", "QA Visible", "implement_started", 12, start),
    event(5, "services", "QA service", "serviceRestarted", 20, restart),
    event(6, "agentController", "QA Visible", "implement_started", 37, start),
    event(7, "agentController", "QA Visible", "implement_started", 46, start)
  ];
  return copy;
}

function stress(snapshot) {
  const fixture = structuredClone(snapshot);
  const sources = fixture.sources;
  const ts = fixture.serverTime;
  const long = "Syntetiskt långt projektnamn med flera delar";
  const repo = sources.gitLocal.data.repositories[0];
  const item = repo.worktrees.find(tree => tree.kind === "primary");
  for (let index = 1; index <= 5; index++) {
    sources.gitLocal.data.repositories.push({ name: long + " " + index, id: "qa-" + index,
      worktrees: [{ ...item, status: "dirty", untrackedFiles: 987654321, ahead: 123456, conflictedFiles: 2 }] });
  }
  sources.agentHistory.data.active = [
    { stage: "implement", project: "QA ACTIVE " + long, startedAt: ts },
    { stage: "review", project: "QA ACTIVE 2", startedAt: ts },
  ];
  sources.agentHistory.data.idleConfirmed = false;
  const services = sources.services.data.services;
  services.push(...[1, 2, 3].map(i => ({ name: long + " " + i, running: false, expected: "running",
    management: "none", readiness: "notRunning" })));
  const residents = sources.resident.data.instances;
  for (let index = 1; index <= 3; index++) residents.push({ name: long + " " + index, id: "qa-" + index,
    enabled: true, running: false, health: "failed", activity: "working", lastWakeAt: ts,
    wakesToday: 999999, wakesSevenDays: 999999999, todayTokens: 987654321234, sevenDayTokens: 987654321999 });
  const quota = sources.codexCapacity.data.windows[0];
  for (const index of [1, 2, 3, 4, 5]) {
    const id = "qa-" + index;
    sources.codexCapacity.data.windows.push({ ...quota, id, label: "QA-kvot " + index,
      usedPercent: index > 2 ? 58 : 96, remainingPercent: index > 2 ? 42 : 4 });
    const history = sources.codexCapacity.data.history.filter(row => row.windowId === quota.id).slice(-12);
    sources.codexCapacity.data.history.push(...history.map(row => ({ ...row, windowId: id })));
  }
  sources.codexCapacity.data.ordinaryUsageAllowed = false;
  sources.codexActivity.data.projects.push(...Array.from({ length: 12 }, (_, index) =>
    ({ name: long + " " + index, tokens: 19001234 + index })));
  fixture.activity.unshift(
    { id: "oddmint-business:quant-123", source: "oddmintBusiness", project: "Operations", type: "boardDecision",
      text: "QUANT HIDDEN", sourceTime: ts, observedAt: ts, severity: "error" },
    { id: "routine:1", source: "resident", type: "wakeCompleted", text: "ROUTINE HIDDEN",
      sourceTime: ts, observedAt: ts, severity: "info" }
  );
  return fixture;
}

function missing(snapshot) {
  const fixture = structuredClone(snapshot);
  for (const key of ["codexActivity", "wakaTime", "agentHistory", "gitHub", "openAiUsage"]) {
    fixture.sources[key] = { status: "offline", availability: "offline", freshness: "unknown", data: null };
  }
  fixture.sources.home.data.measurements.forEach(point => point.history = []);
  fixture.sources.codexCapacity.data.history = [];
  return fixture;
}

async function connect(url) {
  const socket = new WebSocket(url);
  await new Promise((ready, reject) => {
    socket.addEventListener("open", ready, { once: true });
    socket.addEventListener("error", reject, { once: true });
  });
  let nextId = 0;
  const pending = new Map();
  socket.addEventListener("message", ({ data }) => {
    const message = JSON.parse(data);
    const reply = pending.get(message.id);
    if (!reply) return;
    pending.delete(message.id);
    clearTimeout(reply.timer);
    if (message.error) reply.reject(new Error(message.error.message));
    else reply.accept(message.result);
  });
  function send(method, params = {}) {
    return new Promise((accept, reject) => {
      const id = ++nextId;
      const timer = setTimeout(() => { pending.delete(id); reject(new Error("DevTools timeout " + method)); }, 7000);
      pending.set(id, { reject, accept, timer });
      socket.send(JSON.stringify({ id, method, params }));
    });
  }
  return {
    send, close: () => socket.close(),
    async evaluate(expression) {
      const response = await send("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      return response.exceptionDetails ? undefined : response.result?.value;
    }
  };
}

async function eventually(check, timeout = 13000) {
  const end = Date.now() + timeout;
  do {
    const result = await check();
    if (result) return result;
    await wait(90);
  } while (Date.now() < end);
  throw new Error("Browser verification timed out.");
}
