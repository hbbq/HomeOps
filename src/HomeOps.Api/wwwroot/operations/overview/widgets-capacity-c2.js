import { el, num, source } from "../hybrid/ui.js";
import { quotaCountdown, quotaDateFormat, quotaMeter, quotaReference, quotaTone, quotaWindowChart } from "./widgets-ai.js";
import { lineChart, windowHistorySeries } from "./widgets-charts.js";
import { chartKey, count, label, money, notKnown, parts, rows, timeFormat, tokenCount, valid } from "./widgets-ui.js";

const claudeWindows = [["five_hour", "5 hours"], ["seven_day", "7 days"]];
const percentFormat = new Intl.NumberFormat("sv-SE", { maximumFractionDigits: 2 });
const percentage = value => valid(value) && value >= 0 && value <= 100;
const noCycle = () => ({ points: [], reference: [], dates: [], marker: null });
const sameSegment = (a, b) => Number.isInteger(a.segment) && a.segment === b.segment;

export function claudeQuotaView(window, history, lastObservationAt, now) {
  const reset = Date.parse(window?.resetsAt);
  const observed = Date.parse(lastObservationAt);
  if (!window || !valid(observed) || observed > now + 5000 ||
      ["inactive", "unavailable", "expired"].includes(window.status) || valid(reset) && reset <= now) {
    return noCycle();
  }
  if (valid(reset)) {
    return quotaWindowChart(window, history, lastObservationAt, now, window.status === "active", true);
  }
  // A reported amount without boundaries is not a verified cycle. Only actual unbounded points are shown.
  const points = windowHistorySeries(history, window.id, true)
    .filter(point => valid(point.x) && point.x <= Math.min(now, observed) && !valid(point.reset) && percentage(point.y))
    .toSorted((a, b) => a.x - b.x);
  return { points, reference: [], dates: points.length ? [points[0].x, points.at(-1).x] : [], marker: null };
}

function remainingOf(window) {
  if (percentage(window?.remainingPercent)) return window.remainingPercent;
  return percentage(window?.usedPercent) ? 100 - window.usedPercent : null;
}

export function visibleClaudeModelWindows(envelope, now) {
  if (["disabled", "notConfigured"].includes(envelope?.status)) return [];
  return rows(envelope?.data?.windows).filter(window => {
    const reset = Date.parse(window?.resetsAt);
    return window?.modelScope && valid(remainingOf(window)) && valid(reset) && reset > now &&
      !["expired", "inactive", "unavailable"].includes(window.status);
  });
}

function codexLabel(window) {
  const provider = label(window?.label, "").replace(/^Codex\s*(?:·\s*)?/i, "").trim();
  const minutes = window?.windowMinutes;
  const period = !valid(minutes) || minutes <= 0 ? "" : minutes % 1440 === 0 ? `${minutes / 1440} days`
    : minutes % 60 === 0 ? `${minutes / 60} hours` : `${minutes} min`;
  return ["Codex", provider, period].filter(Boolean).join(" · ");
}

function windowState(window, envelope, now) {
  if (envelope.status === "disabled") return "disabled";
  if (envelope.status === "notConfigured") return "not-configured";
  if (envelope.status === "offline" || envelope.availability === "offline") return "offline";
  if (envelope.status === "stale" || envelope.freshness === "stale") return "stale";
  const reset = Date.parse(window?.resetsAt);
  if (window?.status === "expired" || valid(reset) && reset <= now) return "expired";
  if (window?.status === "inactive") return "inactive";
  if (!valid(remainingOf(window))) return "unavailable";
  return valid(reset) && window?.status !== "reported" ? "ready" : "partial";
}

const stateLabels = {
  offline: "Offline", stale: "Stale", inactive: "Inactive", partial: "Partial", expired: "Expired",
  unavailable: "Unavailable", disabled: "Disabled", "not-configured": "Not configured",
};

function chartColumn({ id, provider, title, window, envelope, view, now, presentation }) {
  const state = windowState(window, envelope, now);
  const reset = Date.parse(window?.resetsAt);
  const expired = window?.status === "expired" || valid(reset) && reset <= now;
  const showValue = !expired && window?.status !== "inactive" && window?.status !== "unavailable" &&
    !["disabled", "not-configured"].includes(state);
  const remaining = showValue ? remainingOf(window) : null;
  const reference = view.reference.length ? quotaReference(window, new Date(now).toISOString(), now) : null;
  const observationPace = view.reference.length ? quotaReference(window, envelope.lastObservationAt, now) : null;
  const tone = quotaTone(remaining, observationPace, presentation);
  const resetText = expired ? "Pending" : valid(reset) ? quotaCountdown((reset - now) / 1000) : notKnown;
  const headline = el("strong", "c2-percentage", valid(remaining) ? num(remaining) + "%" : notKnown);
  headline.dataset.tone = tone;

  const graph = view.dates.length ? lineChart([
    { points: view.reference, tone: "ow-quota-pace" },
    { points: view.points, tone: "ow-teal", ...(provider === "claude" && { contiguous: sameSegment }) },
  ], {
    label: title + " · remaining capacity" + (view.reference.length ? " and even pace" : ""),
    dates: view.dates, dateFormat: quotaDateFormat(view.dates), range: view.dates, marker: view.marker,
    low: 0, high: 100, format: value => value + "%", notice: view.points.length ? null : "No history",
  }) : el("figure", "ow-chart ow-line-chart c2-unavailable",
    el("p", "ow-empty ow-chart-missing", "History unavailable"));

  const statusLabel = [stateLabels[state], expired && ["stale", "offline"].includes(state) ? "Expired" : null]
    .filter(Boolean).join(" · ");
  const column = el("section", "c2-window",
    el("div", "c2-window-header", el("h3", "c2-window-name", title),
      statusLabel && el("span", "c2-window-state", statusLabel)),
    el("div", "c2-window-meta", el("div", "c2-reading", headline,
      el("span", "c2-label", valid(remaining) && ["stale", "offline"].includes(state) ? "last known" : "remaining")),
    el("div", "c2-reset", el("span", "c2-label", "Reset in"), el("strong", "", resetText))),
    quotaMeter(remaining, reference, tone), graph);
  column.dataset.capacityWindow = id;
  column.dataset.source = provider;
  column.dataset.state = state;
  if (window?.id) column.dataset.meter = window.id;
  return column;
}

