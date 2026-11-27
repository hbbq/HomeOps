import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { basename, dirname, join, resolve } from "node:path";
import { setTimeout as wait } from "node:timers/promises";

const [mode, artifactDirectory, liveUrl = "http://localhost:54110"] = process.argv.slice(2);
assert.ok(["synthetic", "live"].includes(mode), "Supply synthetic or live.");
const sourceRoot = new URL("../src/HomeOps.Api/wwwroot/operations/hybrid/", import.meta.url);
const scenes = ["development", "quant-lab", "infrastructure"];
const edge = process.env.HYBRID_EDGE_PATH ??
  "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe";
const tempRoot = await realpath(tmpdir());
const profile = await mkdtemp(join(tempRoot, "homeops-hybrid-browser-"));
const browser = spawn(edge, [
  "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--remote-debugging-port=0", "--user-data-dir=" + profile, "about:blank",
], { windowsHide: true, stdio: "ignore" });
const closed = new Promise(done => browser.once("close", done));
let startError;
browser.on("error", error => { startError = error; });
let server;

try {
  const activePort = await eventually(async () => {
    if (startError) throw startError;
    if (browser.exitCode !== null) throw new Error("Edge exited before starting.");
    return readFile(join(profile, "DevToolsActivePort"), "utf8").catch(() => undefined);
  });
  const list = await fetch("http://127.0.0.1:" + activePort.split(/\r?\n/)[0] + "/json/list").then(response => response.json());
  const session = await connect(list.find(item => item.type === "page").webSocketDebuggerUrl);
  try {
    await session.send("Page.enable");
    await session.send("Emulation.setDeviceMetricsOverride", { width: 1920, height: 1080, deviceScaleFactor: 1, mobile: false });
    if (mode === "synthetic") await syntheticChecks(session);
    else await liveChecks(session);
  } finally {
    await Promise.race([session.send("Browser.close").catch(() => {}), wait(750)]);
    session.close();
  }
} finally {
  server?.close();
  if (browser.exitCode === null) {
    await Promise.race([closed, wait(2500)]);
    if (browser.exitCode === null) browser.kill();
  }
  await closed;
  assert.equal(dirname(profile), tempRoot);
  assert.ok(basename(profile).startsWith("homeops-hybrid-browser-"));
  await rm(profile, { recursive: true, force: true, maxRetries: 4, retryDelay: 200 });
}

async function liveChecks(page) {
  assert.ok(artifactDirectory, "Specify a screenshot directory.");
  await mkdir(resolve(artifactDirectory), { recursive: true });
  for (const scene of scenes) {
    await open(page, liveUrl, scene);
    await eventually(() => page.evaluate("document.body.textContent.includes('HomeOps ansluten') && document.querySelector('.ov-workspace-table tbody tr') !== null"));
    assert.equal(await page.evaluate("document.querySelectorAll('[data-widget=bq-workspace] tbody tr').length"), 10,
      "All current ordinary BQ repos should have a row.");
    await inspectLayout(page, scene);
    const { data } = await page.send("Page.captureScreenshot", { format: "png", captureBeyondViewport: false, fromSurface: true });
    await writeFile(join(artifactDirectory, scene + ".png"), Buffer.from(data, "base64"));
  }
}

