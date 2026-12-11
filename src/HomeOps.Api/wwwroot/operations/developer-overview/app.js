import { el, num } from "../hybrid/ui.js";
import { mountContextualPanels } from "./contextual.js";
import { quotaCountdown, quotaMeter, quotaReference, quotaTone, quotaWindowChart } from "../overview/widgets-ai.js";
import { claudeQuotaView, visibleClaudeModelWindows } from "../overview/widgets-capacity-c2.js";
import { linePlot } from "../overview/widgets-charts.js";
import { count, money, notKnown, rows, tokenCount, valid, wakaDuration } from "../overview/widgets-ui.js";

const overviewPath = "/api/operations/developer-overview";
const claudePath = "/api/operations/claude-capacity";
const clockFormat = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", timeStyle: "medium" });
// SMHI SNOW1gv1 symbol_code, ordered from 1 through 27.
const cloud = "M6.5 15a3.5 3.5 0 1 1 0-7h.6a5.5 5.5 0 0 1 10.5 1h.9a3 3 0 0 1 0 6Z";
const showerCloud = "M7 14a3 3 0 0 1-.7-5.9 5 5 0 0 1 9.5.4 2.8 2.8 0 0 1-1 5.5Z";
const rainCloud = "M6.5 14a3.5 3.5 0 1 1 0-7h.6a5.5 5.5 0 0 1 10.5 1h.9a3 3 0 0 1 0 6Z";
const backCloud = "M15 5a4.5 4.5 0 0 1 7 3.5";
const rain = "M12 17l-2 4";
const rainPair = "M9 17l-2 4m9-4-2 4";
const rainHeavy = "M7 17l-2 4m8-4-2 4m8-4-2 4";
const snow = "M12 17v4m-2-3 4 2m0-2-4 2";
const snowPair = "M8 17v4m-2-3 4 2m0-2-4 2m10-3v4m-2-3 4 2m0-2-4 2";
const snowHeavy = "M7 16v3m-1.5-2.3 3 1.6m0-1.6-3 1.6M12 19v3m-1.5-2.3 3 1.6m0-1.6-3 1.6M17 16v3m-1.5-2.3 3 1.6m0-1.6-3 1.6";
const sleet = "M9 17l-2 4m9-4v4m-2-3 4 2m0-2-4 2";
const sleetPair = sleet + "M13 18l-1 3";
const sleetHeavy = "M7 17l-2 4m15-4-2 4m-6-4v4m-2-3 4 2m0-2-4 2";
const lightning = "M13 14l-4 5h4l-2 3";
const weatherSymbols = [
  ["Clear", "M12 2v2m0 16v2M2 12h2m16 0h2M5 5l1.5 1.5m11 11L19 19M5 19l1.5-1.5m11-11L19 5M12 7a5 5 0 1 1 0 10 5 5 0 0 1 0-10Z"],
  ["Mostly clear", "M9 2v2M2 9h2m0-5 1.5 1.5m7 0L14 4M7 13a4.5 4.5 0 1 1 6-5M10 19a3 3 0 0 1-.4-6 4 4 0 0 1 7.7.4 2.8 2.8 0 1 1 1 5.6Z"],
  ["Variable cloudiness", "M6 2v2M2 6h2m5-3 1 1M3 9a4 4 0 0 1 6-3" + cloud + "M8 19h9"],
  ["Partly cloudy", "M5 3v2M2 6h2M3 10a3.5 3.5 0 0 1 5.5-4" + cloud],
  ["Cloudy", cloud + backCloud],
  ["Overcast", cloud + backCloud + "M5 19h13"],
  ["Fog", cloud + "M4 18h16M7 21h10"],
  ["Light rain showers", showerCloud + rain],
  ["Rain showers", showerCloud + rainPair],
  ["Heavy rain showers", showerCloud + rainHeavy],
  ["Thunderstorm", showerCloud + lightning + "M17 17l-2 4"],
  ["Light sleet showers", showerCloud + sleet],
  ["Sleet showers", showerCloud + sleetPair],
  ["Heavy sleet showers", showerCloud + sleetHeavy],
  ["Light snow showers", showerCloud + snow],
  ["Snow showers", showerCloud + snowPair],
  ["Heavy snow showers", showerCloud + snowHeavy],
  ["Light rain", rainCloud + rain],
  ["Rain", rainCloud + rainPair],
  ["Heavy rain", rainCloud + rainHeavy],
  ["Thunder", rainCloud + lightning],
  ["Light sleet", rainCloud + sleet],
  ["Sleet", rainCloud + sleetPair],
  ["Heavy sleet", rainCloud + sleetHeavy],
  ["Light snow", rainCloud + snow],
  ["Snow", rainCloud + snowPair],
  ["Heavy snow", rainCloud + snowHeavy],
];
const unavailableWeather = ["Weather unavailable", "M6 12h12"];

