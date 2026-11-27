const locale = "sv-SE";
const timeZone = "Europe/Stockholm";
const wallClock = new Intl.DateTimeFormat(locale, { timeZone, timeStyle: "medium" });
const shortTime = new Intl.DateTimeFormat(locale, { timeZone, hour: "2-digit", minute: "2-digit" });
const dateOnly = new Intl.DateTimeFormat(locale, { timeZone, weekday: "long", day: "numeric", month: "long", year: "numeric" });
const dateMark = new Intl.DateTimeFormat(locale, { timeZone, day: "numeric", month: "short" });
const localDay = new Intl.DateTimeFormat(locale, { timeZone, day: "numeric", month: "numeric", year: "numeric" });
const localYear = new Intl.DateTimeFormat(locale, { timeZone, year: "numeric" });
const dateWithYear = new Intl.DateTimeFormat(locale, { timeZone, day: "numeric", month: "short", year: "numeric" });
const decimals = new Intl.NumberFormat(locale, { maximumFractionDigits: 1 });
const integers = new Intl.NumberFormat(locale, { maximumFractionDigits: 0 });
const relativeTime = new Intl.RelativeTimeFormat(locale, { numeric: "always" });
const fields = Object.fromEntries([...document.querySelectorAll("[id]")].map(node => [node.id, node]));
const widgets = [...document.querySelectorAll("[data-source]")];
const statusNames = { ready: "Tillgänglig", stale: "Inaktuell", offline: "Offline", unknown: "Okänd", notConfigured: "Ej konfigurerad", idle: "Viloläge" };
const staffStatus = { active: "Arbetar", queued: "I kö", idle: "Viloläge", unknown: "Okänd" };
const agentKinds = ["active", "queued", "awaiting", "blocked", "other"];
let clockOffset = 0;
let sources = {};
let activity = [];
let connection = "unknown";
let charts = [];
let chartFrame = 0;

function element(tag, className, content) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (content != null) node.textContent = content;
  return node;
}

function show(id, value) {
  fields[id].textContent = value;
}

function list(value) { return Array.isArray(value) ? value : []; }
function known(value) { return typeof value === "number" && Number.isFinite(value); }
function numeric(value, unit = "", formatter = decimals) {
  return known(value) ? formatter.format(value) + unit : "—";
}

function timestamp(value) { return typeof value === "string" ? Date.parse(value) : NaN; }
function now() { return Date.now() + clockOffset; }

function relative(value) {
  const date = timestamp(value);
  if (!Number.isFinite(date)) return "—";
  const minutes = Math.max(0, Math.floor((now() - date) / 60000));
  if (minutes === 0) return "< 1 min";
  if (minutes < 60) return relativeTime.format(-minutes, "minute");
  if (minutes < 1440) return relativeTime.format(-Math.floor(minutes / 60), "hour");
  return relativeTime.format(-Math.floor(minutes / 1440), "day");
}

function shortAge(value) {
  const date = timestamp(value);
  if (!Number.isFinite(date)) return "Inaktuell";
  const minutes = Math.max(0, Math.floor((now() - date) / 60000));
  if (minutes < 60) return minutes + " min";
  if (minutes < 1440) return Math.floor(minutes / 60) + " h";
  return Math.floor(minutes / 1440) + " d";
}

function readoutStatus(key, source) {
  const status = connection === "offline" ? "offline" : source?.status ?? "unknown";
  if (status === "ready" && key === "oddmint" && source?.data?.activeCount === 0) return "idle";
  return Object.hasOwn(statusNames, status) ? status : "unknown";
}

