import assert from "node:assert/strict";
import test from "node:test";
import {
  codexDimension, openAiUsdCosts, openAiUsdProjects, quotaTone, quotaWindowChart,
} from "../src/HomeOps.Api/wwwroot/operations/overview/widgets-ai.js";
import { distributionShare, formatDistributionShare, groupDistribution } from "../src/HomeOps.Api/wwwroot/operations/overview/widgets-distribution.js";
import { displayCost, projectCostView } from "../src/HomeOps.Api/wwwroot/operations/overview/widgets-openai-projects.js";
import { claudeQuotaView } from "../src/HomeOps.Api/wwwroot/operations/overview/widgets-capacity-c2.js";
import { resolveProfile } from "../src/HomeOps.Api/wwwroot/operations/overview/profile.js";
import { readFile } from "node:fs/promises";

const config = JSON.parse(await readFile(new URL(
  "../src/HomeOps.Api/wwwroot/operations/overview/display-profiles.v1.json", import.meta.url), "utf8"));
const now = Date.parse("2026-11-27T11:30:00Z");
const reset = now + 30 * 60_000;
const start = reset - 60 * 60_000;
const iso = time => new Date(time).toISOString();
const window = { id: "main", windowMinutes: 60, resetsAt: iso(reset) };
const point = (time, end, usedPercent, windowId = window.id) =>
  ({ windowId, timestamp: iso(time), resetsAt: iso(end), usedPercent });

test("D places both half-width widgets above a full-width Codex Activity", () => {
  const profile = resolveProfile(config, "overview-d");
  const placements = Object.fromEntries(profile.groups.flatMap(group =>
    group.widgets.map(widget => [widget.id, { ...group, variant: widget.variant }])));
  const { capacity, openai, codex } = placements;
  assert.equal(capacity.variant, "half");
  assert.equal(openai.variant, "half");
  assert.equal(codex.variant, "refined");
  assert.equal(capacity.row, openai.row);
  assert.equal(capacity.rowSpan, 1);
  assert.equal(openai.column, capacity.column + 1);
  assert.equal(codex.row, capacity.row + 1);
  assert.equal(codex.column, capacity.column);
  assert.equal(codex.columnSpan, 2);
});

test("quota history uses the current verified time window only and leaves the future empty", () => {
  const samples = [
    point(start - 1, start, 90), point(start + 1, start, 91),
    point(start + 15_000, reset - 1000, 10), point(now - 16_000, reset, 18),
    point(now - 5000, reset, 24, "different"), point(now + 2000, reset, 23),
  ];
  const view = quotaWindowChart(window, samples, iso(now - 16_000), now, true);
  assert.deepEqual(view.dates, [start, reset]);
  assert.deepEqual(view.reference, [{ x: start, y: 100 }, { x: reset, y: 0 }]);
  assert.deepEqual(view.points.map(point => [point.x, point.y]), [[start + 15_000, 90], [now - 16_000, 82]]);
  assert.equal(view.marker, now);
});

test("quota reset replaces the previous period and empty history keeps a verified reference", () => {
  const nextReset = reset + 60 * 60_000;
  const next = { ...window, resetsAt: iso(nextReset) };
  const sample = point(reset - 1000, reset, 89);
  const nextNow = reset + 1000;
  const expired = quotaWindowChart(window, [sample], iso(reset - 1000), nextNow, true);
  assert.deepEqual(expired.points, []);
  assert.deepEqual(expired.reference, []);
  const fresh = quotaWindowChart(next, [sample], iso(nextNow), nextNow, true);
  assert.deepEqual(fresh.points, []);
  assert.deepEqual(fresh.dates, [reset, nextReset]);
  assert.deepEqual(fresh.reference, [{ x: reset, y: 100 }, { x: nextReset, y: 0 }]);
  assert.equal(fresh.marker, nextNow);
});

test("quota fallback shows only reset-matching observations and cannot set a pace", () => {
  const samples = [point(start + 30_000, reset - 1000, 18), point(now - 1000, reset, 22)];
  for (const view of [
    quotaWindowChart({ ...window, windowMinutes: null }, samples, iso(now), now, true),
    quotaWindowChart(window, samples, iso(now), now, false),
  ]) {
    assert.deepEqual(view.reference, []);
    assert.deepEqual(view.dates, [now - 1000, reset]);
    assert.deepEqual(view.points.map(point => point.y), [78]);
  }
  assert.equal(quotaTone(40, 60), "warn");
  assert.equal(quotaTone(62, 60), "neutral");
  assert.equal(quotaTone(72, 60), "good");
  assert.equal(quotaTone(8, 3), "critical");
  assert.equal(quotaTone(15, 20, { capacityLowPercent: 15 }), "critical");
  assert.equal(quotaTone(null, 4), "unknown");
});

