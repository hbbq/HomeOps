import { bandWidgets } from "./bands.js";
import { overviewWidgets } from "./overview.js";
import { pilotWidgets } from "./pilots.js";
import { ProfileError, selectPresentation, validateProfiles } from "./profile.js";
import { createSnapshotFeed } from "./snapshot.js";
import { el } from "./ui.js";

const registry = Object.freeze({ ...bandWidgets, ...overviewWidgets, ...pilotWidgets });
const board = document.querySelector(".hy-board");
const boot = document.querySelector(".hy-boot");

async function start() {
  const configUrl = new URL("./display-profiles.v1.json", import.meta.url);
  const response = await fetch(configUrl, { cache: "no-store", signal: AbortSignal.timeout(8000) });
  if (!response.ok) throw new ProfileError("Displayprofilen kunde inte läsas.");
  const validated = validateProfiles(await response.json(), registry);
  const selection = selectPresentation(validated, location.search);
  const { profile, initialScene, rotate } = selection;
  applyLayout(board, profile.layout);
  const fixed = mountFixedRegions(board, profile);
  const scenes = createSceneController(board, profile.scenes, rotate);
  const feed = createSnapshotFeed(context => {
    fixed.forEach(widget => widget.update(context));
    scenes.update(context);
  });
  scenes.start(initialScene, feed.context());
  fixed.forEach(widget => widget.update(feed.context()));
  boot.hidden = true;
  board.hidden = false;
  void feed.start();

  let lastMinute;
  const ticker = setInterval(() => {
    const context = feed.context();
    const minute = Math.floor(context.now / 60000);
    const minuteChanged = minute !== lastMinute;
    fixed.forEach(widget => widget.tick(context, minuteChanged));
    scenes.tick(context, minuteChanged);
    lastMinute = minute;
  }, 1000);
  window.addEventListener("pagehide", event => {
    if (event.persisted) return;
    clearInterval(ticker);
    scenes.stop();
    feed.stop();
  }, { once: true });
}

function applyLayout(board, layout) {
  board.style.setProperty("--overview-width", layout.overviewPercent + "fr");
  board.style.setProperty("--detail-width", (100 - layout.overviewPercent) + "fr");
  board.style.setProperty("--status-height", layout.statusHeight + "px");
  board.style.setProperty("--ai-height", layout.aiHeight + "px");
  board.style.setProperty("--activity-height", layout.activityHeight + "px");
  board.style.setProperty("--gap", layout.gap + "px");
}

function mountFixedRegions(board, profile) {
  return Object.entries(profile.regions).flatMap(([name, definitions]) => {
    const region = board.querySelector('[data-region="' + name + '"]');
    region.style.setProperty("--tracks", tracks(definitions.map(widget => widget.weight)));
    return definitions.map(definition => mountWidget(region, definition));
  });
}

function mountWidget(parent, definition) {
  const spec = registry[definition.type];
  const root = el("section", "hy-widget hy-widget--" + definition.variant);
  root.dataset.widget = definition.id;
  root.dataset.widgetType = definition.type;
  const meta = el("div", "hy-widget-meta");
  const title = el("h3", "hy-widget-title", spec.title);
  if (spec.href) {
    const link = el("a", "", spec.title);
    link.href = spec.href;
    link.title = spec.title + " · detaljer";
    title.replaceChildren(link);
  }
  const content = el("div", "hy-widget-body");
  root.append(el("header", "hy-widget-header", title, meta), content);
  if (definition.variant === "inline") root.setAttribute("aria-label", spec.title);
  if (definition.placement) {
    const { column, row, width, height } = definition.placement;
    root.style.gridColumn = column + " / span " + width;
    root.style.gridRow = row + " / span " + height;
  }
  parent.append(root);
  const options = { ...definition.options, variant: definition.variant };

  function update(context) {
    try {
      const view = spec.render(context, options);
      meta.replaceChildren(view.meta ?? "");
      content.replaceChildren(view.body);
    } catch {
      meta.replaceChildren();
      content.replaceChildren(el("p", "hy-unavailable", "Uppgifterna kan inte visas"));
    }
  }

  return {
    update,
    tick(context, minuteChanged) {
      if (spec.cadence === "clock" || (spec.cadence === "minute" && minuteChanged)) update(context);
    },
    unmount() {
      root.remove();
    }
  };
}

function createSceneController(board, definitions, rotate) {
  const stage = board.querySelector(".hy-scene-stage");
  const title = board.querySelector(".hy-scene-title");
  const theme = board.querySelector(".hy-scene-theme");
  const order = board.querySelector(".hy-scene-order");
  const names = definitions.map(item => el("li", "", item.name));
  order.replaceChildren(...names);
  let current;
  let outgoing;
  let timer;
  let transitionTimer;
  let context;

  function present(index) {
    const definition = definitions[index];
    const old = current;
    const layer = el("div", "hy-scene-layer");
    layer.dataset.scene = definition.id;
    layer.style.setProperty("--scene-columns", definition.columns);
    layer.style.setProperty("--scene-rows", tracks(definition.rowWeights));
    stage.append(layer);
    const widgets = definition.widgets.map(widget => mountWidget(layer, widget));
    current = { layer, widgets };
    widgets.forEach(widget => widget.update(context));
    title.textContent = definition.name;
    theme.textContent = definition.theme;
    for (const [i, name] of names.entries()) {
      if (i === index) name.setAttribute("aria-current", "true");
      else name.removeAttribute("aria-current");
    }
    if (old) {
      disposeOutgoing();
      old.layer.classList.add("hy-scene-leaving");
      old.layer.setAttribute("aria-hidden", "true");
      layer.classList.add("hy-scene-entering");
      outgoing = old;
      transitionTimer = setTimeout(disposeOutgoing, 200);
    }
    if (rotate && definitions.length > 1) {
      timer = setTimeout(() => present((index + 1) % definitions.length), definition.durationSeconds * 1000);
    }
  }

  function disposeOutgoing() {
    clearTimeout(transitionTimer);
    if (!outgoing) return;
    dispose(outgoing);
    outgoing = undefined;
  }

  function dispose(scene) {
    scene.widgets.forEach(widget => widget.unmount());
    scene.layer.remove();
  }

  return {
    start(initial, initialContext) {
      context = initialContext;
      present(definitions.indexOf(initial));
    },
    update(nextContext) {
      context = nextContext;
      current?.widgets.forEach(widget => widget.update(context));
    },
    tick(nextContext, minuteChanged) {
      context = nextContext;
      current?.widgets.forEach(widget => widget.tick(context, minuteChanged));
    },
    stop() {
      clearTimeout(timer);
      disposeOutgoing();
      if (current) dispose(current);
    }
  };
}

function tracks(weights) {
  return weights.map(weight => "minmax(0, " + weight + "fr)").join(" ");
}

start().catch(error => {
  boot.querySelector(".hy-boot-status").textContent = error instanceof ProfileError ?
    error.message : "Displayprofilen kunde inte startas.";
  boot.querySelector("a").hidden = false;
});
