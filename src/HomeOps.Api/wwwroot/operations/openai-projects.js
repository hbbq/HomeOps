import { el, items, source, statusText } from "./hybrid/ui.js";
import { createSnapshotFeed } from "./hybrid/snapshot.js";

const periods = [
  ["today", "Idag"], ["lastSevenDays", "7 dagar"], ["monthToDate", "Denna månad"], ["lastThirtyDays", "30 dagar"],
];
const kinds = { active: "Aktivt", archived: "Arkiverat", default: "Standardprojekt", unknown: "Okänt projekt-ID", unattributed: "Utan projekt-ID" };
const modalities = { completions: "Text", embeddings: "Embeddings", images: "Bild", audio_speeches: "Talsyntes", audio_transcriptions: "Transkribering" };
const units = [
  ["requests", "Anrop"], ["inputTokens", "Indatatoken"], ["cachedInputTokens", "Varav cachade"],
  ["outputTokens", "Utdatatoken"], ["images", "Bilder"], ["characters", "Tecken"], ["seconds", "Ljudsekunder"],
];
const missing = "—";
const decimals = new Intl.NumberFormat("sv-SE", { maximumSignificantDigits: 17 });
const percentage = new Intl.NumberFormat("sv-SE", { style: "percent", maximumSignificantDigits: 6 });
const utc = new Intl.DateTimeFormat("sv-SE", { timeZone: "UTC", dateStyle: "short", timeStyle: "medium" });

function timestamp(value) {
  return Number.isFinite(Date.parse(value)) ? utc.format(Date.parse(value)) + " UTC" : missing;
}

function reportedProjects(data) {
  if (Array.isArray(data.projectReports)) return data.projectReports;
  // Older snapshots have separate month and rolling-30-day breakdowns and no project-level usage.
  const byName = new Map();
  for (const [key, rows] of [["monthToDate", data.monthProjects], ["lastThirtyDays", data.projects]]) {
    for (const row of items(rows)) {
      const project = byName.get(row.name) ?? { name: row.name };
      project[key] = row.amounts;
      byName.set(row.name, project);
    }
  }
  return Array.from(byName.values());
}

function periodValue(row, period, currency, coverage) {
  const reported = items(row[period]).find(value => value.currency === currency);
  if (typeof reported?.amountExact === "string" && /^-?\d+(\.\d+)?$/.test(reported.amountExact)) {
    const [integer, decimals = ""] = reported.amountExact.split(".");
    const fraction = decimals.replace(/0+$/, "");
    return fraction ? integer + "," + fraction : integer;
  }
  if (Number.isFinite(reported?.amount)) return decimals.format(reported.amount);
  // A missing breakdown (including a pre-catalog snapshot) cannot confirm a project zero.
  return Array.isArray(row[period]) && coverage?.[period] === true ? "0" : missing;
}

function projectLabel(project) {
  const label = el("th", "", project.name);
  label.scope = "row";
  const caption = [kinds[project.kind], project.id !== project.name ? project.id : null].filter(Boolean);
  if (caption.length) label.append(el("small", "", caption.join(" · ")));
  return label;
}

function table(title, headers, rows, className = "") {
  const table = el("table", className,
    el("thead", "", el("tr", "", headers.map(header => {
      const th = el("th", "", header);
      th.scope = "col";
      return th;
    }))), el("tbody", "", rows));
  table.setAttribute("aria-label", title);
  return el("div", "table-wrap", table);
}

function costRows(project, data, organization = false) {
  const allAmounts = periods.flatMap(([period]) => [...items(project[period]), ...items(data[period])]);
  const currencies = [...new Set([...allAmounts, ...items(project.monthShare)].map(row => row.currency).filter(Boolean))].sort();
  return (currencies.length ? currencies : [null]).map(currency => {
    const fraction = items(project.monthShare).find(row => row.currency === currency)?.fraction;
    return el("tr", organization ? "organization" : "",
      projectLabel(project), el("td", "", currency ?? missing),
      periods.map(([period]) => el("td", "", periodValue(project, period, currency, data.coverage))),
      el("td", "", Number.isFinite(fraction) ? percentage.format(fraction) : missing));
  });
}

