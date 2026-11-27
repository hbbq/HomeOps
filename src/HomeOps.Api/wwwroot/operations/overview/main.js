import { createSnapshotFeed } from "../hybrid/snapshot.js";
import { age, el, source, stamp } from "../hybrid/ui.js";
import { resolveProfile, tracks } from "./profile.js";
import { createAttention, selectActivity } from "./issues.js";
import { statusBar } from "./status.js";
import { groupActivity, selectActivityRows } from "./activity-groups.js";
import { oddmintHeading } from "./widgets-right.js";
import { activityTimestamp, refinedAttentionList } from "./monitor-presentation.js";
import { name } from "./widgets-ui.js";
import { residentHeading, widgets } from "./widgets.js";

const board = document.getElementById("board");
const boot = document.getElementById("boot");
const prefix = "/operations/overview/";
const titles = {
  home: "Home Temperatures", workspace: "Workspace Status", development: "Development Activity",
  capacity: "Codex Capacity", codex: "Codex Activity", openai: "OpenAI API",
  agent: "AgentController", resident: "Resident", oddmint: "Oddmint", bq: "BQ Services",
  activity: "Activity Feed", attention: "Attention"
};
const sourceNames = {
  homeOps: "Home", gitLocal: "Workspace", gitHub: "GitHub",
  agentController: "AgentController", services: "BQ", resident: "Resident", windows: "Windows",
  codexCapacity: "Codex", codexActivity: "Codex", oddmint: "Oddmint", oddmintBusiness: "Oddmint",
  openAiUsage: "OpenAI API", wakaTime: "WakaTime", internet: "Internet", smhiWarnings: "SMHI"
};
const secondsStamp = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", timeStyle: "medium" });

const dateAndTime = new Intl.DateTimeFormat("sv-SE", {
  timeZone: "Europe/Stockholm", month: "short", day: "numeric", hour: "2-digit", minute: "2-digit"
});

const shortEventText = {
  implement_started: "Implementation started", serviceRestarted: "Service restarted",
};

await start().catch(error => {
  boot.replaceChildren(document.createTextNode("Overview kunde inte startas. " + error.message + " "),
    Object.assign(el("a", "", "Öppna Operations Center"), { href: "/operations" }));
});

async function json(url) {
  const response = await fetch(url, { cache: "no-cache" });
  if (!response.ok) throw new Error("Profilens konfiguration är otillgänglig.");
  return response.json();
}