function renderMeta(widget, source) {
  const badge = widget.querySelector(":scope > header .badge");
  if (!badge) return;
  const status = readoutStatus(widget.dataset.source, source);
  const stale = source?.freshness === "stale" || status === "stale"
    || (status === "offline" && source?.data != null);
  badge.textContent = statusNames[status];
  badge.dataset.status = status;
  widget.dataset.quality = stale ? "stale" : status;
  const times = [];
  if (stale && status === "offline") times.push("Senast kända");
  if (source?.lastSuccessAt) times.push("Hämtad " + relative(source.lastSuccessAt));
  if (source?.lastObservationAt) times.push("Obs. " + relative(source.lastObservationAt));
  if (source?.lastChangeAt) times.push("Ändrad " + relative(source.lastChangeAt));
  if (!times.length && status !== "notConfigured") times.push("Ingen lyckad hämtning ännu");
  widget.querySelector(":scope > .widget-meta")?.replaceChildren(...times.map(line => element("span", "", line)));
}

function addChart(canvas, values, options = {}) {
  const samples = list(values).flatMap(point => {
    const time = timestamp(point?.timestamp);
    return Number.isFinite(time) ? [{ time, value: point?.value }] : [];
  }).sort((a, b) => a.time - b.time);
  const measurable = samples.filter(point => known(point.value));
  canvas.hidden = measurable.length < 2 || measurable.at(-1).time === measurable[0].time;
  if (!canvas.hidden) charts.push({ canvas, samples, measurable, options });
}

function drawChart({ canvas, samples, measurable, options }) {
  const { width, height } = canvas.getBoundingClientRect();
  if (width < 1 || height < 1) return;
  const ratio = Math.min(window.devicePixelRatio || 1, 2);
  canvas.width = Math.round(width * ratio);
  canvas.height = Math.round(height * ratio);
  const context = canvas.getContext("2d");
  if (!context) return;
  context.scale(ratio, ratio);
  const first = samples[0].time;
  const duration = samples.at(-1).time - first;
  const low = Math.min(...measurable.map(point => point.value));
  const high = Math.max(...measurable.map(point => point.value));
  const padding = Math.max((high - low) * .2, options.padding ?? .3);
  const min = options.minimum ?? (low - padding);
  const max = options.maximum ?? (high + padding);
  const edge = 4;
  const x = time => edge + ((time - first) / duration) * (width - 2 * edge);
  const y = value => height - edge - ((value - min) / (max - min)) * (height - 2 * edge);

  if (options.grid) {
    context.beginPath();
    context.strokeStyle = "#2c414f";
    for (const fraction of [.25, .5, .75]) {
      context.moveTo(edge, height * fraction);
      context.lineTo(width - edge, height * fraction);
    }
    context.stroke();
  }

  context.beginPath();
  context.strokeStyle = options.color ?? "#67e0ca";
  context.lineWidth = options.dots ? 2 : 1.3;
  context.lineCap = "round";
  context.lineJoin = "round";
  let continues = false;
  for (const point of samples) {
    if (!known(point.value)) {
      continues = false;
      continue;
    }
    const px = x(point.time), py = y(point.value);
    if (continues) context.lineTo(px, py);
    else context.moveTo(px, py);
    continues = true;
  }
  context.stroke();
  if (options.dots) {
    context.fillStyle = context.strokeStyle;
    for (const point of measurable) {
      context.beginPath();
      context.arc(x(point.time), y(point.value), 3, 0, Math.PI * 2);
      context.fill();
    }
  }
}

function scheduleCharts() {
  cancelAnimationFrame(chartFrame);
  chartFrame = requestAnimationFrame(() => charts.forEach(drawChart));
}

function temperatureItem(point, label) {
  const item = element("div", "point");
  const values = element("div", "point-value" + (point.stale ? " point-stale" : ""));
  values.append(element("strong", "number point-number", numeric(point.value, "°")));

  const canvas = element("canvas", "point-chart");
  canvas.setAttribute("role", "img");
  canvas.setAttribute("aria-label", "Temperaturhistorik för " + label);
  const captions = {
    "provider-data-old": "Äldre källdata", "not-reported": "Ej rapporterat",
    "device-not-listed": "Enhet saknas", "read-failed": "Läsfel",
  };
  const explanation = point.stale ? captions[point.observationStatus] ?? "Inaktuell"
    : point.lastConfirmedAt ? "Bekr. " + shortAge(point.lastConfirmedAt)
    : point.observedAt ? shortAge(point.observedAt) : "Okänd";
  const quality = element("span", "point-status", explanation);
  quality.dataset.status = point.stale ? "stale" : point.lastConfirmedAt ? "ready" : "unknown";
  item.append(element("span", "point-title", label), values, quality, canvas);
  addChart(canvas, point.history, { color: point.stale ? "#efbf78" : "#67e0ca" });
  return item;
}

