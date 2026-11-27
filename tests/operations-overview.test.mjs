import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { createAttention, selectActivity } from "../src/HomeOps.Api/wwwroot/operations/overview/issues.js";
import { activityTimestamp, attentionPresentation } from "../src/HomeOps.Api/wwwroot/operations/overview/monitor-presentation.js";
import { resolveProfile, variants } from "../src/HomeOps.Api/wwwroot/operations/overview/profile.js";
import { openAiProjectLabel, quotaReference, serviceStatus, tokenCount, wakaDuration, wakaProjectRows, widgets } from
  "../src/HomeOps.Api/wwwroot/operations/overview/widgets.js";
import { sameQuotaWindow, windowHistorySeries } from "../src/HomeOps.Api/wwwroot/operations/overview/widgets-charts.js";

const read = file => readFile(new URL(file, import.meta.url), "utf8").then(JSON.parse);
const manifest = await read("../docs/operations-center/overview-information-manifest.v1.json");
const config = await read("../src/HomeOps.Api/wwwroot/operations/overview/display-profiles.v1.json");
const catalogue = await read("../../investigations/operations-center/phase7/DATA_CATALOG.json");
const now = Date.parse("2026-11-27T10:00:00Z");

test("all fixed profiles mount exactly the same widget registry", () => {
  assert.deepEqual(manifest.profiles, ["overview-a", "overview-c", "overview-d"]);
  const keys = [...Object.keys(widgets), "activity", "attention"].sort();
  for (const id of manifest.profiles) {
    const profile = resolveProfile(config, id);
    assert.deepEqual(profile.groups.flatMap(group => group.widgets.map(widget => widget.id)).sort(), keys);
    assert.equal("scenes" in profile, false);
    assert.equal("rotate" in profile, false);
  }
});

test("layout validation rejects broken dimensions, variants, missing widgets and overlaps", () => {
  assert.throws(() => resolveProfile(config, "overview"), /saknas/);
  for (const modify of [
    value => value.schemaVersion++, value => value.profiles[0].rows[0] = 0,
    value => value.profiles[0].groups[1].column = 1,
    value => value.profiles[0].groups[0].widgets[0].variant = "future",
    value => value.profiles[0].groups[0].widgets.pop(),
    value => value.presentation.wakaTimeProjects = 0,
    value => value.presentation.activityGroupMinutes = 181,
    value => value.presentation.activityImplementationLimit = 9,
    value => value.presentation.activityPriorityHours = -1,
    value => value.presentation.capacityLowPercent = 101,
    value => value.presentation.openAiProjectAliases = { proj_example: "" },
  ]) {
    const invalid = structuredClone(config);
    modify(invalid);
    assert.throws(() => resolveProfile(invalid, "overview-a"));
  }
});

test("all selected IDs are unique and all phase 7 groups are classified", () => {
  const ids = new Set(catalogue.groups.map(group => group.id));
  const used = new Set(manifest.reserveCatalogIds);
  assert.equal(new Set(manifest.entries.map(entry => entry.id)).size, manifest.entries.length);
  for (const entry of manifest.entries) {
    assert.ok(entry.widget === "status" || Object.hasOwn(variants, entry.widget));
    for (const id of entry.catalogIds) {
      assert.ok(ids.has(id), id);
      assert.ok(!manifest.reserveCatalogIds.includes(id), id);
      used.add(id);
    }
  }
  assert.deepEqual(used, ids);
});

test("Overview D shares presentation options and has its own columns and common footer", () => {
  const alternative = structuredClone(config);
  alternative.presentation.wakaTimeProjects = 8;
  alternative.presentation.activityGroupMinutes = 25;
  alternative.presentation.openAiProjectAliases = { proj_example: "Verifierat projektnamn" };
  const profile = resolveProfile(alternative, "overview-d");
  assert.deepEqual(profile.presentation, alternative.presentation);
  const middle = profile.groups.filter(group => group.column === 2 || group.column === 3);
  assert.deepEqual(middle.map(({ row, column, columnSpan, widgets: [widget] }) =>
    [row, column, columnSpan, widget.id, widget.variant]), [
    [1, 2, 1, "capacity", "half"], [1, 3, 1, "openai", "half"], [2, 2, 2, "codex", "refined"],
  ]);
  assert.ok((profile.columns[1] + profile.columns[2]) / profile.columns.reduce((sum, n) => sum + n) > .39);
  const footer = profile.groups.filter(group => group.row === profile.rows.length);
  assert.deepEqual(footer.flatMap(group => group.widgets.map(widget => widget.id)), ["activity", "attention"]);
});

test("token magnitude and WakaTime duration use compact Swedish-local formatting", () => {
  assert.deepEqual([611600, 33200000, 2100000000, 4000000000000, 0, null].map(value => tokenCount(value)),
    ["611,6K", "33,2M", "2,1B", "4T", "0", "—"]);
  assert.equal(tokenCount(1200, true), "≥1,2K");
  assert.equal(wakaDuration(123300), "34h 15m");
});

