import { el, isFresh, source, statusText } from "../hybrid/ui.js";
import { oddmintMode } from "./issues.js";
import { amounts, count, countText, denseCountFormat, elapsed, empty, field, label, listLimit, metric, metrics, name, notes, notKnown, pair, parts, quality, rows, section, status, table, timeFormat, tokenCount, valid } from "./widgets-ui.js";

const stages = {
  ideate: "Idéarbete", triage: "Triagering", investigate: "Utredning",
  implement: "Implementation", review: "Granskning", reject: "Avslag",
};
const compactStages = { ...stages, investigate: "Utred.", implement: "Impl.", review: "Gransk." };
const refinedStages = {
  ideate: "Ideation", triage: "Triage", investigate: "Investigation",
  implement: "Implementation", review: "Review", reject: "Rejection",
};

function refinedQuality(envelope, prefix = "") {
  if (isFresh(envelope)) return "";
  const state = field({
    stale: "Stale", offline: "Unavailable", disabled: "Disabled", notConfigured: "Not configured",
  }, envelope.status, "Unknown");
  const text = prefix ? prefix + " " + state.toLowerCase() : state;
  return envelope.data && ["stale", "offline"].includes(envelope.status) ? text + " · last known" : text;
}

function visibleValue(value, { partial = false } = {}) {
  const reading = tokenCount(partial && value === 0 ? null : value, partial);
  return el("span", value === 0 || !valid(value) ? "ow-dim" : "", reading);
}

function decisionMetric(title, value) {
  return metric(title, visibleValue(value), value > 0 ? "ow-emph" : "");
}

function visiblePair(today, week) {
  return el("span", "ow-value-pair", visibleValue(today),
    el("span", "ow-pair-divider", " / "), visibleValue(week));
}

function compactDuration(start, now) {
  const seconds = Math.floor((now - Date.parse(start)) / 1000);
  if (!valid(seconds) || seconds < 0) return notKnown;
  const minutes = Math.floor(seconds / 60);
  const hours = Math.floor(minutes / 60);
  const days = Math.floor(hours / 24);
  if (days) return days + "d " + hours % 24 + "h";
  if (hours) return hours + "h " + minutes % 60 + "m";
  return (minutes ? minutes + "m " : "") + seconds % 60 + "s";
}

function relativeWake(start, now) {
  const minutes = Math.floor((now - Date.parse(start)) / 60000);
  if (!valid(minutes) || minutes < -1) return notKnown;
  if (minutes < 1) return "just now";
  if (minutes < 60) return minutes + "m ago";
  const hours = Math.floor(minutes / 60);
  return hours < 24 ? hours + "h ago" : Math.floor(hours / 24) + "d ago";
}

function subjectName(value) {
  return typeof value === "string" && value.trim() ? label(value.split("/").at(-1), null) : null;
}

function agentWork(context, history) {
  const data = history.data;
  const active = rows(data?.active);
  const workAge = context.now - Date.parse(data?.workObservedAt);
  const freshWork = valid(workAge) ? workAge >= -5_000 && workAge <= 90_000 : isFresh(history);
  const reliable = context.connected === true && history.availability === "online" && freshWork && Array.isArray(data?.active);
  return {
    active, reliable, working: reliable && active.length > 0,
    idle: reliable && active.length === 0 && data.idleConfirmed === true,
  };
}

function agentIssue(queue, assessment) {
  const failures = queue.data?.stages?.implementation_error;
  if (assessment?.issues.some(issue => issue.rule === "agentFailed")) {
    return status(failures > 0 ? "Implementation errors · " + tokenCount(failures) : "Implementation errors", "error");
  }
  const recurring = rows(assessment?.issues).filter(issue => issue.rule === "agentRecurring");
  if (recurring.length === 0) return null;
  const subject = subjectName(recurring[0].project);
  return el("span", "ow-status ow-agent-issue", "Repeated failures",
    subject ? [" · ", name(subject, "", 23)] : null, recurring.length > 1 ? " · +" + (recurring.length - 1) : null);
}

