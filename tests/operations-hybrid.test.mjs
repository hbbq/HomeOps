import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { bandWidgets } from "../src/HomeOps.Api/wwwroot/operations/hybrid/bands.js";
import { overviewWidgets } from "../src/HomeOps.Api/wwwroot/operations/hybrid/overview.js";
import { pilotWidgets } from "../src/HomeOps.Api/wwwroot/operations/hybrid/pilots.js";
import { ProfileError, selectPresentation, validateProfiles } from "../src/HomeOps.Api/wwwroot/operations/hybrid/profile.js";
import { createSnapshotFeed } from "../src/HomeOps.Api/wwwroot/operations/hybrid/snapshot.js";

const config = await readJson("../src/HomeOps.Api/wwwroot/operations/hybrid/display-profiles.v1.json");
const manifest = await readJson("../docs/operations-center/information-manifest.v1.json");
const widgets = { ...bandWidgets, ...overviewWidgets, ...pilotWidgets };

test("hybrid config mounts sibling instances of the same widget and selects a pinned scene", () => {
  const valid = validateProfiles(config, widgets);
  const { profile, initialScene, rotate } = selectPresentation(valid, "?profile=unknown");
  assert.equal(profile.id, config.defaultProfile);
  assert.equal(initialScene.id, "development");
  assert.equal(rotate, true);
  const permanent = profile.regions.overview.find(widget => widget.type === "workspace");
  const detail = initialScene.widgets.find(widget => widget.type === "workspace");
  assert.notEqual(permanent.id, detail.id);
  assert.equal(permanent.options.scope, "primary");
  assert.equal(detail.options.scope, "linked");
  const selected = selectPresentation(valid, "?scene=quant-lab");
  assert.equal(selected.initialScene.id, "quant-lab");
  assert.equal(selected.rotate, false);
});

for (const [name, mutate] of [
  ["unknown version", raw => { raw.schemaVersion = 99; }],
  ["widget reference", raw => { raw.profiles[0].regions.overview[0].type = "arbitrary"; }],
  ["duplicate instance", raw => { raw.profiles[0].scenes[0].widgets[0].id = raw.profiles[0].regions.status[0].id; }],
  ["unknown data option", raw => { raw.profiles[0].regions.ai[0].options = { sourceUrl: "/secrets" }; }],
  ["overflowing region", raw => { raw.profiles[0].layout.overviewPercent = 100; }],
  ["missing fixed region", raw => { delete raw.profiles[0].regions.activity; }],
  ["off-grid widget", raw => { raw.profiles[0].scenes[0].widgets[0].placement.width += 1; }],
  ["overlap", raw => { raw.profiles[0].scenes[0].widgets[1].placement.row = 1; }],
]) {
  test("validates " + name, () => {
    const invalid = structuredClone(config);
    mutate(invalid);
    assert.throws(() => validateProfiles(invalid, widgets), ProfileError);
  });
}

test("A selections have unique IDs and reference a real permanent widget", () => {
  const profile = config.profiles[0];
  const instances = Object.values(profile.regions).flat().map(item => item.id);
  const identities = new Set(manifest.entries.map(entry => entry.id));
  assert.equal(manifest.entries.length, identities.size);
  for (const entry of manifest.entries) {
    assert.equal(entry.category, "A");
    assert.ok(instances.includes(entry.widgetId), entry.id);
    assert.ok(entry.catalogIds.length > 0 || entry.availability === "future-source", entry.id);
  }
});

test("failed and malformed snapshots preserve the good snapshot and recover in the next poll", async () => {
  const old = { serverTime: "2026-11-26T20:01:00Z", sources: {}, activity: [] };
  const fresh = { ...old, serverTime: "2026-11-26T20:03:00Z" };
  const observed = [];
  const replies = [
    Response.json(old), new Response(null, { status: 503 }),
    Response.json({ ...old, sources: null }), Response.json(fresh),
  ];
  const feed = createSnapshotFeed(context => observed.push(context), async path => {
    assert.equal(path, "/api/operations");
    return replies.shift();
  });
  try {
    while (replies.length) await feed.start();
    assert.deepEqual(observed.map(context => [context.connected, context.snapshot.serverTime]), [
      [true, old.serverTime], [false, old.serverTime], [false, old.serverTime], [true, fresh.serverTime],
    ]);
  } finally {
    feed.stop();
  }
});

async function readJson(path) {
  return JSON.parse(await readFile(new URL(path, import.meta.url), "utf8"));
}
