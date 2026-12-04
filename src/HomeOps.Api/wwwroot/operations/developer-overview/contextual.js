import { el } from "../hybrid/ui.js";

const printerKind = "snapmaker-u1";
const layoutIds = ["a", "b", "c"];
const states = new Map([
  ["preparing", "Preparing"], ["printing", "Printing"], ["paused", "Paused"], ["finalizing", "Finalizing"],
  ["completed", "Completed"], ["cancelled", "Cancelled"], ["error", "Error"], ["unknown", "Unknown activity"],
]);
const toolStates = new Map([["active", "Active"], ["parked", "Parked"], ["switching", "Switching"]]);
const preparationProgressLabels = new Map([["Bed soak", "Bed soaking"], ["Mesh probe points", "Bed probing"]]);
const printProgressSources = ["m73FileCheckpoint", "slicerDisplay", "layerFraction"];
const finishDayFormat = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", day: "numeric", month: "short" });
const finishFormat = new Intl.DateTimeFormat("sv-SE", { timeZone: "Europe/Stockholm", timeStyle: "short" });
const thumbnailPattern = /^\/api\/operations\/snapmaker-u1\/thumbnail\/[0-9a-f]{32}$/;
const colorPattern = /^#[\da-f]{6}$/i;
const absent = "—";

const nonnegative = value => Number.isFinite(value) && value >= 0;
const fraction = value => nonnegative(value) && value <= 1;
const instant = value => typeof value === "string" ? Date.parse(value) : NaN;
const text = value => typeof value === "string" ? value.trim() : "";

function duration(seconds, approximate = false) {
  if (!nonnegative(seconds)) return absent;
  if (seconds === 0) return "0 min";
  if (seconds < 60) return approximate ? "≈ <1 min" : "<1 min";
  const minutes = approximate ? Math.round(seconds / 60) : Math.floor(seconds / 60);
  const hours = Math.floor(minutes / 60);
  const rest = minutes % 60;
  const time = hours ? hours + "h" + (rest ? " " + rest + "m" : "") : minutes + " min";
  return approximate ? "≈ " + time : time;
}

function finish(value, now) {
  const ms = instant(value);
  if (!Number.isFinite(ms) || ms < now) return absent;
  const rounded = Math.round(ms / 60_000) * 60_000;
  return "≈ " + finishFormat.format(rounded) + (finishDayFormat.format(now) === finishDayFormat.format(rounded) ? "" : " " + finishDayFormat.format(rounded));
}

function measure(label, value) {
  const reading = el("strong", "printer-metric-value", value === absent ? "Unavailable" : value);
  reading.title = reading.textContent;
  reading.dataset.available = String(value !== absent);
  return el("div", "printer-metric", el("span", "printer-label", label), reading);
}

function activeForecast(metric, now) {
  const age = now - instant(metric?.observedAt);
  return age >= 0 && age <= 20_000 ? metric.value : null;
}

export function printerForecasts(content, stale, now) {
  const reading = content.estimates ?? {};
  const preparing = content.state === "preparing";
  const active = !stale && (preparing || content.state === "printing");
  const showWork = active || (!stale && content.state === "paused");
  const total = active ? activeForecast(reading.totalJobRemaining, now) : null;
  const print = showWork ? activeForecast(reading.printRemaining, now) : null;
  const hasTotal = nonnegative(total) && total > 0;
  const hasPrint = nonnegative(print) && print > 0;
  const completion = hasTotal ? activeForecast(reading.completionTime, now) : null;
  const scope = reading.printRemaining?.scope;
  const label = hasTotal || (hasPrint && scope === "job") ? "Job remaining" : hasPrint
    ? scope === "afterPreparation" ? "After prep" : scope === "slicerPlan" ? "Slicer left" : "Print remaining"
    : "Remaining";
  return {
    label,
    remaining: duration(hasTotal ? total : hasPrint ? print : null, true),
    finish: finish(completion, now),
    uncertainty: preparing && !stale && !hasTotal ? text(reading.uncertainty) : "",
  };
}

function layers(current, total) {
  const known = value => Number.isInteger(value) && value >= 0;
  if (!known(current) && !known(total)) return absent;
  return (known(current) ? current : absent) + " / " + (known(total) ? total : absent);
}

