import { items } from "../hybrid/ui.js";

const observed = value => Date.parse(value);
const preferredOddmint = new Set(["Operations", "Commercial", "Sources", "Development", "Content Studio"]);

export function oddmintMode(business, hq) {
  if (business?.isDemo === true || !business && hq?.isDemo === true) return "demo";
  if (business?.finance?.automationBudget?.paused === true) return "paused";
  const mode = business?.overview?.mode ?? business?.hq?.mode ?? hq?.mode;
  return typeof mode === "string" ? mode.toLowerCase() : null;
}

export function selectActivity(events, manifest, now, weather) {
  const cutoff = now - manifest.settings.activityMaxAgeHours * 3600_000;
  return items(events).filter(event => {
    const time = observed(event?.sourceTime ?? event?.observedAt);
    if (!(time >= cutoff && time <= now + 120_000)) return false;
    if ((event.source === "oddmint" || event.source === "oddmintBusiness") &&
        (event.id?.toLowerCase().startsWith("oddmint-business:quant-") ||
         (event.project != null && !preferredOddmint.has(event.project)))) return false;
    if (event.source === "smhiWarnings" && event.type === "weatherWarning" &&
        !items(weather?.warnings).some(warning => event.id?.startsWith("smhi-warning:" + warning.id + ":") &&
          warning.publishedAt === event.sourceTime && (warning.endsAt == null || observed(warning.endsAt) > now))) return false;
    if (event.episodeId && ["attentionActivated", "attentionRecovered"].includes(event.type)) return true;
    return manifest.events.some(rule => rule.source === event.source && rule.type === event.type &&
      (!rule.idPrefixes || rule.idPrefixes.some(prefix => event.id?.startsWith(prefix))) &&
      (!rule.projects || rule.projects.includes(event.project)));
  });
}

// The feed retains its last snapshot across transport failures. Only its connection flag is local.
export function attentionView(context) {
  const attention = context.snapshot?.attention;
  return {
    issues: items(attention?.issues),
    transitions: items(attention?.transitions),
    complete: context.connected === true && attention?.complete === true,
  };
}
