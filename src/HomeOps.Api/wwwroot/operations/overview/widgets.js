import { compact, el, isFresh, items, num, source, statusText } from "../hybrid/ui.js";
import { barChart, datesEndingAt, daySeries, lineChart, linePlot, sameQuotaWindow, windowHistorySeries } from "./widgets-charts.js";

import { oddmintMode } from "./issues.js";

const valid = Number.isFinite;
const countFormat = new Intl.NumberFormat("sv-SE", { maximumFractionDigits: 0 });
const tokenFormat = new Intl.NumberFormat("sv-SE", { maximumFractionDigits: 1, useGrouping: false });
const tokenScales = [[1e12, "T"], [1e9, "B"], [1e6, "M"], [1e3, "K"]];
const denseCountFormat = new Intl.NumberFormat("sv-SE", { notation: "compact", maximumFractionDigits: 0 });
const currencyFormats = new Map();
const timeFormat = new Intl.DateTimeFormat("sv-SE", {
  timeZone: "Europe/Stockholm", month: "short", day: "numeric", hour: "2-digit", minute: "2-digit",
});
const stockholmDate = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", dateStyle: "short" });
const dayMs = 86_400_000;
const notKnown = "—";
const rows = rows => items(rows).filter(row => row && typeof row === "object");
const label = (value, fallback = "Okänt") => typeof value === "string" && value.trim() ? value : fallback;
const field = (mapping, key, fallback) => Object.hasOwn(mapping, key) ? mapping[key] : fallback;
const count = (value, partial = false) => valid(value)
  ? (partial ? "≥" : "") + (value >= 10000 ? compact(value) : countFormat.format(value)) : notKnown;
const pair = (a, b, format = count) => format(a) + " / " + format(b);
const countText = (value, positive = "") => el("span",
  value === 0 || !valid(value) ? "ow-dim" : value > 0 ? positive : "", count(value));

export function tokenCount(value, partial = false) {
  if (!valid(value)) return notKnown;
  const scale = tokenScales.find(([size]) => Math.abs(value) >= size * 0.99995);
  return (partial ? "≥" : "") + (scale ? tokenFormat.format(value / scale[0]) + scale[1] : countFormat.format(value));
}

export function wakaDuration(seconds) {
  if (!valid(seconds) || seconds < 0) return notKnown;
  const minutes = Math.floor(seconds / 60);
  if (minutes === 0) return seconds ? "<1m" : "0m";
  const hours = Math.floor(minutes / 60);
  const rest = minutes % 60;
  return hours ? hours + "h" + (rest ? " " + rest + "m" : "") : minutes + "m";
}

function name(value, fallback, visibleLength) {
  const text = label(value, fallback);
  const characters = [...text];
  const short = visibleLength && characters.length > visibleLength;
  const tail = short ? Math.floor(visibleLength / 3) : 0;
  const visible = short ? characters.slice(0, visibleLength - tail - 1).join("") + "…" + characters.slice(-tail).join("") : text;
  const node = el("span", characters.length > 30 ? "ow-name ow-name-long" : "ow-name", visible);
  if (short) node.setAttribute("aria-label", text);
  return node;
}

function status(text, tone = "muted") {
  const node = el("span", "ow-status", text);
  node.dataset.tone = tone;
  return node;
}

function notes(...values) {
  const text = values.filter(Boolean).join(" · ");
  return text ? el("p", "ow-note", text) : null;
}

function quality(envelope, prefix = "") {
  if (isFresh(envelope)) return "";
  const text = statusText(envelope) + (envelope?.data && ["stale", "offline"].includes(envelope.status) ? " · senast känt" : "");
  return prefix ? prefix + " " + text.toLocaleLowerCase("sv-SE") : text;
}

function empty(message) {
  return el("p", "ow-empty", message);
}

function listLimit(all, max, description) {
  const hidden = Math.max(0, all.length - max);
  return { visible: all.slice(0, max), more: hidden ? notes("+" + count(hidden) + " " + description) : null };
}

