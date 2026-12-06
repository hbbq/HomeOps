import assert from "node:assert/strict";
import test from "node:test";
import { vacuumViewport } from "../src/HomeOps.Api/wwwroot/operations/developer-overview/vacuum-viewport.js";

const portrait = {
  image: { x: 700, y: -1300, width: 414, height: 732 },
  robot: { x: 820, y: -890 },
  room: { x: 720, y: -960, width: 140, height: 145 },
  recentPath: { x: 798, y: -900, width: 40, height: 110 },
};

test("the wide receiver uses the landscape orientation and keeps it for the run", () => {
  const first = vacuumViewport(portrait, 1, 724, 170);
  assert.equal(first.turned, true);
  assert.equal(first.overviewWidth, 148);
  assert.equal(first.scale, first.focusWidth / first.view.width);
  assert.equal(first.scale, 170 / first.view.height);

  const grown = { ...portrait, image: { x: 650, y: -1310, width: 850, height: 745 } };
  const sameRun = vacuumViewport(grown, 1, 724, 170, first);
  assert.deepEqual([sameRun.turned, sameRun.span, sameRun.view], [true, first.span, first.view]);
  assert.equal(vacuumViewport(grown, 2, 724, 170, sameRun).turned, false);
  assert.equal(vacuumViewport(portrait, 1, 420, 120, first).overviewWidth, 0);
});

test("small robot and room changes stay put, then movement at the edge pans", () => {
  const first = vacuumViewport(portrait, 1, 724, 170);
  const near = { ...portrait, robot: { ...portrait.robot, x: portrait.robot.x + 12 }, room: null };
  assert.deepEqual(vacuumViewport(near, 1, 724, 170, first).view, first.view);

  const far = { ...portrait, robot: { x: 1080, y: -890 }, room: null, recentPath: null };
  const moved = vacuumViewport(far, 1, 724, 170, first);
  assert.equal(moved.x, first.x);
  assert.notEqual(moved.y, first.y);
  assert.equal(moved.span, first.span);
  assert.ok(Math.abs(moved.point.y - moved.y) <= moved.view.height * 0.3);
  assert.deepEqual(vacuumViewport(far, 1, 724, 170, moved).view, moved.view);
});

test("room and recent path influence a new frame and missing geometry selects the full map", () => {
  const focused = vacuumViewport(portrait, 1, 724, 170);
  const unsegmented = vacuumViewport({ ...portrait, room: null, recentPath: null }, 1, 724, 170);
  assert.notDeepEqual(focused.view, unsegmented.view);
  assert.equal(focused.span, unsegmented.span);
  assert.equal(vacuumViewport(null, 1, 724, 170, focused), null);
  assert.equal(vacuumViewport({ ...portrait, robot: { x: 500, y: -890 } }, 1, 724, 170, focused), null);
});

test("a newly entered room may reframe before the robot reaches the edge", () => {
  const image = { x: 0, y: 0, width: 700, height: 300 };
  const first = vacuumViewport({ image, robot: { x: 200, y: 120 } }, 1, 730, 220);
  const next = {
    image, robot: { x: 280, y: 120 }, roomId: 2,
    room: { x: 260, y: 90, width: 230, height: 60 },
  };
  const moved = vacuumViewport(next, 1, 730, 220, first);
  assert.notEqual(moved.x, first.x);
  assert.equal(moved.scale, first.scale);
  assert.ok(moved.view.x + moved.view.width >= 490);
  assert.deepEqual(vacuumViewport(next, 1, 730, 220, moved).view, moved.view);
});
