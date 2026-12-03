import { el, num } from "../hybrid/ui.js";
import { mountContextualPanels } from "./contextual.js";
import { quotaCountdown, quotaMeter, quotaReference, quotaTone, quotaWindowChart } from "../overview/widgets-ai.js";
import { claudeQuotaView } from "../overview/widgets-capacity-c2.js";
import { linePlot } from "../overview/widgets-charts.js";
import { count, money, notKnown, rows, tokenCount, valid, wakaDuration } from "../overview/widgets-ui.js";

const overviewPath = "/api/operations/developer-overview";
const claudePath = "/api/operations/claude-capacity";
const clockFormat = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", timeStyle: "medium" });
const weatherSymbols = [
  ["☀︎", "Clear"], ["◔", "Mostly clear"], ["⛅︎", "Partly cloudy"], ["☁︎", "Cloudy"], ["☁︎", "Very cloudy"],
  ["☁︎", "Overcast"], ["≋", "Fog"], ["☂︎", "Light rain showers"], ["☂︎", "Rain showers"], ["☂︎", "Heavy rain showers"],
  ["ϟ", "Thunder"], ["❄︎", "Light sleet showers"], ["❄︎", "Sleet showers"], ["❄︎", "Heavy sleet showers"],
  ["❄︎", "Light snow showers"], ["❄︎", "Snow showers"], ["❄︎", "Heavy snow showers"], ["☂︎", "Light rain"],
  ["☂︎", "Rain"], ["☂︎", "Heavy rain"], ["ϟ", "Thunderstorms"], ["❄︎", "Light sleet"], ["❄︎", "Sleet"],
  ["❄︎", "Heavy sleet"], ["❄︎", "Light snow"], ["❄︎", "Snow"], ["❄︎", "Heavy snow"],
];
const capacityPanelIds = ["codex-capacity", "claude-short", "claude-long"];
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
  const weather = document.getElementById("weather-symbol");
  const condition = weatherSymbols[status?.weatherSymbol - 1];
  weather.textContent = condition?.[0] ?? notKnown;
  weather.setAttribute("aria-label", condition?.[1] ?? "Weather unavailable");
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
    capacities = [[codex, weeklyCodex], [claudeEnvelope, windows.find(window => window.id === "five_hour")],
      [claudeEnvelope, windows.find(window => window.id === "seven_day")]];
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
    updateContextualPanels(overview, connected, now);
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