function refinedAgent(context, queue, history, work, assessment) {
  const { active, working, idle } = work;
  const limit = listLimit(working ? active : [], 4, "more active runs");
  const details = el("ul", "ow-runs");
  for (const run of limit.visible) {
    const step = field(refinedStages, run.stage, "Unknown step");
    const project = subjectName(run.project) ?? "Unknown project";
    details.append(el("li", "", el("div", "ow-run-name", name(project, "Unknown project", 22),
      el("span", "ow-run-step", " · " + step)), el("strong", "", compactDuration(run.startedAt, context.now))));
  }
  const queues = queue.data?.stages;
  const data = history.data;
  const outcomes = [
    ["Flow steps", data?.today?.steps, data?.lastSevenDays?.steps],
    ["PR deliveries", data?.today?.implementations, data?.lastSevenDays?.implementations],
  ].map(([title, today, week]) => [title,
    visibleValue(today, { partial: data?.hasCompleteToday === false }),
    visibleValue(week, { partial: data?.hasCompleteSevenDays === false })]);
  return parts("ow-agent ow-refined",
    el("div", "ow-agent-live",
      el("div", "ow-work-summary",
        status(working ? "Working" : idle ? "Idle" : "Unknown", working ? "healthy" : "muted"),
        working ? el("strong", "ow-active-count", tokenCount(active.length) +
          (active.length === 1 ? " active run" : " active runs")) : null,
        limit.more,
        agentIssue(queue, assessment)),
      working ? details : null),
    el("div", "ow-queues",
      section("Automatic queue", metrics(
        metric("Investigations", visibleValue(queues?.queued_investigation)),
        metric("Implementations", visibleValue(queues?.queued_implementation)))),
      section("Owner decisions", metrics(
        decisionMetric("Investigations", queues?.awaiting_investigation_decision),
        decisionMetric("Implementations", queues?.awaiting_implementation_decision))),
      decisionMetric("Blocked", queue.data?.blocked)),
    el("div", "ow-agent-outcomes", table(["", "Today", "7d"], outcomes, "ow-throughput"),
      notes(refinedQuality(queue, "Queue"), refinedQuality(history, "History"))));
}

export function agent(context, variant, _presentation, assessment) {
  const queue = source(context, "agentController");
  const history = source(context, "agentHistory");
  const data = history.data;
  const work = agentWork(context, history);
  if (variant === "refined") return refinedAgent(context, queue, history, work, assessment);
  const { active, reliable, working, idle } = work;
  const workLabel = working ? count(active.length) + (active.length === 1 ? " verifierad körning" : " verifierade körningar")
    : idle ? "Idle" : "Inget bekräftat arbete";
  const runList = el("ul", "ow-runs");
  const limit = listLimit(active, 8, "körningar över visningsgränsen");
  const dense = limit.visible.length > 4 && variant === "compact";
  if (dense) runList.dataset.dense = "";
  for (const run of limit.visible) {
    const step = field(dense ? compactStages : stages, run.stage, "Okänt steg");
    const project = typeof run.project === "string" ? run.project.split("/").at(-1) : "Okänt projekt";
    const runName = el("div", "ow-run-name", el("span", "", step + " · "), name(project, "Okänt projekt", dense ? 13 : 32));
    runName.setAttribute("aria-label", field(stages, run.stage, "Okänt steg") + " · " + project);
    runList.append(el("li", "", runName, el("strong", "", elapsed(run.startedAt, context.now))));
  }
  const stagesData = queue.data?.stages;
  const throughput = [
    ["Produktiva steg", count(data?.today?.steps, data?.hasCompleteToday === false),
      count(data?.lastSevenDays?.steps, data?.hasCompleteSevenDays === false)],
    ["Verifierade till PR", count(data?.today?.implementations, data?.hasCompleteToday === false),
      count(data?.lastSevenDays?.implementations, data?.hasCompleteSevenDays === false)],
  ];
  return parts("ow-agent ow-" + variant,
    el("div", "ow-work-summary", status(workLabel, working ? "healthy" : "muted")),
    active.length ? el("div", "ow-active-runs", !reliable ? notes("Senast verifierade körningar") : null, runList, limit.more) : null,
    el("div", "ow-queues",
      section("Automatisk kö",
        metrics(metric("Utredning", countText(stagesData?.queued_investigation)), metric("Implementation", countText(stagesData?.queued_implementation)))),
      section("Ägarbeslut",
        metrics(metric("Utredning", countText(stagesData?.awaiting_investigation_decision)),
          metric("Implementation", countText(stagesData?.awaiting_implementation_decision)))),
      metric("Blockerade", countText(queue.data?.blocked), queue.data?.blocked > 0 ? "ow-emph" : "")),
    table(["", "Idag", "7 d"], throughput, "ow-throughput"),
    notes(quality(queue, "Kö"), quality(history, "Historik")));
}

const residentHealth = {
  healthy: ["Frisk", "healthy"], degraded: ["Försämrad", "attention"],
  failed: ["Fel", "error"], disabled: ["Avaktiverad", "muted"],
};
const residentWork = {
  working: ["Arbetar", "healthy"], idle: ["Idle", "muted"], disabled: ["Avaktiverad", "muted"],
};

