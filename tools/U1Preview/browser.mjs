import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join, relative, resolve, sep } from "node:path";
import { setTimeout as wait } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import { fixtures } from "./fixtures.mjs";
import { createPreview } from "./preview.mjs";

const edge = process.env.HOMEOPS_EDGE_PATH ?? "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe";
const artifacts = resolve(process.argv[2] ?? fileURLToPath(new URL("screenshots/", import.meta.url)));
const temp = await realpath(tmpdir());
const profile = await mkdtemp(join(temp, "homeops-u1-browser-"));
const preview = await createPreview();
const browser = spawn(edge, [
  "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--remote-debugging-port=0", "--user-data-dir=" + profile, "about:blank",
], { windowsHide: true, stdio: "ignore" });
const closed = new Promise(done => browser.once("close", done));
let startError;
browser.on("error", error => { startError = error; });
let page;

const retainedIds = ["codex-capacity", "claude-short", "claude-long", "codex-activity", "wakatime", "commits", "openai"];
const captures = new Set(["preparation", "bed-soaking", "bed-leveling", "flow-calibration", "unknown-flow-heads", "multi-tool",
  "revised-eta", "near-completion", "paused", "finalizing", "completed", "cancelled", "error", "connection-loss",
  "missing-metadata", "unknown-action", "long-name", "early-print", "unavailable-eta"]);
const receiverStates = ["preparation", "bed-soaking", "bed-leveling", "flow-calibration", "unknown-flow-heads", "paused", "finalizing",
  "completed", "error", "connection-loss", "unavailable-eta"];
const totalPercent = {
  preparation: 2, "bed-soaking": 9, "bed-leveling": 8, "flow-calibration": 3,
  "early-print": 4, "mid-print": 49, "revised-eta": 44, "near-completion": 99,
  "multi-tool": 70, completed: 100, "completed-without-model-progress": 100,
  "thumbnail-failure": 49, "stale-model-progress": 49, "long-name": 49, "lease-expiry": 49,
};
const launchId = "0123456789abcdef0123456789abcdef";
const results = { desktop: [], receiver: [] };
const errors = [];

