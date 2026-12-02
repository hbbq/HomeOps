"use strict";

const inventoryUrl = "/api/operations/physical-displays";
const statusUrl = "/api/operations/physical-display";
const controlHeaders = { "X-HomeOps-Display-Control": "1" };
const form = document.querySelector("#configuration");
const displaySelect = document.querySelector("#display-select");
const profileSelect = document.querySelector("#profile");
const sensorSelect = document.querySelector("#motion-sensor");
const dialog = document.querySelector("#confirm");
const buttons = [...document.querySelectorAll("[data-command]")];
const presenceCommands = new Set(["auto", "always-on", "always-off", "hold", "resume"]);
const modeCommands = new Set(["auto", "always-on", "always-off"]);
const names = {
  auto: "Auto", "always-on": "Always On", "always-off": "Always Off",
  on: "Wake", off: "Power off", restart: "Restart dashboard",
  hold: "Hold", resume: "Resume", "check-auth": "Check authentication",
};
const confirmations = {
  on: ["Wake display?", "Wake starts a fresh Cast session and enables a manual presence hold."],
  off: ["Power off the display?", "HomeOps will hold presence control and request standby from Assistant when it confirms an owned session."],
  restart: ["Restart the dashboard?", "The current owned dashboard may disappear briefly while Cast starts a new session."],
  "always-off": ["Switch to Always Off?", "When presence control is running, HomeOps may power off the owned display."],
};
const labels = {
  "always-on": "Always On", "always-off": "Always Off", "request-completed": "Assistant request completed",
  authenticated: "Authentication verified", "cast-launch-requested": "Cast launch requested",
  "cast-restart-requested": "Dashboard restart requested", "reauthorization-required": "Reauthorization required",
  "ready": "Ready", "owned": "Owned", "dashcast-session-unowned": "DashCast session is unowned",
  "unrelated-cast-session": "Another Cast app is active", "presence-changed": "Presence changed before submission",
  "ok": "OK", "unknown": "Unknown", "off-cooldown": "Power-off cooldown active",
};
const settingLabels = {
  receiverName: "Receiver name", profile: "Dashboard profile", receiverId: "Receiver UUID",
  receiverAddress: "Receiver IPv4", listenAddress: "Listener IPv4", port: "Listener port",
  offDelaySeconds: "Off-delay", sensorDeviceId: "Motion sensor", sensorPointKey: "Motion sensor",
};
const dateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "medium" });

let inventory = null;
let status = null;
let statusFresh = false;
let selectedId = null;
let dirty = false;
let working = false;
let loading = false;
let polling = null;
let pendingCommand = null;
let eventSignature = null;

function element(id) {
  return document.getElementById(id);
}

function showText(id, value) {
  element(id).textContent = value;
}

function statusMessage(id, message, error = false) {
  const box = element(id);
  box.textContent = message;
  box.classList.toggle("error", error);
  box.hidden = !message;
}

function label(value) {
  if (typeof value !== "string" || !value) return "Unknown";
  if (Object.hasOwn(labels, value)) return labels[value];
  const text = value.replace(/[-_]+/g, " ");
  return text[0].toUpperCase() + text.slice(1);
}

function time(value) {
  if (!value) return "—";
  const parsed = new Date(value);
  return Number.isNaN(parsed.getTime()) ? "—" : dateFormat.format(parsed);
}

function combine(...parts) {
  return parts.filter(Boolean).join(" · ");
}

function selected() {
  return inventory?.displays.find(display => display.id === selectedId);
}

function displayName(display) {
  return (display.active && display.liveSettings?.receiverName) || display.name
    || display.settings?.receiverName || display.id;
}

function sensorKey(deviceId, pointKey) {
  return deviceId && pointKey ? JSON.stringify([deviceId, pointKey]) : "";
}