export function residentHeading(context, variant) {
  const envelope = source(context, "resident");
  const refined = variant === "refined";
  const runtimeLabels = refined
    ? { ready: ["Ready", "healthy"], degraded: ["Degraded", "attention"], stopped: ["Runtime stopped", "error"] }
    : { ready: ["Igång", "healthy"], degraded: ["Försämrad", "attention"], stopped: ["Stoppad", "error"] };
  const [text, tone] = isFresh(envelope)
    ? field(runtimeLabels, envelope.data?.runtimeStatus, [refined ? "Unknown" : "Okänd", "muted"])
    : [refined ? refinedQuality(envelope) : statusText(envelope), "muted"];
  const indicator = el("span", "ow-resident-indicator", tone === "healthy" ? null : text);
  indicator.dataset.tone = tone;
  indicator.setAttribute("aria-label", "Resident runtime · " + text);
  const hasEnabled = rows(envelope.data?.instances).some(instance => instance.enabled === true);
  return el("span", "ow-resident-heading", indicator,
    hasEnabled ? el("span", "ow-resident-period", refined ? "Today / 7d" : "Idag / 7 d") : null);
}

function stateIndicator(text, tone, visible = true) {
  const dot = el("span", "ow-state-dot");
  dot.setAttribute("aria-hidden", "true");
  const state = status(visible ? text : "", tone);
  state.classList.add("ow-state-indicator");
  state.prepend(dot);
  if (!visible) state.setAttribute("aria-label", text);
  return state;
}

function residentReading(instance, context, fresh, issues) {
  const work = fresh && instance.running === true ? instance.activity : null;
  const workState = field({ working: ["Working", "healthy"], idle: ["Idle", "muted"] }, work, ["Unknown", "muted"]);
  const issue = issues.find(issue => issue.rule === "residentWakes" && issue.entity === instance.id ||
    issue.rule === "residentConnector" && issue.project === instance.id);
  const health = !fresh ? ["Health unknown", "muted"]
    : instance.running === false ? ["Worker missing", "error"]
    : instance.health === "failed" ? ["Failed", "error"]
    : instance.health === "degraded" ? ["Degraded", "attention"]
    : instance.health === "healthy" ? ["Healthy", "healthy"] : ["Health unknown", "muted"];
  return {
    instance,
    work: status(...workState),
    health,
    problem: fresh && health[1] === "healthy" && issue
      ? issue.rule === "residentWakes" ? "Wake failures" : "Integration fault"
      : null,
    lastWake: relativeWake(instance.lastWakeAt, context.now),
    wakes: visiblePair(instance.wakesToday, instance.wakesSevenDays),
    tokens: visiblePair(instance.todayTokens, instance.sevenDayTokens),
  };
}

function residentHealthIndicator(row, compact) {
  const indicator = stateIndicator(...row.health, !compact || !row.problem);
  return row.problem ? el("span", "ow-instance-health", indicator, status(row.problem, "attention")) : indicator;
}

function refinedResident(context, envelope, instances, assessment, maxInstances) {
  const limit = listLimit(instances, maxInstances, "more instances");
  const issues = rows(assessment?.issues).filter(issue => issue.system === "Resident");
  const fresh = isFresh(envelope);
  const readings = limit.visible.map(instance => residentReading(instance, context, fresh, issues));
  const globalFaults = issues.filter(issue => issue.rule === "residentConnector" && !issue.project);
  const warning = globalFaults.length
    ? status("Runtime integration fault" + (globalFaults.length > 1 ? " · " + globalFaults.length : ""), "attention") : null;
  const showTable = instances.length > 2;
  const display = showTable ? table(["Instance", "Work", "Health", "Last wake", "Wakes", "Tokens"],
    readings.map(row => [name(row.instance.name, label(row.instance.id), 17),
      row.work, residentHealthIndicator(row, true), row.lastWake, row.wakes, row.tokens]), "ow-resident-table")
    : el("div", "ow-resident-instances", ...readings.map(row => el("div", "ow-resident-instance",
      el("div", "ow-instance-title", name(row.instance.name, label(row.instance.id), 26)),
      el("div", "ow-instance-states", row.work, residentHealthIndicator(row, false)),
      el("div", "ow-instance-wake", "Last wake", el("strong", "", row.lastWake)),
      metrics(metric("Wakes", row.wakes), metric("Tokens", row.tokens)))));
  return parts("ow-resident ow-refined",
    readings.length ? display : empty(envelope.data?.enabledCount === 0 ? "No enabled instances" : "Instance data unavailable"),
    el("div", "ow-resident-footer", limit.more, warning));
}

