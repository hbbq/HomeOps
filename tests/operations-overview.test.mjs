import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { attentionView, selectActivity } from "../src/HomeOps.Api/wwwroot/operations/overview/issues.js";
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

test("legacy profiles retain their widget registry and C2 groups AI capacity and runtime", () => {
  assert.deepEqual([...manifest.profiles].sort(), ["overview-a", "overview-c", "overview-c2", "overview-d"]);
  const added = ["aiCapacity", "runtime"];
  const grouped = ["capacity", "agent", "resident", "bq"];
  const legacy = [...Object.keys(widgets), "activity", "attention"];
  assert.deepEqual([...legacy].sort(), ["activity", "agent", "attention", "bq", "capacity", "codex", "development",
    "home", "oddmint", "openai", "resident", "workspace"]);
  for (const id of manifest.profiles) {
    const profile = resolveProfile(config, id);
    const expected = id === "overview-c2" ? [...legacy.filter(key => !grouped.includes(key)), ...added] : [...legacy];
    assert.deepEqual(profile.groups.flatMap(group => group.widgets.map(widget => widget.id)).sort(), expected.sort());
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

test("independent clients and reloads immediately render the server episode, age and verified recovery", () => {
  const issue = { id: "service/bq/db", episodeId: "episode-1", entity: "db", rule: "service",
    firstObservedAt: iso(now - 3_600_000), confirmedAt: iso(now - 3_540_000), coverage: "fresh" };
  const active = { issues: [issue], total: 1, complete: true, transitions: [] };
  const snapshot = { serverTime: iso(now), attention: active, sources: {} };
  const first = attentionView({ snapshot, connected: true });
  const reload = attentionView({ snapshot: structuredClone(snapshot), connected: true });
  assert.deepEqual(first, reload);
  assert.equal(reload.issues[0].firstObservedAt, issue.firstObservedAt);
  const offline = attentionView({ snapshot, connected: false });
  assert.equal(offline.complete, false);
  assert.deepEqual(offline.issues, active.issues);
  const recovery = { id: "recovery-1", type: "attentionRecovered", episodeId: issue.episodeId };
  const recovered = attentionView({ connected: true, snapshot: { attention: {
    issues: [], total: 0, complete: true, transitions: [recovery] } } });
  assert.deepEqual(recovered, { issues: [], complete: true, transitions: [recovery] });
});

test("raw observations cannot create an episode or verify normal coverage in the browser", () => {
  const sources = { services: { status: "ready", data: { services: [
    { name: "db", running: false, expected: "running" },
  ] } } };
  for (const minutes of [0, 1, 5, 60]) {
    assert.deepEqual(attentionView({ connected: true, snapshot: { sources, serverTime: iso(now + minutes * 60_000) } }),
      { issues: [], transitions: [], complete: false });
  }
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
    { id: "warn-new", severity: "warning", confirmedAt: iso(now - 5) },
    { id: "error-old", severity: "error", confirmedAt: iso(now - 40) },
    { id: "error-new", severity: "error", confirmedAt: iso(now - 20) },
    { id: "warn-new", severity: "warning", confirmedAt: iso(now - 5) },
    { id: "warn-old", severity: "warning", confirmedAt: iso(now - 20) },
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