export function renderWeatherSymbol(element, code) {
  const symbol = Number.isInteger(code) ? weatherSymbols[code - 1] : undefined;
  const [label, path] = symbol ?? unavailableWeather;
  element.querySelector("path").setAttribute("d", path);
  element.setAttribute("aria-label", label);
  if (symbol) element.dataset.weatherCode = String(code);
  else delete element.dataset.weatherCode;
}
const capacityPanelIds = ["codex-capacity", "claude-short", "claude-long", "claude-fable"];
const spentPeriods = [["7 days", "lastSevenDays"], ["30 days", "lastThirtyDays"], ["Month", "monthToDate"]];
const fresh = value => value !== "stale";
const record = value => value !== null && typeof value === "object" && !Array.isArray(value);
const validCurrency = value => typeof value === "string" && /^[A-Z]{3}$/.test(value);
const percent = value => valid(value) && value >= 0 && value <= 100;
const emptyCycle = { points: [], reference: [], dates: [], marker: null };
const activitySources = ["codex", "wakaTime", "localCommits", "githubCommits"];

export function isOverview(payload) {
  return valid(Date.parse(payload?.serverTime)) && record(payload.status) && record(payload.activity) &&
    record(payload.openAi) && Array.isArray(payload.openAi.days) && payload.openAi.days.length === 30 &&
    activitySources.every(key => Array.isArray(payload.activity[key]?.days) && payload.activity[key].days.length === 14);
}

export function capacitySummary(envelope, window, now) {
  const reset = Date.parse(window?.resetsAt);
  const expired = window?.status === "expired" || valid(reset) && reset <= now;
  const paused = ["inactive", "unavailable"].includes(window?.status) ||
    ["disabled", "notConfigured"].includes(envelope?.status);
  const remaining = expired || paused ? null : percent(window?.remainingPercent) ? window.remainingPercent :
    percent(window?.usedPercent) ? 100 - window.usedPercent : null;
  const state = envelope?.status === "offline" || envelope?.availability === "offline" ? "Offline"
    : envelope?.status === "stale" || envelope?.freshness === "stale" ? "Stale"
    : envelope?.status === "disabled" ? "Disabled"
    : envelope?.status === "notConfigured" ? "Not configured"
    : expired ? "Expired" : window?.status === "inactive" ? "Inactive"
    : !valid(remaining) ? "Unavailable" : !valid(reset) || window?.status === "reported" ? "Partial" : "";
  return { remaining, reset: !expired && !paused && valid(reset) ? reset : null, state };
}

function renderCapacity(panel, envelope, window, now, provider) {
  const { remaining, reset, state } = capacitySummary(envelope, window, now);
  const data = envelope?.data;
  const observed = envelope?.lastObservationAt;
  const view = !window ? emptyCycle : provider === "claude" ? claudeQuotaView(window, data.history, observed, now)
    : quotaWindowChart(window, data.history, observed, now, data.source === "appServer", true);
  const reference = view.reference.length ? quotaReference(window, new Date(now).toISOString(), now) : null;
  const observationPace = view.reference.length ? quotaReference(window, observed, now) : null;
  const tone = quotaTone(remaining, observationPace);
  const reading = el("strong", "capacity-percent", valid(remaining) ? num(remaining) + "%" : notKnown);
  reading.dataset.tone = tone;
  const resetDuration = el("span", "capacity-reset", valid(reset) ? quotaCountdown((reset - now) / 1000) : notKnown);
  resetDuration.dataset.known = String(valid(reset));
  resetDuration.setAttribute("aria-label", valid(reset) ? "Reset in " + resetDuration.textContent : "Reset time unavailable");
  const title = panel.querySelector("h2").textContent;
  const graph = view.dates.length ? linePlot([
    { points: view.reference, tone: "ow-quota-pace" },
    { points: view.points, tone: "ow-teal", contiguous: (a, b) => Number.isInteger(a.segment) && a.segment === b.segment },
  ], {
    label: title + " · Remaining capacity" + (view.reference.length ? " and even pace" : ""),
    minimum: 0, maximum: 100, range: view.dates, marker: view.marker, height: 224,
  }) : null;
  const plot = el("figure", "capacity-plot", graph,
    view.points.length === 0 && el("p", "plot-missing", "History unavailable"));
  panel.querySelector(".quality").textContent = state;
  panel.querySelector(".capacity-body").replaceChildren(el("div", "capacity-values", reading, resetDuration),
    quotaMeter(remaining, reference, tone), plot);
}