function renderHome(data) {
  const measurements = list(data?.measurements);
  const temperatures = measurements.filter(point => point?.kind === "temperature" && known(point.value)).slice(0, 6);
  const rooms = temperatures.map(point => {
    const label = point.deviceName || point.pointName || "Temperatur";
    const room = label.replace(/^(motion|multipurpose) sensor\s+(?:[-–—:]\s*)?/i, "").trim();
    return { point, label, room: room || label };
  });
  const counts = new Map();
  for (const { room } of rooms) counts.set(room, (counts.get(room) ?? 0) + 1);
  fields.temperatures.replaceChildren(...rooms.map(({ point, label, room }) =>
    temperatureItem(point, counts.get(room) === 1 ? room : [label, point.pointName].filter(Boolean).join(" · "))));
  fields["home-empty"].hidden = temperatures.length > 0;
  show("home-empty", data ? "Temperaturdata saknas" : "Väntar på mätvärden");
  const details = [];
  const humidity = measurements.find(point => point?.kind === "humidity" && !point.stale && known(point.value));
  const battery = measurements.filter(point => point?.kind === "battery" && !point.stale && known(point.value));
  const power = measurements.filter(point => point?.kind === "power" && known(point.value));
  if (humidity) details.push(["Fukt", numeric(humidity.value, " %"), false]);
  if (battery.length) details.push(["Lägsta batteri", numeric(Math.min(...battery.map(point => point.value)), " %", integers), false]);
  const freshPower = power.filter(point => !point.stale);
  if (freshPower.length === 1) {
    details.push([freshPower[0].deviceName || "Effekt", numeric(freshPower[0].value, " W"), false]);
  } else if (freshPower.length > 1) {
    details.push(["Färska effektpunkter", integers.format(freshPower.length), false]);
  } else if (power.length) {
    details.push(["Effekt", "Inaktuella värden", true]);
  }
  fields["home-details"].replaceChildren(...details.map(([label, value, old]) => {
    const detail = element("span", old ? "old" : "", label);
    detail.append(element("strong", "", value));
    return detail;
  }));
}

function renderWeather(data) {
  const points = list(data?.measurements);
  const temperature = points.find(point => point?.kind === "temperature");
  show("weather-temperature", numeric(temperature?.value));
  fields["weather-temperature"].nextElementSibling.hidden = !known(temperature?.value);
  fields["weather-temperature"].dataset.status = temperature?.stale ? "stale" : "";
  show("weather-station", data?.stationName || "SMHI");
  show("weather-time", temperature?.observedAt ? "Observerat " + relative(temperature.observedAt) : "Ingen observation");
  const metrics = [
    ["weather-humidity", "humidity", " %"],
    ["weather-wind", "wind-speed", " m/s"],
    ["weather-pressure", "pressure", " hPa"],
  ];
  for (const [id, kind, unit] of metrics) {
    const point = points.find(item => item?.kind === kind);
    show(id, numeric(point?.value, unit));
    fields[id].dataset.status = point?.stale ? "stale" : "";
  }
}