async function syntheticChecks(page) {
  const shape = await fetch(liveUrl + "/api/operations").then(response => response.json());
  const matchingFixture = structuredClone(shape);
  const config = JSON.parse(await readFile(new URL("display-profiles.v1.json", sourceRoot), "utf8"));
  for (const scene of config.profiles[0].scenes) scene.durationSeconds = 5;
  let corrupt = false;
  let snapshot = matchingFixture;
  let apiRequests = 0;
  server = createServer(async (req, res) => {
    const path = new URL(req.url, "http://localhost").pathname;
    if (path === "/api/operations") {
      apiRequests++;
      if (!snapshot) { res.writeHead(503).end(); return; }
      res.writeHead(200, { "Content-Type": "application/json" }).end(JSON.stringify(snapshot));
      return;
    }
    const name = path === "/operations/hybrid" ? "index.html" : path.slice("/operations/hybrid/".length);
    if (!/^[-.a-z0-9]+\.(?:html|js|css|json)$/.test(name)) { res.writeHead(404).end(); return; }
    const contentType = { html: "text/html", js: "text/javascript", css: "text/css", json: "application/json" }[name.split(".").at(-1)];
    const content = name === "display-profiles.v1.json"
      ? JSON.stringify(corrupt ? { ...config, schemaVersion: 999 } : config)
      : await readFile(new URL(name, sourceRoot)).catch(() => undefined);
    if (!content) { res.writeHead(404).end(); return; }
    res.writeHead(200, { "Content-Type": contentType + "; charset=utf-8" }).end(content);
  });
  await new Promise(done => server.listen(0, "127.0.0.1", done));
  const origin = "http://127.0.0.1:" + server.address().port;
  await open(page, origin, "development");
  await eventually(() => page.evaluate("document.querySelectorAll('.ov-workspace-table').length === 2"));
  assert.equal(await page.evaluate("document.querySelector('[data-widget=bq-workspace] table').dataset.scope"), "primary");
  assert.equal(await page.evaluate("document.querySelector('[data-widget=linked-worktrees] table').dataset.scope"), "linked");
  assert.equal(await page.evaluate("document.querySelectorAll('[id]').length === new Set(Array.from(document.querySelectorAll('[id]'), el => el.id)).size"), true);
  await inspectLayout(page, "development");

  const step = await page.send("Page.addScriptToEvaluateOnNewDocument", { source:
    "const realTimeout = window.setTimeout; window.setTimeout = (fn, ms, ...args) => realTimeout(fn, ms === 10000 ? 350 : ms, ...args);" });
  snapshot = structuredClone(shape);
  const source = snapshot.sources;
  source.gitLocal.data.repositories[0].name = "Långt syntetiskt projektnamn utan visningsgräns ".repeat(6);
  source.gitLocal.data.repositories[0].worktrees.find(tree => tree.kind === "primary").changedFiles = 999999999;
  for (const key of ["codexCapacity", "openAiUsage", "wakaTime"]) {
    source[key] = { status: "notConfigured", availability: "unknown", freshness: "unknown", data: null };
  }
  source.oddmint.data.staff.push(...Array.from({ length: 12 }, (_, i) => ({
    name: "Syntetiskt lååångt medarbetarnamn " + i, role: "worker", workState: "working"
  })));
  source.resident.data.instances.push(...Array.from({ length: 8 }, (_, i) => ({
    name: "Syntetiskt lång Resident-instans " + i, enabled: true, health: "degraded", activity: "idle"
  })));
  await open(page, origin, "development");
  await eventually(() => page.evaluate("document.querySelector('[data-widget=codex-quota]').textContent.includes('Ej konfigurerad')"));
  await inspectLayout(page, "development");
  const requestsBefore = apiRequests;
  await page.evaluate("window.fixedWidget = document.querySelector('[data-widget=bq-workspace]'); true");
  snapshot = null;
  await eventually(() => apiRequests > requestsBefore && page.evaluate("document.querySelector('[data-widget=bq-workspace]').textContent.includes('Anslutning saknas')"));
  snapshot = shape;
  await eventually(() => page.evaluate("!document.querySelector('[data-widget=bq-workspace]').textContent.includes('Anslutning saknas')"));
  assert.equal(await page.evaluate("window.fixedWidget === document.querySelector('[data-widget=bq-workspace]')"), true);
  await page.send("Page.removeScriptToEvaluateOnNewDocument", step);

  const before = apiRequests;
  await open(page, origin);
  await page.evaluate("window.beforeSwitch = Array.from(document.querySelectorAll('.hy-region'), el => [el, JSON.stringify(el.getBoundingClientRect())]); true");
  await eventually(() => page.evaluate("document.querySelector('.hy-scene-layer:not(.hy-scene-leaving)')?.dataset.scene === 'quant-lab'"));
  assert.equal(apiRequests - before, 1, "Scene switch must reuse the existing snapshot stream.");
  assert.equal(await page.evaluate("window.beforeSwitch.every(([el, rect]) => el.isConnected && JSON.stringify(el.getBoundingClientRect()) === rect)"), true);
  await eventually(() => page.evaluate("document.querySelectorAll('.hy-scene-layer').length === 1"));
  await inspectLayout(page, "quant-lab");
  await open(page, origin, "infrastructure");
  await eventually(() => page.evaluate("document.querySelector('.ov-workspace-table tbody tr') !== null"));
  await inspectLayout(page, "infrastructure");

  snapshot = structuredClone(shape);
  const capacity = snapshot.sources.codexCapacity;
  capacity.data.windows = Array.from({ length: 8 }, (_, index) => ({
    id: "test-" + index, label: "Testfönster " + index,
    windowMinutes: index === 7 ? null : 300, resetsAt: new Date(Date.now() + 60000).toISOString(),
    usedPercent: index, remainingPercent: 100 - index,
  }));
  await open(page, origin, "development");
  await eventually(() => page.evaluate("document.querySelectorAll('.band-quota').length === 8"));
  await inspectLayout(page, "development");

  corrupt = true;
  await page.send("Page.navigate", { url: origin + "/operations/hybrid" });
  await eventually(() => page.evaluate("document.querySelector('.hy-boot-status')?.textContent.includes('schemaVersion')"));
  assert.equal(await page.evaluate("!document.querySelector('.hy-boot a').hidden"), true);
  console.log("Synthetic browser checks passed");
}

