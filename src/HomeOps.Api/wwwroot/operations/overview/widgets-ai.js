import { el, isFresh, num, source } from "../hybrid/ui.js";
import { barChart, datesEndingAt, daySeries, lineChart, sameQuotaWindow, windowHistorySeries } from "./widgets-charts.js";
import { amounts, chartKey, count, dayMs, duration, empty, label, metric, metrics, money, name, notes, notKnown, pair, parts, quality, rows, section, status, stockholmDate, timeFormat, tokenCount, valid } from "./widgets-ui.js";
import { projectCostsWidget } from "./widgets-openai-projects.js";
import { distribution, distributionRows, groupDistribution } from "./widgets-distribution.js";

function quotaLabel(window) {
  const minutes = window.windowMinutes;
  const period = valid(minutes) && minutes > 0
    ? minutes % 1440 === 0 ? minutes / 1440 + " d" : minutes % 60 === 0 ? minutes / 60 + " h" : minutes + " min" : "";
  return [label(window.label, label(window.id, "Kvotfönster")), period].filter(Boolean).join(" · ");
}

export function quotaReference(window, observedAt, currentTime) {
  const reset = Date.parse(window.resetsAt);
  const period = valid(window.windowMinutes) ? window.windowMinutes * 60000 : NaN;
  const reference = (reset - Date.parse(observedAt)) / period;
  return reset > currentTime && period > 0 && reference >= 0 && reference <= 1 ? 100 * reference : null;
}

export function quotaWindowChart(window, history, observation, now, verified, includeSegments = false) {
  const reset = Date.parse(window.resetsAt);
  const period = valid(window.windowMinutes) ? window.windowMinutes * 60_000 : NaN;
  const observed = Date.parse(observation);
  const start = verified && period > 0 && observed >= reset - period && observed < reset && observed <= now + 5_000 ? reset - period : null;
  if (!valid(reset) || now >= reset) return { points: [], reference: [], dates: [], marker: null };

  // The app server can report the same reset rounded to neighboring seconds.
  // A timestamp must belong to the intersection, even when these endpoints jitter.
  const tolerance = valid(start) ? Math.min(2_000, period / 100) : 0;
  const points = windowHistorySeries(history, window.id, includeSegments)
    .filter(point => valid(point.y) && point.y >= 0 && point.y <= 100 && valid(point.reset) &&
      Math.abs(point.reset - reset) <= tolerance && point.x <= now && point.x < Math.min(point.reset, reset) &&
      (!valid(start) || point.x >= Math.max(start, point.reset - period)))
    .toSorted((a, b) => a.x - b.x);
  const left = start ?? points[0]?.x;
  return {
    points,
    reference: valid(start) ? [{ x: start, y: 100 }, { x: reset, y: 0 }] : [],
    dates: valid(left) ? [left, reset] : [],
    marker: valid(left) && now >= left ? now : null,
  };
}

export function quotaTone(remaining, reference, { capacityLowPercent = 10, capacityPaceTolerance = 5 } = {}) {
  if (!valid(remaining)) return "unknown";
  if (remaining <= capacityLowPercent) return "critical";
  if (!valid(reference)) return "neutral";
  if (remaining > reference + capacityPaceTolerance) return "good";
  if (remaining < reference - capacityPaceTolerance) return "warn";
  return "neutral";
}

export function quotaMeter(remaining, reference, tone) {
  const meter = el("div", "ow-quota-meter");
  if (valid(remaining)) {
    const available = el("div", "ow-quota-fill");
    available.style.width = Math.max(0, Math.min(100, remaining)) + "%";
    if (tone) available.dataset.tone = tone;
    meter.append(available);
  }
  if (valid(reference) && valid(remaining)) {
    const mark = el("span", "ow-quota-reference");
    mark.style.left = reference + "%";
    meter.append(mark);
  }
  meter.setAttribute("role", "img");
  meter.setAttribute("aria-label", "Återstående kapacitet " + (valid(remaining) ? num(remaining) + " procent" : "okänd")
    + (valid(reference) ? ", jämn referenstakt " + num(reference) + " procent" : ""));
  return meter;
}

const quotaClock = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", timeStyle: "short" });
const quotaDate = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", day: "numeric", month: "short" });

export function quotaDateFormat(dates) {
  return dates.length && stockholmDate.format(dates[0]) === stockholmDate.format(dates[1]) ? quotaClock.format : quotaDate.format;
}

