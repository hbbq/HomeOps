import assert from "node:assert/strict";
import test from "node:test";
import { homeRoomReadings, wakaProjectRows, workspaceReading } from
  "../src/HomeOps.Api/wwwroot/operations/overview/widgets-left.js";

test("low battery belongs to the room's verified device identity, regardless of display name", () => {
  const temperature = (deviceId, observationStatus = "confirmed") => ({
    deviceId, deviceName: "Duplicate display name", observationStatus, kind: "temperature", value: 20,
  });
  const battery = (deviceId, value, details = {}) => ({
    deviceId, deviceName: "Duplicate display name", kind: "battery", value,
    observationStatus: "confirmed", stale: false, ...details,
  });
  const measurements = [
    temperature(2), temperature(1, "read-failed"), temperature(3, "not-reported"),
    battery(1, 0), battery(1, 19), battery(null, 17), battery(10, 20),
    battery(2, 21), battery(3, 8, { stale: true }), battery(3, 5, { observationStatus: "unknown" }),
  ];
  measurements.forEach((point, index) => point.pointId = index + 1);
  const issues = ["4", "5", "6", "7", "9", "10"].map(entity => ({ rule: "battery", entity }));
  const result = homeRoomReadings(measurements, issues);
  assert.deepEqual(result.rooms.map(room => [room.point.deviceId, room.battery, room.problem]), [
    [2, undefined, null], [1, 0, "Sensor read failed"], [3, undefined, "Sensor reading missing"],
  ]);
  assert.equal(result.unassignedBatteries, 2);
  assert.equal(homeRoomReadings(measurements, []).rooms[1].battery, undefined);
});

test("workspace keeps reported zero, missing upstream and missing tracking statistics distinct", () => {
  assert.deepEqual(workspaceReading({ untrackedFiles: 0, upstreamStatus: "localTracking", ahead: 0 }),
    { untracked: 0, ahead: 0, upstream: "tracked" });
  assert.deepEqual(workspaceReading({ untrackedFiles: 5, upstreamStatus: "noUpstream", ahead: 0 }),
    { untracked: 5, ahead: null, upstream: "absent" });
  assert.deepEqual(workspaceReading({ untrackedFiles: null, upstreamStatus: "unknown" }),
    { untracked: null, ahead: null, upstream: "unknown" });
  assert.deepEqual(workspaceReading({ upstreamStatus: "localTracking" }),
    { untracked: null, ahead: null, upstream: "unknown" });
  assert.deepEqual(workspaceReading(undefined), { untracked: null, ahead: null, upstream: "unknown" });
});

test("WakaTime folds only named projects into Other while preserving reported unattributed duration", () => {
  const result = wakaProjectRows({
    projectBreakdownComplete: false,
    projectBreakdown: [
      { name: "Tiny", seconds: 0 }, { name: "HomeOps", seconds: 600 },
      { name: "Unknown Project", seconds: 90 }, { name: "Resident", seconds: 120 }, { seconds: 10 },
      { name: "Unavailable", seconds: null },
    ],
  }, 1);
  assert.deepEqual(result, {
    entries: [
      { label: "HomeOps", value: 600 }, { label: "Unattributed", value: 100 }, { label: "Other", value: 120 },
    ],
    complete: false,
  });
});
