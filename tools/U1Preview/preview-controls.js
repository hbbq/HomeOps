const layout = document.getElementById("layout");
const scenario = document.getElementById("scenario");
const status = document.getElementById("status");
const board = document.querySelector("iframe");
const hint = "Synthetic telemetry and a rendered fixture thumbnail. The board updates at its usual 10-second polling interval.";

async function selectFixture() {
  const response = await fetch("/preview-state", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ layout: layout.value, scenario: scenario.value }),
  });
  if (!response.ok) throw new Error("Unable to select fixture");
  status.textContent = hint;
}

async function start() {
  const response = await fetch("/preview-state");
  if (!response.ok) throw new Error("Fixture preview unavailable");
  const state = await response.json();
  for (const [select, choices, defaultValue] of [[layout, state.layouts, state.layout], [scenario, state.fixtures, state.scenario]]) {
    for (const [id, label] of Object.entries(choices)) select.add(new Option(label, id));
    select.value = defaultValue;
    select.addEventListener("change", () => void selectFixture().catch(error => { status.textContent = error.message; }));
  }
  status.textContent = hint;
  board.src = "/operations/developer-overview";
}

void start().catch(error => { status.textContent = error.message; });
