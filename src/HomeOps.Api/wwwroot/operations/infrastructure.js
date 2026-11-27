const serviceNames = {
  realm: "Realm",
  homeops: "HomeOps",
  oddmint: "Oddmint",
  dashboard: "AgentController Dash",
  runner: "AgentController Runner",
  projectdelve: "ProjectDelve",
  resident: "Resident",
  privatemail: "PrivateMail",
  "privatemail-tunnel": "PrivateMail Tunnel",
};

const serviceManagement = {
  managed: "Hanterad",
  unmanaged: "Ohanterad",
  orphaned: "Föräldralös",
};

function serviceStatus(service) {
  if (service.running === false) {
    if (service.expected === "running") return ["offline", "Oväntat stopp"];
    if (service.expected === "stopped") return ["idle", "Avsiktligt stoppad"];
    return ["unknown", "Stoppad, avsikt okänd"];
  }
  if (service.running !== true) return ["unknown", "Processstatus okänd"];
  if (service.readiness === "ready") return ["ready", "Klar"];
  if (service.readiness === "unready") return ["offline", "Kör, svarar ej"];
  if (service.readiness === "notApplicable") return ["idle", "Kör utan prov"];
  return ["unknown", "Kör, prov okänt"];
}

function serviceTile(service) {
  const row = element("li", "service-tile");
  const [tone, label] = serviceStatus(service);
  const name = serviceNames[service.name] ?? service.name;
  const secondary = [serviceManagement[service.management]];
  if (service.running === true && known(service.uptimeSeconds)) secondary.push(uptime(service.uptimeSeconds));
  const status = element("span", "infra-status", label);
  status.dataset.status = tone;
  row.append(element("strong", "infra-label", name), status,
    element("span", "infra-caption", secondary.filter(Boolean).join(" · ")));
  return row;
}

function renderBqServices(data) {
  const services = list(data?.services).filter(service => typeof service?.name === "string");
  const external = list(data?.externalServices).filter(service => typeof service?.name === "string");
  const running = services.filter(service => service.running === true).length;
  const expected = services.filter(service => service.expected === "running").length;
  const ready = services.filter(service => service.readiness === "ready").length;
  const unknown = services.filter(service => typeof service.running !== "boolean").length;
  const summary = data ? [
    numeric(services.length, " registrerade", integers),
    expected ? numeric(expected, " förväntas köra", integers) : "",
    unknown < services.length ? numeric(running, " kör", integers) : "",
    unknown < services.length ? numeric(ready, " klara", integers) : "",
    unknown ? numeric(unknown, " okända", integers) : "",
  ].filter(Boolean).join(" · ") : "Väntar på tjänstestatus";
  show("service-summary", summary);
  const priority = { offline: 0, unknown: 1, idle: 2, ready: 3 };
  const visibleLimit = 9;
  const sorted = [...services].sort((a, b) => priority[serviceStatus(a)[0]] - priority[serviceStatus(b)[0]]);
  fields["service-list"].replaceChildren(...sorted.slice(0, visibleLimit).map(serviceTile));
  fields["service-external"].replaceChildren(...external.slice(0, 2).map(service => {
    const entry = element("span", "infra-external");
    const status = ["ready", "offline"].includes(service.status) ? service.status : "unknown";
    entry.dataset.status = status;
    entry.textContent = service.name + " · " + statusNames[status];
    return entry;
  }));
  show("service-more", services.length > visibleLimit ? "+" + integers.format(services.length - visibleLimit) + " i API:t" : "");
  fields["service-external-wrap"].hidden = !external.length;
}

const residentRuntimeStatus = {
  ready: ["ready", "Runtime igång"],
  degraded: ["stale", "Runtime har avvikelser"],
  stopped: ["offline", "Runtime stoppad"],
};

const residentHealth = {
  healthy: ["ready", "Frisk"],
  degraded: ["stale", "Avvikelse"],
  failed: ["offline", "Fel"],
  unknown: ["unknown", "Okänd hälsa"],
  disabled: ["unknown", "Avaktiverad"],
};

const residentActivity = {
  idle: ["idle", "Vilar"],
  working: ["ready", "Arbetar"],
  unknown: ["unknown", "Okänd aktivitet"],
  disabled: ["unknown", "Avaktiverad"],
};

function infraStatus([tone, label]) {
  const status = element("span", "infra-status", label);
  status.dataset.status = tone;
  return status;
}

function residentTile(instance) {
  const row = element("li", "resident-tile");
  const header = element("div", "resident-instance-header");
  header.append(element("strong", "infra-label", instance.name ?? instance.id));
  if (instance.enabled === false) {
    header.append(infraStatus(residentHealth.disabled));
  } else {
    header.append(infraStatus(residentActivity[instance.activity] ?? residentActivity.unknown),
      infraStatus(residentHealth[instance.health] ?? residentHealth.unknown));
  }
  const metrics = element("p", "infra-caption resident-metrics");
  if (known(instance.wakesToday) || known(instance.wakesSevenDays)) {
    metrics.append(element("span", "", "Wakes i dag / 7 d  "
      + numeric(instance.wakesToday, "", integers) + " / " + numeric(instance.wakesSevenDays, "", integers)));
  }
  if (known(instance.failedWakesSevenDays) && instance.failedWakesSevenDays > 0) {
    const failures = element("span", "", numeric(instance.failedWakesSevenDays, " fel på 7 d", integers));
    failures.dataset.status = "stale";
    metrics.append(failures);
  }
  if (known(instance.pendingOutputDeliveries) && instance.pendingOutputDeliveries > 0) {
    metrics.append(element("span", "", numeric(instance.pendingOutputDeliveries, " utleveranser väntar", integers)));
  }
  const times = [
    Number.isFinite(timestamp(instance.lastWakeAt)) ? "Senast " + shortDateTime(instance.lastWakeAt) : "",
    Number.isFinite(timestamp(instance.nextWakeAt)) ? "Nästa " + shortDateTime(instance.nextWakeAt) : "",
  ].filter(Boolean).join(" · ");
  const chart = element("canvas", "infra-chart");
  chart.setAttribute("role", "img");
  chart.setAttribute("aria-label", "Wakes per dag, senaste sju dagar");
  addChart(chart, list(instance.dailyActivity).map(day => ({ timestamp: day?.date, value: day?.wakes })),
    { minimum: 0, color: "#8fb7ff", padding: 1, grid: true });
  row.append(header, metrics, element("p", "infra-caption resident-times", times), chart);
  return row;
}

function renderResident(data) {
  const instances = list(data?.instances).filter(instance => typeof instance?.id === "string");
  const runtime = residentRuntimeStatus[data?.runtimeStatus] ?? ["unknown", "Runtime okänd"];
  fields["resident-runtime"].replaceChildren(infraStatus(runtime));
  show("resident-counts", data
    ? numeric(data.runningCount, " kör", integers) + " · " + numeric(data.enabledCount, " aktiverade", integers)
      + " · " + numeric(data.configuredCount, " konfigurerade", integers)
    : "Väntar på instansstatus");
  const priority = { failed: 0, degraded: 1, unknown: 2, healthy: 3, disabled: 4 };
  const visibleLimit = 9;
  const sorted = [...instances].sort((a, b) => (priority[a.health] ?? 2) - (priority[b.health] ?? 2));
  fields["resident-list"].replaceChildren(...sorted.slice(0, 4).map(residentTile));
  show("resident-more", instances.length > 4 ? "+" + integers.format(instances.length - 4) + " i API:t" : "");
}