function parts(className, ...children) {
  return el("div", "ow-widget " + className, ...children);
}

function metric(title, value, emphasis = "") {
  return el("div", "ow-metric " + emphasis, el("span", "ow-label", title), el("strong",
    ["0", "0m", "0h", notKnown].includes(value) ? "ow-value ow-dim" : "ow-value", value));
}

function metrics(...children) {
  return el("div", "ow-metrics", ...children);
}

function table(headers, data, className) {
  const header = el("tr", "", ...headers.map(value => {
    const th = el("th", "", value);
    th.scope = "col";
    return th;
  }));
  const body = el("tbody", "", ...data.map(([first, ...cells]) => {
    const th = el("th", "", first);
    th.scope = "row";
    return el("tr", "", th, ...cells.map(value => el("td", "", value)));
  }));
  return el("table", "ow-table " + className, el("thead", "", header), body);
}

function duration(seconds) {
  if (!valid(seconds) || seconds < 0) return notKnown;
  if (seconds > 0 && seconds < 60) return "<1 min";
  const minutes = Math.floor(seconds / 60);
  const days = Math.floor(minutes / 1440);
  const hours = Math.floor(minutes % 1440 / 60);
  if (days) return days + " d " + hours + " h";
  if (hours) return hours + " h " + minutes % 60 + " min";
  return minutes + " min";
}

function elapsed(timestamp, now) {
  const milliseconds = now - Date.parse(timestamp);
  return valid(milliseconds) && milliseconds >= 0 ? duration(milliseconds / 1000) : notKnown;
}

function money(value, currency) {
  if (!valid(value) || typeof currency !== "string" || !/^[A-Z]{3}$/i.test(currency)) return notKnown;
  const code = currency.toUpperCase();
  if (!currencyFormats.has(code)) currencyFormats.set(code, new Intl.NumberFormat("sv-SE", {
    style: "currency", currency: code, currencyDisplay: "code", maximumFractionDigits: 2,
  }));
  if (Math.abs(value) >= 100000) return compact(value) + " " + code;
  if (value > 0 && value < 0.01) return "<0,01 " + code;
  if (value < 0 && value > -0.01) return ">−0,01 " + code;
  return currencyFormats.get(code).format(value);
}

function amounts(value) {
  const amounts = rows(value).map(row => money(row.amount, row.currency)).filter(value => value !== notKnown);
  return amounts.join(" · ") || notKnown;
}

function section(title, ...children) {
  return el("div", "ow-section", title ? el("h3", "ow-subtitle", title) : null, ...children);
}

function chartKey(tone, text) {
  return el("span", "ow-key " + tone, text);
}

function distribution(title, data, read, format, columns = 1, limit = columns * 7) {
  const entries = rows(data).filter(item => valid(read(item))).map(item => ({
    label: /^unknown$/i.test(item.name) ? "Okänd" : item.name, value: read(item)
  }));
  let displayed = entries;
  if (entries.length > limit) {
    displayed = entries.slice(0, limit - 1);
    const unknown = entries.find(entry => entry.label === "Okänd");
    if (unknown && !displayed.includes(unknown)) displayed[displayed.length - 1] = unknown;
    const others = entries.filter(entry => !displayed.includes(entry));
    displayed.push({ label: "Övriga (" + others.length + ")", value: others.reduce((total, entry) => total + entry.value, 0) });
  }
  return section(title, displayed.length ? distributionRows(displayed, format, columns) : empty("Fördelning saknas"));
}

function distributionRows(entries, format, columns) {
  const graph = el("div", "ow-distribution");
  graph.style.setProperty("--dist-columns", columns);
  const max = Math.max(1, ...entries.map(row => Math.abs(row.value)));
  for (const { label: itemName, value } of entries) {
    const row = el("div", "ow-distribution-row", name(itemName, "Okänt", columns > 1 ? 20 : undefined),
      el("span", "ow-dist-value", format(value)));
    row.style.setProperty("--share", (Math.abs(value) / max * 100).toFixed(2) + "%");
    if (value === 0) row.dataset.zero = "";
    graph.append(row);
  }
  return graph;
}

