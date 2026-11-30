import { el } from "../hybrid/ui.js";
import { agent, bq, resident, residentHeading } from "./widgets-right.js";

export function runtimeOverview(context, presentation, assessment) {
  return el("div", "c2-runtime-grid",
    runtimeSection("agent", "AgentController", () => agent(context, "refined", presentation, assessment)),
    runtimeSection("resident", "Resident", () => resident(context, "refined", presentation, assessment),
      residentHeading(context, "refined")),
    runtimeSection("bq", "BQ Services", () => bq(context, "refined", presentation, assessment)));
}

function runtimeSection(id, title, render, indicator = null) {
  const body = el("div", "panel-body");
  const section = el("section", "c2-runtime-section", el("h3", "panel-title", title, indicator), body);
  section.dataset.runtimeWidget = id;
  try {
    body.append(render());
  } catch {
    body.append(el("p", "muted", "Visning tillfälligt otillgänglig"));
    section.dataset.failed = "true";
  }
  return section;
}
