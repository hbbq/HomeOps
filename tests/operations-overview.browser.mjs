import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { basename, dirname, join, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { setTimeout as wait } from "node:timers/promises";

const [artifacts, live = "http://localhost:54110", mode, snapshotPath, baselineRoot] = process.argv.slice(2);
const ids = ["a", "c", "d"];
const claudeEndpoint = "/api/operations/claude-capacity";
const rendered = `(() => ({
    issues: [...document.querySelectorAll(".attention-list li")].map(row => [row.dataset.episodeId,
      row.querySelector(".event-age").dataset.age]),
    count: [...document.querySelectorAll(".status-field")].find(row =>
      row.querySelector(".status-label")?.textContent === "Attention").querySelector("strong").textContent,
  }))()`;
assert.ok(artifacts, "Specify a screenshot directory.");
await mkdir(resolve(artifacts), { recursive: true });
const sourceRoot = new URL("../src/HomeOps.Api/wwwroot/operations/", import.meta.url);
const manifest = await readFile(new URL("../docs/operations-center/overview-information-manifest.v1.json", import.meta.url), "utf8");
const fixture = snapshotPath ? JSON.parse(await readFile(snapshotPath, "utf8"))
  : await fetch(live + "/api/operations/overview").then(response => { assert.ok(response.ok); return response.json(); });
const baseline = baselineRoot ? {
  root: pathToFileURL(resolve(baselineRoot, "src/HomeOps.Api/wwwroot/operations") + "/"),
  manifest: await readFile(resolve(baselineRoot, "docs/operations-center/overview-information-manifest.v1.json"), "utf8"),
} : null;
let useBaseline = false;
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
let apiRequests = 0;
let claudeState = null;
let claudeRequests = 0;
let claudeStatus = 200;
const server = createServer(async (req, res) => {
  const path = new URL(req.url, "http://localhost").pathname;
  if (path === "/api/operations/overview") {
    apiRequests++;
    if (!state) { res.writeHead(503).end(); return; }
    const payload = state.attention && !state.attention.activity
      ? { ...state, attention: { ...state.attention, activity: [...state.activity, ...state.attention.transitions] } }
      : state;
    respond("application/json", JSON.stringify(payload));
    return;
  }
  if (path === claudeEndpoint) {
    claudeRequests++;
    if (claudeState === null) { res.writeHead(404).end(); return; }
    if (claudeStatus !== 200) { res.writeHead(claudeStatus).end(); return; }
    respond("application/json", JSON.stringify(claudeState));
    return;
  }
  if (path === "/operations/overview/information-manifest.v1.json") {
    respond("application/json", useBaseline ? baseline.manifest : manifest);
    return;
  }
  const name = /^\/operations\/overview(?:-[acd]|-c2)?\/?$/.test(path) ? "overview/display.html" : path.slice("/operations/".length);
  if (!/^(overview|hybrid)\/[a-z.0-9-]+\.(html|js|css|json)$/.test(name)) { res.writeHead(404).end(); return; }
  const types = { html: "text/html", js: "text/javascript", css: "text/css", json: "application/json" };
  const content = await readFile(new URL(name, useBaseline ? baseline.root : sourceRoot)).catch(() => undefined);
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
  const devtools = "http://127.0.0.1:" + activePort.split(/\r?\n/)[0];
  const targets = await fetch(devtools + "/json/list").then(response => response.json());
  page = await connect(targets.find(item => item.type === "page").webSocketDebuggerUrl);
  await page.send("Page.enable");
  await page.send("Emulation.setDeviceMetricsOverride", {
    width: 1920, height: 1080, deviceScaleFactor: 1, mobile: false,
  });
  if (baselineRoot) {
    useBaseline = true;
    await open(origin, "d");
    await assertInventory(fixture);
    await inspect("d", "before");
    useBaseline = false;
  }
  if (mode !== "fixtures") {
    await page.send("Page.navigate", { url: live + "/operations" });
    await eventually(() => page.evaluate("document.querySelector('#view-status[data-status=ready]') !== null"));
    assert.ok(await page.evaluate("document.querySelectorAll('.wallboard .widget').length >= 8 && document.querySelector('#board-updated').dateTime"));
    console.log("Original Operations dashboard received its live snapshot.");
    await compareLiveAliases(live, devtools);
    for (const id of [...ids, "c2"]) {
      await open(live, id);
      await inspect(id, id === "d" ? "refined-live" : "live");
    }
    const liveClaude = await fetch(live + claudeEndpoint);
    if (liveClaude.status === 404 || liveClaude.ok && !(await liveClaude.json()).source?.data) {
      await assertClaudeUnavailable();
    }
    const current = await fetch(live + "/api/operations/overview").then(response => response.json());
    const reports = current.sources.openAiUsage?.data?.projectReports;
    if (Array.isArray(reports)) {
      await open(live, "d");
      assert.equal(await page.evaluate("document.querySelector('[data-widget=openai] a').pathname"), "/operations/openai-projects.html");
      await page.evaluate("document.querySelector('[data-widget=openai] a').click()");
      await eventually(() => page.evaluate("document.querySelector('#report table tbody tr.organization') !== null"));
      const names = await page.evaluate(`[...document.querySelectorAll('#report > section:first-child table tbody tr:not(.organization) th')]
        .map(cell => cell.firstChild.textContent)`);
      assert.ok(reports.every(project => names.includes(project.name)), "Live project names appear in the details table.");
      const { data } = await page.send("Page.captureScreenshot", { format: "png", captureBeyondViewport: false, fromSurface: true });
      await writeFile(join(artifacts, "openai-projects-live.png"), Buffer.from(data, "base64"));
      console.log("Verified " + reports.length + " live OpenAI project rows in the details view.");
    }
  }
  for (const id of ids) {
    await open(origin, id);
    await assertInventory(fixture);
    assert.ok(await page.evaluate(`!document.querySelector('#board').textContent.includes("Commits · 7 dagar") &&
      !document.querySelector('[data-widget=bq]').textContent.includes("registrerade")`));
    await inspect(id, id === "d" ? "after" : "refined");
  }

  state = healthy(fixture);
  await open(origin, "d");
  await assertEmptyAttention("No active issues", false);
  assert.ok(await contains("agent", "Idle"));
  assert.ok(await page.evaluate(`(() => {
    const header = document.querySelector(".overview-status");
    const weather = header.querySelector(".status-weather");
    const condition = weather.querySelector(".weather-condition").getBoundingClientRect();
    const wind = weather.querySelector(".weather-wind").getBoundingClientRect();
    return header.getBoundingClientRect().height === 70 &&
      getComputedStyle(header.querySelector(".clock-value")).fontSize === "48px" &&
      wind.left - condition.right >= 0 && wind.left - condition.right <= 16;
  })()`));
  await assertCreditsSeparated();
  assert.equal(await page.evaluate("document.querySelectorAll('.ow-window').length"), 1);
  assert.equal(await page.evaluate("document.querySelectorAll('.ow-resident-table tbody tr').length"), 0);
  await assertInventory(state);
  await inspect("d", "verified-normal");

  state = healthy(fixture);
  state.attention.complete = false;
  state.sources.smhiWarnings.data.geographicCoverageComplete = false;
  state.sources.agentHistory.data.idleConfirmed = false;
  state.sources.codexCapacity.data.history = [];
  state.sources.openAiUsage.data.today = [];
  state.sources.openAiUsage.data.coverage.today = false;
  state.sources.home.data.measurements.find(row => row.kind === "temperature").history = [];
  await open(origin, "d");
  await assertEmptyAttention("No detected issues", true);
  assert.ok(await contains("agent", "Unknown"));
  assert.ok(await page.evaluate(`document.querySelector('[data-widget=openai]').textContent.includes('Today') &&
    [...document.querySelectorAll('[data-widget=openai] .ow-metric')].some(node =>
      node.querySelector('.ow-label')?.textContent.startsWith('Today') && node.querySelector('.ow-value')?.textContent === '—') &&
    !/credits/i.test(document.querySelector('[data-widget=openai]').textContent)`));
  assert.ok(await page.evaluate("!document.querySelector('.ow-home-grid > li:first-child .ow-spark svg')"));
  await inspect("d", "limited-coverage");

  state = healthy(fixture);
  const serviceStates = [
    ["01-ready", true, "running", "ready", "healthy"],
    ["02-no-probe", true, "running", "notApplicable", "no-probe"],
    ["03-unknown", true, "running", "unknown", "attention"],
    ["04-unready", true, "running", "unready", "error"],
    ["05-stopped", false, "stopped", "notRunning", "muted"],
    ["06-unknown-stop", false, "unknown", "notRunning", "attention"],
    ["07-unexpected-stop", false, "running", "notRunning", "error"],
  ];
  state.sources.services.data.services = serviceStates.map(([name, running, expected, readiness]) =>
    ({ name, running, expected, readiness, management: running ? "managed" : "none" }));
  await open(origin, "d");
  const bqRows = await page.evaluate(`[...document.querySelectorAll('[data-widget="bq"] li')].map(row => {
    const indicator = row.querySelector(".ow-state-indicator");
    return { tone: indicator.dataset.tone, color: getComputedStyle(indicator).color };
  })`);
  assert.deepEqual(bqRows.map(row => row.tone), serviceStates.map(row => row.at(-1)));
  assert.equal(new Set(bqRows.map(row => row.color)).size, 5, "Unknown, failure, ready, no probe and stopped use distinct tones.");
  await inspect("d", "bq-states");

  for (const count of [3, 6, 30, 100]) {
    state = healthy(fixture);
    const api = state.sources.openAiUsage.data;
    const costs = count === 30 ? [{ currency: "USD", amount: 21.52 }, { currency: "EUR", amount: -0.000005 }]
      : [{ currency: "USD", amount: 21.52 }];
    if (count === 100) {
      for (const currency of ["EUR", "CHF", "CAD", "AUD", "JPY", "SEK", "NOK", "GBP", "DKK", "KRW", "NZD"]) {
        costs.push({ currency, amount: -0.0000000235 });
      }
    }
    Object.assign(api, { today: [], lastSevenDays: costs, monthToDate: costs, lastThirtyDays: costs,
      coverage: { today: true, lastSevenDays: count !== 100, monthToDate: count !== 100, lastThirtyDays: true },
      projectCatalog: { status: count === 30 ? "stale" : "fresh" },
      projectReports: Array.from({ length: count }, (_, i) => ({
        name: count === 100 ? "Ｒ".repeat(100) + i : i === 0 ? "Resident" : i === 1 ? "VideoStudio"
          : i === 2 ? "Realm" : "QA new project " + i,
        id: "qa_" + i, kind: "active", today: [], lastSevenDays: i ? [] : costs, monthToDate: i ? [] : costs,
        monthShare: costs.map(cost => ({ currency: cost.currency, fraction: i ? 0 : 1 })),
      })),
    });
    await open(origin, "d");
    assert.ok(await contains("openai", "21,52") && await contains("openai", "7 days"));
    assert.ok(await page.evaluate("document.querySelector('[data-widget=openai] a').pathname === '/operations/openai-projects.html'"));
    if (count === 3) assert.ok(await contains("openai", "VideoStudio") && await contains("openai", "Realm"));
    if (count === 30) assert.ok(await contains("openai", "+25 more projects") && await contains("openai", "EUR") &&
      await contains("openai", "-5.00e-6") && await contains("openai", "Cached names"));
    if (count === 100) {
      assert.ok(await contains("openai", "+8 org currencies") && await contains("openai", "Cost coverage incomplete"));
      assert.ok(await contains("openai", "-2.35e-8") && await contains("openai", "Share *") && await contains("openai", "100%"));
    }
    await inspect("d", "openai-" + count + "-projects");
  }

  state = groupedEvents(healthy(fixture));
  state.attention.activity = state.activity;
  state.activity = [];
  await open(origin, "d");
  const grouped = await page.evaluate(`Array.from(document.querySelectorAll(".activity-list li"), row => ({
    name: row.querySelector(".event-system")?.textContent,
    count: row.querySelector(".event-count")?.textContent,
    time: row.querySelector(".event-time")?.dateTime,
    label: row.querySelector(".event-time")?.textContent,
    top: row.getBoundingClientRect().top,
    left: row.getBoundingClientRect().left,
  }))`);
  const anchor = Date.parse(fixture.serverTime);
  assert.deepEqual(grouped.slice(0, 3).map(({name, count, time}) => ({name, count, time})), [
    { name: "AgentController / QA Visible", count: "×3", time: new Date(anchor).toISOString() },
    { name: "BQ / QA service", count: "×2", time: new Date(anchor - 60000).toISOString() },
    { name: "AgentController / Different project", count: undefined, time: new Date(anchor - 120000).toISOString() },
  ]);
  assert.equal(grouped.length, 8);
  assert.deepEqual(grouped.map(row => row.time), grouped.map(row => row.time).toSorted().reverse());
  assert.equal(grouped.filter(row => row.name.startsWith("AgentController /") && !row.name.includes("Owner")).length, 2);
  assert.equal(grouped.filter(row => row.name.startsWith("BQ /") && !row.name.includes("Recovered")).length, 2);
  assert.ok(grouped.some(row => row.label.length > 5));
  assert.ok(grouped[3].top > grouped[0].top && grouped[4].left > grouped[0].left && grouped[4].top === grouped[0].top);
  await inspect("d", "activity-feed");

  await page.send("Page.addScriptToEvaluateOnNewDocument", {
    source: "const originalSetTimeout = window.setTimeout; window.setTimeout = (fn, ms, ...args) => originalSetTimeout(fn, ms === 10000 ? 280 : ms, ...args);"
  });

  const stressed = stress(healthy(fixture));
  state = structuredClone(stressed);
  state.sources.codexCapacity.data = structuredClone(fixture.sources.codexCapacity.data);
  state.sources.resident.data = structuredClone(fixture.sources.resident.data);
  await open(origin, "d");
  assert.ok(await contains("agent", "Working") && await contains("agent", "QA ACTIVE"));
  assert.ok(await contains("agent", "12m 38s"));
  assert.ok(await page.evaluate(`(() => {
    const agent = document.querySelector('[data-widget="agent"]');
    const runs = [...agent.querySelectorAll(".ow-runs li")];
    const queue = agent.querySelector(".ow-queues");
    const values = [...queue.querySelectorAll(".ow-value")];
    return runs.length === 4 && runs.every(run => run.getBoundingClientRect().bottom <= queue.getBoundingClientRect().top) &&
      values.length === 5 && values.every(value => getComputedStyle(value).fontSize === "24px") &&
      queue.getBoundingClientRect().bottom <= agent.querySelector(".ow-agent-outcomes").getBoundingClientRect().top;
  })()`));
  assert.ok(await page.evaluate(`[
    '[data-widget="codex"] .ow-codex-distributions > :first-child .ow-distribution',
    '[data-widget="openai"] .ow-distribution',
    '[data-widget="development"] .ow-distribution'
  ].every(selector => {
    const names = [...document.querySelectorAll(selector + ' .ow-name')].map(node => node.textContent);
    return names.length >= 7 && names.at(-1) === "Other";
  })`));
  await inspect("d", "active-work");

  state = structuredClone(stressed);
  state.sources.resident.data = structuredClone(fixture.sources.resident.data);
  await open(origin, "d");
  assert.equal(await page.evaluate("document.querySelectorAll('.ow-window').length"), 6);
  assert.ok(await contains("capacity", "4%"));
  await assertCreditsSeparated();
  await inspect("d", "capacity-stress");

  state = structuredClone(stressed);
  state.sources.codexCapacity.data = structuredClone(fixture.sources.codexCapacity.data);
  await open(origin, "d");
  assert.ok(await page.evaluate("document.querySelectorAll('.ow-resident-table tbody tr').length > 2"));
  await inspect("d", "resident-stress");

  state = inventoryStress(stressed);
  await open(origin, "d");
  assert.ok(await contains("capacity", "more windows") && await contains("resident", "more instances") &&
    await contains("workspace", "more repositories") && await contains("home", "more rooms") &&
    await contains("bq", "more services"));
  await inspect("d", "inventory-stress");

  state = stressed;
  await open(origin, "d");
  await eventually(() => contains("attention", "more"));
  assert.ok(await contains("attention", "Limited coverage"));
  assert.ok(await page.evaluate(`!!document.querySelector('[data-widget="attention"] .attention-list li') &&
    !document.querySelector('[data-widget="attention"] .attention-coverage')`));
  assert.ok(await contains("bq", "Not ready"));
  assert.ok(await page.evaluate(`!!document.querySelector(".ow-battery-flag") &&
    !!document.querySelector(".ow-sensor-flag") &&
    document.querySelector("[data-widget=codex]").textContent.includes("3,2T")`));
  assert.ok(await page.evaluate("!document.body.textContent.includes('QUANT HIDDEN') && !document.body.textContent.includes('ROUTINE HIDDEN')"));
  await inspect("d", "attention");
  const original = await page.evaluate(rendered);
  assert.equal(Number(original.count), state.attention.total);
  assert.equal(original.issues.length, 3);
  assert.equal(new Set(original.issues.map(([id]) => id)).size, 3);
  for (const [episode, date] of original.issues) {
    assert.equal(date, state.attention.issues.find(issue => issue.episodeId === episode).firstObservedAt);
  }
  await page.send("Page.reload", { ignoreCache: true });
  await eventually(() => page.evaluate("document.querySelector('.attention-list li') !== null"));
  assert.deepEqual(await page.evaluate(rendered), original);
  const secondTab = await fetch(devtools + "/json/new?about:blank", { method: "PUT" }).then(response => response.json());
  const second = await connect(secondTab.webSocketDebuggerUrl);
  try {
    await second.send("Emulation.setDeviceMetricsOverride", { width: 1920, height: 1080, deviceScaleFactor: 1, mobile: false });
    await second.send("Page.navigate", { url: origin + "/operations/overview-d" });
    await eventually(() => second.evaluate("document.querySelector('.attention-list li') !== null"));
    assert.deepEqual(await second.evaluate(rendered), original);
    await second.send("Page.navigate", { url: origin + "/operations/overview-c" });
    await eventually(() => second.evaluate("document.querySelector('#board[data-profile=overview-c] .attention-list li') !== null"));
    const alternate = await second.evaluate(rendered);
    assert.equal(alternate.count, original.count);
    for (const [episode, date] of alternate.issues) {
      assert.equal(date, state.attention.issues.find(issue => issue.episodeId === episode).firstObservedAt);
    }
  } finally {
    second.close();
    await fetch(devtools + "/json/close/" + secondTab.id);
  }

  await page.evaluate(`window.overviewBefore = [...document.querySelectorAll(".panel")].map(node =>
    [node, JSON.stringify(node.getBoundingClientRect())]); true`);
  const before = apiRequests;
  const stateBeforeDisconnect = state.attention;
  state = null;
  await eventually(() => page.evaluate("document.querySelector('[data-connection=offline]')?.textContent.includes('Frånkopplad')"));
  assert.ok(await contains("agent", "Unknown"));
  await inspect("d", "connection-offline");
  assert.deepEqual(await page.evaluate(rendered), original);
  assert.ok(await contains("attention", "Stale evidence"));
  state = healthy(fixture);
  const recoveries = stateBeforeDisconnect.issues.map(issue => ({
    id: issue.episodeId + ":recovered", episodeId: issue.episodeId, rule: issue.rule, entity: issue.entity,
    source: issue.source, project: issue.project, type: "attentionRecovered",
    text: "Återställt · " + issue.text, sourceTime: null, observedAt: fixture.serverTime,
    severity: "info", origin: "transition",
  }));
  state.attention.transitions = [...recoveries, ...stateBeforeDisconnect.transitions];
  await eventually(() => page.evaluate("document.querySelector('[data-connection=online]') !== null"));
  assert.ok(await page.evaluate(`window.overviewBefore.every(([node, rect]) =>
    node.isConnected && JSON.stringify(node.getBoundingClientRect()) === rect)`));
  assert.ok(apiRequests - before < 8, "One feed requests the cache, shared by all panels.");
  await assertEmptyAttention("No active issues", false);
  assert.equal(await page.evaluate(rendered).then(row => row.count), "0");
  assert.ok(await contains("activity", recoveries[0].text));
  await inspect("d", "connection-recovered");

  state = missing(fixture);
  for (const id of ids) {
    await open(origin, id);
    await inspect(id, "missing");
  }

  await verifyC2(origin, stressed);

  state = structuredClone(fixture);
  state.sources.smhiWarnings = { ...state.sources.smhiWarnings, status: "ready", freshness: "fresh", data: {
    geographicCoverageComplete: true, retrievedAt: fixture.serverTime, warnings: [
      { id: "qa-smhi", level: "ORANGE", levelLabel: "Orange varning", title: "Snöfall i kombination med vind",
        area: "Syntetiskt område", publishedAt: fixture.serverTime, endsAt: null },
    ],
  } };
  const warning = state.sources.smhiWarnings.data.warnings[0];
  state.attention = { complete: true, total: 1, transitions: [], issues: [{
    ...qaIssue(state, "smhi", "smhiWarnings", "SMHI", warning.id, warning.area, "Orange varning · Snöfall", "error"),
    sourceTime: warning.publishedAt,
  }] };
  for (const id of ids) {
    await open(origin, id);
    assert.ok(await contains("attention", "Orange varning"));
    if (id !== "d") assert.ok(await contains("attention", "Tidskillnad mellan"));
    await inspect(id, "weather");
  }

  await writeFile(join(artifacts, "layout-metrics.json"),
    JSON.stringify({ comparisonSnapshotAt: fixture.serverTime, reports }, null, 2) + "\n");
  assert.ok(reports.every(report => report.width === 1920 && report.height === 1080 && report.overflow.length === 0 &&
    report.quotaOverlap === 0 && report.homeOverlap === 0),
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
  return openProfile(page, origin, "/operations/overview-" + id, "overview-" + id);
}

async function openProfile(tab, origin, path, id) {
  await tab.send("Page.navigate", { url: origin + path });
  await eventually(() => tab.evaluate(`location.pathname === ${JSON.stringify(path)} &&
    document.getElementById("board")?.dataset.profile === ${JSON.stringify(id)} &&
    document.querySelector('[data-connection=online]') !== null`));
  await tab.evaluate("document.fonts.ready.then(() => true)");
}

async function compareFrozenAlias(origin) {
  const selection = `(() => {
    const panel = node => ({ widget: node.dataset.widget, variant: node.dataset.variant,
      bounds: JSON.stringify(node.getBoundingClientRect()) });
    const header = document.querySelector(".overview-status").cloneNode(true);
    header.querySelector(".clock-value").textContent = "";
    return { profile: document.querySelector("#board").dataset.profile, header: header.textContent,
      panels: [...document.querySelectorAll(".panel")].map(panel) };
  })()`;
  const reference = await page.evaluate(selection);
  await openProfile(page, origin, "/operations/overview/", "overview-c2");
  assert.deepEqual(await page.evaluate(selection), reference, "C2 fixed profile differs between routes.");
}

async function compareLiveAliases(origin, devtools) {
  const target = await fetch(devtools + "/json/new?about:blank", { method: "PUT" }).then(response => response.json());
  const second = await connect(target.webSocketDebuggerUrl);
  // Capture the same read-only payload the display receives, including episodes below the three-row limit.
  const recordResponse = `const request = window.fetch;
    window.fetch = async (...args) => {
      const response = await request(...args);
      if (new URL(response.url).pathname === "/api/operations/overview" && response.ok) {
        const { attention } = await response.clone().json();
        window.qaEpisodes = attention.issues.map(({ id, episodeId, firstObservedAt, confirmedAt }) =>
          [id, episodeId, firstObservedAt, confirmedAt]).sort();
      }
      return response;
    };`;
  const probe = await page.send("Page.addScriptToEvaluateOnNewDocument", { source: recordResponse });
  try {
    await second.send("Page.enable");
    await second.send("Emulation.setDeviceMetricsOverride", { width: 1920, height: 1080, deviceScaleFactor: 1, mobile: false });
    await second.send("Page.addScriptToEvaluateOnNewDocument", { source: recordResponse });
    await Promise.all([
      openProfile(page, origin, "/operations/overview", "overview-c2"),
      openProfile(second, origin, "/operations/overview-c2", "overview-c2"),
    ]);
    const current = await page.evaluate(rendered);
    const episodes = await page.evaluate("window.qaEpisodes");
    assert.ok(Array.isArray(episodes));
    assert.deepEqual(await second.evaluate("window.qaEpisodes"), episodes);
    assert.deepEqual(await second.evaluate(rendered), current);
    await page.send("Page.reload", { ignoreCache: true });
    await eventually(() => page.evaluate(`performance.getEntriesByType("navigation")[0]?.type === "reload" &&
      document.querySelector('#board[data-profile=overview-c2] [data-connection=online]') !== null`));
    assert.deepEqual(await page.evaluate(rendered), current);
    assert.deepEqual(await page.evaluate("window.qaEpisodes"), episodes);
    const claude = await fetch(origin + claudeEndpoint);
    if (claude.ok) {
      const { source } = await claude.json();
      const now = Date.now();
      const fable = source?.data?.windows?.find(window => window.id === "seven_day_fable" &&
        Number.isFinite(window.remainingPercent) && Date.parse(window.resetsAt) > now &&
        !["inactive", "unavailable", "expired"].includes(window.status));
      if (fable) {
        await assertFableVisible();
        console.log("The live /operations/overview AI Capacity widget includes Fable.");
      }
    }
    await inspect("main", "live");
    console.log("Live primary/overview-c2 tabs and primary reload matched", episodes.length, "server episodes.");
  } finally {
    await page.send("Page.removeScriptToEvaluateOnNewDocument", { identifier: probe.identifier });
    second.close();
    await fetch(devtools + "/json/close/" + target.id);
  }
}

function capacityWindows() {
  return page.evaluate(`Array.from(document.querySelectorAll('[data-widget="aiCapacity"] .c2-window'), node => ({
    id: node.dataset.capacityWindow, source: node.dataset.source, state: node.dataset.state,
    percent: node.querySelector('.c2-percentage')?.textContent.trim(),
    axis: [...node.querySelectorAll('.ow-x-axis .ow-axis-label')].map(label => label.textContent),
    dots: node.querySelectorAll('.ow-chart-dot.ow-teal').length,
    paths: [...node.querySelectorAll('.ow-chart-line.ow-teal')].map(line => line.getAttribute('d')),
    reference: node.querySelector('.ow-chart-line.ow-quota-pace')?.getAttribute('d') ?? null,
    marker: Boolean(node.querySelector('.ow-chart-now')),
  }))`);
}

async function assertFableVisible() {
  const fable = await eventually(() => page.evaluate(`(() => {
    const section = document.querySelector('[data-widget="aiCapacity"] [data-capacity-window="seven_day_fable"]');
    if (!section) return null;
    const heading = section.querySelector(".c2-window-name");
    const panel = section.closest(".panel").getBoundingClientRect();
    const bounds = section.getBoundingClientRect();
    const meta = section.querySelector(".c2-window-meta");
    return {
      label: heading.textContent, remaining: section.querySelector(".c2-percentage").textContent,
      reset: section.querySelector(".c2-reset strong").textContent,
      fits: bounds.width > 0 && bounds.height > 0 && bounds.right <= panel.right &&
        bounds.bottom <= panel.bottom && meta.scrollWidth <= meta.clientWidth + 1,
    };
  })()`));
  assert.match(fable.label, /Fable/);
  assert.match(fable.remaining, /\d+\s*%/);
  assert.match(fable.reset, /\d/);
  assert.equal(fable.fits, true);
}

async function assertClaudeUnavailable() {
  const rows = await eventually(async () => {
    const windows = (await capacityWindows())?.filter(row => row.source === "claude");
    return windows?.length === 2 && windows.every(row => ["disabled", "not-configured", "offline", "unavailable"]
      .includes(row.state) && !/\d+\s*%/.test(row.percent ?? "")) ? windows : null;
  });
  assert.deepEqual(rows.map(row => row.id), ["five_hour", "seven_day"]);
  for (const row of rows) {
    assert.doesNotMatch(row.percent ?? "", /\d+\s*%/);
    assert.deepEqual(row.paths, []);
    assert.equal(row.dots, 0);
    assert.equal(row.reference, null);
    assert.equal(row.marker, false);
  }
  assert.ok(await page.evaluate(`!document.querySelector('.c2-claude-credits') ||
    !/\\d/.test(document.querySelector('.c2-claude-credits').textContent)`));
}

async function verifyC2(origin, stressed) {
  state = healthy(fixture);
  const now = Date.parse(state.serverTime);
  const iso = time => new Date(time).toISOString();
  const codexReset = iso(now + 2 * 86_400_000);
  state.sources.codexCapacity.data.windows = [{ id: "qa-codex", label: "Codex", windowMinutes: 10080,
    remainingPercent: 68, usedPercent: 32, resetsAt: codexReset }];
  state.sources.codexCapacity.data.history = [
    { timestamp: iso(now - 30 * 60000), windowId: "qa-codex", usedPercent: 26, resetsAt: codexReset },
    { timestamp: iso(now - 15 * 60000), windowId: "qa-codex", usedPercent: 32, resetsAt: codexReset },
  ];

  claudeState = null;
  const before = claudeRequests;
  await openProfile(page, origin, "/operations/overview", "overview-c2");
  await eventually(() => claudeRequests > before);
  await assertClaudeUnavailable();
  assert.equal(await page.evaluate("document.querySelector('.overview-legacy-link').pathname"), "/operations/overview-d");
  await inspect("c2", "disabled");

  claudeState = claudeFixture(state, "ready");
  await openProfile(page, origin, "/operations/overview", "overview-c2");
  const ready = await eventually(async () => {
    const rows = await capacityWindows();
    return rows?.some(row => row.id === "five_hour" && row.state === "ready") && rows;
  });
  assert.deepEqual(ready.map(row => row.id), ["codex", "five_hour", "seven_day", "seven_day_fable"]);
  const [codex, short, weekly, fable] = ready;
  assert.match(short.percent, /61\s*%/);
  assert.match(weekly.percent, /73\s*%/);
  assert.equal(short.dots, 1, "One observed point cannot become a historical line.");
  assert.deepEqual(short.paths, []);
  assert.equal(weekly.paths.length, 1);
  assert.match(fable.percent, /99\s*%/);
  assert.equal(fable.dots, 1);
  assert.equal(new Set(ready.map(row => JSON.stringify(row.axis))).size, 4);
  assert.ok(ready.every(row => row.axis.length === 2 && row.reference && row.marker));
  await assertFableVisible();
  assert.ok(await page.evaluate(`(() => {
    const value = document.querySelector('.c2-claude-credits')?.textContent ?? '';
    return value.includes('EUR') && /1[,.]23/.test(value) && /12[,.]5/.test(value) &&
      !document.querySelector('[data-widget="openai"] .c2-claude-credits');
  })()`), "Claude extra usage stays in AI Capacity with its currency.");
  await inspect("c2", "synthetic-one-observation");
  await compareFrozenAlias(origin);

  await page.send("Page.navigate", { url: "about:blank" });
  await eventually(() => page.evaluate("location.protocol === 'about:'"));
  const legacyRequests = claudeRequests;
  await open(origin, "d");
  assert.equal(claudeRequests, legacyRequests, "Legacy D must not request the Claude endpoint.");
  const legacy = await page.evaluate(`(() => {
    const panel = document.querySelector('[data-widget="capacity"]');
    const bounds = panel.getBoundingClientRect();
    const graph = panel.querySelector('.ow-window');
    return { width: bounds.width, height: bounds.height, axis: [...graph.querySelectorAll('.ow-x-axis .ow-axis-label')]
      .map(label => label.textContent), percent: graph.querySelector('.ow-window-left').textContent.trim(),
      paths: [...graph.querySelectorAll('.ow-chart-line.ow-teal')].map(line => line.getAttribute('d')),
      reference: graph.querySelector('.ow-chart-line.ow-quota-pace')?.getAttribute('d') ?? null,
      marker: Boolean(graph.querySelector('.ow-chart-now')) };
  })()`);
  assert.ok(Math.abs(legacy.width - 370.4) < 1 && Math.abs(legacy.height - 312) < 1);
  for (const key of ["percent", "axis", "paths", "reference", "marker"]) {
    assert.deepEqual(codex[key], legacy[key], "Codex plot parity: " + key);
  }
  assert.ok(await page.evaluate(`!document.querySelector('[data-widget="aiCapacity"], [data-widget="runtime"]')`));
  await inspect("d", "c2-legacy-parity");

  for (const scenario of ["inactive", "partial", "stale"]) {
    claudeState = claudeFixture(state, scenario);
    await open(origin, "c2");
    const window = await eventually(async () => (await capacityWindows())?.find(row =>
      row.id === "five_hour" && row.state === scenario));
    if (scenario === "inactive") {
      assert.doesNotMatch(window.percent ?? "", /\d+\s*%/);
      assert.equal(window.dots + window.paths.length, 0);
      assert.equal(window.reference, null);
      assert.equal(window.marker, false);
    } else if (scenario === "partial") {
      assert.match(window.percent, /61\s*%/);
      assert.equal(window.dots, 1);
      assert.deepEqual(window.paths, []);
      assert.equal(window.reference, null);
      assert.equal(window.marker, false);
    } else {
      assert.match(window.percent, /61\s*%/);
    }
    await inspect("c2", "synthetic-" + scenario);
  }

  claudeStatus = 503;
  const retained = await eventually(async () => (await capacityWindows())?.find(row =>
    row.id === "five_hour" && row.state === "offline" && /61\s*%/.test(row.percent)));
  assert.equal(retained.dots, 1);
  assert.ok(await contains("aiCapacity", "last known"));
  assert.ok(await page.evaluate("document.querySelector('[data-connection=online]') !== null"));
  await inspect("c2", "synthetic-source-disconnected");
  claudeStatus = 403;
  await assertClaudeUnavailable();
  claudeStatus = 200;

  state = inventoryStress(stressed);
  claudeState = claudeFixture(state, "gap");
  const runs = state.sources.agentHistory.data.active;
  runs.push(...runs.slice(0, 2).map((run, index) => ({ ...run, project: "Long additional workload ".repeat(5) + index })));
  await open(origin, "c2");
  const gap = await eventually(async () => (await capacityWindows())?.find(row =>
    row.id === "five_hour" && row.state === "ready" && row.paths.length > 0));
  assert.equal((gap.paths.join(" ").match(/M/g) ?? []).length, 2, "Gaps have separate line segments.");
  const limits = await page.evaluate(`(() => {
    const runtime = document.querySelector('[data-widget="runtime"]');
    return [runtime.querySelectorAll('.ow-runs li').length, runtime.querySelectorAll('.ow-resident-table tbody tr').length,
      runtime.querySelectorAll('.ow-services li').length, document.querySelectorAll('.attention-list li').length,
      document.querySelectorAll('.activity-list li').length, document.querySelectorAll('.ow-repo-table tbody tr').length];
  })()`);
  assert.ok(limits[0] > 0 && limits[0] <= 4 && limits[1] > 0 && limits[1] <= 4 && limits[2] > 0 && limits[2] <= 18);
  assert.equal(limits[3], 3);
  assert.ok(limits[4] <= 6);
  assert.ok(limits[5] > 0 && limits[5] <= 16);
  assert.ok(await contains("workspace", "more repositories") && await contains("runtime", "more instances") &&
    await contains("home", "more rooms"));
  assert.ok(await contains("attention", "Limited coverage"));
  assert.equal(await page.evaluate("document.querySelector('.c2-codex-more')?.pathname"), "/operations/overview-d");
  await inspect("c2", "synthetic-stress");

  state = missing(fixture);
  for (const key of ["agentController", "resident", "services"]) {
    state.sources[key] = { status: "offline", availability: "offline", freshness: "unknown", data: null };
  }
  claudeState = null;
  await open(origin, "c2");
  await assertClaudeUnavailable();
  assert.ok(await contains("runtime", "Unknown"));
  assert.ok(await contains("attention", "Limited coverage"));
  await inspect("c2", "synthetic-missing");
}

function claudeFixture(snapshot, scenario) {
  const minute = 60_000;
  const now = Date.parse(snapshot.serverTime) - (scenario === "stale" ? 50 * minute : 0);
  const iso = time => new Date(time).toISOString();
  const window = (id, label, minutes, used, resetsAt) => ({ id, label, windowMinutes: minutes, usedPercent: used,
    remainingPercent: 100 - used, resetsAt: iso(resetsAt), status: "active" });
  const short = window("five_hour", "Five hours", 300, 39, now + 120 * minute);
  const week = window("seven_day", "Seven days", 10080, 27, now + 4 * 86_400_000);
  const point = (window, minutes, usedPercent, segment = 0) => ({ windowId: window.id,
    timestamp: iso(now - minutes * minute), usedPercent, segment, resetsAt: window.resetsAt,
    nominalStartAt: window.resetsAt === null ? null : iso(Date.parse(window.resetsAt) - window.windowMinutes * minute) });
  if (scenario === "inactive") Object.assign(short, { usedPercent: null, remainingPercent: null, resetsAt: null, status: "inactive" });
  if (scenario === "partial") Object.assign(short, { resetsAt: null, status: "reported" });
  const history = [point(week, 30, 23), point(week, 15, 27)];
  const windows = [short, week];
  if (scenario === "ready") {
    const fable = { ...window("seven_day_fable", "Fable", 10080, 1, now + 3 * 86_400_000), modelScope: "Fable" };
    windows.push(fable);
    history.push(point(fable, 10, 1));
  }
  if (scenario === "gap") history.push(point(short, 70, 21), point(short, 55, 24), point(short, 25, 35, 1), point(short, 10, 39, 1));
  else if (scenario !== "inactive") history.push(point(short, 15, 39));
  return { source: {
    status: scenario === "stale" ? "stale" : "ready",
    availability: "online", freshness: scenario === "stale" ? "stale" : "fresh", lastObservationAt: iso(now),
    data: { windows, history,
      extraUsage: { isEnabled: true, usedMinorUnits: 123, limitMinorUnits: 999, utilizationPercent: 12.5, currency: "EUR" },
      freshnessEvidence: "liveScopedArray" },
  }, diagnostics: {} };
}

async function assertEmptyAttention(label, limited) {
  const state = await page.evaluate(`(() => {
    const panel = document.querySelector('[data-widget="attention"]');
    const status = panel.querySelector(".attention-empty");
    const body = panel.querySelector(".panel-body").getBoundingClientRect();
    const range = document.createRange();
    range.selectNodeContents(status);
    const message = range.getBoundingClientRect();
    return {
      text: status.textContent,
      centered: Math.abs((message.left + message.right - body.left - body.right) / 2) <= 2 &&
        Math.abs((message.top + message.bottom - body.top - body.bottom) / 2) <= 2,
      coverage: panel.querySelector(".panel-title .attention-coverage")?.textContent ?? null,
    };
  })()`);
  assert.ok(state.text.includes(label));
  assert.equal(state.centered, true);
  assert.equal(state.coverage, limited ? "Limited coverage" : null);
}

async function assertCreditsSeparated() {
  assert.ok(await page.evaluate(`(() => {
    const footer = document.querySelector('[data-widget="capacity"] .ow-capacity-footer');
    const credits = footer.querySelector(".ow-credits").getBoundingClientRect();
    const reset = footer.querySelector(".ow-reset-credits").getBoundingClientRect();
    const legend = footer.querySelector(".ow-legend").getBoundingClientRect();
    return reset.left - credits.left > footer.getBoundingClientRect().width / 2 &&
      credits.right <= legend.left && legend.right <= reset.left;
  })()`));
}

function contains(widget, content) {
  return page.evaluate(`document.querySelector('[data-widget=${widget}]')?.textContent.includes(${JSON.stringify(content)})`);
}

async function assertInventory(snapshot) {
  const { home, gitLocal, services, resident } = snapshot.sources;
  const expected = [home.data.measurements.filter(row => row.kind === "temperature").length,
    gitLocal.data.repositories.length, services.data.services.length,
    resident.data.instances.filter(row => row.enabled).length];
  const actual = await page.evaluate(`[
    ".ow-home-grid > li", ".ow-repo-table tbody tr", ".ow-services > li",
    ".ow-resident-table tbody tr, .ow-resident-instances > .ow-resident-instance"
  ].map(selector => document.querySelectorAll(selector).length)`);
  assert.deepEqual(actual, expected);
}

async function inspect(id, scenario) {
  assert.ok(await page.evaluate(`Array.from(document.querySelectorAll(
    '[data-profile=overview-c2] [data-widget=activity] .event-system > .ow-name'
  )).every(label => getComputedStyle(label).display === 'inline')`),
    'C2 activity project labels should stay on a single line.');
  const metrics = await page.evaluate("(" + (() => {
    const round = value => Math.round(value * 10) / 10;
    const board = document.getElementById("board").getBoundingClientRect();
    const panels = [...document.querySelectorAll(".panel, .c2-runtime-section")].map(panel => {
      const body = panel.querySelector(".panel-body");
      const inner = body.getBoundingClientRect();
      const rect = panel.getBoundingClientRect();
      const last = Math.max(inner.y, ...Array.from(body.children, child => child.getBoundingClientRect().bottom));
      return {
        widget: panel.dataset.widget ?? panel.dataset.runtimeWidget, x: round(rect.x), y: round(rect.y),
        width: round(rect.width), height: round(rect.height),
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
    const home = document.querySelector('[data-profile="overview-c2"] [data-widget="home"]');
    const homeGrid = home?.querySelector(".ow-home-grid");
    const homeFooter = home?.querySelector(".ow-home > .ow-note");
    const homeLimits = {
      top: home?.querySelector(".panel-title")?.getBoundingClientRect().bottom,
      bottom: (homeFooter ?? home?.querySelector(".panel-body"))?.getBoundingClientRect()[homeFooter ? "top" : "bottom"],
    };
    const homeOverlap = homeGrid ? [...homeGrid.children].filter(row =>
      [...row.children].some(child => {
        const bounds = child.getBoundingClientRect();
        return bounds.height > 0 && (bounds.top < homeLimits.top - 1 || bounds.bottom > homeLimits.bottom + 1);
      })).length : 0;
    return { width: document.documentElement.scrollWidth, height: document.documentElement.scrollHeight,
      board: [board.width, board.height], header: { width: header.width, height: header.height }, panels, quotaOverlap, homeOverlap,
      overflow: panels.filter(panel => panel.overflowX > 1 || panel.overflowY > 1 || panel.failed)
        .map(({ widget, overflowX, overflowY, failed }) => ({ widget, overflowX, overflowY, failed })) };
  }).toString() + ")()");
  reports.push({ id, scenario, ...metrics });
  console.log(JSON.stringify({ id, scenario, width: metrics.width, height: metrics.height,
    overflow: metrics.overflow, quotaOverlap: metrics.quotaOverlap, homeOverlap: metrics.homeOverlap }));
  if (id === "c2" && scenario.startsWith("synthetic-")) {
    await page.evaluate(`(() => {
      const note = document.createElement('div');
      note.id = 'qa-fixture-note';
      note.textContent = 'SYNTHETIC QA · Claude fixtures';
      Object.assign(note.style, { position: 'fixed', right: '24px', bottom: '5px', zIndex: 1000,
        padding: '4px 7px', background: '#111d28', color: '#e8bc80', border: '1px solid #263746' });
      document.body.append(note);
      return true;
    })()`);
  }
  const { data } = await page.send("Page.captureScreenshot", { format: "png", captureBeyondViewport: false, fromSurface: true });
  await page.evaluate("document.getElementById('qa-fixture-note')?.remove()");
  await writeFile(join(artifacts, "overview-" + id + "-" + scenario + ".png"), Buffer.from(data, "base64"));
}

function healthy(snapshot) {
  const copy = structuredClone(snapshot);
  const src = copy.sources;
  const now = Date.parse(copy.serverTime);
  for (const envelope of Object.values(src)) {
    Object.assign(envelope, { status: "ready", freshness: "fresh", availability: "online",
      lastAttemptAt: copy.serverTime, lastObservationAt: copy.serverTime });
  }
  for (const point of src.home.data.measurements) {
    point.stale = false;
    point.observationStatus = "confirmed";
    if (point.kind === "battery") point.value = 85;
  }
  for (const integration of src.acquisition.data.integrations) integration.status = "online";
  src.smhiWarnings.data.warnings = [];
  src.smhiWarnings.data.geographicCoverageComplete = true;
  for (const repo of src.gitLocal.data.repositories) {
    const tree = repo.worktrees.find(row => row.kind === "primary");
    Object.assign(tree, { status: "clean", conflictedFiles: 0, operation: null, untrackedFiles: 0, ahead: 0 });
  }
  const gh = src.gitHub.data ??= { trackedRepositories: 0 };
  gh.availableRepositories = gh.trackedRepositories;
  gh.sevenDayCommits ??= 0;
  src.agentController.data.stages.implementation_error = 0;
  Object.assign(src.agentHistory.data, { active: [], recent: [], recurring: [],
    idleConfirmed: true, hasCompleteToday: true, hasCompleteSevenDays: true, workObservedAt: copy.serverTime });
  src.codexCapacity.data.source = "appServer";
  src.codexCapacity.data.ordinaryUsageAllowed = true;
  src.codexCapacity.data.windows = src.codexCapacity.data.windows.slice(0, 1);
  setQuotaLevel(src.codexCapacity.data, src.codexCapacity.data.windows[0], 83);
  src.codexCapacity.data.credits = { balance: 233.5 };
  src.codexCapacity.data.resetCreditsAvailable = 4;
  Object.assign(src.codexActivity.data.account, { isStale: false });
  src.codexActivity.data.account.lifetimeTokens ??= 0;
  Object.assign(src.openAiUsage.data, { monthCostAlertActive: false, costReportedThrough: copy.serverTime });
  src.openAiUsage.data.days.forEach(day => { day.reported = true; });
  for (const service of src.services.data.services) Object.assign(service, { running: true,
    expected: "running", management: "managed", readiness: "ready", unmanagedCount: 0 });
  Object.assign(src.internet.data, { state: "online", checking: false });
  Object.assign(src.windows.data, { cpuPercent: 1, memoryUsedBytes: 1, memoryTotalBytes: 100 });
  src.windows.data.disks.forEach(disk => { disk.freeBytes = disk.totalBytes; });
  src.resident.data.runtimeStatus = "ready";
  src.resident.data.connectors = [];
  for (const instance of src.resident.data.instances) Object.assign(instance,
    { running: true, activity: "idle", health: "healthy", failedWakesSevenDays: 0 });
  src.oddmintBusiness.data.isDemo = false;
  src.oddmintBusiness.data.overview.mode = "autonomous";
  if (src.oddmintBusiness.data.finance?.automationBudget) src.oddmintBusiness.data.finance.automationBudget.paused = false;
  copy.attention = { complete: true, total: 0, issues: [], transitions: [] };
  copy.activity = [];
  return copy;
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
    event(7, "agentController", "QA Visible", "implement_started", 46, start),
    event(8, "services", "Second service", "serviceRestarted", 52, restart),
    event(9, "services", "Third service", "serviceRestarted", 57, restart),
    event(10, "gitHub", "ProjectDelve", "pullRequestMerged", 83, "PR merged"),
    event(11, "agentController", "Owner decision", "ownerDecisionWaiting", 121, "Implementation decision"),
    event(12, "services", "Recovered", "serviceRecovered", 212, "Service recovered"),
    event(13, "gitHub", "Realm", "releasePublished", 1440, "Release published"),
    event(14, "gitHub", "Stale priority", "workflowFailed", 2900, "Older workflow failure"),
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
  const startedAgo = seconds => new Date(Date.parse(ts) - seconds * 1000).toISOString();
  sources.agentHistory.data.active = [
    { stage: "implement", project: "QA ACTIVE " + long, startedAt: startedAgo(12 * 60 + 38) },
    { stage: "review", project: "QA ACTIVE 2", startedAt: startedAgo(22 * 60 + 5) },
    { stage: "investigate", project: "QA ACTIVE 3 " + long, startedAt: startedAgo(45) },
    { stage: "triage", project: "QA ACTIVE 4 " + long, startedAt: startedAgo(154) },
  ];
  const queue = sources.agentController.data;
  Object.assign(queue.stages, { queued_investigation: 127, queued_implementation: 72,
    awaiting_investigation_decision: 215, awaiting_implementation_decision: 131 });
  queue.blocked = 109;
  sources.agentHistory.data.idleConfirmed = false;
  sources.agentHistory.data.workObservedAt = ts;
  const rooms = sources.home.data.measurements.filter(row => row.kind === "temperature");
  const battery = sources.home.data.measurements.find(row => row.kind === "battery");
  rooms[0].deviceId = battery.deviceId = 812;
  battery.value = 8;
  rooms[1].observationStatus = "failed";
  rooms[1].stale = true;
  sources.smhiWarnings.data.geographicCoverageComplete = false;
  const services = sources.services.data.services;
  services[0].readiness = "unready";
  services.push(...[1, 2, 3].map(i => ({ name: long + " " + i, running: false, expected: "running",
    management: "none", readiness: "notRunning" })));
  const residents = sources.resident.data.instances;
  for (let index = 1; index <= 3; index++) residents.push({ name: long + " " + index, id: "qa-" + index,
    enabled: true, running: false, health: "failed", activity: "working", lastWakeAt: ts,
    wakesToday: 999999, wakesSevenDays: 999999999, todayTokens: 987654321234, sevenDayTokens: 987654321999 });
  const quota = sources.codexCapacity.data.windows[0];
  for (const index of [1, 2, 3, 4, 5]) {
    const id = "qa-" + index;
    const window = { ...quota, id, label: "QA-kvot " + index };
    sources.codexCapacity.data.windows.push(window);
    const history = sources.codexCapacity.data.history.filter(row => row.windowId === quota.id).slice(-12);
    sources.codexCapacity.data.history.push(...history.map(row => ({ ...row, windowId: id })));
    setQuotaLevel(sources.codexCapacity.data, window, index > 2 ? 42 : 4);
  }
  sources.codexCapacity.data.ordinaryUsageAllowed = false;
  sources.gitHub.data.coverage = false;
  const codex = sources.codexActivity.data;
  codex.todayTokens = 3_210_000_000;
  codex.sevenDayTokens = 3_210_000_000_000;
  codex.projects = Array.from({ length: 12 }, (_, index) =>
    ({ name: long + " " + index, tokens: index === 0 ? 1_560_000_000_000 : 150_000_000_000 }));
  const api = sources.openAiUsage.data;
  // Exercise retained snapshots that predate catalog-aware project reporting.
  delete api.projectReports;
  api.monthProjects = Array.from({ length: 10 }, (_, index) => ({
    name: long + " API " + index, amounts: [{ currency: "USD", amount: (10 - index) * 175 }],
  }));
  api.monthToDate = [{ currency: "USD", amount: 9625 }];
  api.todayTokens = 2_482_000_000_000;
  const waka = sources.wakaTime.data;
  waka.projectBreakdown = Array.from({ length: 13 }, (_, index) => ({ name: "QA Project " + index, seconds: 7200 - index * 60 }));
  waka.projectBreakdown.push({ name: "Unknown Project", seconds: 3600 });
  fixture.activity.unshift(
    { id: "oddmint-business:quant-123", source: "oddmintBusiness", project: "Operations", type: "boardDecision",
      text: "QUANT HIDDEN", sourceTime: ts, observedAt: ts, severity: "error" },
    { id: "routine:1", source: "resident", type: "wakeCompleted", text: "ROUTINE HIDDEN",
      sourceTime: ts, observedAt: ts, severity: "info" }
  );
  // Model a confirmed episode for each injected condition. The browser receives this projection
  // directly, exactly as it receives a collector evaluation through the live endpoint.
  const issues = [
    qaIssue(fixture, "service", "services", "BQ", services[0].name, services[0].name, "Readiness-fel", "error"),
    ...services.filter(row => !row.running && row.expected === "running").map(row =>
      qaIssue(fixture, "service", "services", "BQ", row.name, row.name, "Oväntat stoppad", "error")),
    ...sources.gitLocal.data.repositories.filter(row => row.id.startsWith("qa-")).map(row =>
      qaIssue(fixture, "gitConflict", "gitLocal", "Workspace", row.id, row.name, "Oupplöst mergekonflikt", "error")),
    qaIssue(fixture, "battery", "home", "Home", String(battery.pointId), rooms[0].deviceName, "Lågt sensorbatteri · 8 %"),
    qaIssue(fixture, "sensor", "home", "Home", String(rooms[1].pointId), rooms[1].deviceName, "Temperaturvärde saknas"),
    qaIssue(fixture, "quotaBlocked", "codexCapacity", "Codex", "blocked", null, "Användning spärrad"),
    ...sources.codexCapacity.data.windows.filter(row => row.remainingPercent === 4).map(row =>
      qaIssue(fixture, "quota", "codexCapacity", "Codex", row.id, row.label, "Låg återstående kapacitet · 4 %")),
    ...residents.filter(row => row.id.startsWith("qa-")).map(row =>
      qaIssue(fixture, "residentHealth", "resident", "Resident", row.id, row.name, "Aktiverad instans saknar worker")),
  ];
  const transitions = issues.map(issue => ({
    id: issue.episodeId + ":active", type: "attentionActivated", episodeId: issue.episodeId,
    source: issue.source, rule: issue.rule, entity: issue.entity, observedAt: issue.confirmedAt,
    project: issue.project, sourceTime: null, severity: issue.severity, text: issue.text, origin: "transition",
  }));
  fixture.attention = { issues, total: issues.length, complete: false, transitions };
  return fixture;
}

function qaIssue(snapshot, rule, source, system, entity, project, text, severity = "warning") {
  const id = [rule, source, entity].join(":");
  const time = Date.parse(snapshot.serverTime);
  return { id, episodeId: "qa-episode:" + id, rule, source, system, entity, project, text, severity,
    firstObservedAt: new Date(time - 45 * 60_000).toISOString(), confirmedAt: new Date(time - 44 * 60_000).toISOString(),
    lastObservedAt: snapshot.serverTime, coverage: "fresh", freshness: "fresh", sourceTime: null };
}

function setQuotaLevel(capacity, window, remainingPercent) {
  const usedPercent = 100 - remainingPercent;
  Object.assign(window, { remainingPercent, usedPercent });
  const active = capacity.history.filter(row => row.windowId === window.id &&
    Math.abs(Date.parse(row.resetsAt) - Date.parse(window.resetsAt)) <= 2_000)
    .toSorted((a, b) => Date.parse(a.timestamp) - Date.parse(b.timestamp));
  if (!active.length) return;
  const delta = usedPercent - active.at(-1).usedPercent;
  for (const row of active) row.usedPercent = Math.max(0, Math.min(100, row.usedPercent + delta));
}

function inventoryStress(snapshot) {
  const copy = structuredClone(snapshot);
  const { gitLocal, home, resident, services, codexCapacity } = copy.sources;
  const append = (list, total, make) => {
    for (let index = list.length; index < total; index++) list.push(make(index));
  };
  const long = "Syntetiskt extra långt namn";
  const temp = home.data.measurements.find(row => row.kind === "temperature");
  const tempCount = home.data.measurements.filter(row => row.kind === "temperature").length;
  append(home.data.measurements, home.data.measurements.length + 17 - tempCount, index =>
    ({ ...temp, pointId: 8000 + index, deviceId: 8000 + index, deviceName: long + index }));
  append(gitLocal.data.repositories, 26, index => ({ ...gitLocal.data.repositories[0], id: "qa-more-" + index,
    name: long + index }));
  append(resident.data.instances, 12, index => ({ ...resident.data.instances[0], id: "qa-more-" + index,
    enabled: true, name: long + index }));
  append(services.data.services, 21, index => ({ ...services.data.services[0], name: long + index }));
  const quota = codexCapacity.data.windows[0];
  append(codexCapacity.data.windows, 10, index => ({ ...quota, id: "qa-more-" + index, label: long + index }));
  return copy;
}

function missing(snapshot) {
  const fixture = structuredClone(snapshot);
  for (const key of ["codexActivity", "wakaTime", "agentHistory", "gitHub", "openAiUsage"]) {
    fixture.sources[key] = { status: "offline", availability: "offline", freshness: "unknown", data: null };
  }
  fixture.attention = { complete: false, total: 0, issues: [], transitions: [] };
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