function temperatureRoom(point) {
  const room = label(point.deviceName, label(point.pointName, "Temperatur"));
  return room.replace(/^(motion|multipurpose) sensor\s*(?:[-–—:]\s*)?/i, "").trim() || room;
}

function home(context, variant) {
  const envelope = source(context, "home");
  const points = rows(envelope.data?.measurements).filter(point => point.kind === "temperature");
  const limit = listLimit(points, 15, "rum över visningsgränsen");
  const grid = el("ul", "ow-home-grid");
  if (limit.visible.length > 6) grid.dataset.dense = "";
  if (limit.visible.length > 12) grid.dataset.many = "";
  for (const point of limit.visible) {
    const room = temperatureRoom(point);
    const history = rows(point.history).map(sample => ({ x: Date.parse(sample.timestamp), y: sample.value }));
    const graph = linePlot([{ points: history, tone: "ow-teal" }], {
      label: "Temperaturtrend för " + room + ", senaste 24 timmarna", height: 24, range: [context.now - dayMs, context.now],
    });
    let readingStatus = "";
    if (point.stale === true) readingStatus = "Inaktuell";
    else if (point.observationStatus && point.observationStatus !== "confirmed") readingStatus = "Obekräftad";
    const reading = valid(point.value) ? num(point.value) + "°" : notKnown;
    grid.append(el("li", "", el("div", "ow-room-name", name(room, "Temperatur", limit.visible.length > 8 ? 17 : 34),
      readingStatus ? el("span", "ow-room-quality", readingStatus) : null),
    el("strong", "ow-room-value", reading), el("div", "ow-spark", graph)));
  }
  return parts("ow-home ow-" + variant, points.length ? grid : empty("Temperaturdata saknas"), limit.more,
    notes(quality(envelope)));
}

function gitStatus(primary) {
  const operation = field({ merge: "Merge", rebase: "Rebase", cherryPick: "Cherry-pick", revert: "Revert" }, primary?.operation);
  if (primary?.conflictedFiles > 0) {
    const conflict = status("Konflikt", "error");
    return operation ? el("div", "ow-git-operation", conflict, status(operation, "attention")) : conflict;
  }
  if (operation) return status(operation, "attention");
  return field({
    clean: ["Ren", "muted"], dirty: ["Ändrad", "work"], missing: ["Saknas", "error"], timeout: ["Timeout", "error"],
    permissionDenied: ["Åtkomstfel", "error"], unavailable: ["Otillgänglig", "error"], bare: ["Ingen katalog", "muted"],
  }, primary?.status, ["Okänd", "muted"]);
}

function workspace(context, variant) {
  const envelope = source(context, "gitLocal");
  const repositories = rows(envelope.data?.repositories).filter(repo => typeof repo.name === "string")
    .toSorted((left, right) => left.name.localeCompare(right.name, "sv-SE"));
  const readings = repositories.map(repo => [repo.name, rows(repo.worktrees).find(tree => tree.kind === "primary")]);
  const limit = listLimit(readings, 24, "repon över visningsgränsen");
  const dense = readings.length > 12;
  const tables = el("div", "ow-workspace-tables");
  if (dense) tables.dataset.dense = "";
  const split = dense ? Math.ceil(limit.visible.length / 2) : limit.visible.length;
  const cells = limit.visible.map(([repoName, tree]) => {
    const state = gitStatus(tree);
    const indicator = Array.isArray(state) ? status(...state) : state;
    const ahead = tree?.upstreamStatus === "noUpstream" ? status("Ingen ref", "muted")
      : tree?.upstreamStatus === "localTracking" && valid(tree.ahead) ? countText(tree.ahead, "ow-ahead") : status("Okänd", "muted");
    const repoLabel = name(repoName, "Okänt repo", dense ? 16 : 36);
    if (tree?.status === "clean" && !tree.operation && !(tree.conflictedFiles > 0)) repoLabel.classList.add("ow-dim");
    if (tree?.status === "dirty") repoLabel.classList.add("ow-repo-changed");
    return [repoLabel, indicator, countText(tree?.untrackedFiles, "ow-untracked"), ahead];
  });
  for (let index = 0; index < cells.length; index += split) {
    tables.append(table(["Repo", "Läge", dense ? "Osp." : "Ospårade", "Ahead"],
      cells.slice(index, index + split), "ow-repo-table"));
  }
  return parts("ow-workspace ow-" + variant, notes(quality(envelope)),
    readings.length ? tables : empty("Repoöversikt saknas"), limit.more);
}