function sensorName(settings) {
  const key = sensorKey(settings?.sensorDeviceId, settings?.sensorPointKey);
  if (!key) return "No motion sensor";
  return inventory.sensors.find(sensor => sensorKey(sensor.deviceId, sensor.pointKey) === key)?.name
    ?? "Configured motion sensor";
}

function profileName(id) {
  return inventory.profiles.find(profile => profile.id === id)?.name ?? (id || "No profile");
}

function makeOption(value, text) {
  return new Option(text, value);
}

function setButtons() {
  const current = selected();
  const cast = status?.controller?.cast;
  const power = status?.power;
  const policy = status?.presence?.policy;
  const controllerReady = status?.controller?.runtime === "running";
  const actuatorReady = controllerReady && power?.runtime === "ready";
  const presenceReady = status?.presence?.runtime === "running" && !!policy;
  const owned = cast?.ownership === "owned" && cast?.castState === "active";
  const idle = cast?.castState === "idle";
  const recoveryHeld = status?.controller?.paused || power?.recoveryHeld || policy?.recoveryHeld;

  for (const button of buttons) {
    const command = button.dataset.command;
    let available = actuatorReady;
    if (presenceCommands.has(command)) {
      available = presenceReady;
    } else if (command === "on") {
      available = actuatorReady && (idle || owned);
    } else if (command === "off") {
      available = actuatorReady && owned;
    } else if (command === "restart") {
      available = controllerReady && owned && !recoveryHeld;
    }
    button.disabled = !current?.active || !statusFresh || working || !available;
  }

  element("save-configuration").disabled = !current || working || loading || !dirty;
  element("discard").disabled = !current || working || !dirty;
  for (const field of form.querySelectorAll('input, select')) field.disabled = working || loading;
  displaySelect.disabled = loading || working;
  element("refresh").disabled = loading || working;
}

function fillConfiguration(current) {
  const settings = current.settings;
  const live = current.liveSettings;
  for (const name of ["receiverName", "receiverId", "receiverAddress", "listenAddress", "port", "offDelaySeconds"]) {
    form.elements.namedItem(name).value = settings?.[name] ?? "";
  }

  const profiles = inventory.profiles.map(profile => makeOption(profile.id, profile.name));
  profileSelect.replaceChildren(...profiles);
  if (!settings?.profile || !inventory.profiles.some(profile => profile.id === settings.profile)) {
    profileSelect.prepend(makeOption("", "Select a registered profile"));
  }
  profileSelect.value = inventory.profiles.some(profile => profile.id === settings?.profile) ? settings.profile : "";

  const configuredSensor = sensorKey(settings?.sensorDeviceId, settings?.sensorPointKey);
  sensorSelect.replaceChildren(makeOption("", "No motion sensor"),
    ...inventory.sensors.map(sensor => makeOption(sensorKey(sensor.deviceId, sensor.pointKey), sensor.name)));
  if (configuredSensor && ![...sensorSelect.options].some(option => option.value === configuredSensor)) {
    sensorSelect.append(makeOption(configuredSensor, "Configured sensor (unavailable)"));
  }
  sensorSelect.value = configuredSensor;

  element("pending").hidden = !current.restartRequired || !current.active;
  const pendingItems = [];
  if (current.active && current.restartRequired && live) {
    const differing = Object.keys(settingLabels).filter(key => (settings?.[key] ?? "") !== (live[key] ?? ""));
    for (const key of differing.filter(key => key !== "sensorPointKey" && key !== "sensorDeviceId")) {
      const entry = document.createElement("li");
      const format = key === "profile" ? profileName : value => value ?? "—";
      entry.textContent = settingLabels[key] + " · Running " + format(live[key]) + " → Saved " + format(settings[key]);
      pendingItems.push(entry);
    }
    if (differing.some(key => key === "sensorDeviceId" || key === "sensorPointKey")) {
      const entry = document.createElement("li");
      entry.textContent = "Motion sensor · Running " + sensorName(live) + " → Saved " + sensorName(settings);
      pendingItems.push(entry);
    }
  }
  element("pending-list").replaceChildren(...pendingItems);
  dirty = false;
}