export function quotaCountdown(seconds) {
  const minutes = Math.ceil(seconds / 60);
  const hours = Math.floor(minutes / 60);
  const days = Math.floor(hours / 24);
  return [days ? days + "d" : "", days || hours ? hours % 24 + "h" : "", minutes % 60 + "m"].filter(Boolean).join(" ");
}

function quotaWindowRow(window, envelope, context, presentation, dense) {
  const data = envelope.data;
  const now = context.now;
  const verified = data.source === "appServer";
  const view = quotaWindowChart(window, data.history, envelope.lastObservationAt, now, verified);
  const comparison = view.reference.length ? quotaReference(window, envelope.lastObservationAt, now) : null;
  const reference = view.reference.length ? quotaReference(window, new Date(now).toISOString(), now) : null;
  const tone = quotaTone(window.remainingPercent, comparison, presentation);
  const reset = Date.parse(window.resetsAt);
  const remaining = window.remainingPercent;
  const resetText = !valid(reset) ? "—" : reset <= now ? "Pending" : quotaCountdown((reset - now) / 1000);
  const chart = view.dates.length ? lineChart([
    { points: view.reference, tone: "ow-quota-pace" },
    { points: view.points, tone: "ow-teal" },
  ], {
    label: quotaLabel(window) + " · remaining capacity and even pace",
    dates: view.dates, dateFormat: quotaDateFormat(view.dates), range: view.dates, marker: view.marker,
    low: 0, high: 100, format: value => value + "%", notice: view.points.length ? null : "No history",
  }) : empty("History unavailable");
  const value = el("strong", "ow-window-left", valid(remaining) ? num(remaining) + "%" : notKnown);
  value.dataset.tone = tone;
  const title = name(quotaLabel(window), "Quota", dense ? 18 : 40);
  const resetValue = el("span", "ow-reset-value", resetText);
  const heading = el("div", "ow-window-heading", title, value,
    el("div", "ow-reset", el("span", "ow-label", "Reset in"), resetValue));
  return { row: el("li", "ow-window", heading, quotaMeter(remaining, reference, tone), chart),
    hasReference: view.reference.length > 0 };
}

function refinedCapacity(context, envelope, windows, presentation) {
  const data = envelope.data;
  const list = el("ul", "ow-capacity-list");
  const visible = windows.slice(0, 8);
  if (visible.length > 1) list.dataset.multi = "";
  if (visible.length > 2) list.dataset.dense = "";
  const quotaRows = visible.map(window => quotaWindowRow(window, envelope, context, presentation, visible.length > 2));
  list.append(...quotaRows.map(item => item.row));
  const credit = data?.credits?.unlimited === true ? "Unlimited"
    : valid(data?.credits?.balance) ? num(data.credits.balance) : null;
  const credits = [
    credit === null ? null : metric("Credits", credit, "ow-credits"),
    valid(data?.resetCreditsAvailable) ? metric("Reset credits", tokenCount(data.resetCreditsAvailable), "ow-reset-credits") : null,
  ].filter(Boolean);
  const hasReference = quotaRows.some(item => item.hasReference);
  const legend = windows.length ? el("div", "ow-legend",
    chartKey("ow-teal", "Remaining"),
    hasReference && el("span", "ow-reference-key", "Even pace"),
    hasReference && el("span", "ow-now-key", "Now")) : null;
  return parts("ow-capacity ow-half",
    windows.length ? list : empty("Quota unavailable"),
    legend || credits.length ? el("div", "ow-capacity-footer", legend, credits.length ? metrics(...credits) : null) : null,
    notes(windows.length > visible.length ? "+" + (windows.length - visible.length) + " more windows" : "",
      quality(envelope), data?.source === "agentController" ? "Fallback source" : "",
      data?.ordinaryUsageAllowed === false ? "Usage blocked" : ""));
}

