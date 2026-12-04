import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { basename, dirname, join, resolve } from "node:path";
import { setTimeout as wait } from "node:timers/promises";

const assets = new URL("../src/HomeOps.Api/wwwroot/", import.meta.url);
const profilePath = "/operations/developer-overview";
const receiverPath = "/operations/physical-display";
const overviewPath = "/api/operations/developer-overview";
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
const server = createServer(async (req, res) => {
  const path = new URL(req.url, "http://localhost").pathname;
  const json = (data, status = 200) => res.writeHead(status, { "Content-Type": "application/json", "Cache-Control": "no-store" }).end(JSON.stringify(data));
  if (path === overviewPath) {
    return json({
      serverTime: stamp(Date.now()),
      status: officeWeather,
      activity, openAi: { days: days(30) }, codexMonitor: summary, contextualLayout,
      contextualPanels: contextualLayout ? [{
        kind: "snapmaker-u1", priority: 1, freshness: "fresh", expiresAt: stamp(Date.now() + 120_000),
        content: { state: "printing", observedAt: stamp(Date.now()), jobName: "Fixture print" },
      }] : [],
    }, offline ? 503 : 200);
  }
  if (path === "/api/operations/claude-capacity") return json({ source: { status: "disabled" } });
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
      window.setTimeout = (handler, delay, ...args) => set(handler, delay === 10000 ? 45 : delay, ...args);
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

async function until(read, description) {
  const deadline = Date.now() + 9000;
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
  return {
    counts: metrics.map((node, i) => i === 2 && inputStyle.visibility !== "visible" ? "—" : node.querySelector("strong").textContent),
    labels: metrics.map(node => node.getAttribute("aria-label")),
    partialCount: metrics.filter(node => node.dataset.coverage === "partial").length,
    metricStates: metrics.map(node => node.dataset.state),
    inputVisible: inputStyle.visibility === "visible", inputColor: inputStyle.color,
    positions, noOverlap, boardWidth: board.offsetWidth, boardHeight: board.offsetHeight,
    panelCount: elements.length, panelsFit,
    contextualLayout: board.dataset.contextualLayout ?? null,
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