function showSelected(replaceForm) {
  const current = selected();
  element("manager").hidden = !current;
  if (!current) return;

  showText("selected-name", displayName(current));
  const configuredProfile = current.active ? current.liveSettings?.profile ?? current.settings?.profile : current.settings?.profile;
  showText("selected-subtitle", combine(current.active ? "Active display" : "Inactive display", profileName(configuredProfile)));
  element("summary-metrics").hidden = !current.active;
  element("live-column").hidden = !current.active;
  element("events").hidden = !current.active;
  element("manager").classList.toggle("inactive-display", !current.active);

  const state = inventory.configurationState;
  const stateAvailable = !state || ["ready", "loaded", "available", "ok"].includes(state);
  showText("config-state", !stateAvailable
    ? "Configuration storage · " + label(state)
    : current.active ? "Changes apply after HomeOps restarts." : "Settings are saved for this display.");
  if (replaceForm) fillConfiguration(current);
  renderStatus();
}

function feedLabel(feed) {
  if (!feed) return "Unknown";
  return combine(label(feed.state), feed.sourceStatus ? "Source " + label(feed.sourceStatus).toLowerCase() : null,
    feed.lastSuccessAt ? time(feed.lastSuccessAt) : null);
}

function renderStatus() {
  if (!selected()?.active) {
    setButtons();
    return;
  }
  const policy = status?.presence?.policy;
  const cast = status?.controller?.cast;
  const power = status?.power;
  const report = status?.render?.report;
  const motionState = policy?.sensorActive === true ? "Motion" : policy?.sensorActive === false ? "Inactive" : null;
  const held = policy?.held === true;

  showText("summary-mode", policy?.mode ? label(policy.mode) : "Unknown");
  showText("summary-desired", label(power?.desired));
  showText("summary-actual", label(power?.actual ?? "unknown"));
  showText("summary-transition", policy?.nextTransitionAt ? time(policy.nextTransitionAt) : "—");
  showText("hold-state", policy ? held ? "Manual hold active" : "Presence control active" : "Presence control unavailable");
  for (const button of buttons) {
    const command = button.dataset.command;
    if (modeCommands.has(command)) button.setAttribute("aria-pressed", String(command === policy?.mode));
    if (command === "hold") button.hidden = held;
    if (command === "resume") button.hidden = !held;
  }

  const inferred = power?.inferred && power.inferred !== "unknown" ? "Inferred power " + label(power.inferred).toLowerCase() : null;
  const presenceReason = policy?.reason ? label(policy.reason) : null;
  const action = status?.presence?.activeTransition;
  let context = action ? "Scheduled action in progress · " + label(action) : combine(presenceReason, inferred);
  if (cast?.ownership !== "owned" && cast?.castState === "active") {
    context = combine("Active Cast session is outside HomeOps control", presenceReason);
  }
  showText("command-context", context);

  showText("motion-status", combine(label(policy?.sensorStatus), motionState,
    policy?.sensorConfirmedAt ? time(policy.sensorConfirmedAt) : null, status?.presence?.sensorReason ? label(status.presence.sensorReason) : null));
  showText("last-motion", time(policy?.lastMotionAt));
  showText("cast-status", combine(label(cast?.state ?? status?.controller?.runtime),
    cast?.reason ? label(cast.reason) : null, cast?.helperGeneration ? "Helper " + cast.helperGeneration : null));
  showText("session-status", combine(label(cast?.castState), cast?.ownership ? label(cast.ownership) : null,
    cast?.castSessionId || null));
  showText("delivery-status", label(status?.listener));
  showText("render-status", combine(label(status?.render?.state), report ? report.panels + " panels" : null,
    report ? report.failedWidgets + " failed" : null, status?.render?.lastRenderAt ? time(status.render.lastRenderAt) : null));
  showText("overview-feed", feedLabel(status?.overviewFeed));
  showText("claude-feed", feedLabel(status?.claudeFeed));
  showText("auth-status", combine(label(power?.authentication),
    power?.lastAuthenticationOutcome ? label(power.lastAuthenticationOutcome) : null,
    power?.lastAuthenticationAt ? time(power.lastAuthenticationAt) : null));

  renderEvents(status?.events);
  setButtons();
}