async function start() {
  const [config, manifest] = await Promise.all([
    json(prefix + "display-profiles.v1.json"),
    json(prefix + "information-manifest.v1.json")
  ]);
  const id = location.pathname.split("/").filter(Boolean).at(-1);
  if (manifest?.schemaVersion !== 1 || !manifest.profiles?.includes(id) ||
      !Array.isArray(manifest.entries) || !Array.isArray(manifest.events) || !manifest.settings) {
    throw new Error("Ogiltigt informationsmanifest.");
  }
  const profile = resolveProfile(config, id);
  const monitor = createAttention(manifest);
  const refined = id === "overview-d";
  const presentation = { ...profile.presentation, batteryLowPercent: manifest.settings.battery.alarm };
  board.dataset.profile = id;
  board.style.setProperty("--status-height", profile.statusHeight + "px");
  board.style.setProperty("--gap", profile.gap + "px");
  board.style.setProperty("--padding", profile.padding + "px");
  const header = el("header", "overview-status");
  const grid = el("div", "overview-grid");
  grid.style.gridTemplateColumns = tracks(profile.columns);
  grid.style.gridTemplateRows = tracks(profile.rows);
  const entries = [];
  for (const placement of profile.groups) {
    const group = el("div", "overview-group");
    group.style.gridArea = placement.row + " / " + placement.column + " / span " + placement.rowSpan + " / span " + placement.columnSpan;
    const axis = placement.axis === "vertical" ? "gridTemplateRows" : "gridTemplateColumns";
    group.style[axis] = tracks(placement.widgets.map(item => item.weight));
    for (const entry of placement.widgets) {
      const heading = el("h2", "panel-title", titles[entry.id]);
      const body = el("div", "panel-body");
      const panel = el("section", "panel", heading, body);
      panel.dataset.widget = entry.id;
      panel.dataset.variant = entry.variant;
      if (entry.id === "activity" || entry.id === "attention") panel.classList.add("panel-monitor");
      group.append(panel);
      entries.push({ ...entry, panel, body, heading });
    }
    grid.append(group);
  }
  board.replaceChildren(header, grid);
  board.hidden = false;
  boot.hidden = true;
  document.title = "Operations Center · Overview " + id.at(-1).toUpperCase();

  let latest = { snapshot: null, connected: null, now: Date.now() };
  let assessment = monitor.current();
  const feed = createSnapshotFeed(refresh, fetch, "/api/operations/overview");
  let timer;

  function refresh(context) {
    latest = context;
    assessment = monitor.assess(context);
    header.replaceChildren(statusBar(context, assessment, refined));
    for (const { id: widget, variant, body, panel, heading } of entries) {
      try {
        if (widget === "resident") {
          heading.replaceChildren(titles.resident);
          const indicator = residentHeading(context, variant);
          if (indicator) heading.append(indicator);
        }
        if (widget === "oddmint" && refined) heading.replaceChildren(titles.oddmint, oddmintHeading(context));
        if (widget === "attention" && refined) {
          heading.replaceChildren(titles.attention);
          if (assessment.issues.length === 0 && !assessment.complete) {
            heading.append(el("span", "attention-coverage", "Limited coverage"));
          }
        }
        const content = widget === "activity" ? activityList(context, variant, manifest, assessment, presentation) :
          widget === "attention" ? (refined ? refinedAttentionList(context, assessment) : attentionList(context, assessment)) :
            widgets[widget](context, variant, presentation, assessment);
        body.replaceChildren(content);
        delete panel.dataset.failed;
      } catch (error) {
        panel.dataset.failed = "true";
        body.replaceChildren(el("p", "muted", "Visning tillfälligt otillgänglig"));
        console.error("Overview widget " + widget, error);
      }
    }
  }

  function tick() {
    const context = feed.context();
    const time = header.querySelector(".clock-value");
    if (time) time.textContent = secondsStamp.format(context.now);
    for (const node of board.querySelectorAll("[data-age]")) {
      node.textContent = age(node.dataset.age, context.now);
    }
    for (const node of board.querySelectorAll("[data-overview-countdown]")) {
      const seconds = Math.max(0, (Date.parse(node.dataset.overviewCountdown) - context.now) / 1000);
      if (Number.isFinite(seconds)) node.textContent = formatCountdown(seconds);
    }
    if (latest.snapshot && Number.isFinite(assessment.nextCheckAt) && context.now >= assessment.nextCheckAt) refresh(context);
  }

  refresh(latest);
  timer = setInterval(tick, 1000);
  void feed.start();
  window.addEventListener("pagehide", event => {
    if (!event.persisted) {
      feed.stop();
      clearInterval(timer);
    }
  });
}

function formatCountdown(seconds) {
  const total = Math.ceil(seconds / 60);
  const days = Math.floor(total / 1440);
  const hours = Math.floor(total / 60) % 24;
  const minutes = total % 60;
  return days ? days + " d " + hours + " h" : total >= 60 ? hours + " h " + minutes + " min" : minutes + " min";
}