function renderAgent(data) {
  show("agent-total", numeric(data?.total, "", integers));
  show("agent-ideas", known(data?.ideas) ? numeric(data.ideas, " idéer", integers) : "");
  const stages = [
    ["queued_triage", "Triage"],
    ["awaiting_investigation_decision", "Utredningsbeslut"],
    ["awaiting_implementation_decision", "Implementationsbeslut"],
    ["queued_investigation", "Utredningskö"],
    ["queued_implementation", "Implementationskö"],
  ];
  const breakdown = stages.filter(([code]) => known(data?.stages?.[code]))
    .map(([code, label]) => label + " " + numeric(data.stages[code], "", integers));
  show("agent-stages", breakdown.join(" · "));
  for (const kind of agentKinds.slice(0, 4)) show("agent-" + kind, numeric(data?.[kind], "", integers));
  const segments = agentKinds.filter(kind => known(data?.[kind]) && data[kind] > 0).map(kind => {
    const segment = element("span");
    segment.dataset.kind = kind;
    segment.style.flexGrow = data[kind];
    return segment;
  });
  fields["agent-meter"].replaceChildren(...segments);
  const projects = list(data?.projects).filter(project => typeof project?.name === "string" && project.name.length > 0 && known(project.total) && project.total > 0);
  const display = [...projects].sort((a, b) => (b.active ?? 0) - (a.active ?? 0) || b.total - a.total
    || a.name.localeCompare(b.name, locale)).slice(0, 3);
  fields["agent-projects"].replaceChildren(...display.map(project => {
    const row = element("li");
    const name = project.name.split("/").at(-1);
    const total = integers.format(project.total);
    const count = project.active > 0
      ? integers.format(project.active) + " pågående · " + total + " totalt"
      : total + " arbetsobjekt";
    row.append(element("span", "project-name", name), element("span", "project-count number", count));
    return row;
  }));
}
function forecastSlot(period, previous) {
  const slot = element("div", "forecast-slot");
  const date = timestamp(period.validTime);
  const starting = timestamp(period.intervalParametersStartTime);
  const day = !previous || dateMark.format(date) !== dateMark.format(timestamp(previous.validTime));
  const time = element("time", "", shortTime.format(date));
  if (day) time.append(element("small", "forecast-day", dateMark.format(date)));
  time.dateTime = period.validTime;
  const rain = element("span", "rain number", numeric(period.precipitationAmountMillimeters, " mm"));
  if (Number.isFinite(starting) && starting < date && known(period.precipitationAmountMillimeters)) {
    const interval = shortTime.format(starting) + "–" + shortTime.format(date);
    rain.setAttribute("aria-label", rain.textContent + " under intervallet " + interval);
  }
  const wind = element("span", "wind number", numeric(period.windSpeedMetersPerSecond, " m/s"));
  slot.append(time, element("strong", "number", numeric(period.temperatureCelsius, "°")), rain, wind);
  return slot;
}

function renderForecast(data) {
  const periods = list(data?.periods).filter(period => timestamp(period?.validTime) > now())
    .sort((a, b) => timestamp(a.validTime) - timestamp(b.validTime)).slice(0, 6);
  fields["forecast-content"].hidden = !periods.length;
  fields["forecast-empty"].hidden = periods.length > 0;
  show("forecast-empty", data ? "Ingen giltig prognos" : "Väntar på prognos");
  fields["forecast-slots"].replaceChildren(...periods.map((period, index) => forecastSlot(period, periods[index - 1])));
  addChart(fields["forecast-chart"], periods.map(period => ({
    timestamp: period.validTime, value: period.temperatureCelsius,
  })), { grid: true, dots: true, padding: .6 });
}

function createStaff(member) {
  const row = element("li", "staff-member");
  const state = Object.hasOwn(staffStatus, member.status) ? member.status : "unknown";
  const name = member.name || member.role || "Medarbetare";
  row.dataset.status = state;
  const dot = element("span", "staff-indicator");
  dot.setAttribute("aria-hidden", "true");
  row.append(dot, element("strong", "", name), element("small", "", staffStatus[state]));
  if (member.role) row.setAttribute("aria-label", [name, member.role, staffStatus[state]].join(" · "));
  return row;
}

function renderOddmint(data) {
  const modeNames = { manual: "Manuellt läge", assisted: "Assisterat läge", autonomous: "Autonomt läge" };
  show("odd-mode", data?.isDemo ? "Demoläge" : modeNames[data?.mode] || "Okänt driftläge");
  show("odd-schedule", data?.schedule || "");
  const active = known(data?.activeCount) ? integers.format(data.activeCount) + " arbetar" : null;
  const queued = known(data?.queuedCount) ? integers.format(data.queuedCount) + " i kö" : null;
  show("odd-totals", [active, queued].filter(Boolean).join(" · "));
  const staff = list(data?.staff).filter(Boolean).slice(0, 9);
  fields["odd-staff"].replaceChildren(...staff.map(createStaff));
  fields["odd-empty"].hidden = staff.length > 0;
  show("odd-empty", data?.isDemo ? "Ingen faktisk aktivitet i demoläge"
    : data ? "Medarbetarstatus saknas" : "Väntar på medarbetarstatus");
}