function renderEvents(events = []) {
  const recent = [...events].sort((a, b) => Date.parse(b.at) - Date.parse(a.at)).slice(0, 15);
  const signature = JSON.stringify(recent);
  if (signature === eventSignature) return;

  eventSignature = signature;
  element("events-empty").hidden = recent.length > 0;
  element("events-list").replaceChildren(...recent.map(event => {
    const item = document.createElement("div");
    item.className = "event";
    item.setAttribute("role", "listitem");
    const timestamp = document.createElement("time");
    timestamp.textContent = time(event.at);
    if (event.at) timestamp.dateTime = event.at;
    const activity = document.createElement("strong");
    activity.textContent = combine(label(event.category), label(event.action));
    const result = document.createElement("span");
    result.textContent = combine(label(event.outcome), event.reason ? label(event.reason) : null);
    item.append(timestamp, activity, result);
    return item;
  }));
}

async function request(url, options = {}, timeout = 8_000) {
  const response = await fetch(url, { cache: "no-store", ...options, signal: AbortSignal.timeout(timeout) });
  let result = null;
  if (response.status !== 204 && response.headers.get("content-type")?.includes("json")) {
    result = await response.json();
  }
  if (!response.ok) {
    const details = result?.errors && Object.values(result.errors).flat().join(" ");
    const message = result?.message || details || (result?.outcome && label(result.outcome));
    if (response.status === 403) throw new Error("Open display management on the HomeOps host.");
    throw new Error(message || "HomeOps returned HTTP " + response.status + ".");
  }
  return result;
}

async function loadInventory(preserveForm = false) {
  const next = await request(inventoryUrl);
  const previous = selectedId;
  inventory = { ...next, displays: next.displays ?? [], profiles: next.profiles ?? [], sensors: next.sensors ?? [] };
  if (!inventory.displays.some(display => display.id === selectedId)) {
    selectedId = inventory.displays.find(display => display.id === inventory.activeId)?.id ?? inventory.displays[0]?.id ?? null;
  }
  displaySelect.replaceChildren(...inventory.displays.map(display =>
    makeOption(display.id, displayName(display))));
  displaySelect.value = selectedId ?? "";
  showSelected(!(preserveForm && previous === selectedId));
  if (!selected()) statusMessage("load-status", "No physical displays are configured.");
}

function pollStatus() {
  if (polling) return polling;
  polling = (async () => {
    try {
      status = await request(statusUrl);
      statusFresh = true;
      if (selected()) statusMessage("load-status", "");
    } catch (error) {
      statusFresh = false;
      statusMessage("load-status", error.message || "Display status could not be refreshed.", true);
    } finally {
      renderStatus();
      polling = null;
    }
  })();
  return polling;
}

async function refresh() {
  loading = true;
  setButtons();
  try {
    await loadInventory(dirty);
    if (selected()) await pollStatus();
  } catch (error) {
    statusMessage("load-status", error.message || "Display configuration could not be loaded.", true);
  } finally {
    loading = false;
    setButtons();
  }
}

function collectSettings() {
  const data = new FormData(form);
  const sensor = sensorSelect.value ? JSON.parse(sensorSelect.value) : [null, null];
  return {
    profile: profileSelect.value,
    listenAddress: data.get("listenAddress").trim(),
    port: Number(data.get("port")),
    receiverAddress: data.get("receiverAddress").trim(),
    receiverId: data.get("receiverId").trim(),
    receiverName: data.get("receiverName").trim(),
    sensorDeviceId: sensor[0],
    sensorPointKey: sensor[1],
    offDelaySeconds: Number(data.get("offDelaySeconds")),
  };
}