try {
  await mkdir(artifacts, { recursive: true });
  const activePort = await eventually("Edge debugging endpoint", () => {
    if (startError) throw startError;
    if (browser.exitCode !== null) throw new Error("Edge exited during startup");
    return readFile(join(profile, "DevToolsActivePort"), "utf8").catch(() => undefined);
  }, 15_000);
  const devtools = "http://127.0.0.1:" + activePort.split(/\r?\n/)[0];
  const version = await fetch(devtools + "/json/version").then(response => response.json());
  results.browser = version.Browser;
  results.userAgent = version["User-Agent"];
  const targets = await fetch(devtools + "/json/list").then(response => response.json());
  page = await connect(targets.find(target => target.type === "page").webSocketDebuggerUrl);
  page.on("Runtime.exceptionThrown", ({ exceptionDetails }) => errors.push(exceptionDetails.exception?.description ?? exceptionDetails.text));
  await page.send("Page.enable");
  await page.send("Runtime.enable");
  await page.send("Page.addScriptToEvaluateOnNewDocument", { source: `
    window.__fixtureDocument = Math.random();
    if (location.pathname.startsWith("/operations/developer-overview")) {
      const schedule = window.setTimeout.bind(window);
      window.setTimeout = (fn, delay, ...args) => schedule(fn, delay === 10000 ? 200 : delay, ...args);
    }
    if (window !== window.parent && window.parent.location.pathname === "/display") {
      delete Object.hasOwn;
      delete Array.prototype.at;
      delete Array.prototype.toSorted;
      window.__receiverMethodsRemoved = !Object.hasOwn && !Array.prototype.at && !Array.prototype.toSorted;
    }
  ` });

  await viewport(1920, 1080, 1);
  preview.setFixture("", "idle");
  await page.send("Page.navigate", { url: preview.origin + "/operations/developer-overview" });
  const baseline = await eventually("baseline Developer Overview", async () => {
    const current = await readBoard();
    return current?.plots.length === 7 && current.ready && current;
  });
  assertBoard(baseline, "", "idle");
  await screenshot("baseline-idle");

  for (const layout of ["a", "b", "c"]) {
    preview.setFixture(layout, "idle");
    const idle = await expectBoard(layout, "idle");
    assert.deepEqual(idle.panels, baseline.panels, "Idle panel geometry and order match the default");
    assert.deepEqual(idle.plots, baseline.plots, "Idle plots match the default");
    assert.equal(idle.document, baseline.document);
    const states = layout === "c" ? Object.keys(fixtures).filter(key => key !== "lease-expiry")
      : ["mid-print", "preparation", "bed-leveling", "flow-calibration", "long-name", "error", "extended-offline"];
    for (const scenario of states) {
      preview.setFixture(layout, scenario);
      const current = await expectBoard(layout, scenario);
      if (scenario === "mid-print") await screenshot("layout-" + layout + "-mid-print");
      else if (layout === "c" && captures.has(scenario)) await screenshot("state-" + scenario);
      assert.equal(current.document, baseline.document, "Fixture transitions use the same document");
      assertBoard(current, layout, scenario);
      if (layout === "c") assertOriginalWidths(current, baseline);
      results.desktop.push({ layout, scenario, panels: current.panels.map(item => item.id),
        plots: current.plots, printer: current.printer?.rect ?? null, titleClipped: current.printer?.titleClipped ?? false,
        totalProgress: current.printer?.totalProgress, activityProgress: current.printer?.activityProgress });
    }
  }

  const midPrint = results.desktop.find(result => result.layout === "c" && result.scenario === "mid-print");
  const revised = results.desktop.find(result => result.layout === "c" && result.scenario === "revised-eta");
  assert.ok(revised.totalProgress.percent < midPrint.totalProgress.percent, "Revised ETA can reduce job progress");
  assert.ok(revised.activityProgress.percent > midPrint.activityProgress.percent, "Printing advances independently");

  preview.setFixture("b", "missing-metadata");
  await expectBoard("b", "missing-metadata");
  preview.setFixture("b", "thumbnail-failure");
  await eventually("failed thumbnail uses local placeholder", async () => {
    const state = await readBoard();
    return state?.printer?.state === "printing" && state.printer.hasImageSource && state.printer.thumbnailFailed;
  });
  preview.setFixture("b", "missing-metadata");
  await expectBoard("b", "missing-metadata");
  preview.setFixture("b", "mid-print");
  await expectBoard("b", "mid-print");

  preview.setFixture("b", "lease-expiry");
  await expectBoard("b", "lease-expiry");
  preview.setOverviewOnline(false);
  const grace = await eventually("stale panel during feed failure", async () => {
    const current = await readBoard();
    return current?.connection === "offline" && current.printer?.freshness === "stale" && current;
  });
  assert.equal(grace.document, baseline.document);
  assert.ok(grace.printer.metrics.some(value => /Remaining.*Unavailable/.test(value)), "Stale forecast is cleared");
  const expired = await eventually("local visibility lease expiry", async () => {
    const current = await readBoard();
    return current?.connection === "offline" && current.printer === null && current;
  });
  assert.equal(expired.document, baseline.document);
  assert.deepEqual(expired.panels, baseline.panels);

  preview.setFixture("c", "lease-expiry");
  preview.setOverviewOnline(true);
  await expectBoard("c", "lease-expiry");
  const localStale = await eventually("local freshness lease expiry", async () => {
    const current = await readBoard();
    return current?.connection === "online" && current.printer?.freshness === "stale" && current;
  });
  assert.equal(localStale.printer.progressCount, 0, "Both layout C indicators disappear at local freshness expiry");
  preview.setFixture("c", "mid-print");
  const recovered = await expectBoard("c", "mid-print");
  assert.equal(recovered.connection, "online");
  assert.equal(recovered.document, baseline.document);

  console.log("Desktop layouts, media handling and expiry transitions passed.");
  await viewport(1280, 720, 1.5);
  preview.setFixture("a", "idle");
  await page.send("Page.navigate", { url: preview.origin + "/display#" + launchId });
  const first = await expectBoard("a", "idle", true);
  assert.equal(first.compatibilityRestored, true);
  let report = await observeReceiver(7, undefined);
  assert.equal(report.launchId, launchId);
  const receiverDocumentId = report.documentId;

  for (const layout of ["a", "b", "c"]) {
    preview.setFixture(layout, "mid-print");
    const current = await expectBoard(layout, "mid-print", true);
    assertBoard(current, layout, "mid-print");
    assert.ok(current.document, "Receiver iframe document observed");
    assert.equal(current.document, first.document, "Receiver transitions retain the iframe");
    const previousSequence = preview.reports.at(-1)?.sequence ?? 0;
    report = await observeReceiver(layout === "a" ? 7 : 8, layout === "a" ? undefined : 1, previousSequence);
    assert.equal(report.documentId, receiverDocumentId, "Receiver transitions retain heartbeat document");
    await screenshot("receiver-" + layout + "-mid-print");
    results.receiver.push({ layout, ...report });
  }
  for (const scenario of receiverStates) {
    preview.setFixture("c", scenario);
    const current = await expectBoard("c", scenario, true);
    assertBoard(current, "c", scenario);
    assertOriginalWidths(current, first);
    assert.equal(current.document, first.document);
    const previousSequence = preview.reports.at(-1)?.sequence ?? 0;
    report = await observeReceiver(8, 1, previousSequence);
    assert.equal(report.documentId, receiverDocumentId);
    if (["preparation", "bed-soaking", "bed-leveling", "unknown-flow-heads", "paused", "finalizing"].includes(scenario))
      await screenshot("receiver-c-" + scenario);
    results.receiver.push({ layout: "c", scenario, ...report });
  }
  preview.setFixture("c", "extended-offline");
  await expectBoard("c", "extended-offline", true);
  assert.equal((await observeReceiver(7, undefined, report.sequence)).documentId, receiverDocumentId);
  assert.deepEqual(errors, [], "No uncaught page errors");
  assert.ok(preview.reads.overview >= 20 && preview.reads.claude > 0, "Both real feed requests used");
  results.feedReads = preview.reads;
  results.checks = ["Baseline and idle geometry", "All fixture transitions in one desktop document",
    "Built-in media error placeholder", "Local stale and visibility expiry", "Both feeds",
    "Independent progress, ETA revisions, terminal outcomes and unavailable inputs",
    "Readable and unclipped layout C indicators with intact metric labels",
    "Layout C retains all seven original widget widths",
    "Receiver iframe fit and advancing heartbeat across layout C printer states", "Receiver compatibility shims"];
  await writeFile(join(artifacts, "verification.json"), JSON.stringify(results, null, 2) + "\n");
  console.log("U1 browser verification passed. Screenshots: " + artifacts);
} finally {
  page?.close();
  browser.kill();
  await preview.close();
  await Promise.race([closed, wait(5_000)]);
  const local = relative(temp, profile);
  assert.ok(local.startsWith("homeops-u1-browser-") && !local.includes(sep), "Only remove this run's browser profile");
  await rm(profile, { recursive: true, force: true, maxRetries: 6 }).catch(() => {});
}

