const regions = ["status", "overview", "ai", "activity"];
const variants = ["inline", "compact", "detail"];
const identity = /^[a-z][a-z0-9-]{0,47}$/;

export class ProfileError extends Error {}

export function validateProfiles(config, widgets) {
  assert(object(config) && config.schemaVersion === 1, "Profilen måste använda schemaVersion 1.");
  assert(Array.isArray(config.profiles) && config.profiles.length > 0, "Minst en displayprofil krävs.");
  const profiles = new Map();
  for (const profile of config.profiles) {
    assert(object(profile) && identity.test(profile.id ?? "") && !profiles.has(profile.id), "Ogiltigt eller duplicerat profil-ID.");
    assert(label(profile.name), "Profilen saknar namn.");
    assert(object(profile.layout), "Profilen saknar layout.");
    const { overviewPercent, statusHeight, aiHeight, activityHeight, gap } = profile.layout;
    assert(inRange(overviewPercent, 25, 46) && inRange(statusHeight, 60, 150) &&
      inRange(aiHeight, 70, 180) && inRange(activityHeight, 60, 150) && inRange(gap, 6, 18),
    "Layoutens proportioner är utanför de tillåtna gränserna.");
    assert(object(profile.regions) && Object.keys(profile.regions).length === regions.length, "Profilen behöver fyra fasta regioner.");
    const instances = new Set();
    for (const region of regions) {
      assert(Array.isArray(profile.regions[region]) && profile.regions[region].length >= 1 &&
        profile.regions[region].length <= 8, "Ogiltig widgetlista i en fast region.");
      for (const widget of profile.regions[region]) {
        validateWidget(widget, widgets, instances);
        assert(inRange(widget.weight, 1, 100), "En fast widget saknar giltig vikt.");
      }
    }
    assert(typeof profile.rotate === "boolean", "Profilen saknar ett giltigt rotationsval.");
    assert(Array.isArray(profile.scenes) && profile.scenes.length >= 1 && profile.scenes.length <= 24, "Ogiltig scenlista.");
    const sceneIds = new Set();
    for (const scene of profile.scenes) {
      validateScene(scene, widgets, instances, sceneIds);
    }
    profiles.set(profile.id, profile);
  }
  assert(profiles.has(config.defaultProfile), "Standardprofilen kan inte hittas.");
  return { profiles, defaultProfile: config.defaultProfile };
}

export function selectPresentation({ profiles, defaultProfile }, search) {
  const query = new URLSearchParams(search);
  const profile = profiles.get(query.get("profile")) ?? profiles.get(defaultProfile);
  const selected = profile.scenes.find(scene => scene.id === query.get("scene"));
  return { profile, initialScene: selected ?? profile.scenes[0], rotate: profile.rotate && !selected };
}

function validateScene(scene, widgets, instances, sceneIds) {
  assert(object(scene) && identity.test(scene.id ?? "") && !sceneIds.has(scene.id), "Ogiltigt eller duplicerat scen-ID.");
  sceneIds.add(scene.id);
  assert(label(scene.name) && label(scene.theme) && inRange(scene.durationSeconds, 5, 600), "Scenen behöver namn, tema och giltig visningstid.");
  assert(scene.condition === undefined || scene.condition === null, "Scenvillkor stöds i ett senare profilschema.");
  assert(scene.eventPriority === undefined || scene.eventPriority === null, "Händelseprioritet stöds i ett senare profilschema.");
  assert(inRange(scene.columns, 1, 16) && Array.isArray(scene.rowWeights) && scene.rowWeights.length >= 1 &&
    scene.rowWeights.length <= 4 && scene.rowWeights.every(weight => inRange(weight, 1, 100)), "Ogiltigt scenrutnät.");
  assert(Array.isArray(scene.widgets) && scene.widgets.length >= 1 && scene.widgets.length <= 12, "Ogiltig widgetlista i scenen.");
  const occupied = new Set();
  for (const widget of scene.widgets) {
    validateWidget(widget, widgets, instances);
    const { column, row, width, height } = widget.placement ?? {};
    assert(inRange(column, 1, scene.columns) && inRange(row, 1, scene.rowWeights.length) &&
      inRange(width, 1, scene.columns - column + 1) && inRange(height, 1, scene.rowWeights.length - row + 1),
    "Widgeten ligger utanför scenens rutnät.");
    for (let x = column; x < column + width; x++) {
      for (let y = row; y < row + height; y++) {
        const cell = x + ":" + y;
        assert(!occupied.has(cell), "Widgets överlappar i en scen.");
        occupied.add(cell);
      }
    }
  }
}

function validateWidget(widget, widgets, instances) {
  assert(object(widget) && typeof widget.type === "string" && Object.hasOwn(widgets, widget.type), "Okänd widgettyp.");
  assert(identity.test(widget.id ?? "") && !instances.has(widget.id), "Ogiltigt eller duplicerat widget-ID.");
  instances.add(widget.id);
  assert(variants.includes(widget.variant), "Okänd presentationsvariant.");
  const options = widget.options ?? {};
  assert(object(options) && Object.keys(options).every(key => ["scope", "limit"].includes(key)),
    "Widgeten innehåller ett okänt alternativ.");
  assert(options.scope === undefined || (widget.type === "workspace" && ["primary", "linked"].includes(options.scope)),
    "Ogiltig omfattning för widgeten.");
  assert(options.limit === undefined || inRange(options.limit, 1, 128), "Ogiltig radgräns.");
}

function assert(condition, message) {
  if (!condition) throw new ProfileError(message);
}

function object(value) {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

function label(value) {
  return typeof value === "string" && value.trim().length > 0 && value.length <= 90;
}

function inRange(value, min, max) {
  return Number.isInteger(value) && value >= min && value <= max;
}