function renderOddmintBusiness(data) {
  const operations = data?.operations;
  show("odd-ready", numeric(operations?.ready, "", integers));
  show("odd-blocked", numeric(operations?.blocked, "", integers));
  fields["odd-blocked"].dataset.warning = known(operations?.blocked) && operations.blocked > 0;
  show("odd-decisions", numeric(operations?.ownerDecisions, "", integers));
  const summary = [
    known(data?.hq?.completedToday) ? numeric(data.hq.completedToday, " körningar klara i dag UTC", integers) : "",
    known(data?.quant?.activeExperiments) ? numeric(data.quant.activeExperiments, data.quant.paused ? " pausade experiment" : " öppna experiment", integers) : "",
  ].filter(Boolean);
  if (data?.isDemo === true) summary.push("Demoläge");
  show("odd-business-summary", summary.join(" · "));
}


function diskSize(value) {
  if (!known(value)) return "—";
  const gibibytes = value / (1024 ** 3);
  if (gibibytes >= 1024) return numeric(gibibytes / 1024, " TiB", decimals);
  return numeric(gibibytes, " GiB", gibibytes >= 100 ? integers : decimals);
}

function usage(meter, percent) {
  meter.replaceChildren();
  if (!known(percent)) {
    meter.removeAttribute("aria-label");
    meter.removeAttribute("role");
    return;
  }
  const fill = element("span");
  fill.style.width = Math.max(0, Math.min(100, percent)) + "%";
  meter.append(fill);
  meter.setAttribute("role", "img");
  meter.setAttribute("aria-label", numeric(percent, " %", integers) + " används");
}

function createDisk(disk) {
  const row = element("li", "disk");
  const label = element("strong", "number", disk.name || "Disk");
  const available = element("span", "number", known(disk.freeBytes) ? diskSize(disk.freeBytes) + " ledigt" : "Uppgift saknas");
  const meter = element("div", "usage-meter");
  const percent = known(disk.freeBytes) && disk.totalBytes > 0 ? (1 - disk.freeBytes / disk.totalBytes) * 100 : null;
  usage(meter, percent);
  row.append(label, available, meter);
  return row;
}

function uptime(seconds) {
  if (!known(seconds)) return "—";
  const minutes = Math.floor(seconds / 60);
  const hours = Math.floor(minutes / 60);
  const days = Math.floor(hours / 24);
  if (days) return integers.format(days) + " d " + hours % 24 + " h";
  if (hours) return hours + " h " + minutes % 60 + " min";
  return minutes + " min";
}

function transferRate(value) {
  if (!known(value)) return "—";
  if (value < 1024) return numeric(value, " B/s", integers);
  if (value < 1024 ** 2) return numeric(value / 1024, " KiB/s");
  return numeric(value / (1024 ** 2), " MiB/s");
}