test("C2 gives each Claude window an independent cycle and preserves observed segments", () => {
  const fiveHours = 300 * 60_000;
  const sevenDays = 10080 * 60_000;
  const weekReset = now + 3 * 86_400_000;
  const short = { id: "five_hour", status: "active", windowMinutes: 300, resetsAt: iso(reset) };
  const week = { id: "seven_day", status: "active", windowMinutes: 10080, resetsAt: iso(weekReset) };
  const samples = [
    { ...point(now - 30_000, reset + 74, 37, short.id), segment: 3 },
    { ...point(now - 10_000, weekReset, 29, week.id), segment: 1 },
    point(now - 1000, reset - fiveHours, 93, short.id),
    point(now + 1000, weekReset, 55, week.id),
  ];
  const shortView = claudeQuotaView(short, samples, iso(now), now);
  const weekView = claudeQuotaView(week, samples, iso(now), now);
  assert.deepEqual(shortView.dates, [reset - fiveHours, reset]);
  assert.deepEqual(weekView.dates, [weekReset - sevenDays, weekReset]);
  assert.deepEqual(shortView.points.map(row => [row.x, row.y, row.segment]), [[now - 30_000, 63, 3]]);
  assert.deepEqual(weekView.points.map(row => [row.x, row.y, row.segment]), [[now - 10_000, 71, 1]]);
  assert.equal(shortView.marker, now);
  assert.equal(weekView.marker, now);
});

test("C2 no longer has an active reference after expiry or for an unconfirmed window", () => {
  const amount = { id: "five_hour", status: "reported", usedPercent: 0, resetsAt: null, windowMinutes: 300 };
  const history = [{ windowId: amount.id, timestamp: iso(now - 15_000), usedPercent: 0, resetsAt: null, segment: 0 }];
  const view = claudeQuotaView(amount, history, iso(now), now);
  assert.equal(view.points.length, 1);
  assert.equal(view.points[0].y, 100);
  assert.deepEqual(view.reference, []);
  assert.equal(view.marker, null);
  for (const status of ["inactive", "expired", "unavailable"]) {
    assert.deepEqual(claudeQuotaView({ ...amount, status }, history, iso(now), now),
      { points: [], reference: [], dates: [], marker: null });
  }
});

test("shared Other preserves absolute values and leaves unassigned rows explicit", () => {
  const entries = [
    { label: "a", value: 14 }, { label: "b", value: 8 }, { label: "c", value: 3 },
    { label: "Unattributed", value: 2, unattributed: true }, { label: "d", value: 1 },
  ];
  const display = groupDistribution(entries, 2);
  assert.deepEqual(display.map(row => [row.label, row.value]), [["a", 14], ["b", 8], ["Unattributed", 2], ["Other", 4]]);
  assert.equal(display.reduce((sum, row) => sum + row.value, 0), 28);
  assert.equal(distributionShare(display[0].value, 28), 0.5);
  const largestOther = groupDistribution([{ label: "x", value: 6 }, { label: "y", value: 5 }, { label: "z", value: 4 }], 1);
  assert.deepEqual(largestOther, [{ label: "x", value: 6 }, { label: "Other", value: 9 }]);
  assert.equal(distributionShare(0, 28), 0);
  assert.match(formatDistributionShare(0.00001), /^<0,1\s%$/);
  assert.match(formatDistributionShare(0), /^0\s%$/);
  for (const missing of [null, undefined, 0]) assert.equal(distributionShare(0, missing), null);
});

test("Codex token shares use the local seven-day total and preserve unknown effort", () => {
  const data = {
    sevenDayTokens: 100,
    reasoning: [{ name: "high", tokens: 80 }, { name: "Okänd", tokens: 12 }],
  };
  const view = codexDimension(data, "reasoning");
  assert.equal(view.denominator, 100);
  assert.deepEqual(view.entries.map(row => [row.label, row.value]), [["high", 80], ["Unknown", 12], ["Unattributed", 8]]);
  assert.equal(view.coverage, "Includes unattributed tokens");
  assert.equal(codexDimension(data, "models").denominator, null);
  assert.equal(codexDimension({ ...data, sevenDayTokens: 50 }, "reasoning").denominator, null);
});

