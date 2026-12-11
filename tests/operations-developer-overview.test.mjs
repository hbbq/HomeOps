import assert from "node:assert/strict";
import test from "node:test";
import { barScale, capacitySummary, codexMonitorCounts, costCurrency, isOverview, renderWeatherSymbol, reportedCost }
  from "../src/HomeOps.Api/wwwroot/operations/developer-overview/app.js";

import { activeContextualPanels, printerCalibration, printerForecasts } from "../src/HomeOps.Api/wwwroot/operations/developer-overview/contextual.js";
import { visibleClaudeModelWindows } from "../src/HomeOps.Api/wwwroot/operations/overview/widgets-capacity-c2.js";

const now = Date.parse("2026-12-03T10:00:00Z");

test("the projected feed keeps explicit calendar slots even when every value is missing", () => {
  const days = Array.from({ length: 14 }, (_, day) => ({ date: `2026-12-${String(day + 1).padStart(2, "0")}`, value: null }));
  const payload = { serverTime: new Date(now).toISOString(), status: {},
    activity: { codex: { days }, wakaTime: { days }, localCommits: { days }, githubCommits: { days } },
    openAi: { days: new Array(30).fill({ amounts: null }) } };
  assert.equal(isOverview(payload), true);
  assert.equal(isOverview({ ...payload, openAi: {} }), false);
  assert.equal(isOverview({ ...payload, activity: { ...payload.activity, wakaTime: { days: days.slice(1) } } }), false);
});

test("Codex monitor preserves confirmed zero, qualifies partial counts and expires its cached values", () => {
  const expiry = now + 30_000;
  const summary = { activeSessions: 0, activeAgents: 12, inputSessions: 0,
    coverage: "observedScope", freshUntil: new Date(expiry).toISOString() };
  assert.deepEqual(codexMonitorCounts(summary, now), { values: [0, 12, 0], partial: false, stale: false });
  assert.deepEqual(codexMonitorCounts({ ...summary, coverage: "partial", inputSessions: 3 }, now),
    { values: [null, 12, 3], partial: true, stale: false });
  assert.deepEqual(codexMonitorCounts(summary, expiry), { values: [null, null, null], partial: false, stale: true });
  for (const unknown of [null, { ...summary, coverage: "unknown" }, { ...summary, freshUntil: null }]) {
    assert.deepEqual(codexMonitorCounts(unknown, now), { values: [null, null, null], partial: false, stale: false });
  }
  assert.deepEqual(codexMonitorCounts({ ...summary, activeSessions: -1, activeAgents: "12", inputSessions: 1.5 }, now).values,
    [null, null, null]);
});


test("all SMHI forecast codes render as local SVG paths with the matching descriptions", () => {
  const descriptions = [
    "Clear", "Mostly clear", "Variable cloudiness", "Partly cloudy", "Cloudy", "Overcast", "Fog",
    "Light rain showers", "Rain showers", "Heavy rain showers", "Thunderstorm",
    "Light sleet showers", "Sleet showers", "Heavy sleet showers",
    "Light snow showers", "Snow showers", "Heavy snow showers",
    "Light rain", "Rain", "Heavy rain", "Thunder", "Light sleet", "Sleet", "Heavy sleet",
    "Light snow", "Snow", "Heavy snow",
  ];
  const attributes = new Map();
  const shape = new Map();
  const element = {
    dataset: {},
    setAttribute: (name, value) => attributes.set(name, value),
    querySelector(selector) {
      assert.equal(selector, "path");
      return { setAttribute: (name, value) => shape.set(name, value) };
    },
  };
  const renderedShapes = new Set();
  for (const [index, label] of descriptions.entries()) {
    renderWeatherSymbol(element, index + 1);
    assert.equal(attributes.get("aria-label"), label);
    assert.equal(element.dataset.weatherCode, String(index + 1));
    assert.match(shape.get("d"), /^M/);
    renderedShapes.add(shape.get("d"));
  }
  assert.equal(renderedShapes.size, descriptions.length);

  for (const code of [undefined, null, 0, 28, -1, 2.5, "7", Number.NaN]) {
    renderWeatherSymbol(element, code);
    assert.equal(attributes.get("aria-label"), "Weather unavailable");
    assert.equal(element.dataset.weatherCode, undefined);
    assert.equal(shape.get("d"), "M6 12h12");
  }
});