function renderWindows(data) {
  show("cpu", numeric(data?.cpuPercent, " %", integers));
  addChart(fields["cpu-chart"], data?.cpuHistory, { minimum: 0, maximum: 100, color: "#8fb7ff", grid: true });
  const ram = known(data?.memoryUsedBytes) && data.memoryTotalBytes > 0
    ? 100 * data.memoryUsedBytes / data.memoryTotalBytes : null;
  show("ram", numeric(ram, " %", integers));
  show("ram-absolute", known(ram) ? diskSize(data.memoryUsedBytes) + " av " + diskSize(data.memoryTotalBytes) : "—");
  const ramChart = fields["ram-chart"];
  addChart(ramChart, data?.memoryHistory, { minimum: 0, maximum: 100 });
  fields["ram-meter"].hidden = !ramChart.hidden;
  usage(fields["ram-meter"], ram);
  const receive = data?.network?.receiveBytesPerSecond;
  const send = data?.network?.sendBytesPerSecond;
  show("network-rates", known(receive) || known(send)
    ? "↓ " + transferRate(receive) + " · ↑ " + transferRate(send) : "—");
  const traffic = list(data?.networkHistory).map(point => ({
    timestamp: point?.timestamp,
    value: known(point?.receiveBytesPerSecond) && known(point?.sendBytesPerSecond)
      ? point.receiveBytesPerSecond + point.sendBytesPerSecond : null,
  }));
  addChart(fields["network-chart"], traffic, { minimum: 0, padding: 1, color: "#8fb7ff" });
  fields.disks.replaceChildren(...list(data?.disks).filter(Boolean).slice(0, 4).map(createDisk));
  show("uptime", uptime(data?.uptimeSeconds));
}

const integrationNames = { smartthings: "SmartThings", smhi: "SMHI" };
const integrationStates = {
  online: ["Online", "ready"], partial: ["Delvis tillgänglig", "stale"],
  offline: ["Offline", "offline"], unknown: ["Okänd", "unknown"], disabled: ["Avstängd", "unknown"],
};
const integrationFaults = {
  authorization: "behörighetsfel", "upstream-unavailable": "källan svarar inte",
  "invalid-response": "ogiltigt svar", "partial-response": "ofullständigt svar",
  "missing-data": "data saknas", storage: "lagringsfel",
};

function renderAcquisition(data, source) {
  const integrations = new Map(list(data?.integrations).filter(item => typeof item?.id === "string")
    .map(item => [item.id.toLowerCase(), item]));
  fields["acquisition-list"].replaceChildren(...Object.entries(integrationNames).map(([id, name]) => {
    const item = integrations.get(id);
    const state = (connection === "offline" || source?.status === "offline") ? "offline" : item?.status;
    const [label, tone] = integrationStates[state] ?? integrationStates.unknown;
    const row = element("li", "acquisition-entry");
    const badge = element("span", "", label);
    badge.dataset.status = tone;
    const details = [];
    const relevantTime = item?.lastContactAt ?? item?.lastAttemptAt;
    if (relevantTime) details.push((item.lastContactAt ? "Kontakt " : "Försök ") + shortAge(relevantTime));
    if (item?.fault && Object.hasOwn(integrationFaults, item.fault)) details.push(integrationFaults[item.fault]);
    if (Number.isFinite(timestamp(item?.lastSuccessfulCycleAt))) {
      details.push("Cykel " + shortAge(item.lastSuccessfulCycleAt));
    }
    row.append(element("strong", "", name), badge, element("span", "integration-time", details.join(" · ")));
    return row;
  }));
}

const stageNames = {
  ideate: "Idéarbete", triage: "Triagering", investigate: "Utredning", implement: "Implementation", review: "Granskning",
  reject: "Avslag",
};
const outcomeNames = {
  success: "Slutförd", error: "Fel", proposed_idea: "Ny idé", no_idea: "Ingen idé", verification_failed: "Verifieringsfel",
};

function shortDateTime(value) {
  const date = timestamp(value);
  if (!Number.isFinite(date)) return "—";
  const time = shortTime.format(date);
  const present = now();
  if (localDay.format(date) === localDay.format(present)) return time;
  const differentYear = localYear.format(date) !== localYear.format(present);
  return (differentYear ? dateWithYear : dateMark).format(date) + " · " + time;
}

function runName(run) {
  const stage = Object.hasOwn(stageNames, run?.stage) ? stageNames[run.stage] : "Steg";
  return run?.project ? stage + " · " + run.project : stage;
}

