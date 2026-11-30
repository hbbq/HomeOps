import { el, isFresh, num, source } from "../hybrid/ui.js";
import { barChart, datesEndingAt, daySeries, linePlot } from "./widgets-charts.js";
import { count, countText, dayMs, empty, field, label, listLimit, metric, metrics, name, notes, notKnown, parts, quality, rows, section, status, stockholmDate, table, tokenCount, valid, wakaDuration, chartKey } from "./widgets-ui.js";
import { distributionRows } from "./widgets-distribution.js";

function temperatureRoom(point) {
  const room = label(point.deviceName, label(point.pointName, "Temperatur"));
  return room.replace(/^(motion|multipurpose) sensor\s*(?:[-–—:]\s*)?/i, "").trim() || room;
}

const temperatureFormat = new Intl.NumberFormat("sv-SE", { minimumFractionDigits: 1, maximumFractionDigits: 1 });

export function homeRoomReadings(measurements, issues = []) {
  const points = rows(measurements);
  const temperatures = points.filter(point => point.kind === "temperature");
  const batteryIssues = new Set(issues.filter(issue => issue.rule === "battery").map(issue => issue.entity));
  const lowBatteries = points.filter(point => point.kind === "battery" && batteryIssues.has(String(point.pointId)) &&
    valid(point.value) && point.stale === false && point.observationStatus === "confirmed");
  const deviceId = point => Number.isInteger(point.deviceId) && point.deviceId > 0 ? point.deviceId : null;
  const batteryByDevice = new Map();
  for (const battery of lowBatteries) {
    const id = deviceId(battery);
    if (id !== null) batteryByDevice.set(id, Math.min(battery.value, batteryByDevice.get(id) ?? Infinity));
  }
  const roomDevices = new Set(temperatures.map(deviceId).filter(id => id !== null));
  return {
    rooms: temperatures.map(point => ({
      point,
      battery: batteryByDevice.get(deviceId(point)),
      problem: sensorProblem(point),
    })),
    unassignedBatteries: lowBatteries.filter(point => !roomDevices.has(deviceId(point))).length,
  };
}

function sensorProblem(point) {
  if (["read-failed", "failed"].includes(point.observationStatus)) return "Sensor read failed";
  if (["device-not-listed", "not-reported", "missing"].includes(point.observationStatus)) return "Sensor reading missing";
  if (point.stale === true) return "Stale temperature";
  if (!valid(point.value)) return "Temperature unavailable";
  if (point.observationStatus !== "confirmed") return "Temperature unconfirmed";
  return null;
}

function roomWarning(text, type, visible) {
  const warning = el("span", "ow-room-flag " + type, visible);
  warning.setAttribute("aria-label", text);
  warning.setAttribute("role", "img");
  return warning;
}

const sensorLabels = {
  "Sensor read failed": "Read failed",
  "Sensor reading missing": "Missing",
  "Stale temperature": "Stale",
  "Temperature unavailable": "Unavailable",
  "Temperature unconfirmed": "Unconfirmed",
};