function activityList(context, variant, manifest, assessment, presentation) {
  const weather = source(context, "smhiWarnings");
  const sourceEvents = selectActivity(context.snapshot?.activity, manifest, context.now,
    weather.status === "ready" ? weather.data : null).filter(event => event.type !== "weatherWarning");
  const events = [...new Map([...sourceEvents, ...assessment.transitions].map(event => [event.id, event])).values()];
  const groups = groupActivity(events, presentation.activityGroupMinutes);
  const refined = variant === "refined";
  const capacity = variant === "compact" ? 5 : 8;
  const shown = refined ? selectActivityRows(groups, context.now, presentation, capacity) : groups.slice(0, capacity);
  const list = el("ol", "activity-list");
  for (const { event, count } of shown) {
    const date = event.sourceTime ?? event.observedAt;
    const relative = el("span", "event-age", age(date, context.now));
    relative.dataset.age = date;
    const marker = el("span", "event-mark " + (event.severity ?? "info"));
    marker.setAttribute("aria-label", event.severity === "error" ? "Fel" : event.severity === "warning" ? "Varning" : "Info");
    const timeLabel = refined ? activityTimestamp(date, context.now) : stamp(date);
    const time = el("time", "event-time", timeLabel);
    time.dateTime = date;
    if (count > 1 || event.sourceTime == null) {
      time.setAttribute("aria-label", (event.sourceTime == null ? "Observerad " : "Senaste ") + timeLabel);
    }
    const description = el("span", "event-description",
      el("span", "event-text", refined ? (shortEventText[event.type] ?? event.text) : event.text),
      count > 1 && el("strong", "event-count", "×" + count));
    const system = sourceNames[event.source] ?? event.source;
    const subject = refined && event.project
      ? el("span", "event-system", system + " / ", name(event.project, "", 24))
      : el("span", "event-system", [system, event.project].filter(Boolean).join(" / "));
    list.append(el("li", "", marker, time, relative, subject, description,
      event.sourceTime == null && el("span", "event-observed", "Obs.")));
  }
  return shown.length ? list : el("p", "muted empty-monitor",
    context.snapshot ? (refined ? "No recent events" : "Inga senaste händelser") : "Väntar på HomeOps");
}

function diverseIssues(issues) {
  const ordered = [];
  for (const level of ["error", "warning", "info"]) {
    const row = issues.filter(issue => issue.severity === level);
    const firstBySystem = new Map();
    for (const issue of row) {
      if (!firstBySystem.has(issue.system)) firstBySystem.set(issue.system, issue);
    }
    ordered.push(...firstBySystem.values(), ...row.filter(issue => firstBySystem.get(issue.system) !== issue));
  }
  return ordered;
}

function attentionList(context, assessment) {
  const { issues, complete } = assessment;
  if (!issues.length) return el("p", "muted empty-monitor",
    complete ? "Inga aktiva problem" : "Begränsat underlag");
  const list = el("ul", "attention-list");
  const weather = issues.find(issue => issue.detail);
  const sorted = weather ? [weather, ...issues.filter(issue => issue !== weather)] : diverseIssues(issues);
  const limit = weather ? 1 : 3;
  for (const issue of sorted.slice(0, limit)) {
    const date = new Date(issue.sourceTime ?? issue.since).toISOString();
    const relative = el("span", "event-age", age(date, context.now));
    relative.dataset.age = date;
    const weatherTime = (label, value) => value && Number.isFinite(Date.parse(value))
      ? label + " " + dateAndTime.format(Date.parse(value))
      : null;
    const details = issue.detail && el("small", "weather-meta", [
      weatherTime("Publicerad", issue.detail.publishedAt), weatherTime("Levererad", issue.detail.retrievedAt)
    ].filter(Boolean).join(" · "), " · Tidskillnad mellan denna webbsida/tjänst och SMHI.se kan förekomma.");
    const row = el("li", issue.detail ? "weather-issue" : "",
      el("span", "event-mark " + issue.severity), relative,
      el("span", "event-system", [issue.system, issue.project].filter(Boolean).join(" / ")),
      el("span", "issue-text", issue.text, details));
    row.dataset.severity = issue.severity;
    list.append(row);
  }
  const notes = [issues.length > limit ? "+" + (issues.length - limit) + " ytterligare" : null,
    complete ? null : "Begränsat underlag"].filter(Boolean);
  return el("div", "attention-content", list,
    notes.length > 0 && el("small", "muted more-issues", notes.join(" · ")));
}
