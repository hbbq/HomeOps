import assert from "node:assert/strict";
import test from "node:test";
import { groupActivity } from "../src/HomeOps.Api/wwwroot/operations/overview/activity-groups.js";

const time = minutes => new Date(Date.UTC(2026, 10, 27, 10, minutes)).toISOString();
const start = (id, minute, properties = {}) => Object.freeze({
  id,
  source: "agentController",
  type: "implement_started",
  project: "HomeOps",
  sourceTime: time(minute),
  observedAt: time(minute + 1),
  text: "Implementationskörning startade",
  severity: "info",
  origin: "event",
  ...properties
});
const restart = (id, minute, service = "HomeOps") => start(id, minute, {
  source: "services", type: "serviceRestarted", project: service, text: "Tjänsten startades om."
});

test("Activity groups repeats into a fixed newest-event window and keeps the original newest row", () => {
  const old = start("old", 0);
  const boundary = start("boundary", 20);
  const newest = start("newest", 65);
  const service = restart("service", 45);
  const input = Object.freeze([old, newest, service, boundary]);

  const result = groupActivity(input, 45);
  assert.deepEqual(result.map(group => [group.event.id, group.count]),
    [["newest", 2], ["service", 1], ["old", 1]]);
  assert.equal(result[0].event, newest);
  assert.equal(result[0].event.sourceTime, time(65));
  assert.equal(result[0].event.observedAt, time(66));
});

test("Activity can group a repeated service restart even with interleaved projects", () => {
  const input = [restart("old", 10), restart("oddbot", 11, "Oddbot"), restart("current", 12)];
  assert.deepEqual(groupActivity(input, 45).map(group => [group.event.id, group.count]), [["current", 2], ["oddbot", 1]]);
});

test("Activity keeps different or unknown scopes, outcomes and provenance separate", () => {
  const original = start("original", 30);
  const input = [
    original,
    start("other-project", 1, { project: "McpProbe" }),
    start("unknown-project", 2, { project: null }),
    start("another-unknown-project", 3, { project: null }),
    start("outcome-a", 4, { type: "implementation_delivered" }),
    start("outcome-b", 5, { type: "implementation_delivered" }),
    start("different-level", 6, { severity: "warning" }),
    start("different-origin", 7, { origin: "transition" }),
    start("observed-only", 8, { sourceTime: null }),
    start("different-description", 9, { text: "Implementationskörning startade från en omkörning." }),
    restart("one-service", 10),
    restart("another-service", 11, "Oddbot")
  ];

  assert.equal(groupActivity(input, 45).length, input.length);
});

test("Activity sorts actual and observed timestamps and supports disabled grouping", () => {
  const newest = start("newest", 50, { sourceTime: null });
  const observedLate = start("observed-late", 20, { observedAt: time(59) });
  const tie = start("tie", 20, { observedAt: time(58) });
  assert.deepEqual(groupActivity([tie, observedLate, newest], 0).map(group => [group.event.id, group.count]),
    [["newest", 1], ["observed-late", 1], ["tie", 1]]);
});