export function printerCalibration(content) {
  const observed = Array.isArray(content.observedFlowCalibrationHeads) ? content.observedFlowCalibrationHeads : [];
  const heads = observed.filter(head => Number.isInteger(head) && head >= 1 && head <= 4).map(head => "T" + head);
  const history = heads.length ? "Flow observed on " + heads.join(", ") : "";
  if (content.state !== "preparing") return content.state === "printing" ? history : "";

  const selection = content.selectedCalibration;
  const options = [["bedLeveling", "Bed leveling"], ["flow", "Flow"], ["shaper", "Input shaping"]];
  const selected = options.filter(([key]) => selection?.[key] === true).map(([, label]) => label);
  if (selection?.flow === true) {
    const mask = selection.flowTools;
    const tools = Array.isArray(mask) && mask.length === 4 && mask.includes(false) &&
      mask.every(value => typeof value === "boolean")
      ? mask.flatMap((enabled, index) => enabled ? ["T" + (index + 1)] : []) : [];
    selected[selected.indexOf("Flow")] = "Flow (" + (tools.join(", ") || "heads unconfirmed") + ")";
  }
  const request = selected.length ? "Selected · " + selected.join(" · ")
    : options.every(([key]) => selection?.[key] === false) ? "No optional calibration selected"
    : "Calibration selections unavailable";
  return history ? request + " · " + history : request;
}

function temperature(value) {
  return Number.isFinite(value) ? Math.round(value) + "°" : absent;
}

function heater(reading, stale) {
  const actual = temperature(stale ? null : reading?.temperature);
  const target = temperature(stale ? null : reading?.target);
  const result = el("span", "printer-temperature", el("strong", "", actual),
    el("span", "printer-temp-target", "→", target));
  result.setAttribute("aria-label", "Temperature " + actual + " Celsius, target " + target + " Celsius");
  return result;
}

function toolCard(tool, number, stale) {
  const state = stale ? "Unknown" : toolStates.get(tool?.state) ?? "Unknown";
  const material = stale ? "" : text(tool?.material);
  const color = !stale && colorPattern.test(text(tool?.color)) ? tool.color : "";
  const swatch = el("span", "printer-swatch");
  if (color) {
    swatch.style.backgroundColor = color;
    swatch.setAttribute("aria-label", "Filament color " + color);
    swatch.setAttribute("role", "img");
  }
  const card = el("div", "printer-tool",
    el("div", "printer-tool-state", el("strong", "", "T" + number), el("span", "", state)),
    heater(tool, stale),
    el("div", "printer-material", color && swatch, el("span", "", material || (color ? "Color only" : absent))));
  if (state === "Active") card.dataset.active = "true";
  if (material) card.title = material;
  return card;
}

function progress(content) {
  if (content.state === "preparing" && fraction(content.preparationProgress)) {
    return { value: content.preparationProgress, label: text(content.preparationProgressBasis) || "Current activity" };
  }
  const model = content.estimates?.modelProgress;
  if (content.state !== "preparing" && fraction(model?.value)) {
    const label = model.source === "layerFraction" ? "By layer"
      : model.source === "m73FileCheckpoint" || model.source === "slicerDisplay" ? "Slicer progress" : "Model progress";
    const value = content.state === "completed" ? model.value : Math.min(model.value, .99);
    return { value, label, approximate: model.confidence === "provisional" };
  }
  return null;
}

function layoutCProgress(content, stale, now) {
  const readings = { total: null, activity: null };
  if (stale) return readings;
  const terminalAt = instant(content.terminalAt);
  if (content.state === "completed" && Number.isFinite(terminalAt) && terminalAt <= now) {
    readings.total = { value: 1, label: "Job progress" };
    return readings;
  }
  if (content.state !== "preparing" && content.state !== "printing") return readings;

  const estimates = content.estimates ?? {};
  const elapsed = estimates.jobElapsed;
  const remaining = estimates.totalJobRemaining;
  const elapsedSeconds = activeForecast(elapsed, now);
  const remainingSeconds = activeForecast(remaining, now);
  if (elapsed?.scope === "job" && remaining?.scope === "job" &&
      instant(elapsed.observedAt) === instant(remaining.observedAt) &&
      nonnegative(elapsedSeconds) && nonnegative(remainingSeconds) && remainingSeconds > 0) {
    readings.total = { value: Math.min(.99, elapsedSeconds / (elapsedSeconds + remainingSeconds)),
      label: "Job progress", approximate: true };
  }

  const age = now - instant(content.observedAt);
  const preparationLabel = preparationProgressLabels.get(content.preparationProgressBasis);
  if (content.state === "preparing" && preparationLabel && age >= 0 && age <= 20_000 &&
      fraction(content.preparationProgress)) {
    readings.activity = { value: content.preparationProgress, label: preparationLabel };
  }
  const model = estimates.modelProgress;
  const modelProgress = activeForecast(model, now);
  if (content.state === "printing" && model?.scope === "model" &&
      printProgressSources.includes(model.source) && fraction(modelProgress)) {
    readings.activity = { value: Math.min(.99, modelProgress), label: "Print progress", approximate: true };
  }
  return readings;
}

