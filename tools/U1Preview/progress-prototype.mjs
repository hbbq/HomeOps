import { fixtures } from "./fixtures.mjs";

// Illustrative samples anchored to the 4 December 12:43:13–13:44:44 run.
// Fractions and remaining budgets are design fixtures, not recorder measurements.
export const prototypeFixtures = {
  homing: { ...fixtures.preparation, label: "12:44 · Homing", activity: "Homing axes", elapsed: 90, remaining: 3601 },
  soak: { ...fixtures.preparation, label: "12:52 · Bed soak (timed)", activity: "Stabilizing bed temperature", elapsed: 537,
    remaining: 3154, prototypeActivity: { value: .5, label: "Bed soak · timed 30 / 60 s" } },
  probing: { ...fixtures["bed-leveling"], label: "12:55 · Probing (measured)", elapsed: 720, remaining: 2971,
    prototypeActivity: { value: 45 / 121, label: "Bed mesh · measured 45 / 121 points" } },
  model: { ...fixtures["mid-print"], label: "13:18 · Printing model", elapsed: 2100, remaining: 1591,
    prototypeActivity: { value: .46, label: "Model · M73 checkpoint" } },
  revised: { ...fixtures["mid-print"], label: "13:19 · Revised estimate (can decrease)", elapsed: 2160, remaining: 1900,
    prototypeActivity: { value: .47, label: "Model · M73 checkpoint" } },
  paused: { ...fixtures.paused, label: "Paused · no job estimate", elapsed: 2200,
    prototypeActivity: null },
  unavailable: { ...fixtures["unavailable-eta"], label: "Estimate unavailable · M73 retained", elapsed: 2500,
    prototypeActivity: { value: .53, label: "Model · M73 checkpoint" } },
  stale: { ...fixtures["connection-loss"], label: "Stale data · no progress", prototypeActivity: null },
  finalizing: { ...fixtures.finalizing, label: "13:43 · Finalizing", elapsed: 3600, prototypeActivity: null },
  completed: { ...fixtures.completed, label: "13:44:44 · Completed", elapsed: 3691, prototypeActivity: null },
};
for (const fixture of Object.values(prototypeFixtures)) {
  fixture.calibration = {bedLeveling: true, flow: true, flowTools: [true, false, false, false]};
}

// Injected only by the opt-in fixture server; the product renderer stays untouched.
export function prototypeProgress(content, stale) {
  const rows = [];
  const reading = content.estimates ?? {};
  const remaining = reading.totalJobRemaining;
  const elapsed = reading.jobElapsed?.value;
  const age = Date.parse(content.observedAt) - Date.parse(remaining?.observedAt);
  const fresh = !stale && age >= 0 && age <= 20_000;
  const active = content.state === "preparing" || content.state === "printing";
  let value = null;
  if (content.state === "completed") value = 1;
  else if (active && fresh && remaining?.scope === "job" && Number.isFinite(elapsed) && elapsed >= 0 &&
    Number.isFinite(remaining?.value) && remaining.value >= 0 && elapsed + remaining.value > 0) {
    value = Math.min(.99, elapsed / (elapsed + remaining.value));
  }
  if (value !== null) {
    const row = renderProgress({ value, label: content.state === "completed" ? "Total job · completed" : "Estimated total job",
      approximate: content.state !== "completed" }, content.state);
    row.classList.add("prototype-total");
    rows.push(row);
  } else {
    rows.push(el("span", "prototype-no-estimate", "Total job estimate unavailable"));
  }
  const activity = content.prototypeActivity;
  if (active && !stale && Number.isFinite(activity?.value) && activity.value >= 0 && activity.value <= 1) {
    const row = renderProgress({ value: activity.value, label: activity.label,
      approximate: activity.label.includes("M73") }, "completed");
    row.classList.add("prototype-current");
    rows.push(row);
  }
  return rows;
}

export const prototypeProgressSource = prototypeProgress.toString();
