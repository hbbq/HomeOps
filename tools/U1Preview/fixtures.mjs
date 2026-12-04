const start = Date.parse("2026-12-03T11:24:30Z");
const minute = 60_000;
const day = 24 * 60 * minute;
const iso = value => new Date(value).toISOString();
const calendar = (values, map) => values.map((value, index) => ({
  date: iso(start - (values.length - 1 - index) * day).slice(0, 10), ...map(value),
}));
const series = values => ({
  freshness: "fresh", today: values.at(-1), total: values.reduce((total, value) => total + value, 0),
  days: calendar(values, value => ({ value })),
});
const dollars = amount => [{ currency: "USD", amount }];
const costs = [1.32, 1.14, 0.61, 0.43, 0.5, 1.74, 0.72, 0.93, 2.45, 1.72, 0.21, 0.49, 1.57, 0.58, 0.82,
  1.14, 0.45, 0.31, 0.87, 0.62, 1.52, 1.17, 0.89, 0.96, 1.26, 0.58, 1.89, 0.27, 1.64, 0.47];
const sum = values => Math.round(values.reduce((total, value) => total + value, 0) * 100) / 100;

export const layouts = { a: "A · Replace WakaTime", b: "B · Vertical region", c: "C · Horizontal region" };
export const thumbnailPath = "/api/operations/snapmaker-u1/thumbnail/00000000000000000000000000000001";

const capacity = (id, windowMinutes, remainingPercent, minutesToReset, used) => {
  const resetsAt = iso(start + minutesToReset * minute);
  const step = (windowMinutes - minutesToReset) * minute / used.length;
  return {
    window: { id, windowMinutes, resetsAt, remainingPercent, status: "active" },
    history: used.map((usedPercent, index) => ({
      timestamp: iso(start - (used.length - 1 - index) * step),
      windowId: id, resetsAt, usedPercent, segment: 0,
    })),
  };
};
const codex = capacity("seven_day", 10_080, 61, 4_520, [3, 5, 5, 9, 14, 15, 21, 24, 28, 29, 34, 39]);
const claudeShort = capacity("five_hour", 300, 75, 111, [2, 2, 5, 8, 8, 8, 12, 14, 20, 25]);
const claudeLong = capacity("seven_day", 10_080, 46, 3_540, [2, 3, 5, 6, 9, 9, 19, 23, 33, 39, 43, 54]);
const envelope = (id, now, limits, extra) => ({
  status: "ready", availability: "available", freshness: "fresh", lastObservationAt: iso(now),
  data: { source: id, windows: limits.map(limit => limit.window), history: limits.flatMap(limit => limit.history), ...extra },
});

export function claudeSnapshot(now) {
  return { source: envelope("claude", now, [claudeShort, claudeLong],
    { extraUsage: { isEnabled: true, usedMinorUnits: 42, limitMinorUnits: 1000, currency: "USD" } }) };
}

const dashboard = {
  status: { indoorTemperature: 22.4, indoorFreshness: "fresh", outdoorTemperature: 2.9,
    outdoorFreshness: "fresh", weatherSymbol: 3 },
  activity: {
    codex: series([22, 38, 4, 17, 65, 53, 12, 8, 82, 45, 34, 11, 64, 28].map(value => value * 100_000)),
    wakaTime: series([2.4, 4.9, 1.5, 4.3, 3.8, 5.3, 1.5, 2.5, 5.9, 2.5, 3.5, 6.1, 5.2, 3.2].map(value => value * 3600)),
    localCommits: series([1, 18, 8, 3, 12, 22, 3, 6, 20, 10, 4, 0, 16, 9]),
    githubCommits: series([10, 12, 2, 0, 8, 24, 11, 9, 10, 1, 13, 12, 9, 16]),
  },
  openAi: {
    freshness: "fresh",
    lastSevenDays: dollars(sum(costs.slice(-7))),
    lastThirtyDays: dollars(sum(costs)),
    monthToDate: dollars(sum(costs.slice(-3))),
    coverage: { lastSevenDays: true, lastThirtyDays: true, monthToDate: true },
    days: calendar(costs, value => ({ amounts: dollars(value), complete: true })),
  },
};

const tools = [
  { number: 1, temperature: 218, target: 220, state: "active", material: "PLA", color: "#77D4C0" },
  { number: 2, temperature: 177, target: 175, state: "parked", material: "PLA", color: "#EDAD70" },
  { number: 3, temperature: 24, target: 0, state: "parked", material: "PLA", color: "#DEE6E9" },
  { number: 4, temperature: 25, target: 0, state: "parked", material: null, color: null },
];
const calibration = { bedLeveling: false, flow: false, shaper: false };
const slicerSeconds = 5574;
const printing = { state: "printing", activity: "Printing model", layer: 76, totalLayers: 164,
  elapsed: 2874, progress: 0.46, progressSource: "m73FileCheckpoint", prepared: 166, forecast: true };
