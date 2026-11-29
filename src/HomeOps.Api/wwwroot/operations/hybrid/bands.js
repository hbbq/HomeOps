import { age, el, isFresh, items, num, pill, source, statusText } from "./ui.js";

const stockholm = "Europe/Stockholm";
const wallTime = new Intl.DateTimeFormat("sv-SE", { timeZone: stockholm, timeStyle: "medium" });
const shortTime = new Intl.DateTimeFormat("sv-SE", { timeZone: stockholm, timeStyle: "short" });
const dateWithWeekday = new Intl.DateTimeFormat("sv-SE", {
  timeZone: stockholm, weekday: "long", day: "numeric", month: "long", year: "numeric",
});
const dayAndTime = new Intl.DateTimeFormat("sv-SE", {
  timeZone: stockholm, day: "numeric", month: "short", hour: "2-digit", minute: "2-digit",
});
const dateUtc = new Intl.DateTimeFormat("sv-SE", { timeZone: "UTC", day: "numeric", month: "short" });
const swedishDay = new Intl.DateTimeFormat("sv-SE", { timeZone: stockholm, dateStyle: "short" });
const int = new Intl.NumberFormat("sv-SE", { maximumFractionDigits: 0 });
const units = new Intl.NumberFormat("sv-SE", { maximumFractionDigits: 1 });

const emptyValue = "—";
const finite = Number.isFinite;
const timestamp = value => typeof value === "string" ? Date.parse(value) : NaN;
const clockLabel = value => finite(timestamp(value)) ? shortTime.format(timestamp(value)) : emptyValue;
const percent = value => finite(value) ? int.format(value) + " %" : emptyValue;

// SMHI SNOW symbol_code. The station observation API exposes no corresponding condition.
const cloudy = ["☁︎", "Molnigt"];
const rain = ["☂︎", "Regn"];
const showers = ["☂︎", "Regnskurar"];
const snow = ["❄︎", "Snö"];
const snowShowers = ["❄︎", "Snöbyar"];
const sleet = ["☂︎", "Snöblandat regn"];
const sleetShowers = ["☂︎", "Snöblandade skurar"];
const thunder = ["ϟ", "Åska"];
const weatherSymbols = [
  null, ["☀︎", "Klart"], ["⛅︎", "Mest klart"], ["⛅︎", "Växlande molnighet"],
  ["⛅︎", "Halvklart"], cloudy, ["☁︎", "Mulet"], ["≋", "Dimma"],
  showers, showers, showers, thunder, sleetShowers, sleetShowers, sleetShowers,
  snowShowers, snowShowers, snowShowers, rain, rain, rain, thunder, sleet, sleet, sleet,
  snow, snow, snow,
];

const activitySources = {
  acquisition: "HomeOps", home: "HomeOps", weather: "SMHI", forecast: "SMHI",
  agentController: "AgentController", agentHistory: "AgentController",
  codexCapacity: "Codex Capacity", codexActivity: "Codex Activity", openAiUsage: "OpenAI API",
  wakaTime: "WakaTime", windows: "Windows", services: "BQ-tjänster", resident: "Resident",
  oddmint: "Oddmint", oddmintBusiness: "Oddmint", gitLocal: "Lokal Git", gitHub: "GitHub",
  gitComparison: "Git-jämförelse",
};
const eventSeverity = {
  error: ["Fel", "bad"], warning: ["Varning", "warn"], info: ["Info", "info"],
};

function quality(envelope, context) {
  if (context.connected !== false) return statusText(envelope);
  return envelope.data ? "Offline · senast känt" : "Offline";
}

function note(text) {
  return el("span", "band-note", text);
}

function smallNumber(label, value, sublabel) {
  return el("div", "band-kpi", el("span", "band-key", label), el("strong", "band-reading", value),
    sublabel ? note(sublabel) : null);
}

function clock({ now }) {
  const date = new Date(now);
  const time = el("time", "band-wall-clock", wallTime.format(date));
  const day = el("time", "band-wall-date", dateWithWeekday.format(date));
  time.dateTime = date.toISOString();
  day.dateTime = time.dateTime;
  return { body: el("div", "band-clock", time, day) };
}

function weatherSymbol(code) {
  return Number.isInteger(code) ? weatherSymbols[code] : null;
}

function weatherIcon(code) {
  const symbol = weatherSymbol(code);
  if (!symbol) return null;
  const icon = el("span", "band-weather-icon", symbol[0]);
  icon.setAttribute("aria-hidden", "true");
  return icon;
}