function renderProgress(reading, state) {
  if (!reading) return el("span", "printer-progress-unavailable", state === "preparing" ? "" : "Progress unavailable");
  const percentage = reading.value === 1 ? 100 : Math.min(99, Math.round(reading.value * 100));
  const label = (reading.approximate ? "≈ " : "") + percentage + "%";
  const track = el("span", "printer-progress-track");
  const fill = el("span", "printer-progress-fill");
  track.setAttribute("role", "progressbar");
  track.setAttribute("aria-label", reading.label);
  track.setAttribute("aria-valuenow", percentage);
  fill.style.width = reading.value * 100 + "%";
  track.append(fill);
  return el("div", "printer-progress", track, el("span", "printer-progress-value", label),
    el("span", "printer-progress-label", reading.label));
}

function createPrinterView(layout) {
  const dual = layout === "c";
  const state = el("span", "printer-state");
  const title = el("h3", "printer-job");
  const activity = el("p", "printer-activity");
  const detail = el("div", "printer-detail");
  const options = el("p", "printer-calibration");
  const picture = el("img", "printer-image");
  picture.alt = "Job thumbnail";
  picture.hidden = true;
  const placeholder = el("span", "printer-no-image", "No preview");
  const thumbnail = el("figure", "printer-thumbnail", picture, placeholder);
  const metrics = el("div", "printer-metrics");
  const thermals = el("div", "printer-thermals");
  const warning = el("p", "printer-warning");
  const heading = el("h2", "", "Snapmaker U1");
  heading.id = "contextual-panel-title";
  const panel = el("section", "panel printer-panel",
    el("header", "printer-header", heading, state),
    el("div", "printer-body", el("div", "printer-hero", thumbnail,
      el("div", "printer-job-detail", title, activity, detail, options)), metrics, thermals),
    warning);
  panel.id = "contextual-panel";
  panel.setAttribute("aria-labelledby", heading.id);

  function showThumbnail(visible) {
    picture.hidden = !visible;
    placeholder.hidden = visible;
  }

  picture.addEventListener("load", () => showThumbnail(Boolean(picture.getAttribute("src"))));
  picture.addEventListener("error", () => showThumbnail(false));

  let lastThumbnail = "";
  return { panel, render(content, stale, forecast, progressReadings) {
    panel.dataset.state = content.state;
    panel.dataset.freshness = stale ? "stale" : "fresh";
    state.textContent = states.get(content.state);
    title.textContent = text(content.jobName).replace(/\.gcode$/i, "").trim() || "Job name unavailable";
    title.title = title.textContent;
    activity.title = text(content.activity);
    activity.textContent = dual && content.state === "preparing" &&
      (content.actionCode === 257 || content.preparationProgressBasis === "Bed soak") ? "Soaking bed" : activity.title;
    const thumbnailUrl = text(content.thumbnailUrl);
    const url = thumbnailPattern.test(thumbnailUrl) ? thumbnailUrl : "";
    if (url !== lastThumbnail) {
      lastThumbnail = url;
      showThumbnail(false);
      if (url) picture.src = url;
      else picture.removeAttribute("src");
    }
    const readings = content.estimates ?? {};
    options.textContent = [printerCalibration(content), forecast.uncertainty].filter(Boolean).join(" · ");
    options.title = options.textContent;
    if (dual) {
      const { total, activity } = progressReadings;
      const primary = total ? renderProgress(total, content.state)
        : el("span", "printer-progress-unavailable", "Job progress unavailable");
      primary.classList.add("printer-total-progress");
      detail.replaceChildren(primary);
      if (activity) {
        const secondary = renderProgress(activity, content.state);
        secondary.classList.add("printer-activity-progress");
        detail.append(secondary);
      }
    } else {
      detail.replaceChildren(renderProgress(progress(content), content.state));
    }
    const remainingLabel = dual && forecast.label === "Job remaining" ? "Remaining"
      : dual && forecast.label === "Slicer left" ? "Print left" : forecast.label;
    metrics.replaceChildren(
      measure(remainingLabel, forecast.remaining),
      measure(dual ? "ETA" : "Est. finish", forecast.finish),
      measure(stale ? "Last layers" : "Layers", layers(content.layer, content.totalLayers)),
      measure(stale ? "Last elapsed" : "Job elapsed", duration(readings.jobElapsed?.value)),
    );
    const tools = Array.isArray(content.tools) ? content.tools : [];
    thermals.replaceChildren(
      el("div", "printer-thermal-label", el("span", "printer-label", "Print heads · °C"),
        el("div", "printer-bed", el("span", "printer-label", "Bed"), heater(content.bed, stale))),
      el("div", "printer-tools", [1, 2, 3, 4].map(number =>
        toolCard(tools.find(tool => tool?.number === number), number, stale))),
    );
  }, renderWarning(content, stale, age) {
    const warnings = Array.isArray(content.warnings) ? content.warnings.map(text).filter(Boolean) : [];
    const ago = !Number.isFinite(age) ? "" : " · Last update " + (age < 60 ? age + " s" : duration(age)) + " ago";
    warning.textContent = [stale ? "Printer data stale" + ago : "", ...warnings].filter(Boolean).join(" · ");
    warning.title = warning.textContent;
  } };
}