export function home(context, variant, presentation, assessment) {
  const envelope = source(context, "home");
  const refined = variant === "refined";
  const { rooms, unassignedBatteries } = homeRoomReadings(envelope.data?.measurements, refined && isFresh(envelope) ? assessment?.issues : []);
  const limit = listLimit(rooms, presentation?.homeRooms ?? 15, refined ? "more rooms" : "rum över visningsgränsen");
  const grid = el("ul", "ow-home-grid");
  if (limit.visible.length > 6) grid.dataset.dense = "";
  if (limit.visible.length > (refined ? 9 : 12)) grid.dataset.many = "";
  for (const { point, battery, problem } of limit.visible) {
    const room = temperatureRoom(point);
    const history = rows(point.history).map(sample => ({ x: Date.parse(sample.timestamp), y: sample.value }));
    const plotPoints = refined
      ? history.filter(sample => valid(sample.x) && valid(sample.y) && sample.x >= context.now - dayMs && sample.x <= context.now)
      : history;
    const enoughHistory = !refined || new Set(plotPoints.map(sample => sample.x)).size > 1;
    const graph = enoughHistory ? linePlot([{ points: plotPoints, tone: "ow-teal" }], {
      label: "Temperaturtrend för " + room + ", senaste 24 timmarna", height: 24, range: [context.now - dayMs, context.now],
    }) : null;
    const reading = valid(point.value) ? (refined ? temperatureFormat.format(point.value) : num(point.value)) + "°" : notKnown;
    const roomLength = refined ? (limit.visible.length > 6 ? 13 : 25) : (limit.visible.length > 8 ? 17 : 34);
    const roomName = name(room, "Temperatur", roomLength);
    const legacyStatus = point.stale === true ? "Inaktuell"
      : point.observationStatus && point.observationStatus !== "confirmed" ? "Obekräftad" : null;
    const roomLabel = refined ? el("div", "ow-room-name",
      el("div", "ow-room-label", roomName, problem ? el("span", "ow-room-quality", sensorLabels[problem]) : null),
      problem ? roomWarning(problem, "ow-sensor-flag", "⚠") : null,
      valid(battery) ? roomWarning("Low battery · " + num(battery) + " %", "ow-battery-flag") : null)
      : el("div", "ow-room-name", roomName, legacyStatus ? el("span", "ow-room-quality", legacyStatus) : null);
    grid.append(el("li", "", roomLabel, el("strong", "ow-room-value" + (refined && problem ? " ow-dim" : ""), reading),
      el("div", "ow-spark", graph)));
  }
  const acquisition = source(context, "acquisition");
  const smartThings = rows(acquisition.data?.integrations).find(integration => integration.id === "smartThings");
  const acquisitionLabel = refined && isFresh(acquisition) && assessment?.issues.some(issue =>
    issue.rule === "acquisition" && issue.entity === "smartThings") ? field({
    partial: "Sensor collection partial", offline: "Sensor collection unavailable",
  }, smartThings?.status) : null;
  return parts("ow-home ow-" + variant, rooms.length ? grid : empty(refined ? "Temperature data unavailable" : "Temperaturdata saknas"),
    limit.more, notes(unassignedBatteries ? "Low battery · " + unassignedBatteries + " unassigned" : null,
      acquisitionLabel, quality(envelope)));
}

function gitStatus(primary) {
  const operation = field({ merge: "Merge", rebase: "Rebase", cherryPick: "Cherry-pick", revert: "Revert" }, primary?.operation);
  if (primary?.conflictedFiles > 0) {
    const conflict = status("Konflikt", "error");
    return operation ? el("div", "ow-git-operation", conflict, status(operation, "attention")) : conflict;
  }
  if (operation) return status(operation, "attention");
  return field({
    clean: ["Ren", "muted"], dirty: ["Ändrad", "work"], missing: ["Saknas", "error"], timeout: ["Timeout", "error"],
    permissionDenied: ["Åtkomstfel", "error"], unavailable: ["Otillgänglig", "error"], bare: ["Ingen katalog", "muted"],
  }, primary?.status, ["Okänd", "muted"]);
}

function refinedGitStatus(tree, dense) {
  const operation = field({
    merge: "Merge", rebase: "Rebase", cherryPick: dense ? "Pick" : "Cherry-pick", revert: "Revert",
  }, tree?.operation);
  if (tree?.conflictedFiles > 0) return status(["Conflict", operation].filter(Boolean).join(" · "), "error");
  if (operation) return status(operation, "attention");
  const known = field({ clean: ["Clean", "healthy"], dirty: ["Changed", "attention"] }, tree?.status);
  if (known) {
    const indicator = el("span", "ow-git-indicator");
    indicator.dataset.tone = known[1];
    indicator.setAttribute("role", "img");
    indicator.setAttribute("aria-label", known[0]);
    return indicator;
  }
  return status(field({
    missing: "Missing", timeout: "Timeout", permissionDenied: "Access denied", unavailable: "Unavailable",
    bare: "No worktree",
  }, tree?.status, "Unknown"), tree?.status === "bare" ? "muted" : "attention");
}

export function workspaceReading(tree) {
  const untracked = valid(tree?.untrackedFiles) ? tree.untrackedFiles : null;
  if (tree?.upstreamStatus === "noUpstream") return { untracked, ahead: null, upstream: "absent" };
  const ahead = tree?.upstreamStatus === "localTracking" && valid(tree.ahead) ? tree.ahead : null;
  return { untracked, ahead, upstream: ahead === null ? "unknown" : "tracked" };
}

function refinedGitCell(value, tone, unknownLabel, prefix = "") {
  if (value === 0) return "";
  if (!valid(value)) {
    const unknown = el("span", "ow-dim", "?");
    unknown.setAttribute("aria-label", unknownLabel);
    return unknown;
  }
  return el("span", tone, prefix + tokenCount(value));
}