function weather(context) {
  const measured = source(context, "weather");
  const forecast = source(context, "forecast");
  const point = items(measured.data?.measurements).find(row => row?.kind === "temperature");
  const periods = items(forecast.data?.periods).filter(row => timestamp(row?.validTime) >= context.now)
    .sort((first, second) => timestamp(first.validTime) - timestamp(second.validTime)).slice(0, 4);
  const next = periods[0];
  const condition = weatherSymbol(next?.weatherSymbol)?.[1];
  const station = measured.data?.stationName || "SMHI";
  const liveObservation = context.connected !== false && isFresh(measured) && point?.stale !== true;
  const observation = [station, point ? (liveObservation ? "" : "Senast mätt") : quality(measured, context)]
    .filter(Boolean).join(" · ");
  const title = context.connected !== false && isFresh(forecast) ? "Prognos" : "Prognos · " + quality(forecast, context);
  return { body: el("div", "band-weather",
    el("div", "band-outside",
      el("span", "band-outside-reading", finite(point?.value) ? units.format(point.value) + "°" : emptyValue),
      note(observation)),
    el("div", "band-weather-condition",
      el("div", "band-weather-current", weatherIcon(next?.weatherSymbol), el("strong", "", condition || emptyValue)),
      note(next ? "Prognos " + clockLabel(next.validTime) : "Väderläge saknas")),
    el("div", "band-forecast", note(title),
      el("div", "band-forecast-periods", ...periods.map(row => {
        const time = el("time", "", clockLabel(row.validTime));
        time.dateTime = row.validTime;
        const symbol = weatherIcon(row.weatherSymbol);
        const description = weatherSymbol(row.weatherSymbol)?.[1];
        if (symbol && description) {
          symbol.removeAttribute("aria-hidden");
          symbol.setAttribute("role", "img");
          symbol.setAttribute("aria-label", description);
        }
        return el("div", "band-forecast-step", time, symbol,
          el("strong", "", finite(row.temperatureCelsius) ? int.format(row.temperatureCelsius) + "°" : emptyValue));
      }), periods.length ? null : note("Ingen kommande period")))) };
}

function host(context) {
  const windows = source(context, "windows");
  const services = source(context, "services");
  const { cpuPercent, memoryUsedBytes, memoryTotalBytes } = windows.data ?? {};
  const memoryKnown = finite(memoryUsedBytes) && finite(memoryTotalBytes) && memoryTotalBytes > 0;
  const ramPercent = memoryKnown ? 100 * memoryUsedBytes / memoryTotalBytes : null;
  const serviceRows = items(services.data?.services);
  const available = Array.isArray(services.data?.services);
  const running = serviceRows.filter(row => row?.running === true).length;
  const unknown = serviceRows.filter(row => typeof row?.running !== "boolean").length;
  const windowsQuality = isFresh(windows) && context.connected !== false ? "" : quality(windows, context);
  const servicesQuality = isFresh(services) && context.connected !== false
    ? (unknown ? int.format(unknown) + " okända" : "Kör / registrerade") : quality(services, context);
  const ramQuantity = memoryKnown ? units.format(memoryUsedBytes / 2 ** 30) + " / "
    + units.format(memoryTotalBytes / 2 ** 30) + " GiB" : emptyValue;
  return { body: el("div", "band-host",
    smallNumber("CPU", percent(cpuPercent), windowsQuality || "Windows"),
    smallNumber("RAM", percent(ramPercent), windowsQuality ? ramQuantity + " · " + windowsQuality : ramQuantity),
    smallNumber("BQ-tjänster", available
      ? (unknown && unknown === serviceRows.length ? emptyValue : int.format(running)) + " / " + int.format(serviceRows.length)
      : emptyValue, servicesQuality)) };
}

function health(context) {
  const services = source(context, "services");
  const usable = context.connected === true && isFresh(services) && Array.isArray(services.data?.services);
  if (!usable) {
    return { body: el("div", "band-health",
      el("span", "band-key", "BQ-avvikelser"), el("strong", "band-reading", emptyValue), note(quality(services, context))) };
  }
  const rows = services.data.services;
  const issues = rows.filter(row => row?.expected === "running" && row.running === false
    || row?.running === true && row.readiness === "unready");
  const partial = rows.some(row => typeof row?.running !== "boolean"
    || row.running === false && row.expected !== "running" && row.expected !== "stopped"
    || row.running === true && !["ready", "unready", "notApplicable"].includes(row.readiness));
  return { body: el("div", "band-health",
    el("span", "band-key", "BQ-avvikelser"),
    el("strong", issues.length ? "band-reading band-health--issue" : "band-reading", num(issues.length)),
    note(partial ? "Bekräftade · delvis täckning" : "Bekräftade driftavvikelser")) };
}

