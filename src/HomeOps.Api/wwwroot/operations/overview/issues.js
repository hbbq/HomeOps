import { items, isFresh, source } from "../hybrid/ui.js";

const groups = {
  "Home": ["home", "weather", "forecast", "acquisition"],
  "Workspace": ["gitLocal"], "GitHub": ["gitHub"], "WakaTime": ["wakaTime"],
  "AgentController": ["agentController", "agentHistory"],
  "Codex Capacity": ["codexCapacity"], "Codex Activity": ["codexActivity"],
  "OpenAI API": ["openAiUsage"], "BQ": ["services"], "Windows": ["windows"],
  "Resident": ["resident"], "Oddmint": ["oddmint", "oddmintBusiness"],
  "Internet": ["internet"], "SMHI": ["smhiWarnings"]
};

const known = Number.isFinite;
const observed = value => typeof value === "string" ? Date.parse(value) : NaN;
const preferredOddmint = new Set(["Operations", "Commercial", "Sources", "Development", "Content Studio"]);
const severity = { error: 0, warning: 1, info: 2 };

function current(envelope, key) {
  // Cost buckets can lag even while the authenticated collection succeeds.
  return isFresh(envelope) || key === "openAiUsage" && envelope.status === "stale" &&
    envelope.availability === "online";
}

const primary = repo => items(repo?.worktrees).find(tree => tree.kind === "primary");
const project = value => typeof value === "string" && value ? value : null;

export function oddmintMode(business, hq) {
  if (business?.isDemo === true || !business && hq?.isDemo === true) return "demo";
  if (business?.finance?.automationBudget?.paused === true) return "paused";
  const mode = business?.overview?.mode ?? business?.hq?.mode ?? hq?.mode;
  return typeof mode === "string" ? mode.toLowerCase() : null;
}

export function selectActivity(events, manifest, now, weather) {
  const cutoff = now - manifest.settings.activityMaxAgeHours * 3600_000;
  return items(events).filter(event => {
    const time = observed(event?.sourceTime ?? event?.observedAt);
    if (!(time >= cutoff && time <= now + 120_000)) return false;
    if ((event.source === "oddmint" || event.source === "oddmintBusiness") &&
        (event.id?.toLowerCase().startsWith("oddmint-business:quant-") ||
         (event.project != null && !preferredOddmint.has(event.project)))) return false;
    if (event.source === "smhiWarnings" && event.type === "weatherWarning" &&
        !items(weather?.warnings).some(warning => event.id?.startsWith("smhi-warning:" + warning.id + ":") &&
          warning.publishedAt === event.sourceTime && (warning.endsAt == null || observed(warning.endsAt) > now))) return false;
    return manifest.events.some(rule => rule.source === event.source && rule.type === event.type &&
      (!rule.idPrefixes || rule.idPrefixes.some(prefix => event.id?.startsWith(prefix))) &&
      (!rule.projects || rule.projects.includes(event.project)));
  });
}

