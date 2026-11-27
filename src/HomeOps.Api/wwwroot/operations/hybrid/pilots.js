import { el, source, isFresh, statusText, num, compact, age, items, metric, pill } from "./ui.js";

const svgNamespace = "http://www.w3.org/2000/svg";
const stockTime = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", hour: "2-digit", minute: "2-digit" });
const stockDateTime = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" });
const decimals = new Intl.NumberFormat("sv-SE", { maximumFractionDigits: 1 });
const precise = new Intl.NumberFormat("sv-SE", { maximumFractionDigits: 2 });
const dayPattern = /^\d{4}-\d{2}-\d{2}$/;
const displayNames = {
  dashboard: "AgentController Dash",
  runner: "AgentController Runner",
  homeops: "HomeOps",
  oddmint: "Oddmint",
  realm: "Realm",
  projectdelve: "ProjectDelve",
  resident: "Resident",
  privatemail: "PrivateMail",
  "privatemail-tunnel": "PrivateMail Tunnel",
};
const strategies = {
  buyAndHold: "Buy & hold",
  lowVolatility: "Low volatility",
  meanReversion: "Mean reversion",
  random: "Random",
  momentum: "Momentum",
  trendFollowing: "Trend following",
};
const paperStates = { active: "", paused: "Pausad", ended: "Avslutad" };
const coverageLabels = {
  latestClosedSessionObserved: "Senaste stängning finns",
  observedMarketData: "Observerad marknadsdata",
  syntheticMarketData: "Syntetisk marknadsdata",
  behindLatestClose: "Senaste stängning saknas",
};

function rows(value) {
  return items(value).filter(row => row && typeof row === "object");
}

function label(value, fallback = "Okänt") {
  return typeof value === "string" && value.trim() ? value : fallback;
}

function named(mapping, value, fallback) {
  return Object.hasOwn(mapping, value) ? mapping[value] : label(value, fallback);
}

function known(value) {
  return Number.isFinite(value);
}

function measure(value, suffix = "", formatter = decimals) {
  return known(value) ? formatter.format(value) + suffix : "—";
}

function percent(value, signed = false, precision = decimals) {
  return known(value) && signed && value > 0 ? "+" + measure(value, " %", precision) : measure(value, " %", precision);
}

function size(bytes, unit = "GiB") {
  if (!known(bytes) || bytes < 0) return "—";
  return unit === "MiB" ? measure(bytes / 2 ** 20, " MiB") : measure(bytes / 2 ** 30, " GiB");
}

function money(value, currency) {
  return known(value) ? compact(value) + " " + label(currency, "valuta okänd") : "—";
}

function span(value, className = "") {
  return el("span", className, value);
}

function info(value) {
  return el("p", "pilot-note", value);
}

function empty(value) {
  return el("p", "pilot-empty", value);
}

function quality(context, envelope, extra = "") {
  const connection = context.connected === false && envelope.data ? "Senaste snapshot" : "";
  const state = isFresh(envelope) ? "" : statusText(envelope);
  const time = (state || connection) && envelope.lastObservationAt ? age(envelope.lastObservationAt, context.now) : "";
  return [connection, state, time, extra].filter(Boolean).join(" · ");
}

function stats(...elements) {
  return el("div", "pilot-metrics", ...elements);
}

function day(value) {
  return dayPattern.test(value ?? "") ? value.slice(5).replace("-", "/") : "—";
}

function normalizedDayRows(value) {
  return rows(value).filter(row => dayPattern.test(row.date ?? ""));
}

function commitBar(value, max, type, title) {
  const bar = el("span", "pilot-commit-bar " + type, span(known(value) ? num(value) : "—", "pilot-bar-value"));
  bar.dataset.missing = String(!known(value));
  if (known(value)) bar.style.setProperty("--fill", (Math.max(0, value) / max * 78).toFixed(2) + "%");
  bar.setAttribute("aria-label", title + " " + (known(value) ? num(value) : "uppgift saknas"));
  return bar;
}

