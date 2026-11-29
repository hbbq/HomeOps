const compactAmount = new Intl.NumberFormat("sv-SE", { notation: "compact", maximumFractionDigits: 1 });
const currencyFormats = new Map();

function telemetryMoney(amounts, complete) {
  const parts = list(amounts).flatMap(row => {
    if (!known(row?.amount) || !/^[a-z]{3}$/i.test(row.currency ?? "")) return [];
    const code = row.currency.toUpperCase();
    let formatter = currencyFormats.get(code);
    if (!formatter) {
      formatter = new Intl.NumberFormat("sv-SE", { style: "currency", currency: code, currencyDisplay: "code" });
      currencyFormats.set(code, formatter);
    }
    if (row.amount !== 0 && Math.abs(row.amount) < 10 ** -formatter.resolvedOptions().maximumFractionDigits) {
      return [row.amount.toLocaleString("sv-SE", { maximumSignificantDigits: 3 }) + " " + code];
    }
    return [formatter.format(row.amount)];
  });
  if (!parts.length) return complete === true && Array.isArray(amounts) && !amounts.length ? "0" : "—";
  return parts.length > 2 ? parts.slice(0, 2).join(" · ") + " +" + (parts.length - 2) : parts.join(" · ");
}

function telemetryDuration(seconds) {
  if (!known(seconds) || seconds < 0) return "—";
  if (seconds > 0 && seconds < 60) return "< 1 min";
  const minutes = Math.floor(seconds / 60);
  return minutes >= 60 ? Math.floor(minutes / 60) + " h " + minutes % 60 + " min" : minutes + " min";
}

function telemetryNames(values, count, display = row => row.name) {
  return list(values).filter(row => typeof row?.name === "string" && row.name.trim())
    .slice(0, count).map(display).join(" · ");
}

function telemetryTrend(id, values, read, options = {}) {
  addChart(fields[id], list(values).map(row => ({ timestamp: row.timestamp ?? row.date, value: read(row) })),
    { color: "#8fb7ff", grid: true, ...options });
}

function capacityWindow(window) {
  const item = element("li", "capacity-window");
  item.append(element("span", "capacity-label", window.label || window.id));
  const remaining = element("strong", "number", numeric(window.remainingPercent, " % kvar") + " · " + numeric(window.usedPercent, " % använt"));
  if (known(window.remainingPercent) && window.remainingPercent <= 20) remaining.dataset.status = "stale";
  item.append(remaining);
  const meter = element("div", "usage-meter");
  usage(meter, window.usedPercent);
  if (known(window.usedPercent) && window.usedPercent >= 80) meter.classList.add("elevated");
  const scale = element("div", "capacity-scale");
  scale.append(meter);
  if (known(window.windowMinutes) && window.windowMinutes > 0) {
    const period = window.windowMinutes % 1440 === 0 ? numeric(window.windowMinutes / 1440, " dygn", integers)
      : telemetryDuration(window.windowMinutes * 60);
    scale.append(element("span", "capacity-duration", period));
  }
  item.append(scale);
  const reset = element("span", "capacity-reset");
  if (Number.isFinite(timestamp(window.resetsAt))) reset.dataset.resetAt = window.resetsAt;
  item.append(reset);
  return item;
}

function renderCodexCapacity(data, source) {
  const windows = list(data?.windows).filter(window => window && Number.isFinite(window.usedPercent));
  const visible = windows.slice(0, 3);
  const origin = data?.source === "appServer" ? "ChatGPT · App Server"
    : data?.source === "agentController" ? "Reservkälla · AgentController" : "";
  show("capacity-origin", origin || (source?.status === "notConfigured" ? "" : "Inga kvotfönster att visa"));
  fields["capacity-windows"].replaceChildren(...visible.map(capacityWindow));
  const remainingCount = windows.length - visible.length;
  const extras = [];
  if (remainingCount > 0) extras.push("+" + remainingCount + " fönster");
  if (known(data?.resetCreditsAvailable)) extras.push(numeric(data.resetCreditsAvailable, " resetkrediter", integers));
  if (data?.ordinaryUsageAllowed === false) extras.push("Ordinarie användning spärrad");
  if (data?.credits?.unlimited) extras.push("Obegränsad ChatGPT-kredit");
  else if (known(data?.credits?.balance)) extras.push(numeric(data.credits.balance, " ChatGPT-krediter"));
  show("capacity-extra", extras.join(" · "));
  fields["capacity-trend"].setAttribute("aria-label", "Förbrukningshistorik · " + (visible[0]?.label || "Codex"));
  telemetryTrend("capacity-trend", list(data?.history).filter(row => row.windowId === visible[0]?.id).slice(-40),
    row => row.usedPercent, { minimum: 0, maximum: 100, color: "#67e0ca" });
}

