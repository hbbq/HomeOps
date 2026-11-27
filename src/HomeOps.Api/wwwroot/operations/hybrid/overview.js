import { age, compact, el, fragment, isFresh, items, num, source, statusText } from "./ui.js";

const locale = "sv-SE";
const temperatureFormat = new Intl.NumberFormat(locale, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
const countFormat = new Intl.NumberFormat(locale, { maximumFractionDigits: 0 });

const runStages = {
  ideate: "Idéarbete",
  triage: "Triagering",
  investigate: "Utredning",
  implement: "Implementation",
  review: "Granskning",
  reject: "Avslag",
};

const oddmintMode = {
  manual: "Manuell",
  assisted: "Assisterad",
  autonomous: "Autonom",
};
const oddmintPeriod = {
  work: "Arbetstid",
  worktime: "Arbetstid",
  none: "Arbetstid",
  morningBreak: "Förmiddagsrast",
  lunch: "Lunch",
  afternoonBreak: "Eftermiddagsrast",
};
const staffStates = {
  active: ["good", "Arbetar"],
  working: ["good", "Arbetar"],
  handlingOwnerRequest: ["good", "Ägaruppdrag"],
  queued: ["info", "I kö"],
  idle: ["muted", "Idle"],
  unknown: ["muted", "Okänt"],
};
const residentHealth = {
  healthy: ["good", "Frisk"],
  degraded: ["warn", "Avvikelse"],
  failed: ["bad", "Fel"],
  disabled: ["muted", "Avaktiverad"],
  unknown: ["muted", "Okänd hälsa"],
};
const residentActivity = {
  working: ["good", "Arbetar"],
  idle: ["muted", "Idle"],
  disabled: ["muted", "Avaktiverad"],
  unknown: ["muted", "Okänd aktivitet"],
};
const gitStates = {
  clean: ["good", "Ren"],
  dirty: ["info", "Ändrad"],
  missing: ["bad", "Saknas"],
  timeout: ["bad", "Timeout"],
  bare: ["muted", "Bare repo"],
  permissionDenied: ["bad", "Åtkomstfel"],
  unavailable: ["bad", "Otillgänglig"],
  unknown: ["muted", "Okänd"],
};

function nonnegative(value) {
  return Number.isFinite(value) && value >= 0;
}

function textValue(value, fallback = "—") {
  return typeof value === "string" && value.trim() ? value : fallback;
}

function current(context, envelope) {
  return context.connected && isFresh(envelope);
}

function quality(context, envelope) {
  if (!context.connected) return "Anslutning saknas";
  return isFresh(envelope) ? "" : statusText(envelope);
}

function empty(label) {
  return el("p", "ov-empty", label);
}

function state(label, tone = "muted") {
  const node = el("span", "ov-state", label);
  node.dataset.tone = tone;
  return node;
}

function nameOnly(label) {
  if (typeof label !== "string") return "Okänt projekt";
  return textValue(label.split("/").at(-1), "Okänt projekt");
}

function finiteCount(value, prefix = "") {
  if (!nonnegative(value)) return "—";
  return prefix + (value >= 10000 ? compact(value) : countFormat.format(value));
}

function countCell(value, prefix = "") {
  const node = el("td", "ov-number", finiteCount(value, prefix));
  if (value >= 10000) node.setAttribute("aria-label", prefix + countFormat.format(value));
  return node;
}

function labelCount(label, value, tone = "", prefix = "") {
  const node = el("div", "ov-label-count", el("span", "", label),
    el("strong", "ov-number", finiteCount(value, prefix)));
  if (tone) node.dataset.tone = tone;
  return node;
}

function temperatureRoom(point) {
  const label = textValue(point.deviceName, textValue(point.pointName, "Temperatur"));
  return label.replace(/^(motion|multipurpose) sensor\s+(?:[-–—:]\s*)?/i, "").trim() || label;
}

function renderTemperatures(context) {
  const home = source(context, "home");
  const points = items(home.data?.measurements).filter(point => point?.kind === "temperature");
  const labels = new Map();
  for (const point of points) {
    const room = temperatureRoom(point);
    labels.set(room, (labels.get(room) ?? 0) + 1);
  }
  const display = points.slice(0, points.length > 8 ? 7 : 8);
  const isOld = !current(context, home);
  const oldCount = points.filter(point => isOld || point.stale === true).length;
  const unconfirmedCount = points.filter(point => !isOld && point.stale !== true && point.observationStatus !== "confirmed").length;
  const row = el("ul", "ov-temperatures");
  for (const point of display) {
    const room = temperatureRoom(point);
    const label = labels.get(room) > 1 ? textValue(point.deviceName, room) + " · " + textValue(point.pointName) : room;
    const measurement = Number.isFinite(point.value) ? temperatureFormat.format(point.value) + "°" : "—";
    const old = isOld || point.stale === true;
    const isUnconfirmed = point.observationStatus !== "confirmed";
    const reading = el("div", "ov-room-value", el("strong", "ov-number", measurement));
    const entry = el("li", "ov-room", el("span", "", label), reading);
    if (old || isUnconfirmed) {
      entry.dataset.tone = "warn";
      const note = old ? "inaktuell" : "observation obekräftad";
      const marker = el("small", "ov-room-warning", old ? "◷" : "?");
      marker.setAttribute("aria-hidden", "true");
      reading.append(marker);
      entry.setAttribute("aria-label", [label, measurement, note].join(", "));
    }
    row.append(entry);
  }
  if (display.length < points.length) row.append(el("li", "ov-room ov-overflow", el("span", "", "+" + (points.length - display.length) + " rum")));
  const readingStatus = [oldCount ? num(oldCount) + " ◷ inaktuella" : "",
    unconfirmedCount ? num(unconfirmedCount) + " ? obekräftade" : ""].filter(Boolean).join(" · ");
  return {
    meta: quality(context, home) || readingStatus || (points.length ? num(points.length) + " rum" : ""),
    body: points.length ? row : empty("Temperaturdata saknas"),
  };
}

function getWorkspaceRows(data, scope) {
  const repositories = items(data?.repositories).filter(repo => typeof repo?.name === "string" && repo.name.length);
  repositories.sort((a, b) => a.name.localeCompare(b.name, locale));
  if (scope === "linked") {
    return repositories.flatMap(repo => items(repo.worktrees)
      .filter(tree => tree?.kind === "agentController" || tree?.kind === "other")
      .map(tree => ({ name: repo.name, tree })));
  }
  return repositories.map(repo => ({ name: repo.name, tree: items(repo.worktrees).find(tree => tree?.kind === "primary") }));
}

function gitStatus(tree) {
  if (nonnegative(tree?.conflictedFiles) && tree.conflictedFiles > 0) return ["bad", "Konflikt"];
  return Object.hasOwn(gitStates, tree?.status) ? gitStates[tree.status] : gitStates.unknown;
}

function workspaceRow(row, linked) {
  const { name, tree } = row;
  const net = tree?.trackedNet;
  const headAvailable = net && tree?.lineStatsStatus !== "noHead";
  const [tone, label] = gitStatus(tree);
  const sync = tree?.upstreamStatus === "localTracking"
    ? countCell(tree.ahead)
    : el("td", "ov-number ov-sync-status", tree?.upstreamStatus === "noUpstream" ? "Saknas" : tree ? "Okänd" : "—");
  const issue = linked && tree?.kind === "agentController" && typeof tree.branch === "string"
    ? /(?:^|\/)agent\/(\d{1,10})(?:$|\/)/.exec(tree.branch)?.[1] : null;
  const category = tree?.kind === "agentController" ? "AgentWork" : "Annan worktree";
  const linkedLabel = issue ? category + " · #" + issue : category;
  const key = linked ? el("div", "ov-worktree-name", el("strong", "", name),
    el("span", "", linkedLabel)) : el("strong", "", name);
  return el("tr", "",
    el("th", "ov-repo-name", key), el("td", "ov-repo-state", state(label, tone)),
    countCell(tree?.changedFiles), countCell(headAvailable ? net.addedLines : null, "+"),
    countCell(headAvailable ? net.removedLines : null, "−"), countCell(tree?.untrackedFiles), sync);
}

function renderWorkspace(context, options = {}) {
  const git = source(context, "gitLocal");
  const linked = options.scope === "linked";
  const rows = getWorkspaceRows(git.data, options.scope);
  const limit = Number.isSafeInteger(options.limit) && options.limit > 0 ? options.limit : linked ? 7 : 12;
  if (linked) rows.sort((a, b) => Number(b.tree.status === "dirty") - Number(a.tree.status === "dirty"));
  const shown = rows.slice(0, limit);
  const dirty = new Set(rows.filter(({ tree }) => tree?.status === "dirty").map(({ name }) => name)).size;
  const unknown = new Set(rows.filter(({ tree }) => tree?.status !== "clean" && tree?.status !== "dirty").map(({ name }) => name)).size;
  const summary = rows.length
    ? [num(dirty) + (dirty === 1 ? " repo" : " repon") + (linked ? " med ändrade worktrees" : " med ändringar"),
      unknown ? num(unknown) + (unknown === 1 ? " okänt" : " okända") : "", quality(context, git)].filter(Boolean).join(" · ")
    : quality(context, git);
  if (!rows.length) {
    const message = Array.isArray(git.data?.repositories) ? "Inga arbetskataloger i urvalet" : "Git-status saknas";
    return { meta: summary, body: empty(message) };
  }
  const head = el("thead", "", el("tr", "", ...["Repo", "Läge", "Filer", "+ Rad", "− Rad", "Ospår.", "Före"].map(label => el("th", "", label))));
  const body = el("tbody", "", ...shown.map(row => workspaceRow(row, linked)));
  const table = el("table", "ov-workspace-table", head, body);
  table.dataset.scope = linked ? "linked" : "primary";
  table.dataset.density = shown.length > 10 ? "tight" : "normal";
  table.setAttribute("aria-label", "Arbetskataloger med unika ändrade filer, spårade rader relativt HEAD, ospårade filer och commits före känd upstream");
  const notice = shown.length < rows.length
    ? el("p", "ov-workspace-note", "+" + num(rows.length - shown.length) + " arbetskataloger utanför tabellens visningsgräns")
    : null;
  return { meta: summary, body: notice ? fragment(table, notice) : table };
}

function workQueueGroup(title, firstLabel, first, secondLabel, second, tone = "") {
  const group = el("div", "ov-agent-group", el("h3", "", title),
    labelCount(firstLabel, first, nonnegative(first) && first > 0 ? tone : ""),
    labelCount(secondLabel, second, nonnegative(second) && second > 0 ? tone : ""));
  return group;
}

function renderAgent(context) {
  const queue = source(context, "agentController");
  const history = source(context, "agentHistory");
  const observed = current(context, history) && Array.isArray(history.data?.active);
  const active = observed ? items(history.data.active).filter(run => run && typeof run === "object") : [];
  const status = !observed ? "Aktivt arbete okänt"
    : active.length ? num(active.length) + " verifierade pågående" : "0 pågående · Inget bekräftat arbete";
  const running = el("div", "ov-agent-running", state(status, active.length ? "good" : "muted"));
  if (active.length) {
    const runs = el("ul", "ov-agent-runs");
    for (const run of active.slice(0, 2)) {
      const stage = Object.hasOwn(runStages, run.stage) ? runStages[run.stage] : "Okänt steg";
      const date = typeof run.startedAt === "string" ? Date.parse(run.startedAt) : NaN;
      const duration = Number.isFinite(date) && date <= context.now ? age(run.startedAt, context.now) : "—";
      const label = run.project ? stage + " · " + nameOnly(run.project) : stage;
      runs.append(el("li", "", el("span", "", label), el("strong", "ov-number", duration)));
    }
    if (active.length > 2) runs.dataset.more = "+" + num(active.length - 2);
    running.append(runs);
  }
  const stages = queue.data?.stages;
  const queues = el("div", "ov-agent-queues",
    workQueueGroup("Automatisk kö", "Utredning", stages?.queued_investigation, "Implementation", stages?.queued_implementation, "info"),
    workQueueGroup("Ägarbeslut", "Utredning", stages?.awaiting_investigation_decision, "Implementation", stages?.awaiting_implementation_decision, "warn"),
    workQueueGroup("Hinder", "Blockerade", queue.data?.blocked, "Behöver underlag", stages?.needs_input, "warn"));
  const partial = history.data?.hasCompleteToday === false;
  const today = el("div", "ov-agent-today", el("span", "", partial ? "Idag · delvis" : "Idag"),
    labelCount("Produktiva steg", history.data?.today?.steps, "", partial ? "≥" : ""),
    labelCount("Verifierade till PR", history.data?.today?.implementations, "", partial ? "≥" : ""));
  const unavailable = [[queue, "Kö"], [history, "Körhistorik"]]
    .map(([envelope, label]) => quality(context, envelope) ? label + " " + quality(context, envelope).toLowerCase() : "").filter(Boolean);
  return { meta: unavailable.join(" · "), body: fragment(running, queues, today) };
}

function staffView(liveHq, businessHq, preferLive) {
  const statuses = new Map(items(businessHq?.staff).filter(person => person?.name)
    .map(person => [person.name, person.workState]));
  if (preferLive && Array.isArray(liveHq?.staff)) {
    return items(liveHq.staff).filter(person => person?.name).map(person => ({
      name: person.name, role: person.role, workState: person.status === "active" && statuses.get(person.name) === "handlingOwnerRequest"
        ? "handlingOwnerRequest" : person.status,
    }));
  }
  return items(businessHq?.staff).filter(person => person?.name)
    .map(person => ({ name: person.name, role: person.role, workState: person.workState }));
}

function renderOddmint(context) {
  const live = source(context, "oddmint");
  const operations = source(context, "oddmintBusiness");
  const hq = operations.data?.hq;
  const board = operations.data?.operations;
  const quant = operations.data?.quant;
  const latestLive = current(context, live) || !current(context, operations) && Boolean(live.data);
  const demo = latestLive ? live.data?.isDemo === true : operations.data?.isDemo === true;
  const modeModel = latestLive ? live.data?.mode : hq?.mode;
  const mode = demo ? "Demoläge" : Object.hasOwn(oddmintMode, modeModel) ? oddmintMode[modeModel] : "Okänt driftläge";
  const oddtime = latestLive ? live.data?.oddtime : hq?.oddtime;
  const period = latestLive ? live.data?.schedule : Object.hasOwn(oddmintPeriod, hq?.workPeriod) ? oddmintPeriod[hq.workPeriod] : null;
  const staff = demo ? [] : staffView(live.data, current(context, operations) || !latestLive ? hq : null, latestLive);
  const working = latestLive ? live.data?.activeCount
    : Array.isArray(hq?.staff) && staff.every(person => ["working", "handlingOwnerRequest", "queued", "idle"].includes(person.workState))
      ? staff.filter(person => person.workState === "working" || person.workState === "handlingOwnerRequest").length : null;
  const queued = latestLive ? live.data?.queuedCount : hq?.queued;
  const clock = el("div", "ov-odd-clock", el("strong", "ov-number", textValue(oddtime)),
    el("span", "", [mode, textValue(period, "")].filter(Boolean).join(" · ")),
    el("span", "", [finiteCount(working) + " arbetar", finiteCount(queued) + " i kö"].join(" · ")));
  const staffLimit = 12;
  const isCeo = member => member.name === "Mona" || (typeof member.role === "string" && member.role.toLowerCase() === "ceo");
  const sortedStaff = staff.toSorted((a, b) => Number(isCeo(b)) - Number(isCeo(a)));
  const staffShown = sortedStaff.slice(0, staff.length > staffLimit ? staffLimit - 1 : staffLimit);
  const workforce = el("ul", "ov-staff");
  for (const member of staffShown) {
    const [tone, label] = Object.hasOwn(staffStates, member.workState) ? staffStates[member.workState] : staffStates.unknown;
    workforce.append(el("li", "", el("strong", "", member.name), state(label, tone)));
  }
  if (staffShown.length < staff.length) workforce.append(el("li", "ov-overflow", "+" + num(staff.length - staffShown.length) + " fler"));
  const work = el("div", "ov-odd-work",
    labelCount("Redo", board?.ready, board?.ready > 0 ? "info" : ""),
    labelCount("Blockerade", board?.blocked, board?.blocked > 0 ? "warn" : ""),
    labelCount("Ägarbeslut", board?.ownerDecisions, board?.ownerDecisions > 0 ? "warn" : ""),
    labelCount("Ägaråtgärder", board?.ownerActions, board?.ownerActions > 0 ? "warn" : ""),
    labelCount("Aktiva initiativ", board?.activeInitiatives),
    labelCount("Körningar idag UTC", hq?.completedToday),
    labelCount(quant?.paused ? "Paper öppna · pausat" : "Paper öppna", quant?.activeExperiments));
  const availability = [[live, "HQ"], [operations, "Operations"]]
    .map(([envelope, label]) => quality(context, envelope) ? label + " " + quality(context, envelope).toLowerCase() : "").filter(Boolean);
  return {
    meta: availability.join(" · "),
    body: fragment(clock, workforce.childElementCount ? workforce
      : empty(demo ? "Demoläge · inga verkliga medarbetarstatusar" : "Medarbetarstatus saknas"), work),
  };
}

function renderResident(context) {
  const resident = source(context, "resident");
  const all = items(resident.data?.instances).filter(instance => instance?.enabled === true);
  const limit = 6;
  const display = all.slice(0, all.length > limit ? limit - 1 : limit);
  const list = el("ul", "ov-residents");
  for (const instance of display) {
    const [activityTone, activityLabel] = Object.hasOwn(residentActivity, instance.activity)
      ? residentActivity[instance.activity] : residentActivity.unknown;
    const [healthTone, healthLabel] = Object.hasOwn(residentHealth, instance.health)
      ? residentHealth[instance.health] : residentHealth.unknown;
    list.append(el("li", "", el("strong", "", textValue(instance.name, "Namnlös instans")),
      state(activityLabel, activityTone), state(healthLabel, healthTone)));
  }
  if (display.length < all.length) list.append(el("li", "ov-overflow", "+" + num(all.length - display.length) + " fler"));
  const reason = resident.data?.enabledCount === 0 ? "Inga instanser aktiverade" : "Aktiverade instansers tillstånd saknas";
  return { meta: quality(context, resident), body: all.length ? list : empty(reason) };
}

export const overviewWidgets = {
  temperatures: { title: "Inomhus", render: renderTemperatures },
  workspace: { title: "Workspace Status", render: renderWorkspace },
  agent: { title: "AgentController", cadence: "minute", render: renderAgent },
  oddmint: { title: "Oddmint", render: renderOddmint },
  resident: { title: "Resident", render: renderResident },
};