const preparing = { state: "preparing", activity: "Checking print plate", layer: 0, totalLayers: 164,
  elapsed: 87, prepared: 87, tools: tools.map(tool => ({ ...tool, target: 0, state: "parked" })) };
const cooling = tools.map(tool => ({ ...tool, target: 0, state: "parked" }));

export const fixtures = {
  idle: { label: "Idle", visible: false },
  preparation: { label: "Normal preparation", ...preparing, preparationAllowance: 315 },
  "bed-soaking": { label: "Timed bed soak", ...preparing, activity: "Soaking bed at target temperature",
    elapsed: 537, prepared: 537, preparationProgress: 0.5, preparationProgressBasis: "Bed soak",
    calibration: { bedLeveling: true }, preparationAllowance: 315 + 405 },
  "bed-leveling": { label: "Optional bed leveling", ...preparing, activity: "Probing bed mesh",
    elapsed: 500, prepared: 500, preparationProgress: 0.4, preparationProgressBasis: "Mesh probe points",
    calibration: { bedLeveling: true }, preparationAllowance: 315 + 405 },
  "flow-calibration": { label: "Optional flow calibration", ...preparing, activity: "Calibrating flow on head 2", elapsed: 177,
    prepared: 177, calibration: { flow: true, flowTools: [false, true, false, false] }, preparationAllowance: 315 + 210 },
  "unknown-flow-heads": { label: "Flow head count unconfirmed", ...preparing, activity: "Preparing print",
    calibration: { flow: true, flowTools: [true, true, true, true] }, uncertainty: "Flow calibration heads unconfirmed" },
  "early-print": { label: "Early printing", ...printing, layer: 3, elapsed: 244, progress: 0.02 },
  "mid-print": { label: "Mid-print", ...printing },
  "revised-eta": { label: "Revised ETA", ...printing, elapsed: 2934, progress: 0.47, remaining: 3800 },
  "near-completion": { label: "Almost complete", ...printing, layer: 164, elapsed: 5939, progress: 1, remaining: 10 },
  "multi-tool": { label: "Multi-tool printing", ...printing, activity: "Printing with head 2", layer: 119,
    elapsed: 4205, progress: 0.68, tools: tools.map(tool => ({ ...tool, state: tool.number === 2 ? "active" : "parked" })) },
  paused: { label: "Paused", ...printing, state: "paused", activity: "Job paused", warnings: ["Head 2 filament needs attention"] },
  finalizing: { label: "Finalizing", ...printing, state: "finalizing", activity: "Parking heads and cooling", layer: 164,
    progress: 1, elapsed: 5940, tools: cooling },
  completed: { label: "Completed", ...printing, state: "completed", activity: "Print complete", layer: 164,
    progress: 1, elapsed: 6090, tools: cooling, terminal: true },
  "completed-without-model-progress": { label: "Completed without model progress", ...printing, state: "completed",
    activity: "Print complete", layer: 164, progress: null, elapsed: 6090, tools: cooling, terminal: true },
  "unconfirmed-completion": { label: "Completion without terminal observation", ...printing, state: "completed",
    activity: "Print complete", layer: 164, progress: 1, elapsed: 6090, tools: cooling },
  cancelled: { label: "Cancelled", ...printing, state: "cancelled", activity: "Print cancelled", progress: 1, tools: cooling, terminal: true },
  error: { label: "Error", ...printing, state: "error", activity: "Printer error", progress: 1,
    warnings: ["Nozzle heating fault on head 2"], tools: cooling, terminal: true },
  "connection-loss": { label: "Temporary printer connection loss", ...printing, stale: true },
  "extended-offline": { label: "Extended printer offline", visible: false },
  "thumbnail-failure": { label: "Thumbnail read failed", ...printing, brokenThumbnail: true },
  "missing-metadata": { label: "Missing metadata or thumbnail", ...printing, noMetadata: true, totalLayers: null, progress: null, forecast: false },
  "unknown-action": { label: "Unknown machine action", ...preparing, state: "unknown", activity: "Unknown machine action (512)" },
  "unavailable-eta": { label: "Unavailable ETA", ...printing, elapsed: 3374, layer: 88, progress: 0.53, forecast: false },
  "unavailable-elapsed": { label: "Unavailable job elapsed", ...printing, elapsed: null },
  "stale-eta": { label: "Stale ETA during live printing", ...printing, forecastAge: 28_000 },
  "stale-model-progress": { label: "Stale model progress with fresh ETA", ...printing, modelAge: 28_000 },
  "long-name": { label: "Long job name", ...printing,
    jobName: "Modular sensor enclosure for workshop ventilation · production housing, cable interface and interchangeable mounting brackets.gcode" },
  "lease-expiry": { label: "Local freshness and visibility expiry", ...printing, progress: 0.47, freshnessDuration: 2100, leaseDuration: 5500 },
};

