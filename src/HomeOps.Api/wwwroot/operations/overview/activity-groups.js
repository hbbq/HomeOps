const repeatTypes = new Set(["agentController/implement_started", "services/serviceRestarted"]);

function activityTime(event) {
  return Date.parse(event.sourceTime ?? event.observedAt);
}

export function groupActivity(events, windowMinutes) {
  const windowMs = windowMinutes * 60_000;
  const sorted = events.toSorted((a, b) => activityTime(b) - activityTime(a) ||
    Date.parse(b.observedAt) - Date.parse(a.observedAt));
  const groups = [];
  const latestByKey = new Map();
  for (const event of sorted) {
    const time = activityTime(event);
    const type = event.source + "/" + event.type;
    // A missing scope can represent unrelated projects or services.
    const key = Number.isFinite(windowMs) && windowMs > 0 && Number.isFinite(time) &&
      repeatTypes.has(type) && typeof event.project === "string" && event.project.trim()
      ? JSON.stringify([type, event.project, event.severity, event.origin, event.sourceTime != null, event.text])
      : null;
    const latest = latestByKey.get(key);
    if (latest && activityTime(latest.event) - time <= windowMs) {
      latest.count++;
      continue;
    }

    const group = { event, count: 1 };
    groups.push(group);
    if (key !== null) latestByKey.set(key, group);
  }
  return groups;
}