export function capacity(context, variant, presentation = {}) {
  const envelope = source(context, "codexCapacity");
  const data = envelope.data;
  const windows = rows(data?.windows);
  if (variant === "half") return refinedCapacity(context, envelope, windows, presentation);
  const list = el("ul", "ow-capacity-list");
  const history = data?.history;
  const showReference = data?.source === "appServer" && isFresh(envelope) && context.connected === true;
  const credits = [];
  if (data?.credits?.unlimited === true) credits.push("Obegränsade Codex-credits");
  else if (valid(data?.credits?.balance)) credits.push(num(data.credits.balance) + " Codex-credits");
  if (valid(data?.resetCreditsAvailable)) credits.push(count(data.resetCreditsAvailable) + " resetkrediter");

  let hasReference = false;
  if (windows.length > 1) list.dataset.multi = "";
  if (windows.length > 2) list.dataset.dense = "";
  if (windows.length > 4) list.dataset.many = "";
  if (windows.length > 6) list.dataset.extra = "";
  for (const window of windows) {
    const resetIn = Date.parse(window.resetsAt) - context.now;
    const remaining = window.remainingPercent;
    const reference = showReference ? quotaReference(window, envelope.lastObservationAt, context.now) : null;
    hasReference ||= valid(reference) && valid(remaining);
    const meter = quotaMeter(remaining, reference, remaining <= 15 ? "attention" : "");
    const resetLabel = valid(resetIn) ? resetIn > 0 ? "Reset " + duration(resetIn / 1000) : "Inväntar reset" : "Reset okänd";
    const points = windowHistorySeries(history, window.id).filter(point => valid(point.x)).toSorted((a, b) => a.x - b.x);
    const sameDay = points.length && stockholmDate.format(points[0].x) === stockholmDate.format(points.at(-1).x);
    const chart = lineChart([{ points, tone: "ow-teal" }], {
      label: "Återstående kapacitet över tid för " + quotaLabel(window), low: 0, high: 100, format: v => v + "%",
      dates: points.length ? [points[0].x, points.at(-1).x] : [],
      dateFormat: sameDay ? timeFormat.format : undefined,
      contiguous: sameQuotaWindow, gap: 4 * 3600000,
    });
    list.append(el("li", "ow-window",
      el("div", "ow-window-heading", name(quotaLabel(window), "Kvotfönster", windows.length > 2 ? 21 : 42), status(resetLabel),
        el("strong", valid(remaining) && remaining <= 15 ? "ow-window-left ow-low-quota" : "ow-window-left",
          valid(remaining) ? num(remaining) + "%" : notKnown)),
      meter, chart));
  }

  const origin = data?.source === "agentController" ? "Reservkälla" : "";
  const creditsLine = el("div", "ow-credit-line", ...credits.map(value => el("strong", "", value)));
  return parts("ow-capacity ow-" + variant,
    windows.length ? list : empty("Kvotfönster saknas"),
    windows.length || credits.length ? el("div", "ow-capacity-footer",
      windows.length ? el("div", "ow-legend", chartKey("ow-teal", "Kapacitet kvar"),
        hasReference ? el("span", "ow-reference-key", "Referenstakt") : null) : null,
      credits.length ? creditsLine : null) : null,
    notes(quality(envelope), origin, data?.ordinaryUsageAllowed === false ? "Användning spärrad" : ""));
}

const codexCategories = {
  "BQ (roten)": "BQ root", "Utanför BQ": "Outside BQ",
  "Flera BQ-projekt": "Multiple projects", "Okänt projekt": "Unknown project",
  "Okänd modell": "Unknown model", "Okänd": "Unknown",
};

export function codexDimension(data, dimension) {
  const population = data?.sevenDayTokens;
  if (!Array.isArray(data?.[dimension])) return { entries: [], denominator: null, coverage: "Breakdown unavailable" };

  const reported = rows(data[dimension]).filter(row => valid(row.tokens) && row.tokens >= 0).map(row => {
    const sourceName = label(row.name, "Unknown");
    const named = Object.hasOwn(codexCategories, sourceName) ? codexCategories[sourceName] : sourceName;
    const unattributed = /^(?:unknown(?: project| model)?|unattributed|multiple projects)$/i.test(named);
    return { label: named, value: row.tokens, unattributed };
  });
  const sum = reported.reduce((total, entry) => total + entry.value, 0);
  const consistent = valid(population) && population >= sum;
  const missing = consistent ? population - sum : 0;
  if (missing > 0) reported.push({ label: "Unattributed", value: missing, unattributed: true });
  const entries = groupDistribution(reported, 6);
  const coverage = !consistent ? "Breakdown coverage unknown" : entries.some(entry => entry.unattributed && entry.value > 0)
    ? "Includes unattributed tokens" : "";
  return { entries, denominator: consistent ? population : null, coverage };
}

function valuePair(today, week, read) {
  const group = el("div", "ow-value-pair");
  for (const value of [today, week]) {
    group.append(el("strong", value === 0 || !valid(value) ? "ow-dim" : "", read(value)));
  }
  return group;
}