test("OpenAI Today holds a missing value until the actual UTC day has been reported", () => {
  const data = {
    days: [{ date: "2026-11-27" }],
    today: [],
    monthToDate: [{ currency: "USD", amount: 10 }],
    coverage: { today: false, monthToDate: false },
  };
  assert.deepEqual(openAiUsdCosts(data, "2026-11-27"), { today: null, month: 10, sameDay: true, sameMonth: true });
  assert.equal(openAiUsdCosts({ ...data, coverage: { today: true } }, "2026-11-27").today, 0);
  assert.equal(openAiUsdCosts(data, "2026-12-01").month, null);
  assert.equal(openAiUsdCosts({ ...data, today: [{ currency: "USD", amount: 45 }] }, "2026-11-28").today, null);
});

test("OpenAI project rows retain month scope, active aliases and reported USD only", () => {
  const rows = Array.from({ length: 8 }, (_, index) =>
    ({ name: "proj_sample" + index, amounts: [{ currency: "USD", amount: 20 - index }] }));
  const data = {
    monthProjects: [...rows,
      { name: "Utan projekt", amounts: [{ currency: "USD", amount: 5 }] },
      { name: "EUR only", amounts: [{ currency: "EUR", amount: 400 }] }],
    projects: [{ name: "30 days", amounts: [{ currency: "USD", amount: 990 }] }],
  };
  const reportedMonth = 137;
  const view = openAiUsdProjects(data, reportedMonth, { proj_sample0: "Configured alias" });
  assert.equal(view.complete, true);
  assert.equal(view.entries.find(row => row.label === "Configured alias").value, 20);
  assert.deepEqual(view.entries.at(-1), { label: "Other", value: 27 });
  assert.equal(view.entries.find(row => row.unattributed).value, 5);
  assert.equal(view.entries.reduce((sum, row) => sum + row.value, 0), reportedMonth);
  assert.equal(distributionShare(27, reportedMonth), 27 / 137);
  assert.deepEqual(openAiUsdProjects({ projects: data.projects }, reportedMonth, {}).entries, []);
});

test("project summary preserves currency totals, missing coverage and the full project count at any row limit", () => {
  const usd = amount => ({ currency: "USD", amount });
  const eur = amount => ({ currency: "EUR", amount });
  const data = {
    days: [{ date: "2026-11-29" }], today: [], lastSevenDays: [eur(-0.000002)], monthToDate: [usd(9), eur(-0.000002)],
    coverage: { today: true, lastSevenDays: false, monthToDate: true },
    projectReports: [
      { id: "x", name: "Active", kind: "active", monthToDate: [usd(9), eur(-0.000002)],
        monthShare: [{ currency: "USD", fraction: 1 }, { currency: "EUR", fraction: 1 }] },
      { id: "y", name: "New", kind: "active" },
      { id: null, name: "Utan projekt", kind: "unattributed" },
    ],
  };
  const whole = projectCostView(data, "2026-11-29", 6);
  const small = projectCostView(data, "2026-11-29", 2);
  assert.deepEqual(whole.totals, [{ currency: "USD", amounts: [0, null, 9] },
    { currency: "EUR", amounts: [0, -0.000002, -0.000002] }]);
  assert.deepEqual(whole.totals, small.totals);
  assert.equal(small.moreProjects, 1);
  assert.equal(small.moreCurrencies, 1);
  assert.equal(whole.projects.find(row => row.project.id === "y").amounts[0], 0);
  assert.equal(whole.projects.find(row => row.project.id === "x").share, 1);
  assert.ok(small.projects.some(row => row.project.kind === "unattributed"));
  const partialMonth = { ...data, coverage: { ...data.coverage, monthToDate: false } };
  const partial = projectCostView(partialMonth, "2026-11-29", 6);
  assert.equal(partial.periods[2].complete, false);
  assert.equal(partial.projects.find(row => row.project.id === "x").share, 1);
  assert.equal(partial.projects.find(row => row.project.id === "y").share, null);
  assert.deepEqual(projectCostView(data, "2026-12-01", 8).totals[0].amounts, [null, null, null]);
  assert.equal(projectCostView(data, "2026-11-30", 8).projects[0].share, null);
});

test("compact monetary values preserve signs and small nonzero costs", () => {
  assert.equal(displayCost(null), "—");
  assert.equal(displayCost(0), "0");
  assert.equal(displayCost(0.00126), "0,00126");
  assert.equal(displayCost(-0.0000000123), "-1.23e-8");
});