function renderCodexActivity(data) {
  show("codex-sessions", numeric(data?.todaySessions, "", integers) + " / " + numeric(data?.sevenDaySessions, "", integers));
  show("codex-tokens", numeric(data?.todayTokens, "", compactAmount) + " / " + numeric(data?.sevenDayTokens, "", compactAmount));
  telemetryTrend("codex-trend", data?.days, row => row.tokens, {minimum:0});
  const projects = telemetryNames(data?.projects, 3, row => row.name + " " + numeric(row.tokens, "", compactAmount));
  show("codex-projects", projects);
  const coverage = [data?.isComplete === false ? "Lokal · delvis täckning" : "Lokal telemetri"];
  if (known(data?.activeSessions)) coverage.push(numeric(data.activeSessions, " bekräftat aktiva", integers));
  if (known(data?.account?.lifetimeTokens)) {
    coverage.push((data.account.isStale ? "Konto senast " : "Konto totalt ") + numeric(data.account.lifetimeTokens, "", compactAmount));
  }
  show("codex-scope", coverage.join(" · "));
}

function renderOpenAiUsage(data) {
  show("api-spend-day", telemetryMoney(data?.today, data?.coverage?.today));
  show("api-spend-month", telemetryMoney(data?.monthToDate, data?.coverage?.monthToDate));
  show("api-spend-extra", data ? "7 d " + telemetryMoney(data.lastSevenDays, data.coverage?.lastSevenDays) + " · 30 d " + telemetryMoney(data.lastThirtyDays, data.coverage?.lastThirtyDays) : "");
  const currencies = [...new Set(list(data?.days).flatMap(row => list(row.amounts).map(value => value?.currency)).filter(Boolean))];
  const currency = currencies.length === 1 ? currencies[0] : null;
  telemetryTrend("api-spend-trend", currency ? data.days : [],
    row => list(row.amounts).find(amount => amount?.currency === currency)?.amount);
  const top = telemetryNames(data?.models, 1, row => row.name + " · " + numeric(row.requests, " anrop", integers));
  const projects = Array.isArray(data?.projectReports)
    ? telemetryNames(data.projectReports.filter(row => list(row.lastThirtyDays).some(value => value.amount !== 0)), 1,
        row => row.name + " " + telemetryMoney(row.lastThirtyDays))
    : telemetryNames(data?.projects, 1, row => row.name + " " + telemetryMoney(row.amounts));
  show("api-usage-top", [top, projects].filter(Boolean).join(" · "));
  const parts = ["API-creditsaldo saknar läsgränssnitt"];
  if (data) parts.unshift("Rapporterat · UTC");
  if (list(data?.missingSections).length || data?.coverage && Object.values(data.coverage).some(value => value === false)) {
    parts.unshift("Delvis rapporterat");
  }
  show("api-spend-scope", parts.join(" · "));
}

function renderWakaTime(data) {
  show("waka-duration-day", telemetryDuration(data?.todaySeconds));
  show("waka-duration-week", telemetryDuration(data?.sevenDaySeconds));
  telemetryTrend("waka-duration-trend", data?.days, row => row.seconds, {minimum:0,color:"#67e0ca"});
  const projects = telemetryNames(data?.projects, 2, row => row.name + " " + telemetryDuration(row.seconds));
  const editors = telemetryNames(data?.editors, 1, row => row.name + " " + telemetryDuration(row.seconds));
  show("waka-projects", [projects, editors].filter(Boolean).join(" · "));
  const notes = ["Observerad utvecklingsaktivitet"];
  if (data?.complete === false) notes.push("Delvis täckning");
  if (known(data?.ai?.sessions)) notes.push(numeric(data.ai.sessions, " AI-sessioner", integers));
  show("waka-scope", notes.join(" · "));
}

function tickCapacityResets() {
  for (const label of fields["capacity-windows"].querySelectorAll("[data-reset-at]")) {
    const reset = timestamp(label.dataset.resetAt);
    const minutes = Math.ceil((reset - now()) / 60000);
    const countdown = minutes >= 1440 ? Math.floor(minutes / 1440) + " d " + Math.floor(minutes % 1440 / 60) + " h"
      : telemetryDuration(minutes * 60);
    label.textContent = (minutes > 0 ? "Reset om " + countdown + " · " : "Reset beräknad · ")
      + shortDateTime(label.dataset.resetAt);
  }
}