function compactDuration(seconds) {
  if (!finite(seconds) || seconds < 0) return emptyValue;
  const minutes = Math.floor(seconds / 60);
  if (minutes === 0 && seconds > 0) return "<1 min";
  if (minutes >= 1440) return Math.floor(minutes / 1440) + " d " + Math.floor(minutes % 1440 / 60) + " h";
  if (minutes >= 60) return Math.floor(minutes / 60) + " h " + minutes % 60 + " min";
  return minutes + " min";
}

function quotaPeriod(minutes) {
  if (!finite(minutes) || minutes <= 0) return "";
  if (minutes % 1440 === 0) return int.format(minutes / 1440) + " d";
  if (minutes % 60 === 0) return int.format(minutes / 60) + " h";
  return int.format(minutes) + " min";
}

function capacityWindow(window, now, observedAt, showPace) {
  const reset = timestamp(window.resetsAt);
  const countdown = finite(reset) ? reset - now : NaN;
  const period = finite(window.windowMinutes) && window.windowMinutes > 0 ? window.windowMinutes * 60000 : NaN;
  const observed = timestamp(observedAt);
  const elapsedFraction = 1 - (reset - observed) / period;
  const elapsed = showPace && countdown > 0 && elapsedFraction >= 0 && elapsedFraction <= 1
    ? 100 * elapsedFraction : null;
  const used = finite(window.usedPercent) ? Math.max(0, Math.min(100, window.usedPercent)) : null;
  const gauge = el("div", "band-quota-gauge");
  gauge.setAttribute("aria-hidden", "true");
  if (used !== null) {
    const fill = el("span", "band-quota-fill");
    fill.style.width = used + "%";
    gauge.append(fill);
  }
  if (elapsed !== null && used !== null) {
    const reference = el("span", "band-quota-reference");
    reference.style.left = elapsed + "%";
    gauge.append(reference);
  }
  const label = [window.label || window.id, quotaPeriod(window.windowMinutes)].filter(Boolean).join(" · ");
  const remaining = finite(window.remainingPercent) ? percent(window.remainingPercent) : emptyValue;
  const availability = el("strong", "band-quota-left", remaining);
  const resetText = finite(countdown) ? (countdown > 0 ? "Reset " + compactDuration(countdown / 1000) : "Inväntar nytt fönster")
    : "Reset " + emptyValue;
  const resetLine = el("span", "band-quota-reset", resetText);
  if (finite(reset)) resetLine.title = "Reset " + dayAndTime.format(reset);
  const pace = elapsed !== null && used !== null
    ? el("span", "band-quota-pace", percent(window.usedPercent) + " / " + percent(elapsed)) : null;
  if (pace) pace.setAttribute("aria-label", percent(window.usedPercent) + " använt, " + percent(elapsed) + " jämn referenstakt");
  const card = el("li", "band-quota", el("div", "band-quota-title", el("span", "", label), availability), gauge,
    el("div", "band-quota-bottom", resetLine, pace));
  if (window.remainingPercent <= 20 && finite(window.remainingPercent)) card.dataset.level = "low";
  return card;
}

function capacity(context) {
  const envelope = source(context, "codexCapacity");
  const windows = items(envelope.data?.windows).filter(row => row && typeof (row.label || row.id) === "string");
  const live = isFresh(envelope) && context.connected === true;
  const appServer = envelope.data?.source === "appServer";
  const fallback = envelope.data?.source === "agentController";
  const showPace = live && appServer;
  const status = live ? "Kvar" : quality(envelope, context);
  const captions = [status];
  if (fallback) captions.push("Reservkälla");
  const cards = el("ul", "band-quotas",
    ...windows.map(row => capacityWindow(row, context.now, envelope.lastObservationAt, showPace)));
  // Compact rows keep several simultaneous buckets readable in the same fixed-size region.
  if (windows.length > 4) cards.classList.add("band-quotas--dense");
  if (cards.querySelector(".band-quota-reference")) captions.push("Använt / jämn referenstakt");
  return { meta: captions.join(" · "), body: windows.length ? cards : note("Inga kvotfönster · " + status) };
}