function updateReset(panel, envelope, window, now) {
  const duration = panel.querySelector(".capacity-reset");
  if (!duration) return;
  const { reset } = capacitySummary(envelope, window, now);
  if (duration.dataset.known !== String(valid(reset))) {
    renderCapacity(panel, envelope, window, now, panel.id === "codex-capacity" ? "codex" : "claude");
  } else if (valid(reset)) {
    const text = quotaCountdown((reset - now) / 1000);
    if (text !== duration.textContent) {
      duration.textContent = text;
      duration.setAttribute("aria-label", "Reset in " + text);
    }
  }
}

function valuePair(today, total, format, description) {
  const first = el("span", "pair-today", format(today));
  const last = el("span", "pair-total", format(total));
  const separator = el("span", "pair-separator", "/");
  first.dataset.known = String(valid(today));
  last.dataset.known = String(valid(total));
  separator.setAttribute("aria-hidden", "true");
  const pair = el("strong", "pair", first, separator, last);
  pair.setAttribute("aria-label", `${description}: ${format(today)} today, ${format(total)} last 14 days`);
  return pair;
}

export function barScale(values) {
  const known = values.filter(valid);
  const minimum = Math.min(0, ...known);
  const maximum = Math.max(0, ...known);
  const span = maximum - minimum;
  return { span, baseline: minimum < 0 ? -minimum / span * 100 : 0, known: known.length > 0 };
}

function bars(days, series, label, missing) {
  const scale = barScale(series.flatMap(line => line.values.map(day => day?.value)));
  const baseline = el("div", "bar-baseline");
  const groups = days.map((date, index) => {
    const day = el("div", "bar-day", ...series.map(line => {
      const { value, incomplete } = line.values[index] ?? {};
      const bar = el("span", "bar " + line.tone);
      bar.dataset.kind = !valid(value) ? "unknown" : value === 0 ? "zero" : "value";
      const height = valid(value) && scale.span ? Math.abs(value) / scale.span * 100 : 0;
      if (value < 0) bar.dataset.negative = "true";
      if (incomplete) bar.dataset.incomplete = "true";
      if (bar.dataset.kind === "value") bar.style.height = height + "%";
      const bottom = scale.baseline - (value < 0 ? height : 0);
      bar.style.bottom = bottom >= 100 ? "calc(100% - 4px)" : bottom + "%";
      const slot = el("span", "bar-slot", bar);
      slot.title = `${date} · ${line.name ? line.name + " · " : ""}${valid(value) ? line.format(value) : "Unreported"}` +
        (incomplete && valid(value) ? " · Partial" : "");
      return slot;
    }));
    if (series.length > 1) day.dataset.grouped = "";
    return day;
  });
  const chart = el("figure", "bars", baseline, ...groups, !scale.known && el("p", "plot-missing", missing));
  chart.style.setProperty("--baseline", scale.baseline + "%");
  chart.dataset.empty = String(!scale.known);
  chart.setAttribute("role", "img");
  chart.setAttribute("aria-label", label + (!scale.known ? " · " + missing : ""));
  return chart;
}

function activityLine(data, tone, name, format) {
  return { tone, name, format, values: rows(data?.days) };
}

function activityQuality(data, online) {
  return online === false || data?.freshness === "stale" ? "Stale" : "";
}

function renderActivity(panel, data, name, format, tone, online) {
  panel.querySelector(".quality").textContent = activityQuality(data, online);
  panel.querySelector(".summary").replaceChildren(valuePair(data?.today, data?.total, format, name));
  const line = activityLine(data, tone, "", format);
  panel.querySelector(".chart").replaceChildren(bars(line.values.map(day => day.date), [line], name + " per day over 14 days",
    "History unavailable"));
}