function refinedCodex(envelope, data, localTokens, localSessions, accountChart, accountValid, accountDays) {
  const account = data?.account;
  const partial = data?.isComplete === false;
  const format = value => tokenCount(value, partial);
  const dimensions = [
    ["Projects", "projects", "ow-blue"], ["Models", "models", "ow-teal"], ["Reasoning", "reasoning", "ow-purple"],
  ].map(([title, key, tone]) => {
    const { entries, denominator, coverage } = codexDimension(data, key);
    return section(title,
      entries.length ? distributionRows(entries, format, 1, { denominator, tone, labelLength: 25 }) :
        empty(denominator === 0 ? "No recorded tokens" : "Breakdown unavailable"),
      entries.length ? notes(coverage) : null);
  });
  return parts("ow-codex ow-refined",
    el("div", "ow-codex-headline",
      el("div", "ow-codex-totals",
        el("div", "ow-metric", el("span", "ow-label", "Local tokens · Today / 7d"),
          valuePair(data?.todayTokens, data?.sevenDayTokens, format)),
        el("div", "ow-metric", el("span", "ow-label", "Sessions · Today / 7d"),
          valuePair(data?.todaySessions, data?.sevenDaySessions, format)),
        metric("Account lifetime", tokenCount(account?.lifetimeTokens))),
      notes(quality(envelope), partial && valid(data?.sevenDayTokens) ? "Local coverage partial" : "",
        account?.isStale === true ? "Account stale" : "")),
    el("div", "ow-codex-charts",
      section("Local tokens · 7d", localTokens), section("Local sessions · 7d", localSessions)),
    el("div", "ow-codex-account", section("Account tokens · 30d", accountChart,
      accountValid.length > 0 && accountValid.length < accountDays.length ? notes("Account daily coverage partial") : null)),
    el("div", "ow-codex-breakdown",
      el("h3", "ow-subtitle", "Local token distribution · 7d"),
      el("div", "ow-codex-distributions", ...dimensions)));
}

export function codex(context, variant) {
  const envelope = source(context, "codexActivity");
  const data = envelope.data;
  const refined = variant === "refined";
  const account = data?.account;
  const localDays = datesEndingAt(stockholmDate.format(context.now), 7);
  const accountRows = rows(account?.days).filter(row => typeof row.date === "string").toSorted((left, right) => left.date.localeCompare(right.date));
  const accountDays = datesEndingAt(accountRows.at(-1)?.date, 30);
  const accountValid = daySeries(accountRows, accountDays, row => row.tokens).filter(row => valid(row.y));
  const accountSpan = accountValid.length > 0 ? [accountValid[0].x, accountDays.at(-1)] : [];
  const capture = data?.isComplete === false;
  const distributedCount = value => tokenCount(value, capture);
  const localOptions = refined ? { weekdays: true, highlightToday: true, missing: "History unavailable" } : {};
  const localTokens = barChart([{ tone: "ow-blue", points: daySeries(data?.days, localDays, row => row?.tokens) }],
    localDays, { label: "Lokalt observerade tokens per dag", format: tokenCount, ...localOptions });
  const localSessions = barChart([{ tone: "ow-purple", points: daySeries(data?.days, localDays, row => row?.sessions) }],
    localDays, { label: "Lokala sessioner per dag", format: refined ? tokenCount : count, valueLabels: refined, ...localOptions });
  const accountChart = lineChart([{ tone: "ow-teal", points: daySeries(accountRows, accountDays, row => row?.tokens)
    .filter(point => refined || !accountSpan.length || point.x >= accountSpan[0]) }], {
    dates: refined && accountDays.length ? [accountDays[0], accountDays[14], accountDays.at(-1)] : accountSpan,
    label: "Kontots dagliga tokens", low: 0, format: tokenCount, gap: dayMs,
  });
  if (refined) return refinedCodex(envelope, data, localTokens, localSessions, accountChart, accountValid, accountDays);

  return parts("ow-codex ow-" + variant,
    el("div", "ow-codex-totals",
      section("Lokalt · idag / 7 d",
        metrics(metric("Tokens", pair(data?.todayTokens, data?.sevenDayTokens, distributedCount)),
          metric("Sessioner", count(data?.todaySessions, capture) + " / " + count(data?.sevenDaySessions, capture))),
        notes(capture ? "Delvis lokal täckning" : "", quality(envelope))),
      section("Konto",
        metrics(metric("Tokens · livstid", tokenCount(account?.lifetimeTokens))),
        notes(account?.isStale === true ? "Kontostatistik inaktuell" : !account ? "Kontostatistik saknas" : "",
          ["offline", "disabled", "notConfigured"].includes(envelope.status) && account ? quality(envelope) : ""))),
    el("div", "ow-codex-charts",
      section("Lokala tokens", localTokens), section("Lokala sessioner", localSessions),
      section("Kontotokens · upp till 30 d", accountChart)),
    el("div", "ow-codex-breakdown",
      el("h3", "ow-subtitle", "Lokala tokens · 7 d"),
      el("div", "ow-codex-distributions",
        distribution("Projekt", data?.projects, row => row.tokens, distributedCount, 2, 12),
        distribution("Modell", data?.models, row => row.tokens, distributedCount),
        distribution("Reasoning", data?.reasoning, row => row.tokens, distributedCount))));
}