async function viewport(width, height, deviceScaleFactor) {
  await page.send("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor, mobile: false });
}

async function screenshot(name) {
  const { data } = await page.send("Page.captureScreenshot", { format: "png", fromSurface: true });
  const png = Buffer.from(data, "base64");
  assert.deepEqual([png.readUInt32BE(16), png.readUInt32BE(20)], [1920, 1080], name);
  await writeFile(join(artifacts, name + ".png"), png);
}

async function readBoard(physical = false) {
  return page.evaluate(`(() => {
    const w = ${physical} ? document.querySelector("iframe")?.contentWindow : window;
    const d = w?.document;
    const board = d?.getElementById("board");
    if (!board) return null;
    const box = el => {
      const {x, y, width, height} = el.getBoundingClientRect();
      return { x, y, width, height };
    };
    const visible = [...board.querySelectorAll(".panel:not([hidden])")];
    const pane = board.querySelector("#contextual-panel:not([hidden])");
    const picture = pane?.querySelector(".printer-image");
    const job = pane?.querySelector(".printer-job");
    const activity = pane?.querySelector(".printer-activity");
    const font = el => el ? parseFloat(w.getComputedStyle(el).fontSize) : null;
    const clipped = el => el.scrollWidth > el.clientWidth + 1 ||
      (w.getComputedStyle(el).overflowY !== "visible" && el.scrollHeight > el.clientHeight + 1);
    const progressRow = selector => {
      const row = pane.querySelector(selector);
      const track = row?.querySelector("[role=progressbar]");
      if (!track) return null;
      const value = row.querySelector(".printer-progress-value");
      const label = row.querySelector(".printer-progress-label");
      return {
        percent: Number(track.getAttribute("aria-valuenow")),
        accessibleLabel: track.getAttribute("aria-label"),
        value: value?.textContent,
        label: label?.textContent,
        valueSize: font(value),
        labelSize: font(label),
        clipped: [row, value, label].some(el => !el || clipped(el)),
        rect: box(row),
        trackWidth: box(track).width,
      };
    };
    return {
      document: w.__fixtureDocument,
      ready: board.dataset.displayFeedReady === "true",
      layout: board.dataset.contextualLayout ?? "",
      connection: board.querySelector(".connection").dataset.connection,
      status: [".clock-value", "#indoor strong", "#outdoor strong"].map(q => board.querySelector(q).textContent.trim())
        .concat(["#weather-symbol", ".connection"].map(q => board.querySelector(q).getAttribute("aria-label"))),
      failedWidgets: visible.filter(el => el.hasAttribute("data-failed") || el.querySelector("[data-failed=true]")).length,
      scroll: [d.documentElement.scrollWidth, d.documentElement.scrollHeight],
      panels: visible.map(node => ({ id: node.id, ...box(node) })),
      plots: [...board.querySelectorAll(".capacity-plot svg, .activity-panel:not([hidden]) .bars")]
        .map(node => ({ panel: node.closest(".panel").id, width: box(node).width, height: box(node).height })),
      printer: pane ? {
        state: pane.dataset.state, freshness: pane.dataset.freshness, rect: box(pane),
        title: job.title, titleClipped: job.scrollWidth > job.clientWidth || job.scrollHeight > job.clientHeight,
        activity: activity.textContent,
        activityTitle: activity.title,
        activityClipped: activity.scrollWidth > activity.clientWidth + 1 ||
          activity.scrollHeight - activity.clientHeight > parseFloat(w.getComputedStyle(activity).lineHeight) / 2,
        warning: pane.querySelector(".printer-warning").textContent,
        metrics: [...pane.querySelectorAll(".printer-metric")].map(el => el.textContent.trim()),
        tools: pane.querySelectorAll(".printer-tool").length,
        bed: pane.querySelector(".printer-bed").textContent,
        thumbnail: !picture.hidden && picture.naturalWidth > 0,
        hasImageSource: picture.hasAttribute("src"),
        thumbnailFailed: picture.complete && picture.naturalWidth === 0 && picture.hidden,
        calibration: pane.querySelector(".printer-calibration").textContent,
        progress: pane.querySelector("[role=progressbar]")?.getAttribute("aria-valuenow"),
        progressCount: pane.querySelectorAll("[role=progressbar]").length,
        totalProgress: progressRow(".printer-total-progress"),
        activityProgress: progressRow(".printer-activity-progress"),
        metricDetails: [...pane.querySelectorAll(".printer-metric")].map(el => {
          const label = el.querySelector(".printer-label");
          const value = el.querySelector(".printer-metric-value");
          return {
            label: label.textContent, value: value.textContent,
            clipped: [label, value].some(node => node.scrollWidth > node.clientWidth + 1),
          };
        }),
        timingSize: font(pane.querySelector(".printer-metric-value")),
        thumbnailSize: box(pane.querySelector(".printer-thumbnail")),
        activeHeads: [...pane.querySelectorAll(".printer-tool[data-active=true] .printer-tool-state strong")].map(el => el.textContent),
        swatchWidths: [...pane.querySelectorAll(".printer-swatch")].map(el => box(el).width),
        activityTop: box(activity).y,
        jobTop: box(job).y,
        headingEnd: box(pane.querySelector(".printer-header")).x + box(pane.querySelector(".printer-header")).width,
        warningStart: box(pane.querySelector(".printer-warning")).x,
        visibleOverflow: pane.scrollHeight > pane.clientHeight + 1,
        heroEnd: Math.max(...[".printer-thumbnail", ".printer-job-detail"].map(q => pane.querySelector(q).getBoundingClientRect().bottom)),
        metricsTop: pane.querySelector(".printer-metrics").getBoundingClientRect().top,
        metricsEnd: pane.querySelector(".printer-metrics").getBoundingClientRect().bottom,
        thermalsTop: pane.querySelector(".printer-thermals").getBoundingClientRect().top,
      } : null,
      compatibilityRestored: w.__receiverMethodsRemoved === true && typeof w.Object.hasOwn === "function" && typeof w.Array.prototype.at === "function" &&
        typeof w.Array.prototype.toSorted === "function",
    };
  })()`);
}

async function expectBoard(layout, scenario, physical) {
  const fixture = fixtures[scenario];
  return eventually(layout + " / " + scenario + (physical ? " receiver" : ""), async () => {
    const current = await readBoard(physical);
    if (!current?.ready) return null;
    if (fixture.visible === false) return !current.printer && current;
    const panel = current.printer;
    const activityText = layout === "c" && fixture.preparationProgressBasis === "Bed soak" ? "Soaking bed" : fixture.activity;
    if (!panel || current.layout !== layout || panel.state !== fixture.state || panel.activity !== activityText ||
      panel.activityTitle !== fixture.activity ||
      panel.title !== (fixture.jobName ?? "Modular sensor enclosure.gcode").replace(/\.gcode$/i, "") ||
      panel.freshness !== (fixture.stale ? "stale" : "fresh") ||
      (fixture.noMetadata && panel.hasImageSource) ||
      panel.thumbnail === Boolean(fixture.noMetadata || fixture.brokenThumbnail)) return null;
    if (layout === "c") {
      const activity = expectedActivity(fixture);
      if ((panel.totalProgress?.percent ?? null) !== (totalPercent[scenario] ?? null) ||
        (panel.activityProgress?.percent ?? null) !== (activity?.percent ?? null) ||
        panel.activityProgress?.label !== activity?.label ||
        !matchesTiming(panel, fixture, layout)) return null;
    } else if (fixture.preparationProgress != null && panel.progress !== String(fixture.preparationProgress * 100)) {
      return null;
    } else if (fixture.progress != null) {
      const progress = Math.round(fixture.progress * 100);
      const percent = fixture.state === "completed" ? progress : Math.min(99, progress);
      if (panel.progress !== String(percent)) return null;
    }
    return current;
  }, physical ? 14_000 : 7_000);
}

function assertBoard(current, layout, scenario) {
  const fixture = fixtures[scenario];
  const active = fixture.visible !== false;
  const expected = active ? retainedIds.filter(id => layout !== "a" || id !== "wakatime").concat("contextual-panel") : retainedIds;
  assert.deepEqual(current.panels.map(item => item.id).sort(), [...expected].sort(), scenario);
  assert.equal(current.failedWidgets, 0, scenario);
  assert.deepEqual(current.scroll, [1920, 1080], scenario);
  assert.ok(current.status.every(Boolean), scenario);
  assert.equal(current.plots.length, active && layout === "a" ? 6 : 7, scenario);
  for (const panel of current.panels) {
    assert.ok(panel.x >= 0 && panel.y >= 0 && panel.x + panel.width <= 1920 && panel.y + panel.height <= 1080, panel.id);
    for (const other of current.panels) {
      if (panel === other) continue;
      assert.ok(panel.x + panel.width <= other.x + 0.1 || other.x + other.width <= panel.x + 0.1 ||
        panel.y + panel.height <= other.y + 0.1 || other.y + other.height <= panel.y + 0.1, panel.id + " / " + other.id);
    }
  }
  for (const plot of current.plots) assert.ok(plot.width > 140 && plot.height > 60, JSON.stringify(plot));
  if (!active) return;
  assert.equal(current.printer.tools, 4, scenario);
  assert.ok(current.printer.bed.includes("Bed"), scenario);
  assert.equal(current.printer.visibleOverflow, false, scenario);
  if (layout !== "c") {
    assert.equal(current.printer.totalProgress, null, scenario);
    assert.equal(current.printer.activityProgress, null, scenario);
    assert.ok(current.printer.heroEnd <= current.printer.metricsTop, layout + " printer hero overlaps metrics: " + scenario);
    assert.ok(current.printer.metricsEnd <= current.printer.thermalsTop, layout + " metrics overlap print heads: " + scenario);
  } else {
    assert.ok(current.printer.thumbnailSize.width >= 210 && current.printer.thumbnailSize.height >= 195, scenario);
    assert.ok(current.printer.headingEnd <= current.printer.warningStart, scenario + " warning overlaps heading");
    if (fixture.state === "preparing") {
      assert.ok(current.printer.activityTop < current.printer.jobTop, scenario + " should lead with machine activity");
      assert.equal(current.printer.activityClipped, false, scenario + " machine activity clips");
    }
    const total = totalPercent[scenario];
    const activity = expectedActivity(fixture);
    assert.equal(current.printer.progressCount, Number(total != null) + Number(activity != null), scenario);
    assertProgress(current.printer.totalProgress, total == null ? null : { percent: total, label: "Job progress", approximate: total !== 100 },
      current.printer.rect, 44, 18, scenario);
    assertProgress(current.printer.activityProgress, activity, current.printer.rect, 22, 16, scenario);
    if (total != null && activity) {
      const primary = current.printer.totalProgress;
      const secondary = current.printer.activityProgress;
      assert.ok(primary.valueSize > secondary.valueSize, scenario + " job percentage should be larger");
      assert.ok(primary.rect.y + primary.rect.height <= secondary.rect.y + 1, scenario + " progress rows overlap");
    }
    const timing = current.printer.metricDetails.slice(0, 2);
    assert.ok(timing.every(metric => !metric.clipped), scenario + " timing metrics clip: " + JSON.stringify(timing));
    if (fixture.state === "printing" && ["mid-print", "multi-tool"].includes(scenario)) assert.ok(current.printer.timingSize >= 38, scenario);
    assert.deepEqual(current.printer.activeHeads, fixture.stale ? [] : (fixture.tools ?? fixtures["mid-print"].tools ??
      [{ number: 1, state: "active" }]).filter(tool => tool.state === "active").map(tool => "T" + tool.number), scenario);
    if (fixture.stale) assert.equal(current.printer.swatchWidths.length, 0, scenario);
    else assert.ok(current.printer.swatchWidths.length > 0 && current.printer.swatchWidths.every(width => width >= 19), scenario);
  }
  if (scenario === "long-name") assert.equal(current.printer.titleClipped, true);
  if (fixture.stale) assert.match(current.printer.warning, /stale/i);
  for (const warning of fixture.warnings ?? []) assert.ok(current.printer.warning.includes(warning));
  if (fixture.calibration?.bedLeveling) assert.match(current.printer.calibration, /selected.*bed leveling/i);
  if (fixture.calibration?.flow)
    assert.match(current.printer.calibration, scenario === "unknown-flow-heads" ? /selected.*flow.*heads unconfirmed/i : /selected.*flow.*T2/i);
  if (fixture.uncertainty) assert.ok(current.printer.calibration.includes(fixture.uncertainty), scenario);
  assert.ok(matchesTiming(current.printer, fixture, layout), `${scenario}: ${current.printer.metrics}`);
}

function expectedActivity(fixture) {
  if (fixture.stale) return null;
  if (fixture.state === "printing" && fixture.progress != null && (fixture.modelAge ?? 0) <= 20_000) {
    return { percent: Math.min(99, Math.round(fixture.progress * 100)), label: "Print progress", approximate: true };
  }
  if (fixture.state === "preparing" && fixture.preparationProgress != null) {
    const label = fixture.preparationProgressBasis === "Bed soak" ? "Bed soaking" : "Bed probing";
    return { percent: Math.round(fixture.preparationProgress * 100), label, approximate: false };
  }
  return null;
}

function assertProgress(row, expected, panel, minValueSize, minLabelSize, scenario) {
  if (expected == null) {
    assert.equal(row, null, scenario);
    return;
  }
  const { percent, label, approximate } = expected;
  assert.equal(row.percent, percent, scenario);
  assert.equal(row.accessibleLabel, label, scenario);
  assert.equal(row.label, label, scenario);
  assert.equal(row.value, (approximate ? "≈ " : "") + percent + "%", scenario);
  assert.ok(row.valueSize >= minValueSize && row.labelSize >= minLabelSize, scenario + " progress label sizes");
  assert.equal(row.clipped, false, scenario + " progress label clips: " + JSON.stringify(row));
  assert.ok(row.trackWidth > 100, scenario + " progress bar width");
  assert.ok(row.rect.x >= panel.x && row.rect.y >= panel.y && row.rect.x + row.rect.width <= panel.x + panel.width &&
    row.rect.y + row.rect.height <= panel.y + panel.height, scenario + " progress row extends beyond the panel");
}

function matchesTiming(panel, fixture, layout) {
  const jobForecast = !fixture.stale && (fixture.forecastAge ?? 0) <= 20_000 &&
    (fixture.preparationAllowance || fixture.state === "printing" && fixture.forecast);
  const [remaining, finish] = panel.metricDetails;
  const remainingLabel = jobForecast ? layout === "c" ? "Remaining" : "Job remaining"
    : fixture.uncertainty ? "After prep" : fixture.state === "paused" ? layout === "c" ? "Print left" : "Slicer left"
    : "Remaining";
  const finishLabel = layout === "c" ? "ETA" : "Est. finish";
  const workShown = jobForecast || fixture.uncertainty || fixture.state === "paused";
  return remaining.label === remainingLabel && (workShown ? /^≈ /.test(remaining.value) : remaining.value === "Unavailable") &&
    finish.label === finishLabel && (jobForecast ? /^≈\s*\d{2}:\d{2}/.test(finish.value) : finish.value === "Unavailable");
}

function assertOriginalWidths(current, baseline) {
  const panelWidths = panels => panels.filter(panel => retainedIds.includes(panel.id)).map(({ id, x, width }) => ({ id, x, width }));
  assert.deepEqual(panelWidths(current.panels), panelWidths(baseline.panels), "Layout C must preserve original widget widths and columns");
}

async function observeReceiver(panels, contextualPanels, afterSequence = 0) {
  const report = await eventually("receiver heartbeat " + panels + " panels", () => preview.reports.find(
    result => result.sequence > afterSequence && result.panels === panels && result.contextualPanels === contextualPanels), 12_000);
  assert.deepEqual(report.fit, { width: 1280, height: 720, pixelRatio: 1.5, scale: 0.6667 });
  assert.deepEqual([report.viewportWidth, report.viewportHeight, report.documentHeight, report.failedWidgets], [1920, 1080, 1080, 0]);
  return report;
}

async function eventually(label, check, duration = 7_000) {
  const end = Date.now() + duration;
  do {
    const result = await check();
    if (result) return result;
    await wait(60);
  } while (Date.now() < end);
  throw new Error("Timed out waiting for " + label);
}

async function connect(url) {
  const socket = new WebSocket(url);
  await new Promise((ready, reject) => {
    socket.addEventListener("open", ready, { once: true });
    socket.addEventListener("error", reject, { once: true });
  });
  let nextId = 0;
  const pending = new Map();
  const events = new Map();
  socket.addEventListener("message", ({ data }) => {
    const message = JSON.parse(data);
    events.get(message.method)?.(message.params);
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
    send,
    on: (method, handle) => events.set(method, handle),
    close: () => socket.close(),
    async evaluate(expression) {
      const response = await send("Runtime.evaluate", { expression, returnByValue: true });
      if (response.exceptionDetails) throw new Error(response.exceptionDetails.exception?.description ?? response.exceptionDetails.text);
      return response.result?.value;
    },
  };
}