const contextualViews = new Map([[printerKind, {
  create: createPrinterView,
  supports: content => states.has(content?.state),
}]]);

export function selectContextualPanel(snapshot, now) {
  if (!layoutIds.includes(snapshot?.contextualLayout) || !Array.isArray(snapshot?.contextualPanels)) return null;
  let selected = null;
  for (const candidate of snapshot.contextualPanels) {
    if (!contextualViews.get(candidate?.kind)?.supports(candidate.content) || !Number.isFinite(candidate.priority) ||
      !["fresh", "stale"].includes(candidate.freshness) || !(instant(candidate.expiresAt) > now)) continue;
    if (!selected || candidate.priority > selected.priority) selected = candidate;
  }
  return selected;
}

export function mountContextualPanels(board) {
  const activity = board.querySelector(".activity-row");
  const replaced = board.querySelector("#wakatime");
  let current = null;
  let last = {};
  return function update(snapshot, connected, now) {
    const item = selectContextualPanel(snapshot, now);
    if (!item) {
      if (current) {
        current.panel.remove();
        replaced.hidden = false;
        delete board.dataset.contextualLayout;
        current = null;
        last = {};
      }
      return;
    }
    const layout = snapshot.contextualLayout;
    if (!current || item.kind !== last.item.kind || layout !== last.layout) {
      current?.panel.remove();
      current = contextualViews.get(item.kind).create(layout);
      board.dataset.contextualLayout = layout;
      replaced.hidden = layout === "a";
      if (layout === "a") activity.insertBefore(current.panel, replaced);
      else {
        current.panel.dataset.contextualExtra = "true";
        board.append(current.panel);
      }
    }
    const stale = connected === false || item.freshness === "stale" || instant(item.freshUntil) <= now;
    const observed = instant(item.content.observedAt);
    const age = Number.isFinite(observed) ? Math.max(0, Math.floor((now - observed) / 1000)) : null;
    const forecast = printerForecasts(item.content, stale, now);
    const readings = layout === "c" ? layoutCProgress(item.content, stale, now) : null;
    const changed = item !== last.item || layout !== last.layout || stale !== last.stale;
    if (changed || forecast.label !== last.forecast?.label ||
      forecast.remaining !== last.forecast?.remaining || forecast.finish !== last.forecast?.finish ||
      forecast.uncertainty !== last.forecast?.uncertainty ||
      readings?.total?.value !== last.readings?.total?.value || readings?.activity?.value !== last.readings?.activity?.value)
      current.render(item.content, stale, forecast, readings);
    if (changed || stale && age !== last.age)
      current.renderWarning(item.content, stale, age);
    last = { item, layout, stale, age, forecast, readings };
  };
}