function renderCommits(panel, local, github, online) {
  const commits = [[local, "Local", "ow-blue"], [github, "GitHub", "ow-teal"]];
  const freshness = activityQuality(local, online) || activityQuality(github, online);
  const partial = rows(local?.days).some(day => day.incomplete);
  panel.querySelector(".quality").textContent = [freshness, partial ? "Partial" : ""].filter(Boolean).join(" · ");
  panel.querySelector(".summary").replaceChildren(...commits.map(([data, label, tone]) =>
    el("div", "summary-group " + tone,
      el("span", "summary-label", label), valuePair(data?.today, data?.total, count, label + " commits"))));
  const values = commits.map(([data, label, tone]) => activityLine(data, tone, label, count));
  const dates = rows(local?.days ?? github?.days).map(day => day.date);
  panel.querySelector(".chart").replaceChildren(bars(dates, values, "Local and GitHub daily commits over 14 days",
    "History unavailable"));
}

export function costCurrency(data) {
  const amounts = [...spentPeriods.flatMap(([, key]) => rows(data?.[key])), ...rows(data?.days).flatMap(day => rows(day.amounts))];
  const currencies = amounts.map(value => value.currency).filter(validCurrency);
  return currencies.includes("USD") ? "USD" : currencies.sort()[0] ?? null;
}

export function reportedCost(amounts, currency, complete) {
  if (!Array.isArray(amounts)) return null;
  const reported = amounts.filter(item => item.currency === currency && valid(item.amount));
  return reported.length ? reported.reduce((sum, item) => sum + item.amount, 0) : complete ? 0 : null;
}

function costValue(value, currency) {
  const amount = !valid(value) ? notKnown : !currency ? num(value) : money(value, currency).replace(/\s+[A-Z]{3}$/, "");
  const node = el("strong", "cost-value", amount);
  if (amount.length >= 7) node.dataset.long = "";
  node.dataset.known = String(valid(value));
  return node;
}

function renderOpenAi(panel, data, online) {
  const currency = costCurrency(data);
  const coverage = data?.coverage;
  const partial = record(coverage) && spentPeriods.some(([, key]) => coverage[key] === false);
  panel.querySelector(".quality").textContent = [activityQuality(data, online), partial ? "Partial" : ""].filter(Boolean).join(" · ");
  panel.querySelector(".summary").replaceChildren(...spentPeriods.map(([label, key]) => {
    const incomplete = coverage?.[key] === false;
    const labelNode = el("span", "summary-label cost-label", label, incomplete && el("sup", "partial-mark", "*"),
      currency && el("small", "cost-currency", " " + currency));
    if (incomplete) labelNode.setAttribute("aria-label", label + " · Partial reporting (UTC)");
    const complete = coverage?.[key] ?? Array.isArray(data?.[key]);
    return el("div", "summary-group", labelNode, costValue(reportedCost(data?.[key], currency, complete), currency));
  }));
  const days = rows(data?.days);
  const values = days.map(day => ({ value: reportedCost(day.amounts, currency, day.complete ?? Array.isArray(day.amounts)),
    incomplete: day.complete === false }));
  panel.querySelector(".chart").replaceChildren(bars(days.map(day => day.date), [{ tone: "ow-blue", name: "",
    format: value => currency ? money(value, currency) : num(value), values }],
  (currency ? currency + " " : "") + "daily API cost over 30 days UTC", "Cost history unavailable"));
}

function staleEnvelope(envelope, connected) {
  if (!envelope || connected !== false || ["disabled", "notConfigured"].includes(envelope.status)) return envelope;
  return { ...envelope, status: "offline", availability: "offline", freshness: envelope.data ? "stale" : "unknown" };
}

const codexMonitorMetrics = [
  ["activeSessions", "codex-monitor-sessions", "Active Codex sessions"],
  ["activeAgents", "codex-monitor-agents", "Active Codex subagents"],
  ["inputSessions", "codex-monitor-input", "Codex sessions awaiting user input or approval"],
];

export function codexMonitorCounts(summary, now) {
  const expiry = Date.parse(summary?.freshUntil);
  const stale = valid(expiry) && expiry <= now;
  const coverage = !valid(expiry) || stale ? "unknown" : summary?.coverage;
  const partial = coverage === "partial";
  const values = codexMonitorMetrics.map(([key]) => {
    const value = summary?.[key];
    return Number.isSafeInteger(value) && (partial ? value > 0 : coverage === "observedScope" && value >= 0)
      ? value : null;
  });
  return { values, partial, stale };
}

