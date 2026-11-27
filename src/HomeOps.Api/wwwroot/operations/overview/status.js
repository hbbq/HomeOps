import { el, items, num, source, statusText } from "../hybrid/ui.js";

const zones = { timeZone: "Europe/Stockholm" };
const timeFormat = new Intl.DateTimeFormat("sv-SE", { ...zones, timeStyle: "medium" });
const dateFormat = new Intl.DateTimeFormat("sv-SE", { ...zones, weekday: "long", month: "long", day: "numeric", year: "numeric" });
const conditions = [
  ["☀", "Klart"], ["◔", "Mestadels klart"], ["⛅", "Halvklart"], ["☁", "Molnigt"],
  ["☁", "Mycket moln"], ["☁", "Mulet"], ["≋", "Dimma"],
  ["☂", "Lätta regnskurar"], ["☂", "Regnskurar"], ["☂", "Kraftiga regnskurar"], ["ϟ", "Åska"],
  ["❄", "Lätta byar med snöblandat regn"], ["❄", "Byar med snöblandat regn"], ["❄", "Kraftiga byar med snöblandat regn"],
  ["❄", "Lätta snöbyar"], ["❄", "Snöbyar"], ["❄", "Kraftiga snöbyar"],
  ["☂", "Lätt regn"], ["☂", "Regn"], ["☂", "Kraftigt regn"], ["ϟ", "Åskväder"],
  ["❄", "Lätt snöblandat regn"], ["❄", "Snöblandat regn"], ["❄", "Kraftigt snöblandat regn"],
  ["❄", "Lätt snöfall"], ["❄", "Snöfall"], ["❄", "Kraftigt snöfall"]
];

export function statusBar(context, assessment) {
  const weather = source(context, "weather");
  const forecast = source(context, "forecast");
  const readings = items(weather.data?.measurements);
  const temperature = readings.find(point => point.kind === "temperature");
  const wind = readings.find(point => point.kind === "wind-speed");
  const periods = items(forecast.data?.periods);
  const period = periods.find(item => Date.parse(item.validTime) >= context.now - 3600_000);
  const condition = conditions[period?.weatherSymbol - 1];
  const fallbackWind = !Number.isFinite(wind?.value) && Number.isFinite(period?.windSpeedMetersPerSecond);
  const internetStatus = source(context, "internet");
  const internet = internetStatus.data;
  const connection = {
    online: ["Tillgängligt", "good"],
    partial: ["Delvis tillgängligt", "warn"],
    dnsProblem: ["DNS-problem", "warn"],
    outage: ["Avbrott", "bad"],
    unknown: ["Kontrollerar", "muted"]
  }[internet?.state] ?? [statusText(internetStatus), "muted"];
  const bqStatus = source(context, "services");
  const services = items(bqStatus.data?.services);
  const running = services.filter(service => service.running === true).length;
  const coverage = services.some(service => service.running == null);
  const bqIssues = assessment.issues.some(issue => issue.system === "BQ");
  const issueCount = assessment.issues.length;
  const latency = internetStatus.status === "ready" && Number.isFinite(internet?.responseTimeMs)
    ? num(internet.responseTimeMs) + " ms" : null;
  const connectionState = context.connected === true ? "online" : context.connected === false ? "offline" : "loading";
  const homeOps = el("div", "status-homeops",
    el("strong", "homeops-label", el("span", "connection-dot"), "HomeOps"),
    context.connected === false && el("span", "tone-bad", "Frånkopplad"),
    context.connected === false && context.snapshot && el("small", "muted", "Senast mottagna data"));
  homeOps.dataset.connection = connectionState;
  homeOps.setAttribute("aria-label", context.connected === true ? "HomeOps ansluten" :
    context.connected === false ? "HomeOps frånkopplad" : "Ansluter till HomeOps");

  return el("div", "status-grid",
    el("div", "wall-clock", el("time", "clock-value", timeFormat.format(context.now)),
      el("span", "wall-date", dateFormat.format(context.now))),
    el("div", "status-weather",
      el("span", "weather-symbol", condition?.[0] ?? "·"),
      el("div", "status-field weather-observed",
        el("span", "weather-temp", Number.isFinite(temperature?.value) ? num(temperature.value) + " °C" : "—"),
        (temperature?.stale || weather.status !== "ready") &&
          el("small", "", temperature?.stale && weather.status === "ready" ? "Inaktuell" : statusText(weather))),
      el("div", "status-field",
        el("strong", "", condition?.[1] ?? "Väderläge okänt"),
        condition && el("small", "", "Prognos" + (forecast.status === "ready" ? "" : " · " + statusText(forecast).toLowerCase())))),
    field("Vind", (wind?.value ?? period?.windSpeedMetersPerSecond) != null
      ? num(wind?.value ?? period?.windSpeedMetersPerSecond) + " m/s" : "—",
      fallbackWind ? "Prognos" : wind?.stale ? "Inaktuell" : weather.status === "ready" ? null : statusText(weather)),
    field("Internet", internetStatus.status === "ready" ? connection[0] : statusText(internetStatus),
      latency, internetStatus.status === "ready" ? connection[1] : "muted"),
    field("BQ-tjänster", bqStatus.data ? running + "/" + services.length + " kör" : "—",
      bqStatus.status !== "ready" ? statusText(bqStatus) : bqIssues ? "Avvikelse" : coverage ? "Ofullständigt" : null,
      bqIssues ? "warn" : "muted"),
    field("Attention", issueCount || assessment.complete ? String(issueCount) : "—", null,
      issueCount ? assessment.issues.some(issue => issue.severity === "error") ? "bad" : "warn" : "muted"),
    homeOps
  );
}

function field(label, value, secondary, tone = "") {
  return el("div", "status-field",
    el("span", "status-label", label), el("strong", tone && "tone-" + tone, value),
    secondary && el("small", "", secondary));
}
