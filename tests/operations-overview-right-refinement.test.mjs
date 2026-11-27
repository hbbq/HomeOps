import { statusBar } from "../src/HomeOps.Api/wwwroot/operations/overview/status.js";
import { evidenceNote } from "../src/HomeOps.Api/wwwroot/operations/overview/monitor-presentation.js";
import assert from "node:assert/strict";
import test from "node:test";
import { agent, bq, oddmint, oddmintHeading, refinedServiceStatus, resident, residentHeading } from
  "../src/HomeOps.Api/wwwroot/operations/overview/widgets-right.js";

class Element {
  constructor(tag) {
    this.tag = tag;
    this.className = "";
    this.children = [];
    this.dataset = {};
    this.attributes = {};
    this.classList = { add: name => { this.className += " " + name; } };
    this.style = new Map();
    this.style.setProperty = (key, value) => this.style.set(key, value);
  }

  append(...children) { this.children.push(...children); }
  prepend(...children) { this.children.unshift(...children); }
  setAttribute(key, value) { this.attributes[key] = value; }
  get textContent() {
    return this.children.map(child => child instanceof Element ? child.textContent : child).join("");
  }

  findAll(selector) {
    const matches = selector[0] === "." ? this.className.split(" ").includes(selector.slice(1)) : this.tag === selector;
    return [...(matches ? [this] : []),
      ...this.children.filter(child => child instanceof Element).flatMap(child => child.findAll(selector))];
  }
}

globalThis.Node = Element;
globalThis.document = { createElement: tag => new Element(tag) };

const now = Date.parse("2026-11-27T10:00:00Z");
const iso = time => new Date(time).toISOString();
const ready = data => ({ status: "ready", freshness: "fresh", availability: "online", data });
const context = (sources, connected = true) => ({ connected, now, snapshot: { sources } });

test("AgentController reports verified work, separate decisions and throughput, and direct errors", () => {
  const queue = { stages: { queued_investigation: 0, queued_implementation: 2,
    awaiting_investigation_decision: 2, awaiting_implementation_decision: 0, implementation_error: 1 },
  blocked: 3 };
  const history = {
    workObservedAt: iso(now - 1000), hasCompleteToday: true, hasCompleteSevenDays: false,
    today: { steps: 0, implementations: 0 }, lastSevenDays: { steps: 7, implementations: 0 },
    active: [
      { project: "bq/ExampleProject", stage: "implement", startedAt: iso(now - 758_000) },
      { project: null, stage: "review", startedAt: iso(now - 19_000) },
    ],
  };
  const input = context({ agentController: ready(queue), agentHistory: ready(history) });
  const panel = agent(input, "refined", null, { issues: [{ rule: "agentFailed" }] });
  assert.match(panel.textContent, /Working2 active runsImplementation errors · 1/);
  assert.match(panel.textContent, /ExampleProject · Implementation12m 38s/);
  assert.match(panel.textContent, /Unknown project · Review19s/);
  assert.deepEqual(panel.findAll(".ow-subtitle").map(node => node.textContent), ["Automatic queue", "Owner decisions"]);
  assert.deepEqual(panel.findAll("td").map(node => node.textContent), ["0", "≥7", "0", "—"]);
  assert.deepEqual(panel.findAll(".ow-emph").map(node => node.textContent), ["Investigations2", "Blocked3"]);

  history.active.push(...Array.from({ length: 4 }, (_, index) => ({
    project: "Project " + index, stage: "investigate", startedAt: iso(now - 19_000),
  })));
  const many = agent(input, "refined");
  assert.equal(many.findAll("li").length, 4);
  assert.match(many.textContent, /6 active runs/);
  assert.match(many.textContent, /\+2 more active runs/);
});

test("AgentController shows only confirmed idle and keeps the work region in place", () => {
  const history = { active: [], idleConfirmed: true, workObservedAt: iso(now - 1000) };
  const sources = { agentController: ready({}), agentHistory: ready(history) };
  const idle = agent(context(sources), "refined").findAll(".ow-agent-live")[0];
  assert.equal(idle.textContent, "Idle");
  assert.equal(idle.findAll("li").length, 0);
  assert.equal(agent(context(sources, false), "refined").findAll(".ow-agent-live")[0].textContent, "Unknown");
  history.workObservedAt = iso(now - 100_000);
  assert.equal(agent(context(sources), "refined").findAll(".ow-agent-live")[0].textContent, "Unknown");
  history.workObservedAt = iso(now);
  history.idleConfirmed = false;
  assert.equal(agent(context(sources), "refined").findAll(".ow-agent-live")[0].textContent, "Unknown");
});

test("Resident separates per-instance health and work, then switches to a bounded compact table", () => {
  const residentInput = (id, values) => ({
    name: id, id, enabled: true, running: true, health: "healthy", activity: "idle",
    lastWakeAt: iso(now - 13 * 60_000), todayTokens: 0, sevenDayTokens: 1250000000,
    wakesToday: 0, wakesSevenDays: 44, ...values,
  });
  const data = {
    runtimeStatus: "ready", enabledCount: 2, instances: [
      residentInput("Beta", { activity: "working", health: "failed" }),
      residentInput("Alfa", { sevenDayTokens: null }),
      residentInput("Disabled", { enabled: false }),
    ],
  };
  const sources = { resident: ready(data) };
  const input = context(sources);
  assert.equal(residentHeading(input, "refined").findAll(".ow-resident-indicator")[0].dataset.tone, "healthy");
  const two = resident(input, "refined");
  assert.deepEqual(two.findAll(".ow-instance-title").map(node => node.textContent), ["Alfa", "Beta"]);
  assert.match(two.textContent, /AlfaIdleHealthyLast wake13m agoWakes0 \/ 44Tokens0 \/ —/);
  assert.match(two.textContent, /BetaWorkingFailedLast wake13m agoWakes0 \/ 44Tokens0 \/ 1,3B/);
  assert.equal(two.findAll("table").length, 0);
  assert.match(resident(context(sources, false), "refined").textContent, /AlfaUnknownHealth unknown/);

  for (const id of ["Eta", "Delta", "Gamma", "Epsilon", "Zeta"]) data.instances.push(residentInput(id));
  const many = resident(input, "refined", null, { issues: [
    { system: "Resident", rule: "residentWakes", entity: "Alfa" },
    { system: "Resident", rule: "residentConnector", project: null },
  ] });
  assert.deepEqual(many.findAll("tbody")[0].findAll("th").map(node => node.textContent),
    ["Alfa", "Beta", "Delta", "Epsilon", "Eta", "Gamma"]);
  assert.equal(many.findAll(".ow-resident-instance").length, 0);
  assert.match(many.textContent, /AlfaIdleWake failures/);
  assert.match(many.textContent, /\+1 more instancesRuntime integration fault/);
});