function renderCodexMonitor(summary, now) {
  const { values, partial, stale } = codexMonitorCounts(summary, now);
  for (const [index, [, id, label]] of codexMonitorMetrics.entries()) {
    const metric = document.getElementById(id);
    const value = values[index];
    const state = value === null ? "unknown" : value === 0 ? "zero" : "active";
    const coverage = partial ? "partial" : "";
    const text = value === null ? notKnown : value > 9999 ? "9999+" : String(value);
    const qualifier = partial ? " · Partial coverage" : stale ? " · Stale telemetry" : "";
    const aria = label + ": " + (value === null ? "unavailable" : value) + qualifier;
    if (metric.dataset.state !== state) metric.dataset.state = state;
    if (metric.dataset.coverage !== coverage) metric.dataset.coverage = coverage;
    const wide = String(value >= 1000);
    if (metric.dataset.wide !== wide) metric.dataset.wide = wide;
    const quantity = metric.querySelector("strong");
    if (quantity.textContent !== text) quantity.textContent = text;
    if (metric.getAttribute("aria-label") !== aria) {
      metric.setAttribute("aria-label", aria);
      metric.title = aria;
    }
    if (id === "codex-monitor-input") {
      const visible = value > 0;
      if (metric.dataset.visible !== String(visible)) {
        metric.dataset.visible = String(visible);
        metric.setAttribute("aria-hidden", String(!visible));
      }
    }
  }
}

function renderReadings(status, connected) {
  for (const [id, value, freshness] of [["indoor", status?.indoorTemperature, status?.indoorFreshness],
    ["outdoor", status?.outdoorTemperature, status?.outdoorFreshness]]) {
    const reading = document.getElementById(id);
    const state = valid(value) && (connected === false || !fresh(freshness)) ? "stale" : valid(value) ? "fresh" : "unknown";
    reading.dataset.freshness = state;
    reading.querySelector("strong").textContent = valid(value) ? num(value) + "°" : notKnown;
    reading.setAttribute("aria-label", `${id} temperature: ${valid(value) ? num(value) + " degrees Celsius" : "unavailable"}` +
      (state === "stale" ? " · Last known" : ""));
  }
  renderWeatherSymbol(document.getElementById("weather-symbol"), status?.weatherSymbol);
  const connection = document.getElementById("connection");
  connection.dataset.connection = connected === true ? "online" : connected === false ? "offline" : "waiting";
  connection.setAttribute("aria-label", connected === true ? "HomeOps connected" : connected === false ? "HomeOps offline" : "Connecting to HomeOps");
}

const minorFormats = new Map();
function currencyMinor(value, currency) {
  if (!Number.isSafeInteger(value) || value < 0 || !validCurrency(currency)) return notKnown;
  if (!minorFormats.has(currency)) minorFormats.set(currency, new Intl.NumberFormat("sv-SE", { style: "currency", currency }));
  const format = minorFormats.get(currency);
  return format.format(value / (10 ** format.resolvedOptions().maximumFractionDigits));
}

function renderCredits(codex, claude) {
  const credits = codex?.data?.credits;
  const extra = claude?.data?.extraUsage;
  const balance = credits?.unlimited === true ? "Unlimited" : num(credits?.balance);
  const usage = !extra ? notKnown : extra.isEnabled === false ? "Disabled"
    : `${currencyMinor(extra.usedMinorUnits, extra.currency)} / ${currencyMinor(extra.limitMinorUnits, extra.currency)}`;
  for (const [id, value, envelope] of [["codex-credits", balance, codex],
    ["codex-reset-credits", tokenCount(codex?.data?.resetCreditsAvailable), codex], ["claude-extra", usage, claude]]) {
    const node = document.getElementById(id);
    node.textContent = value;
    node.dataset.stale = String(!fresh(envelope?.freshness) || envelope?.status === "offline");
  }
}

function pollFeed(url, validate, onChange) {
  let state = { payload: null, connected: null };
  let active;
  let timer;
  let stopped = false;
  async function poll() {
    if (stopped || active) return;
    active = new AbortController();
    const timeout = setTimeout(() => active.abort(), 8_000);
    try {
      const response = await fetch(url, { cache: "no-store", signal: active.signal });
      if ([401, 403, 404].includes(response.status)) state = { payload: null, connected: false };
      else if (!response.ok) state = { ...state, connected: false };
      else {
        const payload = await response.json();
        if (!validate(payload)) throw new Error("Invalid display feed");
        state = { payload, connected: true };
      }
    } catch {
      state = { ...state, connected: false };
    } finally {
      clearTimeout(timeout);
      active = undefined;
    }
    if (stopped) return;
    timer = setTimeout(poll, 10_000);
    onChange(state);
  }
  return { start: poll, stop() { stopped = true; clearTimeout(timer); active?.abort(); } };
}