function commitChart(local, published) {
  const localByDay = new Map(normalizedDayRows(local?.days).map(row => [row.date, row.commits]));
  const publishedByDay = new Map(normalizedDayRows(published?.days).map(row => [row.date, row.commits]));
  const dates = [...new Set([...localByDay.keys(), ...publishedByDay.keys()])].sort().slice(-7);
  if (!dates.length) return empty("Ingen commithistorik tillgänglig");
  const counts = dates.flatMap(date => [localByDay.get(date), publishedByDay.get(date)]).filter(known);
  const max = Math.max(1, ...counts);
  const chart = el("figure", "pilot-commit-figure");
  const grid = el("div", "pilot-commit-grid");
  grid.style.setProperty("--days", dates.length);
  for (const date of dates) {
    grid.append(el("div", "pilot-commit-day",
      el("div", "pilot-commit-bars",
        commitBar(localByDay.get(date), max, "local", "Lokalt"),
        commitBar(publishedByDay.get(date), max, "remote", "GitHub")),
      span(day(date), "pilot-axis")));
  }
  chart.append(grid, el("figcaption", "pilot-legends",
    span("Lokalt · nåbara refs", "pilot-key local"),
    span("GitHub · default branches", "pilot-key remote")));
  return chart;
}

function commits(context) {
  const local = source(context, "gitLocal");
  const published = source(context, "gitHub");
  const states = [
    ["Lokalt", quality(context, local, local.data?.historyComplete === false ? "Delvis täckning" : "")],
    ["GitHub", quality(context, published, published.data?.coverage === false ? "Delvis täckning" : "")],
  ];
  const details = states.filter(([, value]) => value).map(([name, value]) => name + " · " + value);
  return {
    meta: details.join(" · ") || "7 kalenderdagar",
    body: el("div", "pilot-flow pilot-commits",
      stats(
        metric("Lokalt idag", num(local.data?.todayCommits)),
        metric("Lokalt 7 d", num(local.data?.sevenDayCommits)),
        metric("GitHub idag", num(published.data?.todayCommits)),
        metric("GitHub 7 d", num(published.data?.sevenDayCommits))),
      commitChart(local.data, published.data)),
  };
}

function table(headers, data, classname = "") {
  const header = el("tr", "");
  for (const title of headers) {
    const cell = el("th", "", title);
    cell.scope = "col";
    header.append(cell);
  }
  const body = el("tbody", "");
  for (const values of data) {
    const row = el("tr", "");
    const [first, ...others] = values;
    const cell = el("th", "", first);
    cell.scope = "row";
    row.append(cell, ...others.map(value => el("td", "", value)));
    body.append(row);
  }
  return el("table", "pilot-table " + classname, el("thead", "", header), body);
}

function firstByTime(values, field) {
  return values.filter(row => Number.isFinite(Date.parse(row[field])))
    .sort((left, right) => Date.parse(right[field]) - Date.parse(left[field]))[0];
}

function delivery(context) {
  const envelope = source(context, "gitHub");
  const data = envelope.data;
  const repositories = rows(data?.repositories);
  const latestRelease = firstByTime(repositories, "latestReleaseAt");
  const latestSuccess = firstByTime(repositories, "latestSuccessfulWorkflowAt");
  const issueRows = repositories
    .filter(row => row.failedWorkflowRunsSevenDays > 0 || row.openPullRequests > 0 || row.longOpenIssues > 0)
    .sort((left, right) => (right.failedWorkflowRunsSevenDays ?? 0) - (left.failedWorkflowRunsSevenDays ?? 0))
    .slice(0, 4);
  return {
    meta: quality(context, envelope, data?.coverage === false ? "Delvis täckning" : "GitHub · 7 dagar"),
    body: data ? el("div", "pilot-flow",
      stats(
        metric("Mergade PR", num(data.mergedPullRequestsSevenDays)),
        metric("CI-fel", num(data.failedWorkflowRunsSevenDays), data.failedWorkflowRunsSevenDays > 0 ? "warn" : undefined),
        metric("Tillgängliga repon", num(data.availableRepositories) + " / " + num(data.trackedRepositories))),
      el("dl", "pilot-facts",
        el("dt", "", "Senaste release"), el("dd", "", latestRelease
          ? label(latestRelease.project, latestRelease.repository) + " · " + label(latestRelease.latestReleaseVersion, stockDateTime.format(Date.parse(latestRelease.latestReleaseAt)))
          : "Ingen observerad"),
        el("dt", "", "Senaste gröna CI"), el("dd", "", latestSuccess
          ? label(latestSuccess.project, latestSuccess.repository) + " · " + stockDateTime.format(Date.parse(latestSuccess.latestSuccessfulWorkflowAt))
          : "Ingen observerad")),
      issueRows.length
        ? table(["Repo", "Öppna PR", "Äldre issues", "CI-fel"], issueRows.map(row => [
          label(row.project, row.repository), num(row.openPullRequests), num(row.longOpenIssues), num(row.failedWorkflowRunsSevenDays),
        ]))
        : null) : empty(statusText(envelope)),
  };
}