export function openAiProjectLabel(project, aliases = {}) {
  const name = label(project?.name);
  if (!/^proj_[A-Za-z0-9_-]+$/.test(name)) return name;
  const alias = Object.hasOwn(aliases, name) ? aliases[name] : null;
  if (typeof alias === "string" && alias.trim()) return alias.trim();
  return name.length > 16 ? name.slice(0, 9) + "…" + name.slice(-5) : name;
}

function projectCosts(data, variant, aliases) {
  const monthProvided = Array.isArray(data?.monthProjects);
  const projects = rows(monthProvided ? data.monthProjects : data?.projects);
  const currencies = [...new Set(projects.flatMap(project => rows(project.amounts).map(value => value.currency)))];
  const title = "Projektkostnad · " + (monthProvided ? "denna månad" : "30 dagar");
  if (!currencies.length) return section(title, empty("Projektkostnader saknas"));
  return currencies.map(currency => distribution(title + (currencies.length > 1 ? " · " + currency : ""),
    projects.map(project => ({ name: openAiProjectLabel(project, aliases),
      amount: rows(project.amounts).find(row => row.currency === currency)?.amount })),
    row => row.amount, amount => money(amount, currency), projects.length > 14 && variant === "wide" ? 3 : projects.length > 6 ? 2 : 1));
}

function usdAmounts(data) {
  const reported = rows(data).filter(row => row.currency === "USD" && valid(row.amount));
  return reported.length ? reported.reduce((sum, row) => sum + row.amount, 0) : null;
}

export function openAiUsdCosts(data, today) {
  const reportDay = rows(data?.days).map(day => day.date)
    .filter(date => typeof date === "string" && /^\d{4}-\d{2}-\d{2}$/.test(date)).sort().at(-1);
  const sameDay = !reportDay || reportDay === today;
  const sameMonth = !reportDay || reportDay.slice(0, 7) === today.slice(0, 7);
  const forDay = usdAmounts(data?.today) ?? (data?.coverage?.today === true ? 0 : null);
  const forMonth = usdAmounts(data?.monthToDate) ?? (data?.coverage?.monthToDate === true ? 0 : null);
  return { today: sameDay ? forDay : null, month: sameMonth ? forMonth : null, sameDay, sameMonth };
}

export function openAiUsdProjects(data, month, aliases) {
  if (!Array.isArray(data?.monthProjects)) return { entries: [], complete: false };
  const projects = rows(data.monthProjects).flatMap(project => {
    const value = usdAmounts(project.amounts);
    if (!valid(value)) return [];
    const unattributed = typeof project.name !== "string" ||
      /^(?:utan projekt|unknown|unattributed)$/i.test(project.name.trim()) || !project.name.trim();
    return [{ label: unattributed ? "Unattributed" : openAiProjectLabel(project, aliases), value, unattributed }];
  });
  const reported = projects.reduce((sum, project) => sum + project.value, 0);
  const difference = valid(month) ? month - reported : null;
  const reconciled = valid(difference) && Math.abs(difference) <= Math.max(1e-10, Math.abs(month) * Number.EPSILON * 16);
  return { entries: groupDistribution(projects, 6), complete: reconciled };
}

