import assert from "node:assert/strict";
import test from "node:test";
import { renderReport } from "../src/HomeOps.Api/wwwroot/operations/openai-projects.js";

class Element {
  constructor(tag) { this.tag = tag; this.children = []; }
  append(...children) { this.children.push(...children); }
  setAttribute(key, value) { this[key] = value; }
  get textContent() { return this.children.map(child => child instanceof Element ? child.textContent : child).join(""); }
  all(tag) {
    return [...(this.tag === tag ? [this] : []), ...this.children.filter(child => child instanceof Element).flatMap(child => child.all(tag))];
  }
}
globalThis.Node = Element;
globalThis.document = { createElement: tag => new Element(tag) };

const complete = { today: true, lastSevenDays: true, monthToDate: true, lastThirtyDays: true };
const report = changes => ({ today: [], lastSevenDays: [], monthToDate: [], lastThirtyDays: [], coverage: complete,
  projectCatalog: { status: "fresh" }, projectReports: [], missingSections: [], ...changes });
const project = (name, changes = {}) =>
  ({ id: "id-" + name, name, kind: "active", today: [], lastSevenDays: [], monthToDate: [], lastThirtyDays: [], usage: [], ...changes });
const rows = section => section.all("tbody").flatMap(body => body.all("tr")).map(row => row.children.map(cell => cell.textContent));

test("detail view includes every returned project, type and ID as the catalog grows", () => {
  const projects = Array.from({ length: 45 }, (_, i) => project("Studio " + i));
  const extra = [project("Default Project", { kind: "default" }), project("Old", { kind: "archived" }),
    project("proj_unknown", { id: "proj_unknown", kind: "unknown" }), project("Utan projekt", { id: null, kind: "unattributed" })];
  const [costs] = renderReport(report({ projectReports: [...projects, ...extra] }));
  const result = rows(costs);
  assert.equal(result.length, 1 + 45 + 4);
  assert.deepEqual(result[45].slice(2, 6), ["0", "0", "0", "0"]);
  for (const text of ["Studio 44", "Standardprojekt", "Arkiverat", "Okänt projekt-ID", "Utan projekt-ID"]) {
    assert.ok(result.some(([label]) => label.includes(text)), text);
  }
});

test("costs preserve currencies, decimal precision, coverage and shares", () => {
  const tiny = { currency: "USD", amount: 1e-28, amountExact: "0.0000000000000000000000000001" };
  const euros = { currency: "EUR", amount: 12.345678901234567, amountExact: "12.3456789012345678901000000" };
  const [costs] = renderReport(report({ today: [tiny], monthToDate: [tiny, euros], coverage: { ...complete, today: false, lastSevenDays: false },
    projectReports: [project("Billing", { today: [tiny], monthToDate: [tiny], monthShare: [
      { currency: "USD", fraction: 0.00000000007 }, { currency: "EUR", fraction: 0 },
    ] })] }));
  const [orgEur, orgUsd, eur, usd] = rows(costs);
  assert.equal(orgEur[4], "12,3456789012345678901");
  assert.equal(orgUsd[2], "0,0000000000000000000000000001");
  assert.deepEqual(usd.slice(1, 6), ["USD", orgUsd[2], "—", orgUsd[2], "0"]);
  assert.deepEqual(eur.slice(1, 6), ["EUR", "—", "—", "0", "0"]);
  assert.match(usd[6], /[1-9]/);
  assert.match(eur[6], /^0\s*%$/);
  assert.ok(costs.textContent.includes("Ofullständig täckning"));
});

test("partial month shows the supplied share of reported costs and labels its coverage", () => {
  const [costs] = renderReport(report({ coverage: { ...complete, monthToDate: false },
    monthToDate: [{ currency: "USD", amount: 12 }], projectReports: [
      project("Partial", { monthToDate: [{ currency: "USD", amount: 3 }], monthShare: [{ currency: "USD", fraction: 0.25 }] }),
      project("Absent", { monthShare: [{ currency: "USD", fraction: null }] }),
    ] }));
  assert.match(costs.all("thead")[0].textContent, /Andel av rapporterad månadskostnadOfullständig täckning/);
  assert.match(rows(costs)[1].at(-1), /^25\s*%$/);
  assert.equal(rows(costs)[2].at(-1), "—");
});

test("project usage keeps metrics and missing modalities separate, even with a stale catalog", () => {
  const [costs, usage] = renderReport(report({ projectCatalog: { status: "stale", lastSuccessAt: "2026-10-10T13:40:00Z" },
    missingSections: ["images"], projectReports: [project("Cached", { usage: [
      { kind: "completions", requests: 4, inputTokens: 10, cachedInputTokens: 2, outputTokens: 12 },
      { kind: "audio_speeches", requests: 1, characters: 54, seconds: 3 },
    ] })] }));
  assert.match(costs.textContent, /Inaktuell.*2026-10-10/);
  assert.match(usage.textContent, /Användningsdata saknas · Bild/);
  assert.deepEqual(rows(usage).map(row => row.slice(1)), [
    ["Text", "4", "10", "2", "12", "—", "—", "—"], ["Talsyntes", "1", "—", "—", "—", "—", "54", "3"],
  ]);
});

test("partial UTC coverage retains reported usage and distinguishes an unavailable endpoint", () => {
  const [, usage] = renderReport(report({ missingSections: ["images"], incompleteUsageSections: ["completions"],
    projectReports: [project("Partial", { usage: [{ kind: "completions", requests: 7 }] })] }));
  assert.deepEqual(usage.all("p").map(p => p.textContent), [
    "Användningsdata saknas · Bild", "Delvis rapporterade UTC-dygn · Text",
  ]);
  assert.equal(rows(usage)[0][2], "7");
});

test("pre-catalog snapshots expose legacy month and rolling costs without inventing unavailable breakdowns", () => {
  const [costs, usage] = renderReport({ today: [{ currency: "USD", amount: 0.04 }], coverage: complete,
    projects: [{ name: "Old", amounts: [{ currency: "USD", amount: 2 }] }],
    monthProjects: [{ name: "Old", amounts: [{ currency: "USD", amount: 1 }] }] });
  assert.deepEqual(rows(costs)[1], ["Old", "USD", "—", "—", "1", "2", "—"]);
  assert.match(usage.textContent, /Projektanvändning saknas/);
  assert.match(costs.textContent, /Projektkatalog · Ej tillgänglig/);
});