function run(board) {
  const clock = document.getElementById("clock");
  const fablePanel = document.getElementById("claude-fable");
  let overview = null;
  let claude = null;
  let connected = null;
  let claudeConnected = null;
  let offset = 0;
  let capacities = [];
  const updateContextualPanels = mountContextualPanels(board);

  function drawPanel(id, render) {
    const panel = document.getElementById(id);
    try {
      render(panel);
      delete panel.dataset.failed;
    } catch {
      panel.dataset.failed = "true";
      panel.querySelector(".quality").textContent = "Unavailable";
    }
  }

  function drawCapacity() {
    const now = Date.now() + offset;
    const codex = staleEnvelope(overview?.codexCapacity, connected);
    const claudeEnvelope = staleEnvelope(claude?.source, claudeConnected);
    const weeklyCodex = rows(codex?.data?.windows).find(window => window.windowMinutes === 10_080);
    const windows = rows(claudeEnvelope?.data?.windows);
    const fable = visibleClaudeModelWindows(claudeEnvelope, now).find(window => window.id === "seven_day_fable");
    capacities = [[codex, weeklyCodex], [claudeEnvelope, windows.find(window => window.id === "five_hour")],
      [claudeEnvelope, windows.find(window => window.id === "seven_day")]];
    fablePanel.hidden = !fable;
    fablePanel.parentElement.toggleAttribute("data-scoped-quota-visible", Boolean(fable));
    if (fable) capacities.push([claudeEnvelope, fable]);
    capacities.forEach(([envelope, limit], index) => drawPanel(capacityPanelIds[index], panel =>
      renderCapacity(panel, envelope, limit, now, index === 0 ? "codex" : "claude")));
    renderCredits(codex, claudeEnvelope);
  }

  function drawOverview() {
    renderReadings(overview?.status, connected);
    drawCapacity();
    const data = overview?.activity;
    drawPanel("codex-activity", panel => renderActivity(panel, data?.codex, "Local Codex tokens", tokenCount, "ow-blue", connected));
    drawPanel("wakatime", panel => renderActivity(panel, data?.wakaTime, "Recorded coding time", wakaDuration, "ow-purple", connected));
    drawPanel("commits", panel => renderCommits(panel, data?.localCommits, data?.githubCommits, connected));
    drawPanel("openai", panel => renderOpenAi(panel, overview?.openAi, connected));
  }

  function tick() {
    const now = Date.now() + offset;
    clock.textContent = clockFormat.format(now);
    clock.dateTime = new Date(now).toISOString();
    renderCodexMonitor(overview?.codexMonitor, now);
    updateContextualPanels(overview, connected, now);
    if (!fablePanel.hidden && Date.parse(capacities.at(-1)[1].resetsAt) <= now) drawCapacity();
    capacities.forEach(([envelope, limit], index) => {
      const panel = document.getElementById(capacityPanelIds[index]);
      if (panel.dataset.failed !== "true") drawPanel(panel.id, node => updateReset(node, envelope, limit, now));
    });
  }

  function fitPreview() {
    const scale = Math.min(innerWidth / 1920, innerHeight / 1080);
    board.style.left = (innerWidth - 1920 * scale) / 2 + "px";
    board.style.top = (innerHeight - 1080 * scale) / 2 + "px";
    board.style.transform = "scale(" + scale + ")";
  }

  if (!Object.hasOwn(document.documentElement.dataset, "physicalDisplay")) {
    fitPreview();
    window.addEventListener("resize", fitPreview);
  }
  drawOverview();
  tick();
  const seconds = setInterval(tick, 1_000);
  const overviewFeed = pollFeed(overviewPath, isOverview, state => {
    overview = state.payload;
    connected = state.connected;
    if (connected) {
      offset = Date.parse(overview.serverTime) - Date.now();
      board.dataset.displayFeedReady = "true";
    }
    drawOverview();
    tick();
  });
  const claudeFeed = pollFeed(claudePath, payload => record(payload?.source), state => {
    claude = state.payload;
    claudeConnected = state.connected;
    drawCapacity();
  });
  void overviewFeed.start();
  void claudeFeed.start();
  window.addEventListener("pagehide", event => {
    if (event.persisted) return;
    clearInterval(seconds);
    overviewFeed.stop();
    claudeFeed.stop();
    window.removeEventListener("resize", fitPreview);
  });
}

if (typeof document !== "undefined") {
  const board = document.getElementById("board");
  if (board) run(board);
}
