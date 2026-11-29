import { el } from "../hybrid/ui.js";
import { barChart, datesEndingAt, daySeries } from "./widgets-charts.js";
import { empty, metric, metrics, name, notes, notKnown, parts, quality, rows, section, table, tokenCount, valid } from "./widgets-ui.js";

const windows = ["today", "lastSevenDays", "monthToDate"];
const headings = ["Today", "7 days", "Month"];
const number = new Intl.NumberFormat("sv-SE", { maximumFractionDigits: 2, useGrouping: false });
const smallNumber = new Intl.NumberFormat("sv-SE", { maximumSignificantDigits: 3, useGrouping: false });
const maxOverviewCurrencies = 4;
const special = new Set(["default", "unknown", "unattributed"]);

export function displayCost(value) {
  if (!valid(value)) return notKnown;
  const magnitude = Math.abs(value);
  if (magnitude !== 0 && (magnitude < 0.0001 || magnitude >= 1e6)) return value.toExponential(2);
  return magnitude < 0.01 ? smallNumber.format(value) : number.format(value);
}

function currencies(record) {
  return [...new Set([...windows, "lastThirtyDays"].flatMap(period => rows(record?.[period]))
    .filter(item => valid(item.amount)).map(item => item.currency))].sort();
}

function valueFor(record, period, currency) {
  return rows(record[period]).find(item => item.currency === currency)?.amount;
}

// The snapshot's final daily slot is the UTC day for which its rolling windows were computed.
export function projectCostView(data, today, rowLimit) {
  const date = rows(data.days).at(-1)?.date;
  const current = !date || date === today;
  const sameMonth = !date || date.slice(0, 7) === today.slice(0, 7);
  const periods = windows.map(period => ({
    period,
    applicable: period === "monthToDate" ? sameMonth : current,
    complete: current && data.coverage?.[period] === true,
  }));
  const amount = (record, { period, applicable, complete }, currency) => applicable
    ? valueFor(record, period, currency) ?? (complete ? 0 : null) : null;
  const units = currencies(data);
  const primary = units.includes("USD") ? "USD" : units[0] ?? null;
  const orderedUnits = [primary, ...units.filter(code => code !== primary)];
  const reports = rows(data.projectReports).toSorted((a, b) => {
    const attention = Number(special.has(b.kind)) - Number(special.has(a.kind));
    if (attention) return attention;
    for (const unit of orderedUnits) {
      const difference = Math.abs(valueFor(b, "monthToDate", unit) ?? 0) - Math.abs(valueFor(a, "monthToDate", unit) ?? 0);
      if (difference) return difference;
    }
    return a.name.localeCompare(b.name) || String(a.id).localeCompare(String(b.id));
  });
  const visible = reports.slice(0, rowLimit);
  let moreCurrencies = 0;
  let freeRows = rowLimit - visible.length;
  const projects = visible.flatMap(project => {
    const reportedUnits = currencies(project);
    const projectUnits = orderedUnits.filter(code => reportedUnits.includes(code));
    if (!projectUnits.length) projectUnits.push(primary);
    const extra = Math.min(freeRows, projectUnits.length - 1);
    freeRows -= extra;
    moreCurrencies += projectUnits.length - 1 - extra;
    return projectUnits.slice(0, 1 + extra).map(currency => ({
      project, currency, amounts: periods.map(period => amount(project, period, currency)),
      share: current ? rows(project.monthShare).find(row => row.currency === currency)?.fraction ?? null : null,
    }));
  });
  const totals = orderedUnits.map(currency => ({ currency, amounts: periods.map(period => amount(data, period, currency)) }));
  return { periods, totals, projects, moreProjects: reports.length - visible.length, moreCurrencies, primary, current };
}