function svg(tag, attributes) {
  const node = document.createElementNS(svgNamespace, tag);
  for (const [key, value] of Object.entries(attributes)) node.setAttribute(key, value);
  return node;
}

function linePlot(series, width, height, range, limits, chartLabel) {
  const valid = series.some(run => run.points.some(point => known(point.y) && known(point.x)));
  if (!valid) return null;
  const left = 3;
  const right = width - 3;
  const top = 3;
  const bottom = height - 3;
  const x = value => left + (right - left) * ((value - range[0]) / (range[1] - range[0]));
  const y = value => bottom - (bottom - top) * ((value - limits[0]) / (limits[1] - limits[0]));
  const graph = svg("svg", { viewBox: "0 0 " + width + " " + height, preserveAspectRatio: "none", role: "img", "aria-label": chartLabel });
  for (const line of series) {
    const points = [...line.points].filter(point => known(point.x)).sort((a, b) => a.x - b.x);
    const gap = line.maxGap ?? Infinity;
    const connects = (first, second) => known(first?.y) && known(second?.y) && second.x - first.x <= gap;
    const path = [];
    const marks = [];
    for (const [index, point] of points.entries()) {
      if (!known(point.y)) continue;
      const prior = points[index - 1];
      const next = points[index + 1];
      const endsGap = connects(prior, point);
      const coordinates = [x(point.x), y(point.y)];
      path.push((endsGap ? "L" : "M") + coordinates.map(value => value.toFixed(2)).join(" "));
      if (!endsGap && !connects(point, next)) {
        marks.push(svg("circle", { cx: coordinates[0], cy: coordinates[1], r: 2.5, class: "pilot-chart-dot " + line.tone }));
      }
    }
    if (path.length) {
      graph.append(svg("path", { d: path.join(" "), class: "pilot-chart-line " + line.tone, "vector-effect": "non-scaling-stroke" }), ...marks);
    }
  }
  return graph;
}

function equitySpark(row) {
  const samples = rows(row.equityHistory)
    .filter(sample => dayPattern.test(sample.session ?? ""))
    .map(sample => ({ x: Date.parse(sample.session), y: sample.virtualEquity }));
  const values = samples.map(sample => sample.y).filter(known);
  if (!values.length) return span("Saknas", "pilot-axis");
  if (values.length === 1) return span("1 värdering", "pilot-axis");
  const dates = samples.map(sample => sample.x).filter(known);
  const start = Math.min(...dates);
  const end = Math.max(...dates);
  const lower = Math.min(...values);
  const upper = Math.max(...values);
  return linePlot(
    [{ points: samples, tone: "remote", maxGap: 4 * 86400000 }],
    112, 24, [start, Math.max(start + 1, end)], [lower === upper ? lower - Math.max(1, Math.abs(lower) * 0.0001) : lower, upper],
    "Virtuellt eget kapital, " + num(values.length) + " värderingar i " + label(row.currency, "okänd valuta"));
}