function usageRows(project) {
  return items(project.usage).map(metric => el("tr", "", projectLabel(project),
    el("td", "", modalities[metric.kind] ?? metric.kind),
    units.map(([key]) => el("td", "", Number.isFinite(metric[key]) ? decimals.format(metric[key]) : missing))));
}

export function renderReport(data) {
  const projects = reportedProjects(data);
  const organization = { ...data, name: "Organisationen" };
  const heading = (key, label) => el("span", "", label,
    data.coverage?.[key] === true ? "" : el("small", "warning", "Ofullständig täckning"));
  const headings = periods.map(([key, label]) => heading(key, label));
  const catalog = data.projectCatalog;
  const catalogStatus = catalog?.status === "fresh" ? "Aktuell vid insamling"
    : catalog?.status === "stale" ? "Inaktuell · tidigare projektnamn visas" : "Ej tillgänglig";
  const catalogLine = el("p", catalog?.status === "fresh" ? "" : "warning",
    "Projektkatalog · " + catalogStatus + (catalog?.lastSuccessAt ? " · senast hämtad " + timestamp(catalog.lastSuccessAt) : ""));
  const day = items(data.days).at(-1)?.date;
  const costs = el("section", "", el("h2", "", "Rapporterade kostnader"),
    el("p", "", "UTC-dygn" + (day ? " till och med " + day : "") +
      ". Perioderna omfattar rapportdagen. Leverantören kan komplettera dagens belopp."),
    el("p", "", "Kostnader rapporterade till " + timestamp(data.costReportedThrough) +
      ". Vid ofullständig täckning visas rapporterade delbelopp. Streck betyder att värdet saknas."),
    catalogLine,
    table("Rapporterade kostnader per valuta och projekt", ["Projekt", "Valuta", ...headings, heading("monthToDate", "Andel av rapporterad månadskostnad")],
      [...costRows(organization, data, true), ...projects.flatMap(project => costRows(project, data))]));
  if (!projects.length) costs.append(el("p", "", "Inga projekt i lägesbilden."));
  const missingUsage = items(data.missingSections).filter(key => Object.hasOwn(modalities, key));
  const partialUsage = items(data.incompleteUsageSections).filter(key => Object.hasOwn(modalities, key));
  const usage = el("section", "", el("h2", "", "Rapporterad användning per projekt · 7 UTC-dygn"));
  if (missingUsage.length) usage.append(el("p", "warning", "Användningsdata saknas · " + missingUsage.map(key => modalities[key]).join(", ")));
  if (partialUsage.length) usage.append(el("p", "warning", "Delvis rapporterade UTC-dygn · " + partialUsage.map(key => modalities[key]).join(", ")));
  const rows = projects.flatMap(usageRows);
  usage.append(rows.length ? table("Rapporterad projektanvändning", ["Projekt", "Kategori", ...units.map(([, label]) => label)], rows, "usage")
    : el("p", "", Array.isArray(data.projectReports) ? "Ingen projektanvändning rapporterad för perioden." : "Projektanvändning saknas i denna lägesbild."));
  return [costs, usage];
}

function mount() {
  const report = document.getElementById("report");
  const status = document.getElementById("source-status");
  let rendered;
  const feed = createSnapshotFeed(context => {
    const envelope = source(context, "openAiUsage");
    status.textContent = (context.connected ? "Källa · " + statusText(envelope) : "HomeOps saknar anslutning") +
      (envelope.lastSuccessAt ? " · senast insamlat " + timestamp(envelope.lastSuccessAt) : "");
    status.className = context.connected && envelope.status === "ready" ? "" : "warning";
    // Most dashboard reads return the same collector payload. Keep selections and scroll position intact.
    const version = envelope.data ? envelope.lastSuccessAt ?? JSON.stringify(envelope.data) : null;
    if (version === rendered) return;
    rendered = version;
    report.replaceChildren(...(envelope.data ? renderReport(envelope.data) : [el("p", "", "Rapporten är inte tillgänglig.")]));
  });
  void feed.start();
  window.addEventListener("pagehide", event => { if (!event.persisted) feed.stop(); });
}

if (typeof document !== "undefined" && document.getElementById("openai-projects")) mount();
