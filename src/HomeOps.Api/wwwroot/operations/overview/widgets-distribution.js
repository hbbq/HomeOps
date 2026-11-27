import { el } from '../hybrid/ui.js';
import { valid, rows, section, empty, name } from './widgets-ui.js';

export function distribution(title, data, read, format, columns = 1, limit = columns * 7) {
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

const percentFormat = new Intl.NumberFormat("sv-SE", { style: "percent", maximumFractionDigits: 1 });

export function distributionShare(value, denominator) {
  return valid(value) && valid(denominator) && denominator > 0 ? value / denominator : null;
}

export function formatDistributionShare(share) {
  if (share === null) return "—";
  if (share !== 0 && Math.abs(share) < 0.0005) {
    return (share > 0 ? "<" : ">") + percentFormat.format(Math.sign(share) * 0.001);
  }
  return percentFormat.format(share);
}

export function groupDistribution(entries, limit) {
  const sorted = entries.filter(entry => valid(entry.value)).toSorted((a, b) => b.value - a.value);
  const attributed = sorted.filter(entry => !entry.unattributed);
  const leading = attributed.slice(0, limit);
  const remainder = attributed.slice(limit);
  const displayed = sorted.filter(entry => entry.unattributed || leading.includes(entry));
  if (remainder.length) {
    displayed.push({ label: "Other", value: remainder.reduce((total, entry) => total + entry.value, 0) });
  }
  return displayed;
}

export function distributionRows(entries, format, columns, options = {}) {
  const { tone, denominator, labelLength } = options;
  const graph = el("div", "ow-distribution");
  graph.style.setProperty("--dist-columns", columns);
  if (tone) graph.classList.add("ow-distribution-refined", tone);
  const max = Math.max(Number.MIN_VALUE, denominator ?? 0, ...entries.map(row => Math.abs(row.value)));
  const shares = Object.hasOwn(options, "denominator");
  for (const { label: itemName, value, unattributed } of entries) {
    const share = distributionShare(value, denominator);
    const row = el("div", "ow-distribution-row", name(itemName, "Unknown", labelLength ?? (columns > 1 ? 20 : undefined)),
      el("span", "ow-dist-value", format(value)),
      shares && el("span", "ow-dist-percent", formatDistributionShare(share)));
    row.style.setProperty("--share", (Math.abs(value) / max * 100).toFixed(2) + "%");
    if (value === 0) row.dataset.zero = "";
    if (unattributed) row.dataset.unattributed = "";
    graph.append(row);
  }
  return graph;
}