function claudeEnvelope(context) {
  const envelope = context.claudeCapacity?.source ?? {};
  if (["notConfigured", "disabled"].includes(envelope.status)) return { ...envelope, data: null, lastObservationAt: null };
  if (context.claudeConnected !== false) return envelope;
  return { ...envelope, status: "offline", availability: "offline", freshness: envelope.data ? "stale" : "unknown" };
}

function creditMetric(title, value) {
  return el("div", "c2-credit-metric", el("span", "c2-label", title), el("strong", "", value));
}

function creditLedger(codex, claude) {
  const extra = claude?.extraUsage;
  const codexBalance = codex?.credits?.unlimited === true ? "Unlimited"
    : valid(codex?.credits?.balance) ? num(codex.credits.balance) : null;
  const codexReset = valid(codex?.resetCreditsAvailable) ? tokenCount(codex.resetCreditsAvailable) : null;
  const currency = extra?.currency;
  const minorScale = typeof currency === "string" && /^[A-Z]{3}$/.test(currency)
    ? 10 ** new Intl.NumberFormat("sv-SE", { style: "currency", currency }).resolvedOptions().maximumFractionDigits : null;
  const formatMinor = value => minorScale !== null && Number.isSafeInteger(value) && value >= 0
    ? money(value / minorScale, currency) : notKnown;
  const spend = extra?.isEnabled === false ? "Disabled" : extra
    ? `${formatMinor(extra.usedMinorUnits)} / ${formatMinor(extra.limitMinorUnits)}` : notKnown;
  const utilization = extra?.isEnabled !== false && valid(extra?.utilizationPercent) && extra.utilizationPercent >= 0
    ? percentFormat.format(extra.utilizationPercent) + "% used" : "";
  return el("div", "c2-ledger", el("div", "c2-codex-credits",
    codexBalance !== null && creditMetric("Codex credits", codexBalance),
    codexReset !== null && creditMetric("Reset credits", codexReset)),
  el("div", "c2-claude-credits", creditMetric("Claude personal extra usage", spend),
    utilization && el("span", "c2-label", utilization)));
}

const approvedReasons = {
  authentication_error: "Sign-in required", incompatible_version: "Claude Code version unsupported",
  throttled: "Rate limited", freshness_unconfirmed: "Freshness unconfirmed", no_meter_data: "No meter data",
};

function footerNotes(codex, claude, diagnostics, moreWindows) {
  const details = [];
  if (codex.data?.source === "agentController") details.push("Codex fallback source");
  if (codex.data?.ordinaryUsageAllowed === false) details.push("Codex usage blocked");
  if (Object.hasOwn(approvedReasons, diagnostics?.reason)) details.push(approvedReasons[diagnostics.reason]);
  else if (diagnostics?.halted === true) details.push("Claude collection paused");
  if (diagnostics?.historyWriteFailed === true) details.push("Claude history storage unavailable");
  const observed = Date.parse(claude.lastObservationAt);
  if (valid(observed)) details.push("Claude observed " + timeFormat.format(observed));
  const more = moreWindows ? el("a", "c2-codex-more", `+${count(moreWindows)} Codex windows in Overview D`) : null;
  if (more) more.href = "/operations/overview-d";
  return el("div", "ow-note c2-source-note", details.length ? el("span", "", details.join(" · ")) : null, more);
}

export function aiCapacity(context, presentation = {}) {
  const { now } = context;
  const codex = source(context, "codexCapacity");
  const codexWindows = rows(codex.data?.windows);
  const primary = codexWindows.find(window => valid(remainingOf(window)) && Date.parse(window.resetsAt) > now) ?? codexWindows[0];
  const codexView = primary ? quotaWindowChart(primary, codex.data?.history, codex.lastObservationAt, now,
    codex.data?.source === "appServer") : noCycle();
  const claude = claudeEnvelope(context);
  const claudeMeters = rows(claude.data?.windows);
  const columns = [chartColumn({ id: "codex", provider: "codex", title: codexLabel(primary), window: primary,
    envelope: codex, view: codexView, now, presentation })];
  const claudeColumns = [
    ...claudeWindows.map(([id, period]) => [id, period, claudeMeters.find(item => item.id === id)]),
    ...visibleClaudeModelWindows(claude, now).map(window => [window.id, window.modelScope, window]),
  ];
  for (const [id, name, window] of claudeColumns) {
    const view = claudeQuotaView(window, claude.data?.history, claude.lastObservationAt, now);
    columns.push(chartColumn({ id, provider: "claude", title: `Claude · ${name}`, window, envelope: claude,
      view, now, presentation }));
  }
  const plotGrid = el("div", columns.length > 3 ? "c2-plot-grid c2-plot-grid-compact" : "c2-plot-grid", ...columns);
  return parts("c2-capacity", plotGrid,
    el("div", "ow-legend c2-legend", chartKey("ow-teal", "Remaining"),
      el("span", "ow-reference-key", "Even pace"), el("span", "ow-now-key", "Now")),
    creditLedger(codex.data, claude.data),
    footerNotes(codex, claude, context.claudeCapacity?.diagnostics, codexWindows.length > 1 ? codexWindows.length - 1 : 0));
}