function renderAgentHistory(data, source) {
  const active = list(data?.active).filter(Boolean);
  const activeLine = fields["history-active"];
  const current = connection === "ready" && source?.status === "ready";
  if (!data || !current) {
    activeLine.textContent = data ? "Aktiv körning kan inte bekräftas nu" : "Körhistorik saknas";
  } else if (active.length === 0) {
    activeLine.textContent = "Inget bekräftat pågående steg";
  } else {
    const summary = element("strong", "", active.length === 1 ? "Pågår nu" : active.length + " bekräftade steg pågår");
    const first = active[0];
    const since = first.startedAt ? " · sedan " + shortDateTime(first.startedAt) : "";
    activeLine.replaceChildren(summary, element("span", "", runName(first) + since));
  }
  for (const [key, period] of [["today", data?.today], ["week", data?.lastSevenDays]]) {
    for (const metric of ["runs", "steps", "implementations", "failures"]) {
      show("history-" + key + "-" + metric, numeric(period?.[metric], "", integers));
    }
  }
  const recent = list(data?.recent).filter(Boolean).slice(0, 2);
  fields["history-recent"].replaceChildren(...recent.map(item => {
    const row = element("li");
    const outcome = Object.hasOwn(outcomeNames, item.outcome) ? outcomeNames[item.outcome] : "Avslutat";
    row.append(element("span", "", runName(item) + " · " + outcome),
      element("span", "number", shortDateTime(item.completedAt)));
    return row;
  }));
  const projects = list(data?.projects).filter(item => item?.name && known(item.steps) && item.steps > 0);
  const prominent = projects.sort((a, b) => b.steps - a.steps || a.name.localeCompare(b.name, locale)).slice(0, 2);
  const projectSummary = prominent.map(item => item.name + " " + integers.format(item.steps));
  show("history-projects", projectSummary.length ? "Steg per projekt · " + projectSummary.join(" · ") : "");
  const coverage = [];
  if (data?.hasCompleteSevenDays === false && data.coverageSince) {
    coverage.push("Historik från " + shortDateTime(data.coverageSince));
  }
  const recurring = list(data?.recurring).find(item => known(item?.count) && item.count > 1);
  if (recurring) coverage.push("Återkommande fel · " + runName(recurring) + " (" + integers.format(recurring.count) + ")");
  if (known(data?.unresolvedCount) && data.unresolvedCount > 0) {
    coverage.push(integers.format(data.unresolvedCount) + " utan bekräftad slutstatus");
  }
  show("history-coverage", coverage.join(" · "));
}

const activityNames = {
  agentcontroller: "AgentController", agenthistory: "AgentController", acquisition: "Insamling",
  smhi: "SMHI", smartthings: "SmartThings", oddmint: "Oddmint HQ", oddmintbusiness: "Oddmint", forecast: "Prognos", windows: "Windows",
  home: "HomeOps", homeops: "HomeOps", weather: "Väder", gitlocal: "Lokal Git", github: "GitHub",
  services: "BQ-tjänster", bqservices: "BQ-tjänster", resident: "Resident",
  codexcapacity: "Codexkapacitet", codexactivity: "Codexaktivitet", openaiusage: "OpenAI API", wakatime: "WakaTime",
};

function renderActivity() {
  const entries = activity.filter(item => typeof item?.text === "string"
    && (Number.isFinite(timestamp(item.sourceTime)) || Number.isFinite(timestamp(item.observedAt)))).slice(0, 5);
  const badge = fields["activity-status"];
  badge.hidden = connection !== "offline";
  badge.textContent = "Offline";
  badge.dataset.status = "offline";
  fields["activity-empty"].hidden = entries.length > 0;
  show("activity-empty", connection === "offline" ? "Aktivitetsflödet kan inte hämtas"
    : "Inga registrerade händelser ännu");
  fields["activity-list"].replaceChildren(...entries.map(item => {
    const row = element("li");
    const preferredTime = item.origin === "transition" ? item.observedAt : item.sourceTime;
    const when = Number.isFinite(timestamp(preferredTime)) ? preferredTime
      : [item.sourceTime, item.observedAt].find(date => Number.isFinite(timestamp(date)));
    const time = element("time", "number", shortDateTime(when));
    time.dateTime = when;
    const content = element("div", "activity-entry");
    const summary = element("span", "activity-text", item.text);
    summary.dataset.severity = item.severity;
    const label = activityNames[String(item.source).toLowerCase()] ?? item.source;
    const metadata = [label, item.project, item.origin === "transition" ? "Observerat" : ""]
      .filter((part, index, parts) => part && parts.indexOf(part) === index).join(" · ");
    content.append(summary, element("span", "activity-context", metadata));
    row.append(time, content);
    return row;
  }));
}