function refinedOpenAi(envelope, presentation, today, dates, days) {
  const data = envelope.data;
  const costs = openAiUsdCosts(data, today);
  const format = value => Math.abs(value) >= 100_000 ? tokenCount(value) + " USD" : money(value, "USD");
  const costMetric = (title, value, emphasis) => {
    const amount = format(value).replace(/\s+USD$/, "");
    const dim = value === 0 || !valid(value);
    return el("div", "ow-metric " + emphasis, el("span", "ow-label", title),
      el("strong", "ow-value" + (dim ? " ow-dim" : "") + (amount.length > 7 ? " ow-amount-long" : ""),
        amount, valid(value) && el("small", "ow-cost-unit", " USD")));
  };
  const projects = costs.sameMonth ? openAiUsdProjects(data, costs.month, presentation.openAiProjectAliases) : { entries: [] };
  const points = daySeries(days, dates, day => day?.reported === true ? usdAmounts(day.amounts) ?? 0 : null);
  const chart = barChart([{ points, tone: "ow-blue" }], dates, {
    label: "Reported daily USD cost · 30 days UTC", format, signed: true, sparseTicks: true,
    highlightToday: true, missing: "Cost history unavailable",
  });
  const todayTokens = costs.sameDay ? data?.todayTokens : null;
  const partialTokens = valid(todayTokens) && data?.todayTokensComplete === false;
  const partialHistory = points.some(point => valid(point.y)) && points.slice(0, -1).some(point => !valid(point.y));
  const monthCoverage = !data ? "" : !costs.sameMonth ? "Awaiting current month" : data.coverage?.monthToDate === false
    ? "Month reporting partial" : "";
  const retention = envelope.status === "stale" && data?.costReportedThrough?.slice(0, 10) === today ? "" : quality(envelope);
  return parts("ow-openai ow-half",
    metrics(
      costMetric("Month to date", costs.month, "ow-api-month"),
      costMetric("Today", costs.today, "ow-api-today"),
      metric("Tokens today", tokenCount(todayTokens, partialTokens))),
    section("Daily cost · 30d UTC", chart),
    section("Project costs · Month to date",
      projects.entries.length ? distributionRows(projects.entries, format, 1, {
        denominator: costs.month, tone: "ow-blue", labelLength: 30,
      }) : empty(costs.month === 0 && projects.complete ? "No reported project costs" : "Project costs unavailable")),
    notes(monthCoverage, partialHistory ? "Daily coverage partial" : "",
      projects.entries.length && !projects.complete ? "Project coverage partial" : "",
      partialTokens ? "Token coverage partial" : "", retention));
}

export function openai(context, variant, presentation = {}) {
  const envelope = source(context, "openAiUsage");
  const data = envelope.data;
  const today = new Date(context.now).toISOString().slice(0, 10);
  const dates = datesEndingAt(today, 30);
  const days = rows(data?.days);
  if (Array.isArray(data?.projectReports)) return projectCostsWidget(envelope, variant, today);
  if (variant === "half") return refinedOpenAi(envelope, presentation, today, dates, days);
  const currencies = [...new Set([...days.flatMap(day => rows(day.amounts)), ...rows(data?.monthToDate)]
    .map(row => row.currency).filter(code => /^[a-z]{3}$/i.test(code)))];
  const todayValue = amounts(data?.today);
  const monthValue = amounts(data?.monthToDate);
  const zero = currencies.length === 1 ? money(0, currencies[0]) : "0 · rapporterat";
  const charts = currencies.map(currency => {
    const points = daySeries(days, dates, day => day.reported === true
      ? (rows(day.amounts).find(row => row.currency === currency)?.amount ?? 0) : null);
    const minimum = Math.min(0, ...points.map(point => point.y).filter(valid));
    return lineChart([{ points, tone: "ow-blue" }], {
      label: "Daglig rapporterad kostnad i " + currency, dates: [dates[0], dates[14], dates.at(-1)], low: minimum,
      format: value => money(value, currency), gap: dayMs,
    });
  });
  const monthLabel = monthValue === notKnown && data?.coverage?.monthToDate === true ? zero : monthValue;
  const todayLabel = todayValue === notKnown && data?.coverage?.today === true ? zero : todayValue;
  const lagLabel = data?.coverage?.today === false && todayValue === notKnown ? "Dagens kostnad inväntas" : "";
  return parts("ow-openai ow-" + variant,
    metrics(metric("Kostnad idag UTC", todayLabel),
      metric("Denna månad", monthLabel),
      metric(data?.todayTokensComplete === false ? "Tokens idag UTC · delvis" : "Tokens idag UTC",
        tokenCount(data?.todayTokens, data?.todayTokensComplete === false))),
    section("Kostnad per dag · 30 d UTC",
      ...(charts.length ? charts : [empty("Kostnadshistorik saknas")])),
    projectCosts(data, variant, presentation.openAiProjectAliases),
    notes(lagLabel, envelope.status === "stale" && data ? "" : quality(envelope),
      data?.coverage?.monthToDate === false && monthValue !== notKnown ? "Månaden delvis rapporterad" : ""));
}
