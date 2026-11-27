const implementationStart = "agentController/implement_started";
const serviceRestart = "services/serviceRestarted";
const repeatTypes = new Set([implementationStart, serviceRestart]);
const deliveries = new Set([
  "pullRequestMerged", "releasePublished", "implementation_delivered", "ownerDecisionWaiting",
  "initiativeOpened", "initiativeCompleted", "boardDecision", "contentPackageCompleted",
  "contentProductionDelivered", "contentPublished",
]);

const eventType = event => event.source + "/" + event.type;
const routineType = event => ["warning", "error"].includes(event.severity) ? null : eventType(event);

function activityTime(event) {
  return Date.parse(event.sourceTime ?? event.observedAt);
}

export function groupActivity(events, windowMinutes) {
  const windowMs = windowMinutes * 60_000;
  const sorted = events.toSorted(newestFirst);
  const groups = [];
  const latestByKey = new Map();
  for (const event of sorted) {
    const time = activityTime(event);
    const type = eventType(event);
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

function newestFirst(a, b) {
  return activityTime(b) - activityTime(a) || Date.parse(b.observedAt) - Date.parse(a.observedAt);
}

export function selectActivityRows(groups, now, {
  activityImplementationLimit, activityRestartLimit, activityPriorityHours,
}, capacity) {
  const cutoff = now - activityPriorityHours * 3_600_000;
  const prioritized = group => {
    const { event } = group;
    return activityPriorityHours > 0 && activityTime(event) >= cutoff && (
      ["warning", "error"].includes(event.severity) || deliveries.has(event.type) ||
      /Recovered$/.test(event.type ?? "") || event.id?.endsWith(":recovered")
    );
  };
  const limits = new Map([[implementationStart, activityImplementationLimit], [serviceRestart, activityRestartLimit]]);
  const ordered = groups.toSorted((a, b) =>
    Number(prioritized(b)) - Number(prioritized(a)) || newestFirst(a.event, b.event));
  const selected = [];
  for (const group of ordered) {
    if (selected.length >= capacity) break;
    const type = routineType(group.event);
    if (limits.has(type)) {
      const remaining = limits.get(type);
      if (remaining <= 0) continue;
      limits.set(type, remaining - 1);
    }
    selected.push(group);
  }
  return selected.sort((a, b) => newestFirst(a.event, b.event));
}