test("Oddmint D uses business counts and operating mode without economy, Oddtime or Quant fields", () => {
  const input = context({ oddmintBusiness: ready({
    overview: { mode: "autonomous", working: 0, staffCount: 12, queued: 3, blocked: 7, ownerDecisions: 1,
      activeInitiatives: 2, completedToday: 5, completedSevenDays: 15,
      monthRevenue: [{ amount: 2000, currency: "USD" }], monthCosts: [{ amount: 123, currency: "USD" }] },
    finance: { automationBudget: { paused: true } },
    quant: { activeExperiments: 42 }, hq: { oddtime: "Oddtime", staff: [{ name: "Individual" }] },
  }) });
  const panel = oddmint(input, "refined");
  assert.deepEqual(panel.findAll(".ow-metric").map(node => node.textContent), [
    "Working / total0 / 12", "Queued3", "Blocked7", "Decisions1", "Initiatives2", "Runs · today / 7d UTC5 / 15",
  ]);
  assert.doesNotMatch(panel.textContent, /USD|Oddtime|Quant|Individual/);
  assert.match(oddmint(input, "compact").textContent, /USD/);
  const heading = oddmintHeading(input);
  assert.equal(heading.textContent, "Paused");
  assert.equal(heading.dataset.tone, "attention");
});

test("BQ distinguishes faults, readiness gaps, and intentional stops without normal status text", () => {
  const successful = { expected: "running", running: true, management: "managed", readiness: "ready" };
  assert.deepEqual(refinedServiceStatus(successful), ["Ready", "healthy", false]);
  assert.deepEqual(refinedServiceStatus({ running: false, expected: "stopped" }), ["Intentional stop", "muted", false]);
  assert.deepEqual(refinedServiceStatus({ running: false, expected: "running" }), ["Unexpected stop", "error", true]);
  assert.deepEqual(refinedServiceStatus({ running: null }), ["Status unknown", "attention", true]);
  assert.deepEqual(refinedServiceStatus({ ...successful, readiness: "unknown" }), ["Readiness unknown", "attention", true]);
  assert.deepEqual(refinedServiceStatus({ ...successful, readiness: "notApplicable" }),
    ["No readiness probe", "no-probe", true]);
  assert.deepEqual(refinedServiceStatus({ running: false, expected: "unknown" }),
    ["Stop intent unknown", "attention", true]);
  assert.deepEqual(refinedServiceStatus({ ...successful, readiness: "unready", management: "unmanaged" }),
    ["Not ready · Unmanaged", "error", true]);
  const input = context({ services: ready({ services: [
    { ...successful, name: "Zebra" },
    { name: "Alfa", running: false, expected: "stopped" },
    { ...successful, name: "Beta", readiness: "unready" },
  ] }) });
  const panel = bq(input, "refined");
  assert.deepEqual(panel.findAll("li").map(node => node.textContent), ["Alfa", "BetaNot ready", "Zebra"]);
  assert.deepEqual(panel.findAll(".ow-state-indicator").map(node => node.dataset.tone), ["muted", "error", "healthy"]);
  assert.equal(panel.findAll(".ow-services")[0].style.get("--service-rows"), 2);
});

test("restored Internet outage owns the status row throughout the adapter's startup and recovery", () => {
  const ctx = context({ internet: ready({ state: "online", checking: true, responseTimeMs: 15 }) });
  const issue = { rule: "internet", severity: "error", freshness: "stale", coverage: "limited" };
  const assessment = { issues: [issue], complete: false };
  const field = () => statusBar(ctx, assessment, true).findAll(".status-field")
    .find(node => node.textContent.startsWith("Internet"));
  assert.equal(field().textContent, "InternetAvbrottInaktuellt underlag");
  assert.match(evidenceNote(ctx, issue).textContent, /Stale evidence/);
  issue.freshness = "fresh";
  assert.equal(field().textContent, "InternetAvbrott");
  assessment.issues = [];
  ctx.snapshot.sources.internet.data = { state: "dnsProblem", checking: false };
  assert.equal(field().textContent, "InternetDNS-problem");
  ctx.snapshot.sources.internet.data.state = "partial";
  assert.equal(field().textContent, "InternetDelvis tillgängligt");
});

test("a fresh failed collection verifies an outage while retained dependent evidence is qualified", () => {
  const source = { rule: "source", coverage: "unavailable", freshness: "fresh" };
  assert.equal(evidenceNote({ connected: true }, source), null);
  assert.match(evidenceNote({ connected: true }, { ...source, rule: "cpu" }).textContent, /Stale evidence/);
  assert.match(evidenceNote({ connected: false }, source).textContent, /Stale evidence/);
});