function money(values) {
  return items(values).flatMap(row => finite(row?.amount) && /^[A-Z]{3}$/i.test(row.currency ?? "")
    ? [new Intl.NumberFormat("sv-SE", {
      style: "currency", currency: row.currency, currencyDisplay: "code",
      notation: Math.abs(row.amount) >= 10000 ? "compact" : "standard",
      ...(row.amount !== 0 && Math.abs(row.amount) < 1 ? { maximumSignificantDigits: 3 } : {}),
    }).format(row.amount)] : []);
}

function costWindow(label, amounts, complete) {
  const values = money(amounts);
  if (complete === true && Array.isArray(amounts) && !amounts.length) values.push("0");
  return el("div", "band-cost-window", el("span", "band-key", label),
    el("strong", "band-cost-value", values.length ? values.join(" · ") : emptyValue),
    note(values.length ? (complete === false ? "Delvis rapporterat" : "") : "Belopp ej rapporterat"));
}

function costs(context) {
  const envelope = source(context, "openAiUsage");
  const data = envelope.data;
  const fetching = context.connected === true && envelope.availability === "online";
  const through = timestamp(data?.costReportedThrough);
  const meta = fetching ? (finite(through) ? "Rapport t.o.m. " + dateUtc.format(through) : "Rapporterat · UTC")
    : quality(envelope, context);
  const checked = timestamp(envelope.lastSuccessAt);
  const today = new Date(context.now).toISOString().slice(0, 10);
  const reportedDay = items(data?.days).at(-1)?.date ?? (finite(checked) ? new Date(checked).toISOString().slice(0, 10) : null);
  const currentDay = reportedDay === today;
  const currentMonth = typeof reportedDay === "string" && reportedDay.slice(0, 7) === today.slice(0, 7);
  return { meta, body: el("div", "band-costs",
    costWindow("Idag · UTC", currentDay ? data?.today : null, data?.coverage?.today),
    costWindow("Månad · UTC", currentMonth ? data?.monthToDate : null, data?.coverage?.monthToDate)) };
}

function wakatime(context) {
  const envelope = source(context, "wakaTime");
  const data = envelope.data;
  const checked = timestamp(envelope.lastSuccessAt);
  const day = items(data?.days).at(-1)?.date ?? (finite(checked) ? swedishDay.format(checked) : null);
  const today = day === swedishDay.format(context.now) ? data?.todaySeconds : null;
  return { meta: isFresh(envelope) && context.connected === true ? (data?.complete === false ? "Delvis täckning" : "") : quality(envelope, context),
    body: el("div", "band-waka", el("strong", "band-reading", compactDuration(today)),
      note("Registrerat idag")) };
}

function feedItem(item, now) {
  const candidate = item.origin === "transition" ? item.observedAt : item.sourceTime;
  const date = [candidate, item.observedAt, item.sourceTime].find(value => finite(timestamp(value)));
  const at = el("time", "band-event-time");
  if (date) {
    at.dateTime = date;
    at.textContent = dayAndTime.format(timestamp(date)) + " · " + age(date, now);
  } else {
    at.textContent = "Tid okänd";
  }
  const [level, tone] = eventSeverity[item.severity] || ["Okänd nivå", "muted"];
  const label = activitySources[item.source] ?? item.source;
  const scope = [label, item.project, item.origin === "transition" ? "Observerat" : ""]
    .filter((value, index, list) => typeof value === "string" && value && list.indexOf(value) === index).join(" · ");
  return el("li", "band-event", el("div", "band-event-header", pill(level, tone), at),
    el("div", "band-event-text", item.text), el("div", "band-event-scope", scope));
}

function activity(context) {
  const connection = context.connected === true ? ["HomeOps ansluten", "good"]
    : context.connected === false ? ["HomeOps offline", "bad"] : ["Ansluter till HomeOps", "muted"];
  const events = items(context.snapshot?.activity).filter(row => typeof row?.text === "string" && row.text.trim());
  return { meta: pill(...connection),
    body: events.length ? el("ol", "band-events", ...events.map(row => feedItem(row, context.now)))
      : note(context.snapshot ? "Inga registrerade händelser" : "Väntar på aktivitetsflödet") };
}

export const bandWidgets = {
  clock: { title: "Lokal tid", cadence: "clock", render: clock },
  weather: { title: "Väder", render: weather },
  host: { title: "Lokal infrastruktur", render: host },
  health: { title: "Bekräftad BQ-drift", render: health },
  capacity: { title: "Codex Capacity", cadence: "minute", render: capacity },
  costs: { title: "OpenAI API Costs", href: "/operations/openai-projects.html", render: costs },
  wakatime: { title: "WakaTime", render: wakatime },
  activity: { title: "Aktivitetsflöde", cadence: "minute", render: activity },
};