test("WakaTime Other includes every remaining project and preserves coverage status", () => {
  const projects = Array.from({ length: 26 }, (_, index) => ({ name: "Project " + index, seconds: index + 1 }));
  const full = wakaProjectRows({ projectBreakdown: projects, projectBreakdownComplete: true }, 6);
  assert.equal(full.entries.length, 7);
  assert.deepEqual(full.entries.at(-1), { label: "Other", value: 210 });
  assert.equal(full.entries.reduce((total, project) => total + project.value, 0), 351);
  assert.equal(full.complete, true);
  assert.equal(wakaProjectRows({ projectBreakdown: projects, projectBreakdownComplete: false }).complete, false);
  assert.equal(wakaProjectRows({ projects: projects.slice(0, 20), sevenDaySeconds: 4000 }).complete, false);
});

test("OpenAI identifiers use exact aliases or a compact stable display identifier", () => {
  const id = "proj_Z123456789abcdef";
  assert.equal(openAiProjectLabel({ name: id }, { [id]: "Känt projekt" }), "Känt projekt");
  assert.equal(openAiProjectLabel({ name: id }, { proj_different: "Annat" }), "proj_Z123…bcdef");
  assert.equal(openAiProjectLabel({ name: "Utan projekt" }), "Utan projekt");
});

const iso = t => new Date(t).toISOString();
const event = (id, source, type, project, sourceTime = iso(now - 1000)) => ({
  id, source, type, project, sourceTime, observedAt: iso(now), text: "Test", severity: "info", origin: "event"
});
test("events use a positive allowlist and exclude indirect Quant and routine work", () => {
  const events = [
    event("test-1", "resident", "wakeCompleted", "Watcher"),
    event("test-2", "agentController", "investigate_started", "HomeOps"),
    event("test-3", "oddmint", "workCompleted", null),
    event("test-4", "oddmintBusiness", "boardDecision", "Quant Lab"),
    event("oddmint-business:quant-abcdef", "oddmintBusiness", "boardDecision", "Operations"),
    event("test-5", "oddmintBusiness", "boardDecision", null),
    event("agent:investigate:abc", "agentController", "error", "HomeOps"),
    event("agent:implement:def", "agentController", "error", "HomeOps"),
    event("test-6", "oddmintBusiness", "boardDecision", "Operations"),
    event("test-7", "gitHub", "workflowRecovered", "HomeOps"),
    event("test-8", "homeOps", "sourceUnavailable", null),
    event("test-9", "gitLocal", "gitConflict", "linked"),
  ];
  assert.deepEqual(selectActivity(events, manifest, now).map(event => event.id),
    ["agent:implement:def", "test-6", "test-7"]);
});

test("SMHI warning needs current matching geography and can have no end time", () => {
  const warning = { id: "x", publishedAt: iso(now - 1000), endsAt: null };
  const events = [event("smhi-warning:x:2", "smhiWarnings", "weatherWarning", "Testregion")];
  assert.equal(selectActivity(events, manifest, now, { warnings: [warning] }).length, 1);
  assert.equal(selectActivity(events, manifest, now, { warnings: [{ ...warning, endsAt: iso(now - 1) }] }).length, 0);
  assert.equal(selectActivity(events, manifest, now).length, 0);
});

function context(t, sources, connected = true) {
  return { now: t, connected, snapshot: { serverTime: iso(t), sources: Object.fromEntries(
    Object.entries(sources).map(([key, data]) => [key, { status: "ready", freshness: "fresh", availability: "online",
      lastObservationAt: iso(t), lastAttemptAt: iso(t), data }])
  ) } };
}

test("one BQ incident per service, two observations, explicit recovery, and intentional stop", () => {
  const monitor = createAttention(manifest);
  const fault = { name: "local", running: true, management: "unmanaged", readiness: "unready", expected: "running" };
  const disabled = { name: "other", running: false, management: "none", readiness: "notRunning", expected: "stopped" };
  const bq = (t, item) => context(t, { services: { services: [item, disabled] } });
  assert.equal(monitor.assess(bq(now, fault)).issues.length, 0);
  assert.equal(monitor.assess(bq(now, fault)).issues.length, 0);
  const established = monitor.assess(bq(now + 60_000, fault));
  assert.deepEqual(established.issues.map(issue => issue.id), ["service:local"]);
  assert.equal(established.transitions.length, 1);
  const healthy = { ...fault, management: "managed", readiness: "ready" };
  assert.equal(monitor.assess(bq(now + 120_000, healthy)).issues.length, 1);
  const recovered = monitor.assess(bq(now + 180_000, healthy));
  assert.equal(recovered.issues.length, 0);
  assert.equal(recovered.transitions.length, 2);
  assert.ok(recovered.transitions.at(-1).text.startsWith("Återställt"));
  assert.equal(recovered.transitions[0].sourceTime, null);
});