export function resident(context, variant, presentation, assessment) {
  const envelope = source(context, "resident");
  const data = envelope.data;
  const instances = rows(data?.instances).filter(instance => instance.enabled === true)
    .toSorted((a, b) => label(a.name).localeCompare(label(b.name), "sv-SE"));
  if (variant === "refined") return refinedResident(context, envelope, instances, assessment, presentation?.residentInstances ?? 6);
  const limit = listLimit(instances, 8, "aktiverade instanser över visningsgränsen");
  const dense = limit.visible.length > 4;
  const splitColumns = limit.visible.length > 5;
  const format = splitColumns ? value => valid(value) && value >= 10000 ? denseCountFormat.format(value) : count(value) : count;
  const cells = limit.visible.map(instance => {
    const time = Date.parse(instance.lastWakeAt);
    const lastWake = valid(time) ? timeFormat.format(time) : notKnown;
    const wake = el("span", "", dense && valid(time) ? elapsed(instance.lastWakeAt, context.now) : lastWake);
    if (dense) wake.setAttribute("aria-label", "Senaste wake " + lastWake);
    const health = field(residentHealth, instance.health, ["Okänd hälsa", "muted"]);
    const work = field(residentWork, instance.activity, ["Okänt arbete", "muted"]);
    return [name(instance.name, label(instance.id), splitColumns ? 15 : 32),
      el("div", "ow-inst-states", status(...work), status(...health)), wake,
      pair(instance.wakesToday, instance.wakesSevenDays, format), pair(instance.todayTokens, instance.sevenDayTokens, tokenCount)];
  });
  const tables = el("div", "ow-resident-tables");
  if (dense) tables.dataset.dense = "";
  if (splitColumns) tables.dataset.split = "";
  const split = splitColumns ? Math.ceil(cells.length / 2) : cells.length;
  for (let index = 0; index < cells.length; index += split) {
    tables.append(table(["Instans", "Arbete / hälsa", dense ? "Wake" : "Senaste wake", "Wakes", "Tokens"],
      cells.slice(index, index + split), "ow-resident-table"));
  }
  return parts("ow-resident ow-" + variant, cells.length ? tables : empty(data?.enabledCount === 0 ? "Inga aktiverade instanser" : "Instansdata saknas"),
    limit.more);
}

function oddmintState(context) {
  const envelope = source(context, "oddmintBusiness");
  const overview = envelope.data?.overview;
  const live = source(context, "oddmint");
  const fallback = envelope.data?.hq;
  const board = envelope.data?.operations;
  const modeId = oddmintMode(envelope.data, live.data);
  const demo = modeId === "demo";
  const current = overview ?? (fallback ? {
    mode: fallback.mode, working: fallback.working, queued: fallback.queued,
    staffCount: Array.isArray(fallback.staff) ? fallback.staff.length : undefined, blocked: board?.blocked,
    ownerDecisions: board?.ownerDecisions, activeInitiatives: board?.activeInitiatives, completedToday: fallback.completedToday,
  } : undefined);
  return { envelope, modeId, demo, current };
}

export function oddmintHeading(context) {
  const { modeId, envelope } = oddmintState(context);
  const mode = field({ manual: "Manual", assisted: "Assisted", autonomous: "Autonomous", paused: "Paused", demo: "Demo" },
    modeId, "Unknown");
  const tone = ["demo", "paused"].includes(modeId) ? "attention" : "muted";
  return status(mode + (!isFresh(envelope) && envelope.data ? " · last known" : ""), tone);
}

export function oddmint(context, variant) {
  const { envelope, modeId, demo, current } = oddmintState(context);
  if (variant === "refined") {
    const real = demo ? null : current;
    return parts("ow-oddmint ow-refined",
      metrics(metric("Working / total", visiblePair(real?.working, real?.staffCount)),
        metric("Queued", visibleValue(real?.queued)),
        decisionMetric("Blocked", real?.blocked),
        decisionMetric("Decisions", real?.ownerDecisions),
        metric("Initiatives", visibleValue(real?.activeInitiatives)),
        metric("Runs · today / 7d UTC", visiblePair(real?.completedToday, real?.completedSevenDays))),
      notes(refinedQuality(envelope)));
  }
  const mode = field({ manual: "Manuell", assisted: "Assisterad", autonomous: "Autonom", paused: "Pausad", demo: "Demoläge" },
    modeId, "Okänt driftläge");
  const workforce = demo ? notKnown : pair(current?.working, current?.staffCount);
  return parts("ow-oddmint",
    el("div", "ow-work-summary", status(demo ? "Demoläge" : mode, demo || mode === "Pausad" ? "attention" : "muted"),
      notes(quality(envelope))),
    metrics(metric("Arbetar / totalt", workforce), metric("I kö", countText(current?.queued)),
      metric("Blockerade", countText(current?.blocked), current?.blocked > 0 ? "ow-emph" : ""),
      metric("Ägarbeslut", countText(current?.ownerDecisions), current?.ownerDecisions > 0 ? "ow-emph" : ""),
      metric("Aktiva initiativ", countText(current?.activeInitiatives))),
    metrics(metric("Körningar UTC · idag / 7 d", pair(current?.completedToday, current?.completedSevenDays)),
      metric("Intäkter · månad", amounts(current?.monthRevenue)), metric("Kostnader · månad", amounts(current?.monthCosts))));
}