export function createAttention(manifest) {
  const enabled = new Set(manifest.entries.filter(entry => entry.category === "V").flatMap(entry => entry.rules));
  const settings = manifest.settings;
  const state = new Map();
  const transitions = new Map();
  let assessment = { issues: [], complete: false, transitions: [] };

  function assess(context) {
    if (context.connected !== true) {
      assessment = { ...assessment, complete: false };
      return assessment;
    }
    const { now } = context;
    const candidates = new Map();
    const evaluated = new Map();
    let complete = true;
    const envelopes = Object.fromEntries(Object.values(groups).flat().map(key => [key, source(context, key)]));
    function read(key) {
      const envelope = envelopes[key];
      const sample = observed(envelope.lastAttemptAt ?? envelope.lastObservationAt ?? context.snapshot?.serverTime);
      if (!current(envelope, key) || !Number.isFinite(sample) || envelope.data == null) return null;
      evaluated.set(key, sample);
      return envelope.data;
    }
    function add(rule, key, system, subject, id, text, options = {}) {
      if (!enabled.has(rule) || !id || !Number.isFinite(evaluated.get(key))) return;
      const identity = rule + ":" + id;
      candidates.set(identity, {
        id: identity, key, system, project: subject, text,
        severity: options.severity ?? "warning", confirm: options.confirm ?? settings.confirmationSamples,
        duration: options.duration ?? 0, maxGap: options.maxGap ?? 0,
        sourceTime: options.sourceTime ?? null, detail: options.detail ?? null
      });
    }

    for (const [system, keys] of Object.entries(groups)) {
      const entries = keys.map(key => [key, envelopes[key]]);
      const unavailable = entries.filter(([key, value]) =>
        value.status === "offline" || value.status === "stale" && !current(value, key));
      if (entries.some(([key, value]) => !current(value, key))) complete = false;
      const evidence = unavailable.length ? unavailable : entries.filter(([key, value]) => current(value, key));
      const sample = Math.max(...evidence.map(([, value]) => observed(value.lastAttemptAt ?? value.lastObservationAt))
        .filter(Number.isFinite));
      evaluated.set("source/" + system, sample);
      if (unavailable.length) {
        add("source", "source/" + system, system, null, system, "Insamling otillgänglig eller inaktuell", {
          confirm: settings.confirmationSamples
        });
      }
    }

    const home = read("home");
    for (const point of items(home?.measurements)) {
      const subject = project(point.deviceName ?? point.pointName);
      if (point.kind === "battery" && !point.stale && known(point.value) &&
          below("battery", point.pointId, point.value)) {
        add("battery", "home", "Home", subject, point.pointId, "Lågt sensorbatteri · " + point.value + " %");
      }
      if (point.kind === "temperature" && (point.stale || ["failed", "missing"].includes(point.observationStatus))) {
        complete = false;
        add("sensor", "home", "Home", subject, point.pointId, "Temperaturvärde saknas eller är inaktuellt");
      }
    }
    const acquisition = read("acquisition");
    for (const integration of items(acquisition?.integrations)) {
      if (["offline", "partial"].includes(integration.status)) {
        complete = false;
        add("acquisition", "acquisition", "Home", integration.id, integration.id, "Insamling ofullständig");
      }
    }
    const weather = read("smhiWarnings");
    if (weather?.geographicCoverageComplete === false) complete = false;
    for (const warning of items(weather?.warnings)) {
      if (!(observed(warning.publishedAt) <= now && (warning.endsAt == null || observed(warning.endsAt) > now))) continue;
      add("smhi", "smhiWarnings", "SMHI", warning.area, warning.id, warning.levelLabel + " · " + warning.title,
        { severity: warning.level === "RED" ? "error" : "warning", confirm: 1, sourceTime: warning.publishedAt,
          detail: { publishedAt: warning.publishedAt, retrievedAt: weather.retrievedAt, endsAt: warning.endsAt } });
    }

    const git = read("gitLocal");
    for (const repo of items(git?.repositories)) {
      const tree = primary(repo);
      if (tree?.conflictedFiles > 0) {
        add("gitConflict", "gitLocal", "Workspace", repo.name, repo.id, "Oupplöst mergekonflikt", { severity: "error" });
      }
      if (!(tree?.conflictedFiles > 0) && ["merge", "rebase", "cherryPick"].includes(tree?.operation)) {
        const label = tree.operation === "cherryPick" ? "cherry-pick" : tree.operation;
        add("gitOperation", "gitLocal", "Workspace", repo.name, repo.id, "Pågående " + label);
      }
      if (!tree || !["dirty", "clean"].includes(tree.status) || !known(tree.untrackedFiles) ||
          (tree.upstreamStatus !== "noUpstream" && !known(tree.ahead))) {
        complete = false;
        add("gitIncomplete", "gitLocal", "Workspace", repo.name, repo.id, "Git-status saknas eller är ofullständig");
      }
    }
    const github = read("gitHub");
    if (github && (github.availableRepositories < github.trackedRepositories || !known(github.sevenDayCommits))) {
      complete = false;
      add("source", "gitHub", "GitHub", null, "GitHub", "Otillräcklig GitHub-täckning");
    }

    const agent = read("agentController");
    if (agent?.stages?.implementation_error > 0) {
      add("agentFailed", "agentController", "AgentController", null, "implementation-error",
        "Objekt med implementationsfel · " + agent.stages.implementation_error, { severity: "error" });
    }
    const agentHistory = read("agentHistory");
    if (agentHistory?.hasCompleteSevenDays === false) complete = false;
    for (const row of items(agentHistory?.recurring)) {
      const latest = items(agentHistory.recent).find(outcome => outcome.stage === row.stage && outcome.project === row.project);
      if (row.project && row.count >= 2 && latest && ["error", "verification_failed"].includes(latest.outcome) &&
          now - observed(latest.completedAt) <= settings.agentRecentHours * 3600_000) {
        add("agentRecurring", "agentHistory", "AgentController", row.project, row.project + "/" + row.stage,
          "Återkommande fel · " + row.stage);
      }
    }

    const capacity = read("codexCapacity");
    if (capacity?.ordinaryUsageAllowed === false) {
      add("quotaBlocked", "codexCapacity", "Codex", null, "ordinary", "Ordinarie användning blockerad", { severity: "error", confirm: 1 });
    }
    if (capacity && capacity.source !== "appServer") {
      add("quotaFallback", "codexCapacity", "Codex", null, "fallback", "App Server saknas · reservkälla används", { confirm: 1 });
    }
    for (const window of items(capacity?.windows)) {
      if (known(window.remainingPercent) && below("quota", window.id, window.remainingPercent)) {
        add("quota", "codexCapacity", "Codex", window.label, window.id,
          "Låg återstående kapacitet · " + Math.round(window.remainingPercent) + " %", { confirm: 1 });
      }
    }
    const codex = read("codexActivity");
    if (codex && (!codex.account || codex.account.isStale || !known(codex.account.lifetimeTokens))) {
      complete = false;
      add("account", "codexActivity", "Codex", null, "account", "Kontostatistik saknas eller är inaktuell");
    }

    const api = read("openAiUsage");
    if (api) {
      if (api.monthCostAlertActive === true) {
        add("costThreshold", "openAiUsage", "OpenAI API", null, "month", "API-kostnad över konfigurerad månadsgräns", { confirm: 1 });
      }
      const grace = settings.openAiCostGraceHours * 3600_000;
      const reportedThrough = observed(api.costReportedThrough);
      const olderGap = items(api.days).some(day => day.reported === false &&
        now - observed(day.date + "T00:00:00Z") > grace + 86_400_000);
      if ((!Number.isFinite(reportedThrough) &&
          now - observed(envelopes.openAiUsage.lastObservationAt) >= grace) ||
          (Number.isFinite(reportedThrough) && now - reportedThrough > grace) || olderGap) {
        complete = false;
        add("costCoverage", "openAiUsage", "OpenAI API", null, "coverage", "Kostnadsrapportering fördröjd eller ofullständig");
      }
    }

    const services = read("services");
    for (const service of items(services?.services)) {
      const management = service.running === true &&
        (["unmanaged", "orphaned"].includes(service.management) || service.unmanagedCount > 0);
      const stopped = service.running === false && service.expected === "running";
      const unready = service.running === true && service.readiness === "unready";
      if (management || stopped || unready) {
        const text = stopped ? "Oväntat stoppad" : management ? "Kör utanför BQ-hantering" : "Readiness-fel";
        add("service", "services", "BQ", service.name, service.name, text,
          { severity: stopped || unready ? "error" : "warning" });
      } else if (service.running == null || service.running && service.readiness === "unknown" ||
          service.running === false && service.expected === "unknown") {
        complete = false;
      }
    }
    const internet = read("internet");
    if (internet?.state === "unknown" || internet?.checking) complete = false;
    if (internet?.state === "outage") {
      add("internet", "internet", "Internet", null, "connectivity", "Bekräftat brett avbrott", { severity: "error", confirm: 1 });
    }
    if (["partial", "dnsProblem"].includes(internet?.state)) complete = false;

    const windows = read("windows");
    if (windows) {
      resource("cpu", "cpu", windows.cpuPercent, null, "Hög CPU-belastning");
      resource("memory", "memory", known(windows.memoryUsedBytes) && windows.memoryTotalBytes > 0
        ? 100 * windows.memoryUsedBytes / windows.memoryTotalBytes : null, null, "Hög RAM-användning");
      for (const disk of items(windows.disks)) {
        resource("disk", disk.name, known(disk.freeBytes) && disk.totalBytes > 0
          ? 100 * (1 - disk.freeBytes / disk.totalBytes) : null, disk.name, "Kritiskt lågt diskutrymme");
      }
    }

    const resident = read("resident");
    const runtimeStopped = resident?.runtimeStatus === "stopped" && resident.enabledCount > 0;
    if (runtimeStopped) add("runtime", "resident", "Resident", null, "runtime", "Runtime stoppad trots aktiverade instanser",
      { severity: "error" });
    const activeResidents = items(resident?.instances).filter(instance => instance.enabled);
    for (const instance of activeResidents) {
      if (runtimeStopped) continue;
      if (instance.running === false || ["degraded", "failed"].includes(instance.health)) {
        add("residentHealth", "resident", "Resident", instance.name, instance.id,
          instance.running === false ? "Aktiverad instans saknar worker" : "Instanshälsa försämrad");
      } else if (instance.health === "unknown") complete = false;
      if (instance.failedWakesSevenDays >= settings.residentFailedWakes &&
          (!instance.lastSuccessfulWakeAt || observed(instance.lastSuccessfulWakeAt) < observed(instance.lastWakeAt))) {
        add("residentWakes", "resident", "Resident", instance.name, instance.id, "Återkommande misslyckade wakes");
      }
    }
    for (const connector of items(resident?.connectors)) {
      if (runtimeStopped || connector.monitoring !== true || connector.status !== "failed" ||
          (connector.instanceId && !activeResidents.some(instance => instance.id === connector.instanceId))) continue;
      add("residentConnector", "resident", "Resident", connector.instanceId,
        (connector.instanceId ?? "") + "/" + connector.id, "Integrationsfel · " + connector.id);
    }

    const business = read("oddmintBusiness");
    const oddmint = read("oddmint");
    const mode = oddmintMode(business, oddmint);
    const oddmintSource = business ? "oddmintBusiness" : "oddmint";
    if (mode === "demo" || mode === "paused") {
      add("oddmintMode", oddmintSource, "Oddmint", null, "mode",
        mode === "demo" ? "Verksamheten är i demoläge" : "Autonom verksamhet pausad");
    }

    for (const [id, candidate] of candidates) observe(id, candidate, evaluated.get(candidate.key), now);
    for (const [id, item] of state) {
      if (candidates.has(id)) continue;
      // A recovered source confirms the outcome. A source failure can only hide its older evidence.
      const sample = evaluated.get(item.candidate.key);
      if (item.candidate.detail?.endsAt && observed(item.candidate.detail.endsAt) <= now) state.delete(id);
      else if (Number.isFinite(sample)) observe(id, null, sample, now);
      else complete = false;
    }
    const issues = [...state.values()].filter(item => item.active && evaluated.has(item.candidate.key))
      .map(item => ({ ...item.candidate, since: item.since, observedAt: item.observedAt }))
      .sort((a, b) => severity[a.severity] - severity[b.severity] || a.since - b.since || a.id.localeCompare(b.id));
    for (const [id, event] of transitions) {
      if (now - observed(event.observedAt) > settings.activityMaxAgeHours * 3600_000) transitions.delete(id);
    }
    const nextExpiry = Math.min(...issues.map(issue => observed(issue.detail?.endsAt)).filter(Number.isFinite));
    assessment = { issues, complete: complete && ![...state.values()].some(item => item.pending),
      transitions: [...transitions.values()], nextCheckAt: nextExpiry };
    return assessment;

    function below(rule, id, value) {
      const limits = settings[rule];
      return state.get(rule + ":" + id)?.active ? value < limits.recover : value <= limits.alarm;
    }
    function resource(rule, id, value, subject, text) {
      if (!known(value)) {
        complete = false;
        return;
      }
      const limits = settings[rule];
      const threshold = state.get(rule + ":" + id)?.active ? limits.recover : limits.alarm;
      if (value >= threshold) add(rule, "windows", "Windows", subject, id, text, {
        duration: limits.minutes * 60_000, maxGap: 45_000, severity: rule === "disk" ? "error" : "warning"
      });
    }
  }

  function observe(id, candidate, sample, now) {
    const previous = state.get(id);
    const present = candidate !== null;
    if (!previous && !present) return;
    if (previous && sample <= previous.sample) {
      if (present) previous.candidate = candidate;
      return;
    }
    const item = previous ?? { active: false, observedAt: null, since: null };
    const attributes = candidate ?? item.candidate;
    if (item.active === present) {
      if (!present) state.delete(id);
      else state.set(id, { ...item, candidate, sample, pending: null });
      return;
    }
    const continuous = item.pending?.present === present &&
      (!attributes.maxGap || sample - item.sample <= attributes.maxGap);
    const pending = continuous
      ? { ...item.pending, samples: item.pending.samples + 1 }
      : { present, since: sample, samples: 1 };
    if (pending.samples < attributes.confirm || sample - pending.since < attributes.duration) {
      state.set(id, { ...item, candidate: attributes, sample, pending });
      return;
    }

    if (present) {
      state.set(id, { active: true, candidate, sample, since: pending.since, observedAt: now });
    } else {
      state.delete(id);
    }
    // Durable producer events already cover these transitions. Retain locally derived ones in this session.
    if (["source", "smhi", "internet", "costThreshold"].includes(id.split(":")[0])) return;
    const event = {
      id: "overview:" + id + ":" + sample + ":" + (present ? "active" : "recovered"),
      source: attributes.system, project: attributes.project,
      severity: present ? attributes.severity : "info",
      text: present ? attributes.text : "Återställt · " + attributes.text.split(" · ")[0],
      sourceTime: null, observedAt: new Date(now).toISOString(), origin: "transition"
    };
    transitions.set(event.id, event);
    if (transitions.size > 80) transitions.delete(transitions.keys().next().value);
  }

  return { assess, current: () => assessment };
}