function paper(context) {
  const envelope = source(context, "oddmintBusiness");
  const quant = envelope.data?.quant;
  const experiments = rows(quant?.paperTrading);
  const limit = 7;
  const visible = experiments.slice(0, limit);
  return {
    meta: quality(context, envelope, quant?.paused === true ? "Pausad" : "Paper trading"),
    body: quant ? el("div", "pilot-flow",
      stats(
        metric("Öppna experiment", num(quant.activeExperiments)),
        metric("Pausade", num(quant.pausedExperiments)),
        metric("Avslutade", num(quant.endedExperiments))),
      el("h3", "pilot-subtitle", "Virtuellt kapital per experiment"),
      visible.length ? table(["Strategi", "Slutvärde", "Avk.", "Drawdown", "Värderingar"], visible.map(row => [
        el("span", "pilot-stack",
          span(named(strategies, row.strategyCategory), "pilot-ellipsis"),
          span([label(row.market, ""), label(row.lastValuationSession, ""), named(paperStates, row.status, ""), row.lastValuationRetrospective === true ? "Retrospektiv" : ""]
            .filter(Boolean).join(" · "), "pilot-axis pilot-ellipsis")),
        money(row.virtualCloseEquity, row.currency),
        span(percent(row.returnPercent, true, precise), row.returnPercent > 0 ? "pilot-positive" : row.returnPercent < 0 ? "pilot-negative" : ""),
        percent(row.maximumDrawdownPercent, false, precise),
        equitySpark(row),
      ]), "pilot-paper-table") : empty("Inga experiment i projektionen"),
      experiments.length > limit ? info("+" + num(experiments.length - limit) + " experiment i API:t") : null,
      info("Avkastning och drawdown gäller varje simulerat experiment. Trendlinjer har individuell skala och följer sparade stängningsvärden."))
      : empty(statusText(envelope)),
  };
}
function marketRows(quant) {
  const data = quant?.marketData;
  const observations = rows(data?.dailyObservations);
  const recentByMarket = new Map();
  for (const entry of rows(data?.latestCollections)) {
    if (entry.phase !== "regular" || typeof entry.market !== "string") continue;
    const previous = recentByMarket.get(entry.market);
    if (!previous || Date.parse(entry.attemptAt) > Date.parse(previous.attemptAt)) recentByMarket.set(entry.market, entry);
  }
  const keys = [...new Set([...observations.map(row => row.market), ...recentByMarket.keys()])];
  return keys.flatMap(key => {
    const matching = observations.filter(row => row.market === key);
    const collection = recentByMarket.get(key);
    if (matching.length) return matching.map(observation => [
      label(key),
      num(observation.observedSymbolsSevenCalendarDays),
      label(observation.latestSession, "—"),
      span(named(coverageLabels, observation.status, "Täckning okänd"), observation.status === "latestClosedSessionObserved" ? "pilot-positive" : "pilot-muted"),
    ]);
    return [[label(key), "—", "—", collection?.status === "noNewData" ? "Inga nya data" : "Ingen observerad täckning"]];
  });
}

function quant(context) {
  const envelope = source(context, "oddmintBusiness");
  const data = envelope.data?.quant;
  const market = marketRows(data);
  const periodLimit = 5;
  const periods = rows(data?.historicalBacktests).filter(row => row.period === 2);
  return {
    meta: quality(context, envelope, data?.enabled === false ? "Avaktiverad" : "Historisk simulering"),
    body: data ? el("div", "pilot-flow",
      stats(
        metric("Backtests klara", num(data.completedBacktests)),
        metric("I kö", num(data.backtestCounts?.queued)),
        metric("Kör", num(data.backtestCounts?.running)),
        metric("Fel", num(data.backtestCounts?.failed))),
      el("h3", "pilot-subtitle", "Marknadsdata"),
      market.length ? table(["Marknad", "Symboler 7 d", "Session", "Täckning"], market.slice(0, 3), "pilot-market-table")
        : empty("Ingen verifierad marknadstäckning"),
      market.length > 3 ? info("+" + num(market.length - 3) + " marknadsrader i API:t") : null,
      el("h3", "pilot-subtitle", "Senaste backtests · period 2"),
      periods.length ? table(["Strategi", "T.o.m.", "Avk.", "Drawdown"], periods.slice(0, periodLimit).map(row => [
        el("span", "pilot-stack", span(named(strategies, row.strategyCategory), "pilot-ellipsis"),
          span(named(coverageLabels, row.marketDataProvenance, "Proveniens okänd"), "pilot-axis pilot-ellipsis")),
        label(row.through, "—"),
        span(percent(row.returnPercent, true, precise), row.returnPercent > 0 ? "pilot-positive" : row.returnPercent < 0 ? "pilot-negative" : ""),
        percent(row.maximumDrawdownPercent, false, precise),
      ]), "pilot-backtest-table") : empty("Inga jämförbara periodresultat"),
      periods.length > periodLimit ? info("+" + num(periods.length - periodLimit) + " periodresultat i API:t") : null)
      : empty(statusText(envelope)),
  };
}

