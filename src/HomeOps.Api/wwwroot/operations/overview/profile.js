export const variants = Object.freeze({
  home: ["wide", "compact", "refined"], workspace: ["table", "refined"], development: ["wide", "compact", "refined"],
  capacity: ["wide", "tower", "half"], codex: ["wide", "refined"], openai: ["wide", "compact", "half"],
  agent: ["compact", "tower", "refined"], resident: ["table", "roomy", "refined"], oddmint: ["compact", "refined"], bq: ["compact", "roomy", "refined"],
  activity: ["wide", "compact", "refined"], attention: ["compact", "refined"]
});

const alignedVariants = Object.freeze({
  home: ["refined"], workspace: ["refined"], development: ["refined"],
  aiCapacity: ["aligned"], openai: ["half"], codex: ["aligned"],
  runtime: ["aligned"], oddmint: ["refined"], attention: ["refined"], activity: ["aligned"],
});

const positive = value => Number.isFinite(value) && value > 0 && value <= 4096;
const index = value => Number.isInteger(value) && value > 0;
const within = (value, min, max) => Number.isInteger(value) && value >= min && value <= max;

function resolvePresentation(options) {
  const defaults = {
    wakaTimeProjects: 6, activityGroupMinutes: 45, openAiProjectAliases: {},
    capacityLowPercent: 10, capacityPaceTolerance: 5,
    activityImplementationLimit: 2, activityRestartLimit: 2, activityPriorityHours: 24,
  };
  if (options === undefined) return defaults;
  if (!options || typeof options !== "object" || Array.isArray(options) ||
      Object.keys(options).some(key => !Object.hasOwn(defaults, key))) {
    throw new Error("Ogiltiga visningsinställningar.");
  }
  const presentation = { ...defaults, ...options };
  const { wakaTimeProjects, activityGroupMinutes, openAiProjectAliases: aliases } = presentation;
  if (!within(wakaTimeProjects, 1, 12) || !within(activityGroupMinutes, 0, 180) ||
      !within(presentation.capacityLowPercent, 0, 100) || !within(presentation.capacityPaceTolerance, 0, 100) ||
      !within(presentation.activityImplementationLimit, 0, 8) || !within(presentation.activityRestartLimit, 0, 8) ||
      !within(presentation.activityPriorityHours, 0, 72) || !aliases || typeof aliases !== "object" || Array.isArray(aliases) ||
      Object.entries(aliases).some(([key, name]) => !/^proj_[A-Za-z0-9_-]{1,99}$/.test(key) ||
        typeof name !== "string" || name.trim() !== name || name.length === 0 || name.length > 80 ||
        /[\u0000-\u001f\u007f]/u.test(name))) {
    throw new Error("Ogiltiga visningsinställningar.");
  }
  return presentation;
}

export function resolveProfile(config, id) {
  if (config?.schemaVersion !== 1 || !Array.isArray(config.profiles)
      || !["statusHeight", "gap", "padding"].every(key => positive(config[key]))) {
    throw new Error("Ogiltigt schema för displayprofiler.");
  }
  const matches = config.profiles.filter(profile => profile?.id === id);
  if (matches.length !== 1) throw new Error("Displayprofilen saknas eller är duplicerad.");
  const profile = matches[0];
  const availableVariants = id === "overview-c2" ? alignedVariants : variants;
  if (!["columns", "rows"].every(key => Array.isArray(profile[key]) && profile[key].length
      && profile[key].length <= 24 && profile[key].every(positive)) || !Array.isArray(profile.groups)) {
    throw new Error("Ogiltiga kolumner eller rader.");
  }

  const placements = new Set();
  const widgets = new Set();
  for (const { column, row, columnSpan, rowSpan, axis, widgets: entries } of profile.groups) {
    if (![column, row, columnSpan, rowSpan].every(index) || column + columnSpan - 1 > profile.columns.length
        || row + rowSpan - 1 > profile.rows.length || !["vertical", "horizontal"].includes(axis)
        || !Array.isArray(entries) || entries.length === 0) throw new Error("Ogiltig layoutregion.");
    for (let y = row; y < row + rowSpan; y++) {
      for (let x = column; x < column + columnSpan; x++) {
        const key = x + "," + y;
        if (placements.has(key)) throw new Error("Layoutregionerna överlappar.");
        placements.add(key);
      }
    }
    for (const { id: widgetId, variant, weight } of entries) {
      if (!Object.hasOwn(availableVariants, widgetId) || !availableVariants[widgetId].includes(variant)
          || !positive(weight) || widgets.has(widgetId)) throw new Error("Ogiltig widgetplacering.");
      widgets.add(widgetId);
    }
  }
  if (widgets.size !== Object.keys(availableVariants).length || placements.size !== profile.columns.length * profile.rows.length) {
    throw new Error("Profilen saknar en layoutregion eller widget.");
  }
  return { ...profile, statusHeight: config.statusHeight, gap: config.gap, padding: config.padding,
    presentation: resolvePresentation(config.presentation) };
}

export function tracks(weights) {
  return weights.map(weight => "minmax(0," + weight + "fr)").join(" ");
}
