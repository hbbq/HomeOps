import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import vm from "node:vm";

const assets = new URL("../src/HomeOps.Api/wwwroot/operations/physical-display/", import.meta.url);

async function script(name) {
  return new vm.Script(await readFile(new URL(name, assets), "utf8"), { filename: name });
}

test("receiver shims restore the C2 methods absent on Chrome 90", async () => {
  const compat = await script("compat.js");
  const browser = vm.createContext();
  vm.runInContext("delete Array.prototype.at; delete Array.prototype.toSorted; delete Object.hasOwn;", browser);
  compat.runInContext(browser);

  assert.equal(vm.runInContext("[1, 2].at(-1)", browser), 2);
  assert.equal(vm.runInContext("[1, 2].at(-3)", browser), undefined);
  assert.equal(vm.runInContext("const values = [5, 3]; values.toSorted().join() + ':' + values.join()", browser), "3,5:5,3");
  assert.equal(vm.runInContext("Object.hasOwn(Object.create({ foo: 1 }), 'foo')", browser), false);
  assert.equal(vm.runInContext("Object.hasOwn({ __proto__: null, foo: 1 }, 'foo')", browser), true);
  assert.equal(vm.runInContext("Object.keys(Array.prototype).length", browser), 0);

  const modern = vm.createContext();
  const nativeSort = vm.runInContext("Array.prototype.toSorted", modern);
  compat.runInContext(modern);
  assert.equal(vm.runInContext("Array.prototype.toSorted", modern), nativeSort);
});

test("wrapper fits the whole desktop-sized frame and recenters after resize", async () => {
  const frame = { width: "1920", height: "1080", style: {} };
  let resize;
  const browser = vm.createContext({
    document: { querySelector: () => frame },
    innerWidth: 1280,
    innerHeight: 720,
    window: { addEventListener(type, handler) { assert.equal(type, "resize"); resize = handler; } },
  });
  (await script("fit.js")).runInContext(browser);
  assert.deepEqual(frame.style, { left: "0px", top: "0px", transform: "scale(0.6666666666666666)" });

  browser.innerWidth = 1280;
  browser.innerHeight = 800;
  resize();
  assert.equal(frame.style.top, "40px");
  browser.innerWidth = 1500;
  browser.innerHeight = 720;
  resize();
  assert.equal(frame.style.left, "110px");
});

test("heartbeat requires a rendered feed, two frames and a changed clock", async () => {
  const root = { dataset: {}, scrollHeight: 1080 };
  const clock = { textContent: "private clock text" };
  const board = {
    hidden: false,
    dataset: {},
    querySelector: selector => selector === ".clock-value" ? clock : null,
    querySelectorAll: () => Array.from({ length: 10 }, (_, index) => ({
      dataset: {},
      querySelector: selector => index === 1 && selector === '[data-failed=true]',
    })),
  };
  const launchId = 'c0'.repeat(16);
  const frames = [];
  const requests = [];
  let sample;
  let pagehide;
  let stopped = false;
  const browser = vm.createContext({
    document: { documentElement: root, getElementById: () => board },
    innerWidth: 1920,
    innerHeight: 1080,
    crypto: { getRandomValues: bytes => bytes.fill(123) },
    AbortController,
    requestAnimationFrame: callback => frames.push(callback),
    setInterval(callback) { sample = callback; return 1; },
    clearInterval() { stopped = true; },
    setTimeout() {},
    clearTimeout() {},
    window: {
      parent: { location: { hash: "#" + launchId } },
      addEventListener(type, handler) { assert.equal(type, "pagehide"); pagehide = handler; },
    },
    fetch(path, options) {
      requests.push({ path, ...options });
      return Promise.resolve();
    },
  });
  (await script("heartbeat.js")).runInContext(browser);
  assert.equal(root.dataset.physicalDisplay, "");
  sample();
  assert.equal(frames.length, 0, "a placeholder clock produces no heartbeat");

  board.dataset.displayFeedReady = "true";
  sample();
  frames.shift()();
  assert.equal(requests.length, 0);
  frames.shift()();
  assert.equal(requests.length, 0, "first painted clock establishes a baseline");

  sample();
  frames.shift()();
  frames.shift()();
  assert.equal(requests.length, 0, "a frozen clock produces no heartbeat");

  clock.textContent = "changed clock";
  sample();
  frames.shift()();
  assert.equal(requests.length, 0, "an animation callback alone does not count");
  frames.shift()();
  assert.equal(requests.length, 1);
  assert.equal(requests[0].path, "/render-heartbeat");
  assert.equal(requests[0].method, "POST");
  assert.equal(requests[0].credentials, "omit");
  assert.equal(requests[0].mode, "same-origin");
  assert.equal(requests[0].referrerPolicy, "origin");
  assert.deepEqual(JSON.parse(requests[0].body), {
    documentId: "7b".repeat(16),
    launchId,
    sequence: 1,
    viewportWidth: 1920,
    viewportHeight: 1080,
    documentHeight: 1080,
    panels: 10,
    failedWidgets: 1,
  });

  clock.textContent = "next tick";
  sample();
  assert.equal(frames.length, 0, "a pending request prevents overlap");
  await new Promise(resolve => setImmediate(resolve));
  sample();
  frames.shift()();
  frames.shift()();
  assert.equal(JSON.parse(requests[1].body).sequence, 2);

  pagehide({ persisted: false });
  assert.equal(stopped, true);
  assert.equal(requests[1].signal.aborted, true);
});