function hostPlot(data) {
  const cpu = rows(data.cpuHistory).map(row => ({ x: Date.parse(row.timestamp), y: row.value }));
  const memory = rows(data.memoryHistory).map(row => ({ x: Date.parse(row.timestamp), y: row.value }));
  const knownTimes = [...cpu, ...memory].map(point => point.x).filter(known);
  if (!knownTimes.length) return empty("Ingen resursserie tillgänglig");
  const end = Math.max(...knownTimes);
  const start = Math.min(end - 1000, ...knownTimes);
  const lineMaxGap = 45000;
  const plot = linePlot([
    { points: cpu, tone: "local", maxGap: lineMaxGap },
    { points: memory, tone: "remote", maxGap: lineMaxGap },
  ], 300, 100, [start, end], [0, 100], "CPU och fysiskt minne per prov, fast skala 0 till 100 procent");
  if (!plot) return empty("Ingen resursserie tillgänglig");
  return el("figure", "pilot-host-figure",
    el("div", "pilot-host-grid", el("div", "pilot-vertical-axis", span("100 %"), span("50"), span("0")),
      el("div", "pilot-host-plot", plot)),
    el("div", "pilot-time-axis", span(stockTime.format(start)), span(stockTime.format(end))),
    el("figcaption", "pilot-legends", span("CPU", "pilot-key local"), span("Fysiskt RAM", "pilot-key remote")));
}

function diskSummary(data) {
  const values = rows(data.disks).slice(0, 4);
  if (!values.length) return null;
  return el("div", "pilot-disks", ...values.map(disk => {
    const valid = known(disk.freeBytes) && known(disk.totalBytes) && disk.totalBytes > 0 && disk.freeBytes >= 0;
    const free = valid ? disk.freeBytes / disk.totalBytes * 100 : null;
    const unit = valid && disk.totalBytes >= 2 ** 40 ? "TiB" : "GiB";
    const freeLabel = valid ? measure(disk.freeBytes / (unit === "TiB" ? 2 ** 40 : 2 ** 30)) : "—";
    const totalLabel = valid ? measure(disk.totalBytes / (unit === "TiB" ? 2 ** 40 : 2 ** 30), " " + unit) : "—";
    const meter = el("span", "pilot-disk-meter");
    if (valid) meter.style.setProperty("--free", Math.max(0, Math.min(100, free)).toFixed(2) + "%");
    return el("div", "pilot-disk",
      el("strong", "", label(disk.name, "Disk")), el("span", "pilot-ellipsis", freeLabel + " / " + totalLabel + " ledigt"), meter);
  }));
}