export function overviewSnapshot(now, layout, scenario, stateChangedAt, fixtureOverride) {
  const fixture = fixtureOverride ?? fixtures[scenario];
  const base = { serverTime: iso(now), ...dashboard,
    codexCapacity: envelope("appServer", now, [codex], { credits: { balance: 32 }, resetCreditsAvailable: 4_300_000 }) };
  if (!layout) return base;
  if (fixture.visible === false) return { ...base, contextualLayout: layout, contextualPanels: [] };

  const obs = fixture.stale ? stateChangedAt - 28_000 : fixture.leaseDuration ? stateChangedAt : now;
  const observedAt = iso(obs);
  const metric = (value, scope, source, confidence = "observed", measuredAt = observedAt) =>
    value == null ? null : { value, scope, source, confidence, observedAt: measuredAt };
  const modelBudget = slicerSeconds * (1 - (fixture.progress ?? 0.03));
  const estimatedJobRemaining = fixture.remaining ?? (fixture.preparationAllowance
    ? modelBudget + Math.max(0, fixture.preparationAllowance - fixture.elapsed)
    : fixture.state === "printing" && fixture.forecast ? modelBudget : null);
  const estimateSource = fixture.state === "preparing" ? "preparationAllowanceAndM73Plan" : "m73FileCheckpoint";
  const forecastAt = obs - (fixture.forecastAge ?? 0);
  return {
    ...base, contextualLayout: layout, contextualPanels: [{
      kind: "snapmaker-u1", priority: 100, freshness: fixture.stale ? "stale" : "fresh",
      freshUntil: iso(obs + (fixture.freshnessDuration ?? 20_000)),
      expiresAt: iso(fixture.terminal ? stateChangedAt + 90_000 : obs + (fixture.leaseDuration ?? 60_000)),
      content: {
        state: fixture.state, runId: "fixture-run-1", jobName: fixture.jobName ?? "Modular sensor enclosure.gcode",
        observedAt, terminalAt: fixture.terminal ? iso(stateChangedAt) : null,
        prototypeActivity: fixture.prototypeActivity ?? null,
        activity: fixture.activity, preparationProgress: fixture.preparationProgress ?? null,
        preparationProgressBasis: fixture.preparationProgressBasis ?? null,
        selectedCalibration: { ...calibration, ...fixture.calibration }, layer: fixture.layer, totalLayers: fixture.totalLayers,
        tools: fixture.tools ?? tools,
        bed: { temperature: 58, target: fixture.terminal || fixture.state === "finalizing" ? 0 : 60 },
        warnings: fixture.warnings ?? [], thumbnailUrl: fixture.noMetadata ? null : fixture.brokenThumbnail ? thumbnailPath.slice(0, -1) + "2" : thumbnailPath,
        estimates: {
          jobElapsed: metric(fixture.elapsed, "job", "printerTotalDuration"),
          preparationElapsed: metric(fixture.prepared, "preparation", "observedPreparation"),
          slicerDuration: fixture.noMetadata ? null : metric(slicerSeconds, "slicerPlan", "moonrakerFileMetadata", "provisional"),
          modelProgress: metric(fixture.progress, "model", fixture.progressSource, "provisional", iso(obs - (fixture.modelAge ?? 0))),
          printRemaining: fixture.state === "paused" ? metric(modelBudget, "slicerPlan", "m73FileCheckpoint", "provisional")
            : fixture.uncertainty ? metric(modelBudget, "afterPreparation", "m73StartupCheckpoint", "provisional") : null,
          totalJobRemaining: metric(estimatedJobRemaining, "job", estimateSource, "provisional", iso(forecastAt)),
          completionTime: metric(estimatedJobRemaining == null ? null : iso(forecastAt + estimatedJobRemaining * 1000),
            "job", estimateSource, "provisional", iso(forecastAt)),
          uncertainty: fixture.uncertainty ?? null,
        },
      },
    }],
  };
}

export function previewClock() {
  const began = Date.now();
  return () => start + Date.now() - began;
}
