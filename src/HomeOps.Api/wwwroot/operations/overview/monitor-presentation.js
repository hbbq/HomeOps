import { age, el, stamp } from "../hybrid/ui.js";
import { name } from "./widgets-ui.js";

const zone = { timeZone: "Europe/Stockholm" };
const day = new Intl.DateTimeFormat("sv-SE", { ...zone, dateStyle: "short" });
const earlier = new Intl.DateTimeFormat("sv-SE", {
  ...zone, day: "numeric", month: "numeric", hour: "2-digit", minute: "2-digit",
});
const severityRank = { error: 0, warning: 1, info: 2 };
const descriptions = {
  source: "Collection unavailable or stale", sensor: "Temperature missing or stale", acquisition: "Incomplete collection",
  gitConflict: "Unresolved merge conflict", gitIncomplete: "Incomplete Git status",
  agentRecurring: "Recurring workflow failure", quotaBlocked: "Usage blocked",
  quotaFallback: "App Server unavailable · fallback", account: "Account data unavailable or stale",
  costThreshold: "Monthly cost above limit", costCoverage: "Cost reporting incomplete",
  internet: "Internet outage", cpu: "High CPU load", memory: "High memory usage",
  disk: "Critically low disk space", runtime: "Runtime stopped with enabled instances",
  residentHealth: "Instance unhealthy", residentWakes: "Repeated wake failures",
  residentConnector: "Integration failed",
};

export function activityTimestamp(value, now) {
  const timestamp = Date.parse(value);
  if (!Number.isFinite(timestamp)) return "—";
  return day.format(timestamp) === day.format(now) ? stamp(value) : earlier.format(timestamp);
}

export function attentionPresentation({ issues, complete }, limit = 3) {
  const sorted = issues.toSorted((a, b) =>
    severityRank[a.severity] - severityRank[b.severity] ||
    Date.parse(b.confirmedAt) - Date.parse(a.confirmedAt) || a.id.localeCompare(b.id));
  const seen = new Set();
  const unique = sorted.filter(issue => {
    if (seen.has(issue.id)) return false;
    seen.add(issue.id);
    return true;
  });
  return {
    rows: unique.slice(0, limit), more: Math.max(0, unique.length - limit),
    limited: !complete, empty: complete ? "No active issues" : "No detected issues",
  };
}

function issueText(issue) {
  const kind = issue.rule;
  if (kind === "battery") return "Low sensor battery · " + issue.text.split(" · ").at(-1);
  if (kind === "quota") return "Low capacity · " + issue.text.split(" · ").at(-1);
  if (kind === "agentFailed") return "Implementation failures · " + issue.text.split(" · ").at(-1);
  if (kind === "gitOperation") return issue.text.replace(/^Pågående /, "") + " in progress";
  if (kind === "oddmintMode") return issue.text.includes("demoläge") ? "Demo mode" : "Autonomous work paused";
  if (kind === "service") {
    if (issue.text === "Oväntat stoppad") return "Unexpected stop";
    return issue.text === "Readiness-fel" ? "Not ready" : "Unmanaged";
  }
  return descriptions[kind] ?? issue.text;
}

export function evidenceNote(context, issue) {
  const stale = context.connected === false || ["stale", "unknown"].includes(issue.freshness);
  // A fresh failed contact verifies a source outage while its dependent measurements lack evidence.
  if (stale || issue.rule !== "source" && ["unavailable", "stale", "unevaluable"].includes(issue.coverage)) {
    return el("span", "muted", " · Stale evidence");
  }
  return null;
}

export function refinedAttentionList(context, assessment) {
  const { rows, more, limited, empty } = attentionPresentation(assessment);
  if (!rows.length) return el("p", "attention-empty",
    el("span", "issue-symbol " + (limited ? "info" : "clear"), limited ? "○" : "●"), empty);
  const list = el("ul", "attention-list");
  for (const issue of rows) {
    const date = issue.firstObservedAt;
    const relative = el("span", "event-age", age(date, context.now));
    relative.dataset.age = date;
    const icon = issue.severity === "error" ? "◆" : issue.severity === "warning" ? "▲" : "●";
    const marker = el("span", "issue-symbol " + issue.severity, icon);
    marker.setAttribute("aria-label", issue.severity === "error" ? "Error" : issue.severity === "warning" ? "Warning" : "Info");
    const text = issueText(issue);
    const row = el("li", "", marker, relative,
      el("span", "issue-subject", el("span", "issue-system", issue.system),
        issue.project && name(issue.project, "", 21)),
      el("span", "issue-text", text, evidenceNote(context, issue)));
    row.dataset.episodeId = issue.episodeId;
    row.dataset.severity = issue.severity;
    list.append(row);
  }
  return el("div", "attention-content", list,
    (more || limited) && el("div", "attention-notes",
      more > 0 && el("span", "", "+" + more + " more"),
      limited && el("span", "", "Limited coverage")));
}