function resources(context) {
  const envelope = source(context, "windows");
  const data = envelope.data;
  const processes = rows(data?.processGroups);
  const displayed = processes.slice(0, 8);
  return {
    meta: quality(context, envelope, "Windows"),
    body: data ? el("div", "pilot-flow",
      hostPlot(data),
      diskSummary(data),
      el("h3", "pilot-subtitle", "Belastning per verifierat tjänsteträd"),
      displayed.length ? table(["Tjänst", "Processer", "CPU", "Privat minne"], displayed.map(row => [
        el("span", "pilot-ellipsis", named(displayNames, row.service, "Okänd tjänst")),
        num(row.observedProcesses),
        percent(row.cpuPercent, false, precise),
        size(row.privateBytes, "MiB"),
      ]), "pilot-process-table") : empty("Inga verifierade processträd"),
      processes.length > 8 || data.serviceRootsKnown === false || displayed.some(row => row.complete === false)
        ? info([data.serviceRootsKnown === false || displayed.some(row => row.complete === false) ? "Delvis processtäckning" : "",
          processes.length > 8 ? num(processes.length - 8) + " ytterligare tjänster" : ""].filter(Boolean).join(" · "))
        : null) : empty(statusText(envelope)),
  };
}

function duration(seconds) {
  if (!known(seconds) || seconds < 0) return "—";
  const minutes = Math.floor(seconds / 60);
  const days = Math.floor(minutes / 1440);
  const hours = Math.floor(minutes / 60) % 24;
  if (days) return num(days) + " d " + num(hours) + " h";
  if (hours) return num(hours) + " h " + num(minutes % 60) + " m";
  return num(minutes) + " m";
}

function serviceState(row) {
  if (row.running === false && row.expected === "running") return ["offline", "Oväntat stopp"];
  if (row.running === false && row.expected === "stopped") return ["disabled", "Avsiktligt stoppad"];
  if (row.running === false) return ["unknown", "Stoppad · avsikt okänd"];
  if (row.running !== true) return ["unknown", "Process okänd"];
  if (row.readiness === "ready") return ["ready", "Klar"];
  if (row.readiness === "unready") return ["offline", "Kör · svarar ej"];
  if (row.readiness === "notApplicable") return ["idle", "Kör · utan prov"];
  return ["unknown", "Kör · prov okänt"];
}

function services(context) {
  const envelope = source(context, "services");
  const data = envelope.data;
  const registered = rows(data?.services);
  const limit = 12;
  const priority = { offline: 0, unknown: 1, idle: 2, ready: 3, disabled: 4 };
  const tones = { offline: 'bad', unknown: 'warn', idle: 'muted', ready: 'good', disabled: 'muted' };
  const observed = registered.filter(row => typeof row.running === "boolean");
  const running = observed.filter(row => row.running === true).length;
  const ready = registered.filter(row => row.running === true && row.readiness === "ready").length;
  const sorted = [...registered].sort((left, right) => priority[serviceState(left)[0]] - priority[serviceState(right)[0]]);
  const management = { managed: "Hanterad", unmanaged: "Ohanterad", orphaned: "Föräldralös" };
  return {
    meta: quality(context, envelope, data && observed.length < registered.length ? "Delvis observerad" : "Registry · readiness"),
    body: data && Array.isArray(data.services) ? el("div", "pilot-flow",
      stats(
        metric("Bekräftat kör", observed.length || !registered.length ? num(running) : "—"),
        metric("Readiness klar", observed.length || !registered.length ? num(ready) : "—"),
        metric("Registrerade", num(registered.length))),
      sorted.length ? table(["Tjänst", "Läge", "Drifttid"], sorted.slice(0, limit).map(row => {
        const [tone, state] = serviceState(row);
        return [
          el("span", "pilot-stack",
            span(named(displayNames, row.name, "Okänd tjänst"), "pilot-ellipsis"),
            Object.hasOwn(management, row.management) ? span(management[row.management], "pilot-axis") : null),
          pill(state, tones[tone]),
          duration(row.running === true ? row.uptimeSeconds : null),
        ];
      }), "pilot-service-table") : empty("Inga registrerade tjänster"),
      sorted.length > limit ? info("+" + num(sorted.length - limit) + " tjänster i API:t") : null)
      : empty(statusText(envelope)),
  };
}

export const pilotWidgets = {
  commits: { title: "Commitaktivitet", render: commits },
  delivery: { title: "GitHub · PR & CI", render: delivery },
  paper: { title: "Paper trading", render: paper },
  quant: { title: "Backtests & täckning", render: quant },
  resources: { title: "Värdens resurser", render: resources },
  services: { title: "BQ Services", render: services },
};