function organizationCosts(view) {
  return metrics(...headings.map((heading, index) => {
    const incomplete = !view.periods[index].complete;
    const node = metric(heading + (incomplete ? " *" : ""), "", index === 2 ? "ow-api-month" : "");
    for (const { currency, amounts } of view.totals.slice(0, maxOverviewCurrencies)) {
      const value = amounts[index];
      const line = el("span", "ow-cost-line", displayCost(value),
        currency && (view.totals.length > 1 || valid(value)) && el("small", "ow-cost-unit", currency));
      if (valid(value)) line.title = String(value) + (currency ? " " + currency : "");
      node.lastChild.append(line);
    }
    return node;
  }));
}

function projectTable(view) {
  if (!view.projects.length) return empty("No project rows reported");
  const unit = view.totals.length === 1 ? view.primary : null;
  const entries = view.projects.map(({ project, currency, amounts, share }) => {
    const label = project.kind === "unattributed" ? "Unattributed" : project.name;
    const projectName = name(label, "Unknown", unit ? 16 : 12);
    projectName.dataset.kind = project.kind;
    projectName.title = [label, project.kind, project.id].filter(Boolean).join(" · ");
    if (project.kind === "archived") projectName.prepend("† ");
    if (project.kind === "unknown") projectName.prepend("? ");
    if (!unit && currency) projectName.append(el("small", "ow-cost-unit", currency));
    return [projectName, ...amounts.map(value => {
      const cell = el("span", "", displayCost(value));
      if (valid(value)) cell.title = String(value) + (currency ? " " + currency : "");
      return cell;
    }), valid(share) ? displayCost(100 * share) + "%" : notKnown];
  });
  return table(["Project" + (unit ? " · " + unit : ""), ...headings, view.periods[2].complete ? "Share" : "Share *"], entries, "ow-proj-table");
}

export function projectCostsWidget(envelope, variant, today) {
  const data = envelope.data;
  const unitCount = currencies(data).length;
  const visibleUnits = Math.min(unitCount, maxOverviewCurrencies);
  // Budget table rows against this profile's fixed panel and the organization currency lines.
  const rowBudget = Math.max(1, (variant === "wide" ? 4 : variant === "compact" ? 8 : 6) - Math.max(0, visibleUnits - 1));
  const view = projectCostView(data, today, rowBudget);
  const dates = datesEndingAt(today, 30);
  const points = daySeries(rows(data.days), dates, day => day?.reported ? valueFor(day, "amounts", view.primary) ?? 0 : null);
  const chart = barChart([{ points, tone: "ow-blue" }], dates, {
    label: "Reported daily cost · " + (view.primary ?? "no reported currency") + " · 30 days UTC", format: displayCost,
    signed: true, sparseTicks: true, highlightToday: true, missing: "Cost history unavailable",
  });
  const catalog = data.projectCatalog?.status;
  const meta = [
    view.periods.some(period => !period.complete) && "* Cost coverage incomplete",
    data.coverage?.lastThirtyDays === false && "30d partial",
    catalog !== "fresh" && (catalog === "stale" ? "Cached names" : "Catalog unavailable"),
    quality(envelope),
  ];
  const tokens = view.current ? data.todayTokens : null;
  const detail = el("a", "ow-project-link", [
    view.moreProjects && "+" + view.moreProjects + " more projects",
    view.moreCurrencies && "+" + view.moreCurrencies + " project currency rows",
    unitCount > visibleUnits && "+" + (unitCount - visibleUnits) + " org currencies",
    "Project details",
  ].filter(Boolean).join(" · "));
  detail.href = "/operations/openai-projects.html";
  const chartTitle = ["Daily cost · 30d UTC", view.primary].filter(Boolean).join(" · ");
  const history = section(chartTitle, chart);
  history.firstChild.append(el("span", "ow-api-token-count", "Tokens today " + tokenCount(tokens, data.todayTokensComplete === false)));
  const widget = parts("ow-openai ow-" + variant + " ow-project-costs", organizationCosts(view), history,
    projectTable(view), el("div", "ow-project-footer", detail, notes(...meta)));
  if (unitCount > 1) widget.classList.add("ow-multi-currency");
  return widget;
}