test("capacity preserves zero, declines unreported resets, and rejects an expired reading", () => {
  const envelope = { status: "ready", freshness: "fresh" };
  const reset = Date.parse("2026-12-03T12:00:00Z");
  assert.deepEqual(capacitySummary(envelope, { remainingPercent: 0, resetsAt: new Date(reset).toISOString() }, now),
    { remaining: 0, reset, state: "" });
  assert.deepEqual(capacitySummary(envelope, { status: "reported", usedPercent: 30 }, now),
    { remaining: 70, reset: null, state: "Partial" });
  assert.deepEqual(capacitySummary(envelope, { remainingPercent: 30, resetsAt: "2026-12-03T09:00:00Z" }, now),
    { remaining: null, reset: null, state: "Expired" });
});

test("model quotas preserve confirmed zero and omit missing, invalid and expired readings", () => {
  const reset = now + 60_000;
  const meter = { modelScope: "Fable", remainingPercent: 0, resetsAt: new Date(reset).toISOString(), status: "active" };
  const envelope = { data: { windows: [
    { ...meter, modelScope: null },
    { ...meter, modelScope: "Haiku", remainingPercent: null },
    { ...meter, modelScope: "Sonnet", resetsAt: null },
    meter,
  ] } };
  assert.deepEqual(visibleClaudeModelWindows(envelope, now), [meter]);
  assert.deepEqual(visibleClaudeModelWindows({ ...envelope, freshness: "stale" }, now), [meter]);
  assert.deepEqual(visibleClaudeModelWindows(envelope, reset), []);
  assert.deepEqual(visibleClaudeModelWindows({ ...envelope, status: "disabled" }, now), []);
  assert.deepEqual(visibleClaudeModelWindows(null, now), []);
});

test("bar scale includes signed adjustments and distinguishes all-zero history from no data", () => {
  assert.deepEqual(barScale([null, undefined]), { span: 0, baseline: 0, known: false });
  assert.deepEqual(barScale([null, 0]), { span: 0, baseline: 0, known: true });
  assert.deepEqual(barScale([-4, null, 12]), { span: 16, baseline: 25, known: true });
});

test("OpenAI costs use one reported currency and retain partial amounts and missing days", () => {
  const usd = { currency: "USD", amount: 0.96 };
  const eur = { currency: "EUR", amount: 1.23 };
  const currencies = { lastSevenDays: [eur, usd], monthToDate: null, days: [{ amounts: [] }] };
  assert.equal(costCurrency(currencies), "USD");
  assert.equal(costCurrency({ days: [{ amounts: [eur] }] }), "EUR");
  assert.equal(costCurrency({ days: [{ amounts: [] }] }), null);
  assert.equal(reportedCost([eur, usd], "USD", false), 0.96);
  assert.equal(reportedCost([], "USD", true), 0);
  assert.equal(reportedCost([eur], "USD", false), null);
  assert.equal(reportedCost(null, "USD", false), null);
});

test("contextual selection respects the profile, known kinds, priority and visibility deadline", () => {
  const panel = { kind: "snapmaker-u1", priority: 1, freshness: "fresh", content: { state: "printing" },
    expiresAt: new Date(now + 1000).toISOString() };
  const error = { ...panel, priority: 2, content: { state: "error" } };
  const unsupported = { ...panel, priority: 100, kind: "other" };
  const expired = { ...panel, priority: 100, expiresAt: new Date(now).toISOString() };
  const idle = { ...panel, priority: 100, content: { state: "idle" } };
  const waiting = { ...panel, kind: "codex-waiting-for-input", content: { count: 1, sessions: [{ title: "Session" }] } };
  const emptyWaiting = { ...waiting, priority: 100, content: { count: 0, sessions: [] } };
  const contextualPanels = [panel, error, unsupported, expired, idle, waiting, emptyWaiting];
  assert.equal(activeContextualPanels({ contextualPanels }, now).size, 0);
  assert.deepEqual([...activeContextualPanels({ contextualLayout: "a", contextualPanels }, now).values()], [error, waiting]);
  assert.equal(activeContextualPanels({ contextualLayout: "c", contextualPanels }, now + 1000).size, 0);
});

test("the Roborock S5 shares the contextual slot only while active or in error", () => {
  const envelope = { priority: 80, freshness: "fresh", expiresAt: new Date(now + 1000).toISOString() };
  const printer = { ...envelope, kind: "snapmaker-u1", content: { state: "printing" } };
  const waiting = { ...envelope, kind: "codex-waiting-for-input", content: { count: 1, sessions: [{}] } };
  const active = state => ({ ...envelope, kind: "roborock-s5", content: { state, map: null } });
  for (const contextualLayout of ["a", "b", "c"]) {
    for (const state of ["cleaning", "returning", "paused", "error"]) {
      const vacuum = active(state);
      const contextualPanels = [printer, waiting, vacuum];
      assert.deepEqual([...activeContextualPanels({ contextualLayout, contextualPanels }, now).values()], contextualPanels);
    }
  }
  for (const state of ["idle", "docked", "charging", "offline", undefined]) {
    const snapshot = { contextualLayout: "c", contextualPanels: [active(state), printer, waiting] };
    assert.deepEqual([...activeContextualPanels(snapshot, now).values()], [printer, waiting]);
  }
});