function refinedWorkspaceRow(repoName, tree, dense) {
  const { untracked, ahead, upstream } = workspaceReading(tree);
  const repoLabel = name(repoName, "Unknown repo", dense ? 11 : 22);
  if (tree?.status === "clean" && !tree.operation && !(tree.conflictedFiles > 0)) repoLabel.classList.add("ow-dim");
  if (tree?.status === "dirty") repoLabel.classList.add("ow-repo-changed");
  const aheadCell = upstream === "absent"
    ? Object.assign(el("span", "ow-dim", "—"), { ariaLabel: "No upstream" })
    : refinedGitCell(ahead, "ow-ahead", "Ahead unavailable", "↑");
  return [repoLabel, refinedGitStatus(tree, dense),
    refinedGitCell(untracked, "ow-untracked", "Untracked unavailable"), aheadCell];
}

export function workspace(context, variant, presentation) {
  const envelope = source(context, "gitLocal");
  const repositories = rows(envelope.data?.repositories).filter(repo => typeof repo.name === "string")
    .toSorted((left, right) => left.name.localeCompare(right.name, "sv-SE"));
  const readings = repositories.map(repo => [repo.name, rows(repo.worktrees).find(tree => tree.kind === "primary")]);
  const refined = variant === "refined";
  const limit = listLimit(readings, presentation?.workspaceRepositories ?? 24,
    refined ? "more repositories" : "repon över visningsgränsen");
  const dense = readings.length > (refined ? 10 : 12);
  const tables = el("div", "ow-workspace-tables");
  if (dense) tables.dataset.dense = "";
  const split = dense ? Math.ceil(limit.visible.length / 2) : limit.visible.length;
  const cells = limit.visible.map(([repoName, tree]) => {
    if (refined) return refinedWorkspaceRow(repoName, tree, dense);
    const state = gitStatus(tree);
    const indicator = Array.isArray(state) ? status(...state) : state;
    const ahead = tree?.upstreamStatus === "noUpstream" ? status("Ingen ref", "muted")
      : tree?.upstreamStatus === "localTracking" && valid(tree.ahead) ? countText(tree.ahead, "ow-ahead") : status("Okänd", "muted");
    const repoLabel = name(repoName, "Okänt repo", dense ? 16 : 36);
    if (tree?.status === "clean" && !tree.operation && !(tree.conflictedFiles > 0)) repoLabel.classList.add("ow-dim");
    if (tree?.status === "dirty") repoLabel.classList.add("ow-repo-changed");
    return [repoLabel, indicator, countText(tree?.untrackedFiles, "ow-untracked"), ahead];
  });
  for (let index = 0; index < cells.length; index += split) {
    const headers = refined ? ["Repo", "Status", "Untracked", "Ahead"] : ["Repo", "Läge", dense ? "Osp." : "Ospårade", "Ahead"];
    tables.append(table(headers,
      cells.slice(index, index + split), "ow-repo-table"));
  }
  return parts("ow-workspace ow-" + variant, notes(quality(envelope)),
    readings.length ? tables : empty(refined ? "Repository status unavailable" : "Repoöversikt saknas"), limit.more);
}

const isUnattributedProject = project => typeof project.name !== "string" || !project.name.trim() ||
  /^unknown(?: project)?$/i.test(project.name);

export function wakaProjectRows(data, limit = 6) {
  const full = Array.isArray(data?.projectBreakdown);
  const projects = rows(full ? data.projectBreakdown : data?.projects)
    .filter(project => valid(project.seconds) && project.seconds >= 0)
    .toSorted((a, b) => b.seconds - a.seconds);
  const attributed = projects.filter(project => !isUnattributedProject(project));
  const unattributed = projects.filter(isUnattributedProject);
  const leading = attributed.slice(0, limit).map(project => ({ label: project.name, value: project.seconds }));
  const other = attributed.slice(limit);
  const totalDuration = items => items.reduce((total, project) => total + project.seconds, 0);
  if (unattributed.length) leading.push({ label: "Unattributed", value: totalDuration(unattributed) });
  if (other.length) leading.push({ label: "Other", value: totalDuration(other) });
  return { entries: leading, complete: full && data.projectBreakdownComplete === true };
}

function commitsKey(tone, name, points, incomplete) {
  const known = points.filter(point => valid(point.y));
  const partial = incomplete || known.length < points.length;
  const total = known.reduce((sum, point) => sum + point.y, 0);
  const readable = known.length && (total > 0 || !partial) ? tokenCount(total, partial) : notKnown;
  const key = chartKey(tone, "");
  key.append(name, " · ", el("strong", total === 0 ? "ow-dim" : "", readable));
  return key;
}

