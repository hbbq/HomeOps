const standardNumber = new Intl.NumberFormat("sv-SE", { maximumFractionDigits: 1 });
const compactNumber = new Intl.NumberFormat("sv-SE", { notation: "compact", maximumFractionDigits: 1 });
const wallTime = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", timeStyle: "short" });
const statusLabels = {
  ready: "Aktuell", stale: "Inaktuell", offline: "Otillgänglig", unknown: "Okänt",
  notConfigured: "Ej konfigurerad", disabled: "Avaktiverad"
};

export function el(tag, className = "", ...children) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  appendChildren(node, children);
  return node;
}

export function fragment(...children) {
  const node = document.createDocumentFragment();
  appendChildren(node, children);
  return node;
}

function appendChildren(node, children) {
  for (const child of children.flat(Infinity)) {
    if (child instanceof Node) node.append(child);
    else if (typeof child === "string" || typeof child === "number") node.append(String(child));
  }
}

export function source(context, key) {
  const value = context.snapshot?.sources?.[key] ?? {};
  if (context.connected !== false || value.status === "notConfigured" || value.status === "disabled") return value;
  return { ...value, status: "offline", availability: "offline", freshness: value.data ? "stale" : "unknown" };
}

export function isFresh(envelope) {
  return envelope?.status === "ready" && envelope?.freshness === "fresh";
}

export function statusText(envelope) {
  return Object.hasOwn(statusLabels, envelope?.status) ? statusLabels[envelope.status] : "Okänt";
}

export function num(value) {
  return Number.isFinite(value) ? standardNumber.format(value) : "—";
}

export function compact(value) {
  return Number.isFinite(value) ? compactNumber.format(value) : "—";
}

export function age(date, now = Date.now()) {
  const time = parseTime(date);
  if (!Number.isFinite(time)) return "—";
  const seconds = Math.max(0, Math.floor((now - time) / 1000));
  if (seconds < 60) return "nyss";
  if (seconds < 3600) return Math.floor(seconds / 60) + " min sedan";
  if (seconds < 86400) return Math.floor(seconds / 3600) + " h sedan";
  return Math.floor(seconds / 86400) + " d sedan";
}

export function stamp(date) {
  const time = parseTime(date);
  return Number.isFinite(time) ? wallTime.format(time) : "—";
}

function parseTime(value) {
  if (Number.isFinite(value)) return value;
  return typeof value === "string" ? Date.parse(value) : NaN;
}

export function items(value) {
  return Array.isArray(value) ? value : [];
}

export function metric(label, value, tone) {
  return el("div", "hy-metric " + toneClass(tone),
    el("span", "hy-label", label), el("strong", "hy-value", value ?? "—"));
}

export function pill(label, tone) {
  return el("span", "hy-pill " + toneClass(tone), label);
}

function toneClass(tone) {
  return ["good", "ok", "warn", "bad", "muted", "info"].includes(tone) ? "tone-" + tone : "";
}