test("a fresh slicer-only estimate remains scoped and never becomes a job finish", () => {
  const content = { state: "printing", estimates: {
    printRemaining: { value: 2120, scope: "slicerPlan", observedAt: new Date(now).toISOString() },
  } };
  assert.deepEqual(printerForecasts(content, false, now), { label: "Slicer left", remaining: "≈ 35 min", finish: "—", uncertainty: "" });
  for (const result of [printerForecasts(content, true, now), printerForecasts(content, false, now + 20_001)]) {
    assert.equal(result.remaining, "—");
    assert.equal(result.finish, "—");
  }
});

test("preparation and printing show a fresh minute-level job remaining and local completion time", () => {
  const observedAt = new Date(now).toISOString();
  const estimates = {
    totalJobRemaining: { value: 482, scope: "job", observedAt },
    completionTime: { value: new Date(now + 482_000).toISOString(), scope: "job", observedAt },
  };
  for (const state of ["preparing", "printing"]) {
    assert.deepEqual(printerForecasts({ state, estimates }, false, now), {
      label: "Job remaining", remaining: "≈ 8 min", finish: "≈ 11:08", uncertainty: "",
    });
  }
});

test("preparation uncertainty keeps slicer work scoped and a pause keeps only remaining work", () => {
  const observedAt = new Date(now).toISOString();
  const printRemaining = { value: 82, scope: "slicerPlan", observedAt };
  const content = { state: "preparing", estimates: { printRemaining, uncertainty: "Flow head count unconfirmed" } };
  assert.deepEqual(printerForecasts(content, false, now), {
    label: "Slicer left", remaining: "≈ 1 min", finish: "—", uncertainty: "Flow head count unconfirmed",
  });
  assert.equal(printerForecasts({ ...content, estimates: {
    ...content.estimates, printRemaining: { ...printRemaining, scope: "afterPreparation" },
  } }, false, now).label, "After prep");
  assert.equal(printerForecasts(content, true, now).uncertainty, "");
  assert.deepEqual(printerForecasts({ state: "paused", estimates: {
    printRemaining: { ...printRemaining, scope: "model", value: 29 },
    totalJobRemaining: { value: 29, observedAt }, completionTime: { value: new Date(now + 29_000).toISOString(), observedAt },
  } }, false, now), { label: "Print remaining", remaining: "≈ <1 min", finish: "—", uncertainty: "" });
  assert.equal(printerForecasts({ state: "paused", estimates: {
    printRemaining: { ...printRemaining, scope: "job" },
  } }, false, now).label, "Job remaining");
});

test("finalization, terminal states and a zero countdown do not show completion forecasts", () => {
  const observedAt = new Date(now).toISOString();
  const estimates = { totalJobRemaining: { value: 0, observedAt },
    completionTime: { value: new Date(now + 60_000).toISOString(), observedAt } };
  for (const state of ["printing", "finalizing", "completed", "cancelled", "error"]) {
    assert.deepEqual(printerForecasts({ state, estimates }, false, now), {
      label: "Remaining", remaining: "—", finish: "—", uncertainty: "",
    });
  }
});

test("the printer panel distinguishes uncertain requests from observed physical heads", () => {
  const content = { state: "preparing", selectedCalibration: { bedLeveling: false, flow: true, shaper: false } };
  for (const flowTools of [undefined, [true, true, true, true], [true, false, null, false]]) {
    assert.equal(printerCalibration({ ...content, selectedCalibration: { ...content.selectedCalibration, flowTools } }),
      "Selected · Flow (heads unconfirmed)");
  }
  assert.equal(printerCalibration({ ...content, observedFlowCalibrationHeads: [3] }),
    "Selected · Flow (heads unconfirmed) · Flow observed on T3");
  assert.equal(printerCalibration({ ...content, state: "printing", observedFlowCalibrationHeads: [3] }),
    "Flow observed on T3");
  assert.equal(printerCalibration({ ...content, selectedCalibration: { ...content.selectedCalibration,
    flowTools: [false, true, false, false] } }), "Selected · Flow (T2)");
  assert.equal(printerCalibration({ ...content, selectedCalibration: { ...content.selectedCalibration,
    flow: false, flowTools: [true, true, true, true] } }), "No optional calibration selected");
});
