import { el, items, num } from "../hybrid/ui.js";

const dayMs = 86_400_000;
const svgNs = "http://www.w3.org/2000/svg";
const shortTime = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", day: "numeric", month: "short" });
const dayFormat = date => shortTime.format(date);
const barDateFormat = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", day: "numeric" });
const dayKey = value => typeof value === "string" && /^\d{4}-\d\d-\d\d$/.test(value) ? Date.parse(value) : NaN;
const valid = Number.isFinite;

export function datesEndingAt(value, days) {
  const end = dayKey(value);
  return valid(end) ? Array.from({ length: days }, (_, index) => end - (days - index - 1) * dayMs) : [];
}

export function dateLabel(day) {
  return valid(day) ? dayFormat(day) : "";
}

function axisLabel(format, value) {
  return el("span", "ow-axis-label", format(value));
}

function svg(tag, attributes) {
  const node = document.createElementNS(svgNs, tag);
  for (const [key, value] of Object.entries(attributes)) node.setAttribute(key, value);
  return node;
}

/** Project the observed points onto a common time axis and split discontinuities. */
export function linePlot(series, {
  label, range, minimum, maximum, gap = Infinity, contiguous = () => true, height = 50,
} = {}) {
  const sorted = series.map(({ points, tone }) => ({
    points: points.filter(point => valid(point.x)).toSorted((a, b) => a.x - b.x), tone,
  }));
  const coordinates = sorted.flatMap(line => line.points).filter(point => valid(point.y));
  if (!coordinates.length) return null;
  const times = sorted.flatMap(line => line.points.map(point => point.x));
  const left = range?.[0] ?? Math.min(...times);
  const right = range?.[1] ?? Math.max(...times);
  const low = minimum ?? Math.min(...coordinates.map(point => point.y));
  const high = maximum ?? Math.max(...coordinates.map(point => point.y));
  const width = 640;
  const x = point => left === right ? width / 2 : 3 + (point.x - left) / (right - left) * (width - 6);
  const y = point => low === high ? height / 2 : height - 3 - (point.y - low) / (high - low) * (height - 6);
  const graph = svg("svg", {
    viewBox: "0 0 " + width + " " + height, preserveAspectRatio: "none", role: "img", "aria-label": label,
  });

  for (const { points, tone } of sorted) {
    const connects = (a, b) => valid(a?.y) && valid(b?.y) && b.x - a.x <= gap && contiguous(a, b);
    const paths = [];
    let path = "";
    points.forEach((point, index) => {
      if (!valid(point.y)) return;
      const previous = connects(points[index - 1], point);
      const next = connects(point, points[index + 1]);
      const pointX = x(point).toFixed(2);
      const pointY = y(point).toFixed(2);
      if (!previous && !next) {
        graph.append(svg("line", { x1: pointX, x2: Number(pointX) + 0.2, y1: pointY, y2: pointY,
          "vector-effect": "non-scaling-stroke", class: "ow-chart-dot " + tone }));
        return;
      }
      if (!previous) path = "M" + pointX + " " + pointY;
      else path += " L" + pointX + " " + pointY;
      if (!next) paths.push(path);
    });
    if (paths.length) graph.append(svg("path", {
      d: paths.join(" "), "vector-effect": "non-scaling-stroke", class: "ow-chart-line " + tone,
    }));
  }
  return graph;
}

export function lineChart(series, { label, low, high, format = num, dates = [], dateFormat = dateLabel, ...options }) {
  const figure = el("figure", "ow-chart ow-line-chart");
  const graph = linePlot(series, { label, minimum: low, maximum: high, ...options });
  if (!graph) {
    figure.append(el("p", "ow-empty ow-chart-missing", "Historik saknas"));
    return figure;
  }
  const values = series.flatMap(line => line.points.map(point => point.y)).filter(valid);
  const upper = high ?? Math.max(...values);
  const lower = low ?? Math.min(...values);
  const yAxis = el("div", "ow-y-axis", axisLabel(format, upper), upper === lower ? null : axisLabel(format, lower));
  const xAxis = el("div", "ow-x-axis", ...[...new Set(dates)].map(date => axisLabel(dateFormat, date)));
  figure.append(el("div", "ow-line-grid", yAxis, el("div", "ow-plot", graph)), xAxis);
  return figure;
}

export function daySeries(rows, dates, read) {
  const values = new Map(items(rows).map(row => [dayKey(row?.date), read(row)]));
  return dates.map(x => ({ x, y: values.get(x) }));
}

export function barChart(series, dates, { label, format = num } = {}) {
  const figure = el("figure", "ow-chart ow-bar-chart");
  const values = series.flatMap(line => line.points.map(point => point.y)).filter(valid);
  if (!values.length) {
    figure.append(el("p", "ow-empty ow-chart-missing", "Historik saknas"));
    return figure;
  }
  const high = Math.max(0, ...values);
  const entries = dates.map((date, index) => {
    const bars = series.map(({ points, name, tone }) => {
      const value = points[index]?.y;
      const bar = el("span", "ow-day-bar " + tone);
      bar.dataset.kind = !valid(value) ? "unknown" : value === 0 ? "zero" : "value";
      bar.style.setProperty("--height", valid(value) && high > 0 ? value / high * 100 + "%" : "0%");
      bar.setAttribute("aria-label", (name ? name + " " : "") + (valid(value) ? format(value) : "saknas"));
      return bar;
    });
    return el("div", "ow-day-group", ...bars);
  });
  const axis = el("div", "ow-y-axis", axisLabel(format, high), high > 0 ? axisLabel(format, 0) : null);
  const plot = el("div", "ow-bar-grid", ...entries);
  const days = el("div", "ow-bar-dates", ...dates.map((date, index) => {
    const showMonth = index === 0 || new Date(date).getUTCDate() === 1;
    const tick = axisLabel(showMonth ? dateLabel : barDateFormat.format, date);
    tick.setAttribute("aria-label", dateLabel(date));
    return tick;
  }));
  figure.setAttribute("aria-label", label);
  figure.style.setProperty("--days", dates.length);
  figure.append(axis, plot, days);
  return figure;
}

export function windowHistorySeries(history, windowId) {
  return items(history).filter(point => point?.windowId === windowId).map(point => ({
    x: Date.parse(point.timestamp), y: valid(point.usedPercent) ? 100 - point.usedPercent : null,
    reset: Date.parse(point.resetsAt),
  }));
}

export function sameQuotaWindow(a, b) {
  return valid(a.reset) && a.reset === b.reset;
}
