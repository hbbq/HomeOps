import assert from "node:assert/strict";
import test from "node:test";
import { barScale, capacitySummary, costCurrency, isOverview, reportedCost }
  from "../src/HomeOps.Api/wwwroot/operations/developer-overview/app.js";

import { printerForecasts, selectContextualPanel } from "../src/HomeOps.Api/wwwroot/operations/developer-overview/contextual.js";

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
  const contextualPanels = [panel, error, unsupported, expired, idle];
  assert.equal(selectContextualPanel({ contextualPanels }, now), null);
  assert.equal(selectContextualPanel({ contextualLayout: "a", contextualPanels }, now), error);
  assert.equal(selectContextualPanel({ contextualLayout: "c", contextualPanels }, now + 1000), null);
});

test("a fresh slicer-only estimate remains scoped and never becomes a job finish", () => {
  const content = { state: "printing", estimates: {
    printRemaining: { value: 2120, scope: "slicerPlan", observedAt: new Date(now).toISOString() },
  } };
  assert.deepEqual(printerForecasts(content, false, now), { label: "Slicer left", remaining: "≈ 35 min", finish: "—" });
  for (const result of [printerForecasts(content, true, now), printerForecasts(content, false, now + 20_001),
    printerForecasts({ ...content, state: "paused" }, false, now)]) {
    assert.equal(result.remaining, "—");
    assert.equal(result.finish, "—");
  }
});