export function wakaProjectRows(data, limit = 6) {
  const full = Array.isArray(data?.projectBreakdown);
  const projects = rows(full ? data.projectBreakdown : data?.projects)
    .filter(project => valid(project.seconds) && project.seconds >= 0)
    .toSorted((a, b) => b.seconds - a.seconds);
  const leading = projects.slice(0, limit).map(project => ({ label: project.name, value: project.seconds }));
  const other = projects.slice(limit);
  if (other.length) leading.push({ label: "Other", value: other.reduce((total, project) => total + project.seconds, 0) });
  return { entries: leading, complete: full && data.projectBreakdownComplete === true };
}

function development(context, variant, presentation = {}) {
  const git = source(context, "gitLocal");
  const github = source(context, "gitHub");
  const waka = source(context, "wakaTime");
  const local = git.data;
  const published = github.data;
  const tracked = waka.data;
  const days = datesEndingAt(stockholmDate.format(context.now), 7);
  const gitPartial = local?.historyComplete === false;
  const githubPartial = published?.coverage === false;
  const wakaPartial = tracked?.complete === false;
  const gitDays = [
    { name: "Lokalt", tone: "ow-blue", points: daySeries(local?.days, days, row => row?.commits) },
    { name: "GitHub", tone: "ow-teal", points: daySeries(published?.days, days, row => row?.commits) },
  ];
  const wakaDays = [{ tone: "ow-purple", points: daySeries(tracked?.days, days, row => row?.seconds) }];
  const projects = wakaProjectRows(tracked, presentation.wakaTimeProjects);

  return parts("ow-development ow-" + variant,
    section(null,
      metrics(metric("Lokalt idag", count(local?.todayCommits, gitPartial)),
        metric("Lokalt 7 d", count(local?.sevenDayCommits, gitPartial)),
        metric("GitHub 7 d", count(published?.sevenDayCommits, githubPartial))),
      barChart(gitDays, days, { label: "Lokala commits och publicerade commits per dag" }),
      el("div", "ow-legend", chartKey("ow-blue", "Lokala commits"), chartKey("ow-teal", "GitHub · default branch")),
      notes(quality(git, "Lokalt"), gitPartial ? "Lokal historik delvis" : "",
        quality(github, "GitHub"), githubPartial ? "GitHub delvis" : "")),
    section("WakaTime",
      metrics(metric("Idag", wakaDuration(tracked?.todaySeconds)), metric("7 d", wakaDuration(tracked?.sevenDaySeconds))),
      barChart(wakaDays, days, { label: "Registrerad utvecklingsaktivitet per dag", format: wakaDuration }),
      notes(quality(waka), wakaPartial ? "Aktivitet delvis rapporterad" : "",
        tracked && !projects.complete ? "Ofullständig projektfördelning" : ""),
      projects.entries.length ? distributionRows(projects.entries, wakaDuration, projects.entries.length > 11 ? 3 : 2)
        : empty("Projekttid saknas")));
}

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