export function serviceStatus(service, dense = false) {
  if (service.running === false) {
    if (service.expected === "running") return ["Oväntat stopp", "error"];
    if (service.expected === "stopped") return [dense ? "Avs. stopp" : "Avsiktligt stopp", "muted"];
    return [dense ? "Stopp · okänt" : "Stopp · okänd avsikt", "muted"];
  }
  if (service.running !== true) return ["Okänd", "muted"];
  if (service.readiness === "ready") return ["Kör · klar", "healthy"];
  if (service.readiness === "unready") return [dense ? "Kör · fel" : "Kör · readiness-fel", "error"];
  if (service.readiness === "notApplicable") return ["Kör · inget prov", "muted"];
  return [dense ? "Kör · prov ?" : "Kör · readiness okänd", "muted"];
}

export function refinedServiceStatus(service) {
  if (service.running === false) {
    if (service.expected === "running") return ["Unexpected stop", "error", true];
    if (service.expected === "stopped") return ["Intentional stop", "muted", false];
    return ["Stop intent unknown", "attention", true];
  }
  if (service.running !== true) return ["Status unknown", "attention", true];
  const unmanaged = ["unmanaged", "orphaned"].includes(service.management) || service.unmanagedCount > 0;
  if (service.readiness === "unready") return [unmanaged ? "Not ready · Unmanaged" : "Not ready", "error", true];
  if (unmanaged) return ["Unmanaged", "attention", true];
  if (service.expected === "stopped") return ["Unexpected run", "attention", true];
  if (service.management === "unknown") return ["Management unknown", "attention", true];
  if (service.readiness === "ready") return ["Ready", "healthy", false];
  if (service.readiness === "notApplicable") return ["No readiness probe", "no-probe", true];
  return ["Readiness unknown", "attention", true];
}

export function bq(context, variant) {
  const envelope = source(context, "services");
  const services = rows(envelope.data?.services).toSorted((a, b) => label(a.name).localeCompare(label(b.name), "sv-SE"));
  if (variant === "refined") {
    const limit = listLimit(services, 18, "more services");
    const grid = el("ul", "ow-services");
    grid.style.setProperty("--service-rows", Math.ceil(limit.visible.length / 2));
    if (services.length > 10) grid.dataset.dense = "";
    if (services.length > 14) grid.dataset.many = "";
    for (const service of limit.visible) {
      const [description, tone, showText] = refinedServiceStatus(service);
      const indicator = stateIndicator(description, tone, false);
      if (showText) indicator.setAttribute("aria-hidden", "true");
      const serviceName = name(service.name, "Unknown service", showText ? 23 : 36);
      if (tone === "muted") serviceName.classList.add("ow-dim");
      grid.append(el("li", "", indicator, serviceName, showText ? status(description, tone) : null));
    }
    return parts("ow-bq ow-refined", services.length ? grid : empty("Services unavailable"),
      el("div", "ow-bq-footer", notes(refinedQuality(envelope)), limit.more));
  }
  const limit = listLimit(services, 20, "tjänster över visningsgränsen");
  const grid = el("ul", "ow-services");
  const dense = services.length > 9;
  if (dense) grid.dataset.dense = "";
  if (services.length > 15) grid.dataset.many = "";
  for (const service of limit.visible) {
    const serviceLabel = status(...serviceStatus(service, dense));
    if (dense) serviceLabel.setAttribute("aria-label", serviceStatus(service)[0]);
    grid.append(el("li", "", name(service.name, "Okänd tjänst", dense ? 15 : 31), serviceLabel));
  }
  return parts("ow-bq ow-" + variant, notes(quality(envelope)),
    services.length ? grid : empty("Tjänstestatistik saknas"), limit.more);
}