async function open(page, origin, scene) {
  await page.send("Page.navigate", { url: origin + "/operations/hybrid" + (scene ? "?scene=" + scene : "") });
  await eventually(() => page.evaluate("document.querySelector('.hy-board')?.hidden === false && document.querySelector('.hy-scene-title')?.textContent !== ''"));
  if (scene) {
    await eventually(() => page.evaluate("document.querySelector('.hy-scene-layer:not(.hy-scene-leaving)')?.dataset.scene").then(actual => actual === scene));
  }
  await page.evaluate("document.fonts.ready.then(() => true)");
}

async function inspectLayout(page, scene) {
  const result = await page.evaluate("(" + (() => {
    const root = document.documentElement;
    const effects = Array.from(document.querySelectorAll(".hy-widget-body")).flatMap(el => {
      const x = el.scrollWidth - el.clientWidth;
      const y = el.scrollHeight - el.clientHeight;
      return x > 2 || y > 2 ? [[el.closest(".hy-widget").dataset.widget, x, y]] : [];
    });
    const failed = Array.from(document.querySelectorAll(".hy-unavailable")).length;
    return { width: root.scrollWidth, height: root.scrollHeight, effects, failed };
  }).toString() + ")()");
  console.log(JSON.stringify({ scene, ...result }));
  assert.deepEqual([result.width, result.height], [1920, 1080]);
  assert.deepEqual(result.effects, [], "Widget body overflow");
  assert.equal(result.failed, 0, "A widget renderer threw");
}

async function connect(url) {
  const socket = new WebSocket(url);
  await new Promise((ready, reject) => {
    socket.addEventListener("open", ready, { once: true });
    socket.addEventListener("error", reject, { once: true });
  });
  let id = 0;
  const pending = new Map();
  socket.addEventListener("message", ({ data }) => {
    const message = JSON.parse(data);
    const reply = pending.get(message.id);
    if (!reply) return;
    pending.delete(message.id);
    if (message.error) reply.reject(new Error(message.error.message));
    else reply.resolve(message.result);
  });
  socket.addEventListener("close", () => {
    for (const reply of pending.values()) reply.reject(new Error("DevTools closed during " + reply.method));
    pending.clear();
  });
  function send(method, params = {}) {
    return new Promise((resolve, reject) => {
      pending.set(++id, { method, resolve, reject });
      socket.send(JSON.stringify({ id, method, params }));
    });
  }
  return {
    send,
    close: () => socket.close(),
    async evaluate(expression) {
      const result = await send("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      return result.exceptionDetails ? undefined : result.result?.value;
    }
  };
}

async function eventually(check, timeout = 15000) {
  const end = Date.now() + timeout;
  do {
    const value = await check();
    if (value) return value;
    await wait(80);
  } while (Date.now() < end);
  throw new Error("Browser verification timed out");
}
