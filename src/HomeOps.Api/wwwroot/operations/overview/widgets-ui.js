import { compact, el, isFresh, items, statusText } from '../hybrid/ui.js';

export const valid = Number.isFinite;
export const countFormat = new Intl.NumberFormat("sv-SE", { maximumFractionDigits: 0 });
export const tokenFormat = new Intl.NumberFormat("sv-SE", { maximumFractionDigits: 1, useGrouping: false });
export const tokenScales = [[1e12, "T"], [1e9, "B"], [1e6, "M"], [1e3, "K"]];
export const denseCountFormat = new Intl.NumberFormat("sv-SE", { notation: "compact", maximumFractionDigits: 0 });
export const currencyFormats = new Map();
export const timeFormat = new Intl.DateTimeFormat("sv-SE", {
  timeZone: "Europe/Stockholm", month: "short", day: "numeric", hour: "2-digit", minute: "2-digit",
});
export const stockholmDate = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", dateStyle: "short" });
export const dayMs = 86_400_000;
export const notKnown = "—";
export const rows = rows => items(rows).filter(row => row && typeof row === "object");
export const label = (value, fallback = "Okänt") => typeof value === "string" && value.trim() ? value : fallback;
export const field = (mapping, key, fallback) => Object.hasOwn(mapping, key) ? mapping[key] : fallback;
export const count = (value, partial = false) => valid(value)
  ? (partial ? "≥" : "") + (value >= 10000 ? compact(value) : countFormat.format(value)) : notKnown;
export const pair = (a, b, format = count) => format(a) + " / " + format(b);
export const countText = (value, positive = "") => el("span",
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

export function name(value, fallback, visibleLength) {
  const text = label(value, fallback);
  const characters = [...text];
  const short = visibleLength && characters.length > visibleLength;
  const tail = short ? Math.floor(visibleLength / 3) : 0;
  const visible = short ? characters.slice(0, visibleLength - tail - 1).join("") + "…" + characters.slice(-tail).join("") : text;
  const node = el("span", characters.length > 30 ? "ow-name ow-name-long" : "ow-name", visible);
  if (short) node.setAttribute("aria-label", text);
  return node;
}

export function status(text, tone = "muted") {
  const node = el("span", "ow-status", text);
  node.dataset.tone = tone;
  return node;
}

export function notes(...values) {
  const text = values.filter(Boolean).join(" · ");
  return text ? el("p", "ow-note", text) : null;
}

export function quality(envelope, prefix = "") {
  if (isFresh(envelope)) return "";
  const text = statusText(envelope) + (envelope?.data && ["stale", "offline"].includes(envelope.status) ? " · senast känt" : "");
  return prefix ? prefix + " " + text.toLocaleLowerCase("sv-SE") : text;
}

export function empty(message) {
  return el("p", "ow-empty", message);
}

export function listLimit(all, max, description) {
  const hidden = Math.max(0, all.length - max);
  return { visible: all.slice(0, max), more: hidden ? notes("+" + count(hidden) + " " + description) : null };
}

export function parts(className, ...children) {
  return el("div", "ow-widget " + className, ...children);
}

export function metric(title, value, emphasis = "") {
  return el("div", "ow-metric " + emphasis, el("span", "ow-label", title), el("strong",
    ["0", "0m", "0h", notKnown].includes(value) ? "ow-value ow-dim" : "ow-value", value));
}

export function metrics(...children) {
  return el("div", "ow-metrics", ...children);
}

export function table(headers, data, className) {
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

export function duration(seconds) {
  if (!valid(seconds) || seconds < 0) return notKnown;
  if (seconds > 0 && seconds < 60) return "<1 min";
  const minutes = Math.floor(seconds / 60);
  const days = Math.floor(minutes / 1440);
  const hours = Math.floor(minutes % 1440 / 60);
  if (days) return days + " d " + hours + " h";
  if (hours) return hours + " h " + minutes % 60 + " min";
  return minutes + " min";
}

export function elapsed(timestamp, now) {
  const milliseconds = now - Date.parse(timestamp);
  return valid(milliseconds) && milliseconds >= 0 ? duration(milliseconds / 1000) : notKnown;
}

export function money(value, currency) {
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

export function amounts(value) {
  const amounts = rows(value).map(row => money(row.amount, row.currency)).filter(value => value !== notKnown);
  return amounts.join(" · ") || notKnown;
}

export function section(title, ...children) {
  return el("div", "ow-section", title ? el("h3", "ow-subtitle", title) : null, ...children);
}

export function chartKey(tone, text) {
  return el("span", "ow-key " + tone, text);
}