function capacity(context, variant) {
  const envelope = source(context, "codexCapacity");
  const data = envelope.data;
  const windows = rows(data?.windows);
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
    const meter = el("div", "ow-quota-meter");
    if (valid(remaining)) {
      const available = el("div", "ow-quota-fill");
      available.style.width = Math.max(0, Math.min(100, remaining)) + "%";
      if (remaining <= 15) available.dataset.tone = "attention";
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

function codex(context, variant) {
  const envelope = source(context, "codexActivity");
  const data = envelope.data;
  const account = data?.account;
  const localDays = datesEndingAt(stockholmDate.format(context.now), 7);
  const accountRows = rows(account?.days).filter(row => typeof row.date === "string").toSorted((left, right) => left.date.localeCompare(right.date));
  const accountDays = datesEndingAt(accountRows.at(-1)?.date, 30);
  const accountValid = daySeries(accountRows, accountDays, row => row.tokens).filter(row => valid(row.y));
  const accountSpan = accountValid.length > 0 ? [accountValid[0].x, accountDays.at(-1)] : [];
  const capture = data?.isComplete === false;
  const distributedCount = value => tokenCount(value, capture);
  const localTokens = barChart([{ tone: "ow-blue", points: daySeries(data?.days, localDays, row => row?.tokens) }],
    localDays, { label: "Lokalt observerade tokens per dag", format: tokenCount });
  const localSessions = barChart([{ tone: "ow-purple", points: daySeries(data?.days, localDays, row => row?.sessions) }],
    localDays, { label: "Lokala sessioner per dag", format: count });
  const accountChart = lineChart([{ tone: "ow-teal", points: daySeries(accountRows, accountDays, row => row?.tokens)
    .filter(point => !accountSpan.length || point.x >= accountSpan[0]) }], {
    dates: accountSpan, label: "Kontots dagliga tokens", low: 0, format: tokenCount, gap: dayMs,
  });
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

function openai(context, variant, presentation = {}) {
  const envelope = source(context, "openAiUsage");
  const data = envelope.data;
  const today = new Date(context.now).toISOString().slice(0, 10);
  const dates = datesEndingAt(today, 30);
  const days = rows(data?.days);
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

const stages = {
  ideate: "Idéarbete", triage: "Triagering", investigate: "Utredning",
  implement: "Implementation", review: "Granskning", reject: "Avslag",
};
const compactStages = { ...stages, investigate: "Utred.", implement: "Impl.", review: "Gransk." };

function agent(context, variant) {
  const queue = source(context, "agentController");
  const history = source(context, "agentHistory");
  const data = history.data;
  const active = rows(data?.active);
  const observed = Date.parse(data?.workObservedAt);
  const workAge = context.now - observed;
  const freshWork = valid(observed) ? workAge >= -5_000 && workAge <= 90_000 : isFresh(history);
  const reliable = context.connected === true && history.availability === "online" && freshWork && Array.isArray(data?.active);
  const idle = reliable && active.length === 0 && data.idleConfirmed === true;
  const working = reliable && active.length > 0;
  const workLabel = working ? count(active.length) + (active.length === 1 ? " verifierad körning" : " verifierade körningar")
    : idle ? "Idle" : "Inget bekräftat arbete";
  const runList = el("ul", "ow-runs");
  const limit = listLimit(active, 8, "körningar över visningsgränsen");
  const dense = limit.visible.length > 4 && variant === "compact";
  if (dense) runList.dataset.dense = "";
  for (const run of limit.visible) {
    const step = field(dense ? compactStages : stages, run.stage, "Okänt steg");
    const project = typeof run.project === "string" ? run.project.split("/").at(-1) : "Okänt projekt";
    const runName = el("div", "ow-run-name", el("span", "", step + " · "), name(project, "Okänt projekt", dense ? 13 : 32));
    runName.setAttribute("aria-label", field(stages, run.stage, "Okänt steg") + " · " + project);
    runList.append(el("li", "", runName, el("strong", "", elapsed(run.startedAt, context.now))));
  }
  const stagesData = queue.data?.stages;
  const throughput = [
    ["Produktiva steg", count(data?.today?.steps, data?.hasCompleteToday === false),
      count(data?.lastSevenDays?.steps, data?.hasCompleteSevenDays === false)],
    ["Verifierade till PR", count(data?.today?.implementations, data?.hasCompleteToday === false),
      count(data?.lastSevenDays?.implementations, data?.hasCompleteSevenDays === false)],
  ];
  return parts("ow-agent ow-" + variant,
    el("div", "ow-work-summary", status(workLabel, working ? "healthy" : "muted")),
    active.length ? el("div", "ow-active-runs", !reliable ? notes("Senast verifierade körningar") : null, runList, limit.more) : null,
    el("div", "ow-queues",
      section("Automatisk kö",
        metrics(metric("Utredning", countText(stagesData?.queued_investigation)), metric("Implementation", countText(stagesData?.queued_implementation)))),
      section("Ägarbeslut",
        metrics(metric("Utredning", countText(stagesData?.awaiting_investigation_decision)),
          metric("Implementation", countText(stagesData?.awaiting_implementation_decision)))),
      metric("Blockerade", countText(queue.data?.blocked), queue.data?.blocked > 0 ? "ow-emph" : "")),
    table(["", "Idag", "7 d"], throughput, "ow-throughput"),
    notes(quality(queue, "Kö"), quality(history, "Historik")));
}

const residentHealth = {
  healthy: ["Frisk", "healthy"], degraded: ["Försämrad", "attention"],
  failed: ["Fel", "error"], disabled: ["Avaktiverad", "muted"],
};
const residentWork = {
  working: ["Arbetar", "healthy"], idle: ["Idle", "muted"], disabled: ["Avaktiverad", "muted"],
};

export function residentHeading(context) {
  const envelope = source(context, "resident");
  const [text, tone] = isFresh(envelope)
    ? field({ ready: ["Igång", "healthy"], degraded: ["Försämrad", "attention"], stopped: ["Stoppad", "error"] },
      envelope.data?.runtimeStatus, ["Okänd", "muted"])
    : [statusText(envelope), "muted"];
  const indicator = el("span", "ow-resident-indicator", tone === "healthy" ? null : text);
  indicator.dataset.tone = tone;
  indicator.setAttribute("aria-label", "Resident runtime · " + text);
  const hasEnabled = rows(envelope.data?.instances).some(instance => instance.enabled === true);
  return el("span", "ow-resident-heading", indicator,
    hasEnabled ? el("span", "ow-resident-period", "Idag / 7 d") : null);
}

function resident(context, variant) {
  const envelope = source(context, "resident");
  const data = envelope.data;
  const instances = rows(data?.instances).filter(instance => instance.enabled === true)
    .toSorted((a, b) => label(a.name).localeCompare(label(b.name), "sv-SE"));
  const limit = listLimit(instances, 8, "aktiverade instanser över visningsgränsen");
  const dense = limit.visible.length > 4;
  const splitColumns = limit.visible.length > 5;
  const format = splitColumns ? value => valid(value) && value >= 10000 ? denseCountFormat.format(value) : count(value) : count;
  const cells = limit.visible.map(instance => {
    const time = Date.parse(instance.lastWakeAt);
    const lastWake = valid(time) ? timeFormat.format(time) : notKnown;
    const wake = el("span", "", dense && valid(time) ? elapsed(instance.lastWakeAt, context.now) : lastWake);
    if (dense) wake.setAttribute("aria-label", "Senaste wake " + lastWake);
    const health = field(residentHealth, instance.health, ["Okänd hälsa", "muted"]);
    const work = field(residentWork, instance.activity, ["Okänt arbete", "muted"]);
    return [name(instance.name, label(instance.id), splitColumns ? 15 : 32),
      el("div", "ow-inst-states", status(...work), status(...health)), wake,
      pair(instance.wakesToday, instance.wakesSevenDays, format), pair(instance.todayTokens, instance.sevenDayTokens, tokenCount)];
  });
  const tables = el("div", "ow-resident-tables");
  if (dense) tables.dataset.dense = "";
  if (splitColumns) tables.dataset.split = "";
  const split = splitColumns ? Math.ceil(cells.length / 2) : cells.length;
  for (let index = 0; index < cells.length; index += split) {
    tables.append(table(["Instans", "Arbete / hälsa", dense ? "Wake" : "Senaste wake", "Wakes", "Tokens"],
      cells.slice(index, index + split), "ow-resident-table"));
  }
  return parts("ow-resident ow-" + variant, cells.length ? tables : empty(data?.enabledCount === 0 ? "Inga aktiverade instanser" : "Instansdata saknas"),
    limit.more);
}

function oddmint(context) {
  const envelope = source(context, "oddmintBusiness");
  const overview = envelope.data?.overview;
  const live = source(context, "oddmint");
  const fallback = envelope.data?.hq;
  const board = envelope.data?.operations;
  const modeId = oddmintMode(envelope.data, live.data);
  const demo = modeId === "demo";
  const current = overview ?? (fallback ? {
    mode: fallback.mode, working: fallback.working, queued: fallback.queued,
    staffCount: Array.isArray(fallback.staff) ? fallback.staff.length : undefined, blocked: board?.blocked,
    ownerDecisions: board?.ownerDecisions, activeInitiatives: board?.activeInitiatives, completedToday: fallback.completedToday,
  } : undefined);
  const mode = field({ manual: "Manuell", assisted: "Assisterad", autonomous: "Autonom", paused: "Pausad", demo: "Demoläge" },
    modeId, "Okänt driftläge");
  const workforce = demo ? notKnown : pair(current?.working, current?.staffCount);
  return parts("ow-oddmint",
    el("div", "ow-work-summary", status(demo ? "Demoläge" : mode, demo || mode === "Pausad" ? "attention" : "muted"),
      notes(quality(envelope))),
    metrics(metric("Arbetar / totalt", workforce), metric("I kö", countText(current?.queued)),
      metric("Blockerade", countText(current?.blocked), current?.blocked > 0 ? "ow-emph" : ""),
      metric("Ägarbeslut", countText(current?.ownerDecisions), current?.ownerDecisions > 0 ? "ow-emph" : ""),
      metric("Aktiva initiativ", countText(current?.activeInitiatives))),
    metrics(metric("Körningar UTC · idag / 7 d", pair(current?.completedToday, current?.completedSevenDays)),
      metric("Intäkter · månad", amounts(current?.monthRevenue)), metric("Kostnader · månad", amounts(current?.monthCosts))));
}

export function serviceStatus(service, dense = false) {
  if (service.running === false) {
    if (service.expected === "running") return ["Oväntat stopp", "error"];
    if (service.expected === "stopped") return [dense ? "Avs. stopp" : "Avsiktligt stopp", "muted"];
    return [dense ? "Stopp · okänt" : "Stopp · okänd avsikt", "muted"];
  }
  if (service.running !== true) return ["Okänd", "muted"];
  if (service.readiness === "ready") return ["Kör · klar", "healthy"];
  if (service.readiness === "unready") return [dense ? "Kör · fel" : "Kör · readiness-fel", "error"];
  if (service.readiness === "notApplicable") return ["Kör · inget prov", "muted"];
  return [dense ? "Kör · prov ?" : "Kör · readiness okänd", "muted"];
}

function bq(context, variant) {
  const envelope = source(context, "services");
  const services = rows(envelope.data?.services).toSorted((a, b) => label(a.name).localeCompare(label(b.name), "sv-SE"));
  const limit = listLimit(services, 20, "tjänster över visningsgränsen");
  const grid = el("ul", "ow-services");
  const dense = services.length > 9;
  if (dense) grid.dataset.dense = "";
  if (services.length > 15) grid.dataset.many = "";
  for (const service of limit.visible) {
    const serviceLabel = status(...serviceStatus(service, dense));
    if (dense) serviceLabel.setAttribute("aria-label", serviceStatus(service)[0]);
    grid.append(el("li", "", name(service.name, "Okänd tjänst", dense ? 15 : 31), serviceLabel));
  }
  return parts("ow-bq ow-" + variant, notes(quality(envelope)),
    services.length ? grid : empty("Tjänstestatistik saknas"), limit.more);
}

export const widgets = { home, workspace, development, capacity, codex, openai, agent, resident, oddmint, bq };