test("Codex thresholds are hysteretic without replacing cached state during a connection failure", () => {
  const monitor = createAttention(manifest);
  const state = (t, remaining) => context(t, { codexCapacity: { source: "appServer",
    windows: [{ id: "weekly", label: "7 dagar", remainingPercent: remaining }] } });
  assert.equal(monitor.assess(state(now, 14)).issues.length, 1);
  assert.equal(monitor.assess({ ...state(now + 1000, 18), connected: false }).issues.length, 1);
  assert.equal(monitor.assess(state(now + 2000, 18)).issues.length, 1);
  assert.equal(monitor.assess(state(now + 3000, 22)).issues.length, 0);
});

test("primary conflicts only and undefined stats stay unknown", () => {
  const monitor = createAttention(manifest);
  const trees = [{ kind: "primary", status: "clean", upstreamStatus: "noUpstream", untrackedFiles: 0 },
    { kind: "agentController", conflictedFiles: 500, operation: "merge" }];
  const version = t => context(t, { gitLocal: { repositories: [{ id: "repo", name: "Repo", worktrees: trees }] } });
  monitor.assess(version(now));
  assert.equal(monitor.assess(version(now + 60_000)).issues.length, 0);
  trees[0].status = "unknown";
  monitor.assess(version(now + 120_000));
  assert.deepEqual(monitor.assess(version(now + 180_000)).issues.map(issue => issue.id), ["gitIncomplete:repo"]);
});

test("quota histories do not connect across a reset and pace needs known duration", () => {
  const before = { timestamp: iso(now - 1000), resetsAt: iso(now), usedPercent: 85, windowId: "weekly" };
  const after = { timestamp: iso(now + 1000), resetsAt: iso(now + 86400_000), usedPercent: 1, windowId: "weekly" };
  const history = windowHistorySeries([before, after], "weekly");
  assert.deepEqual(history.map(point => point.y), [15, 99]);
  assert.equal(sameQuotaWindow(...history), false);
  assert.equal(sameQuotaWindow(history[0], history[0]), true);
  assert.equal(quotaReference({ windowMinutes: 60, resetsAt: iso(now + 1800_000) }, iso(now), now), 50);
  assert.equal(quotaReference({ resetsAt: iso(now + 1800_000) }, iso(now), now), null);
  assert.equal(serviceStatus({ expected: "stopped", running: false })[1], "muted");
});


test("Oddmint pause uses confirmed dispatch evidence and excludes Quant-only states", () => {
  const monitor = createAttention(manifest);
  const active = { overview: { mode: "autonomous" }, quant: { paused: true },
    finance: { automationBudget: { paused: false } } };
  const snapshot = (time, business) => context(time, { oddmintBusiness: business });
  monitor.assess(snapshot(now, active));
  assert.equal(monitor.assess(snapshot(now + 1000, active)).issues.length, 0);
  const paused = { ...active, finance: { automationBudget: { paused: true } } };
  monitor.assess(snapshot(now + 2000, paused));
  assert.deepEqual(monitor.assess(snapshot(now + 3000, paused)).issues.map(issue => issue.id), ["oddmintMode:mode"]);
});

test("the versioned D selection retires permanent month economics only for D", () => {
  assert.equal(manifest.revision, "9.5");
  const selection = manifest.profilePresentation["overview-d"];
  assert.deepEqual(selection.reserveEntries, ["oddmint.month-revenue", "oddmint.month-expense"]);
  for (const id of selection.reserveEntries) assert.equal(manifest.entries.find(entry => entry.id === id).category, "P");
  for (const id of Object.keys(selection.representations)) assert.ok(manifest.entries.some(entry => entry.id === id), id);
  assert.equal(manifest.entries.find(entry => entry.id === "oddmint.revenue").category, "V");
});

test("Attention distinguishes complete and limited evidence and ranks discoveries by severity then recency", () => {
  assert.deepEqual(attentionPresentation({ issues: [], complete: true }),
    { rows: [], more: 0, limited: false, empty: "No active issues" });
  assert.deepEqual(attentionPresentation({ issues: [], complete: false }),
    { rows: [], more: 0, limited: true, empty: "No detected issues" });
  const issues = [
    { id: "warn-new", severity: "warning", since: now - 10, observedAt: now - 5 },
    { id: "error-old", severity: "error", since: now - 50, observedAt: now - 40 },
    { id: "error-new", severity: "error", since: now - 70, observedAt: now - 20 },
    { id: "warn-new", severity: "warning", since: now - 10, observedAt: now - 5 },
    { id: "warn-old", severity: "warning", since: now - 50, observedAt: now - 20 },
  ];
  const result = attentionPresentation({ issues, complete: false });
  assert.deepEqual(result.rows.map(issue => issue.id), ["error-new", "error-old", "warn-new"]);
  assert.equal(result.more, 1);
  assert.equal(result.limited, true);
});

test("older events display the Stockholm date and retain the time", () => {
  const reference = Date.parse("2026-11-27T23:30:00Z");
  assert.equal(activityTimestamp("2026-11-27T23:10:00Z", reference), "00:10");
  assert.match(activityTimestamp("2026-11-27T22:05:00Z", reference), /27.*11.*23:05/);
});