const renderers = {
  home: renderHome,
  weather: renderWeather,
  forecast: renderForecast,
  agentController: renderAgent,
  oddmint: renderOddmint,
  oddmintBusiness: renderOddmintBusiness,
  windows: renderWindows,
  services: renderBqServices,
  resident: renderResident,
  codexCapacity: renderCodexCapacity,
  codexActivity: renderCodexActivity,
  openAiUsage: renderOpenAiUsage,
  wakaTime: renderWakaTime,
  acquisition: renderAcquisition,
  agentHistory: renderAgentHistory,
  gitLocal: renderLocalGit,
  gitHub: renderGitHub,
};

function render() {
  charts = [];
  for (const widget of widgets) {
    const key = widget.dataset.source;
    const source = sources[key];
    renderMeta(widget, source);
    renderers[key](source?.data, source);
  }
  renderActivity();
  tick();
  scheduleCharts();
}

function tick() {
  const date = new Date(now());
  show("clock-time", wallClock.format(date));
  fields["clock-time"].dateTime = date.toISOString();
  show("clock-date", dateOnly.format(date));
  fields["clock-date"].dateTime = date.toISOString();

  tickCapacityResets();

  const oddmint = sources.oddmint;
  const oddtime = oddmint?.data?.oddtime;
  const observedAt = timestamp(oddmint?.lastObservationAt);
  const receivedAt = timestamp(oddmint?.lastSuccessAt);
  const continuing = connection === "ready" && oddmint?.status === "ready" && typeof oddtime === "string"
    && Number.isFinite(observedAt) && Number.isFinite(receivedAt);
  if (continuing) {
    const oddDate = new Date(observedAt + Math.max(0, date.getTime() - receivedAt));
    const two = part => String(part).padStart(2, "0");
    const days = (oddDate.getUTCFullYear() + two(oddDate.getUTCMonth() + 1)) + "-"
      + two(oddDate.getUTCDate()) + "-" + two(oddDate.getUTCHours());
    const minutes = oddDate.getUTCMinutes();
    show("oddtime", days + " " + Math.floor(minutes / 10) + ":" + minutes % 10 + ":" + two(oddDate.getUTCSeconds()));
    fields.oddtime.dateTime = oddDate.toISOString();
  } else {
    show("oddtime", typeof oddtime === "string" ? oddtime.replace(/ Oddtime$/i, "") : "—");
    fields.oddtime.removeAttribute("datetime");
  }
}

async function refresh() {
  const started = Date.now();
  try {
    const response = await fetch("/api/operations", { cache: "no-store", signal: AbortSignal.timeout(8000) });
    if (!response.ok) throw new Error("Operations Center did not return a snapshot");
    const snapshot = await response.json();
    const serverTime = timestamp(snapshot?.serverTime);
    if (!Number.isFinite(serverTime) || !snapshot?.sources || typeof snapshot.sources !== "object" || Array.isArray(snapshot.sources)) {
      throw new Error("The Operations Center snapshot is invalid");
    }
    clockOffset = serverTime - (started + Date.now()) / 2;
    sources = snapshot.sources;
    activity = list(snapshot.activity);
    connection = "ready";
    show("view-status", "Skärmen är ansluten");
    show("board-updated", "Senaste ögonblicksbild " + wallClock.format(serverTime));
    fields["board-updated"].dateTime = snapshot.serverTime;
  } catch {
    connection = "offline";
    show("view-status", "Skärmen är frånkopplad");
  } finally {
    fields["view-status"].dataset.status = connection;
    window.setTimeout(refresh, 10000);
    render();
  }
}

window.addEventListener("resize", scheduleCharts);
tick();
window.setInterval(tick, 1000);
refresh();