async function saveConfiguration(event) {
  event.preventDefault();
  if (working || !dirty || !selected()) return;
  const settings = collectSettings();
  working = true;
  setButtons();
  statusMessage("config-message", "Saving configuration…");
  try {
    const result = await request(inventoryUrl + "/" + encodeURIComponent(selectedId) + "/configuration", {
      method: "PUT", headers: { ...controlHeaders, "Content-Type": "application/json" },
      body: JSON.stringify(settings),
    }, 12_000);
    const message = result?.outcome === "unchanged" ? "Configuration already saved."
      : result?.restartRequired ? "Configuration saved. Restart HomeOps to apply." : "Configuration saved.";
    statusMessage("config-message", message);
    try {
      await loadInventory();
    } catch {
      statusMessage("config-message", message + " Refresh to see the saved settings.", true);
    }
  } catch (error) {
    statusMessage("config-message", error.message || "Configuration could not be saved.", true);
  } finally {
    working = false;
    setButtons();
  }
}

function commandUrl(command) {
  if (presenceCommands.has(command)) return statusUrl + "/presence/" + command;
  if (command === "restart") return statusUrl + "/restart";
  return statusUrl + "/power/" + command;
}

async function runCommand(command) {
  if (working || !statusFresh || !selected()?.active || buttons.find(button => button.dataset.command === command)?.disabled) return;
  working = true;
  setButtons();
  statusMessage("action-status", names[command] + " in progress…");

  try {
    const result = await request(commandUrl(command), { method: "POST", headers: controlHeaders }, 115_000);
    if (!result) {
      const change = command === "hold" ? "Manual hold active." : command === "resume"
        ? "Presence control resumed." : names[command] + " selected.";
      statusMessage("action-status", change);
    } else {
      const accepted = ["ok", "authenticated", "request-completed", "cast-launch-requested", "cast-restart-requested"];
      statusMessage("action-status", label(result.outcome) + ".", !accepted.includes(result.outcome));
    }
  } catch (error) {
    statusMessage("action-status", error.message || "HomeOps could not complete the request.", true);
  } finally {
    await pollStatus();
    working = false;
    setButtons();
  }
}

for (const button of buttons) {
  button.addEventListener("click", () => {
    const command = button.dataset.command;
    if (confirmations[command]) {
      pendingCommand = command;
      showText("confirm-title", confirmations[command][0]);
      showText("confirm-detail", confirmations[command][1]);
      showText("confirm-action", names[command]);
      dialog.returnValue = "";
      dialog.showModal();
    } else {
      void runCommand(command);
    }
  });
}

dialog.addEventListener("close", () => {
  const command = pendingCommand;
  pendingCommand = null;
  if (command && dialog.returnValue === "apply") void runCommand(command);
});
displaySelect.addEventListener("change", () => {
  if (dirty && !window.confirm("Switch displays and discard your unsaved edits?")) {
    displaySelect.value = selectedId;
    return;
  }
  selectedId = displaySelect.value;
  statusMessage("action-status", "");
  statusMessage("config-message", "");
  showSelected(true);
  if (selected()?.active) void pollStatus();
});
element("discard").addEventListener("click", () => {
  fillConfiguration(selected());
  statusMessage("config-message", "Unsaved edits discarded.");
  setButtons();
});
form.addEventListener("input", () => {
  dirty = true;
  statusMessage("config-message", "");
  setButtons();
});
form.addEventListener("submit", saveConfiguration);
element("refresh").addEventListener("click", () => void refresh());
void refresh();
setInterval(() => {
  if (selected()?.active) void pollStatus();
}, 5_000);