function refinedDevelopment(git, github, waka, days, gitDays, wakaDays, projects) {
  const [local, published] = gitDays;
  // A partial local inventory can establish a lower bound, including on days with some activity.
  // A zero in that inventory cannot establish that the whole workspace had no commits.
  const localIncomplete = git.data?.historyComplete === false;
  const localDays = localIncomplete
    ? { ...local, points: local.points.map(point => point.y === 0 ? { ...point, y: null } : point) }
    : local;
  const chartOptions = { weekdays: true, highlightToday: true };
  const wakaSection = section(null,
    el("div", "ow-waka-header", el("h3", "ow-subtitle", "WakaTime"),
      metrics(metric("Today", wakaDuration(waka.data?.todaySeconds)), metric("7d", wakaDuration(waka.data?.sevenDaySeconds)))),
    barChart(wakaDays, days, { ...chartOptions, label: "Recorded activity · 7d", format: wakaDuration }),
    projects.entries.length
      ? distributionRows(projects.entries, wakaDuration, 1, { tone: "ow-purple", labelLength: 38 })
      : empty("Project activity unavailable"),
    notes(quality(waka), waka.data?.complete === false ? "Partial activity" : "",
      waka.data && !projects.complete ? "Partial project coverage" : ""));
  if (projects.entries.length > 7) wakaSection.dataset.dense = "";
  return parts("ow-development ow-refined",
    section(null,
      el("div", "ow-legend", el("span", "ow-subtitle", "Commits · 7d"),
        commitsKey("ow-blue", "Local", localDays.points, localIncomplete),
        commitsKey("ow-teal", "GitHub", published.points, false)),
      barChart([localDays, published], days, { ...chartOptions, valueLabels: true,
        label: "Commits per day · local history and published GitHub default branches", format: tokenCount }),
      notes(quality(git, "Local"), localIncomplete ? "Partial local history" : "",
        quality(github, "GitHub"), github.data?.coverage === false ? "Partial GitHub coverage" : "")),
    wakaSection);
}

export function development(context, variant, presentation = {}) {
  const git = source(context, "gitLocal");
  const github = source(context, "gitHub");
  const waka = source(context, "wakaTime");
  const local = git.data;
  const published = github.data;
  const tracked = waka.data;
  const days = datesEndingAt(stockholmDate.format(context.now), 7);
  const gitPartial = local?.historyComplete === false;
  const githubPartial = published?.coverage === false;
  const wakaPartial = tracked?.complete === false;
  const gitDays = [
    { name: "Lokalt", tone: "ow-blue", points: daySeries(local?.days, days, row => row?.commits) },
    { name: "GitHub", tone: "ow-teal", points: daySeries(published?.days, days, row => row?.commits) },
  ];
  const wakaDays = [{ tone: "ow-purple", points: daySeries(tracked?.days, days, row => row?.seconds) }];
  const projects = wakaProjectRows(tracked, presentation.wakaTimeProjects);
  if (variant === "refined") return refinedDevelopment(git, github, waka, days, gitDays, wakaDays, projects);

  return parts("ow-development ow-" + variant,
    section(null,
      metrics(metric("Lokalt idag", count(local?.todayCommits, gitPartial)),
        metric("Lokalt 7 d", count(local?.sevenDayCommits, gitPartial)),
        metric("GitHub 7 d", count(published?.sevenDayCommits, githubPartial))),
      barChart(gitDays, days, { label: "Lokala commits och publicerade commits per dag" }),
      el("div", "ow-legend", chartKey("ow-blue", "Lokala commits"), chartKey("ow-teal", "GitHub · default branch")),
      notes(quality(git, "Lokalt"), gitPartial ? "Lokal historik delvis" : "",
        quality(github, "GitHub"), githubPartial ? "GitHub delvis" : "")),
    section("WakaTime",
      metrics(metric("Idag", wakaDuration(tracked?.todaySeconds)), metric("7 d", wakaDuration(tracked?.sevenDaySeconds))),
      barChart(wakaDays, days, { label: "Registrerad utvecklingsaktivitet per dag", format: wakaDuration }),
      notes(quality(waka), wakaPartial ? "Aktivitet delvis rapporterad" : "",
        tracked && !projects.complete ? "Ofullständig projektfördelning" : ""),
      projects.entries.length ? distributionRows(projects.entries, wakaDuration, projects.entries.length > 11 ? 3 : 2)
        : empty("Projekttid saknas")));
}
