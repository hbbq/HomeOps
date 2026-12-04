import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { readFile, writeFile, mkdtemp, rm, realpath } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { setTimeout as wait } from "node:timers/promises";
import { createPreview } from "./preview.mjs";
import { prototypeFixtures } from "./progress-prototype.mjs";

const preview = await createPreview(0, { prototype: true });
const temp = await realpath(tmpdir());
const profile = await mkdtemp(join(temp, "homeops-u1-prototype-"));
const browser = spawn(process.env.HOMEOPS_EDGE_PATH ?? "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe", [
  "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--remote-debugging-port=0", "--user-data-dir=" + profile, "about:blank",
], { windowsHide: true, stdio: "ignore" });
const closed = new Promise(resolve => browser.once("close", resolve));
let page;
try {
  const activePort = await eventually(() => readFile(join(profile, "DevToolsActivePort"), "utf8").catch(() => null));
  const targets = await fetch("http://127.0.0.1:" + activePort.split(/\r?\n/)[0] + "/json/list").then(r => r.json());
  page = await connect(targets.find(t => t.type === "page").webSocketDebuggerUrl);
  await page.send("Page.enable");
  await page.send("Runtime.enable");
  await page.send("Emulation.setDeviceMetricsOverride", { width: 1920, height: 1080, deviceScaleFactor: 1, mobile: false });
  await page.send("Page.addScriptToEvaluateOnNewDocument", { source:
    "const schedule = window.setTimeout.bind(window); window.setTimeout = (fn, delay, ...args) => schedule(fn, delay === 10000 ? 100 : delay, ...args);" });
  await page.send("Page.navigate", { url: preview.origin + "/operations/developer-overview" });
  await eventually(() => page.evaluate("document.querySelector('.prototype-total') && document.querySelectorAll('.capacity-plot svg').length > 0"));
  const frames = {};
  const report = [];
  for (const [id, fixture] of Object.entries(prototypeFixtures)) {
    preview.setFixture("c", id);
    await eventually(() => page.evaluate(`document.querySelector('.printer-activity')?.textContent === ${JSON.stringify(fixture.activity)}`));
    // Two fixtures deliberately share the same activity; wait for its elapsed metric too.
    await eventually(() => page.evaluate(`document.querySelector('.printer-metric:last-child strong')?.textContent === ${JSON.stringify(fixture.elapsed < 3600 ? Math.floor(fixture.elapsed / 60) + " min" : Math.floor(fixture.elapsed / 3600) + "h" + (Math.floor(fixture.elapsed / 60) % 60 ? " " + Math.floor(fixture.elapsed / 60) % 60 + "m" : ""))}`));
    const state = await page.evaluate(`(() => {
      const panel = document.querySelector('.printer-panel');
      const total = panel.querySelector('.prototype-total [role=progressbar]');
      const current = panel.querySelector('.prototype-current [role=progressbar]');
      const clipped = [...panel.querySelectorAll('.printer-detail *, .printer-metric-value')].filter(e =>
        e.children.length === 0 && e.clientWidth > 0 && e.scrollWidth > e.clientWidth + 1).map(e => e.textContent);
      return {total: total ? Number(total.getAttribute('aria-valuenow')) : null,
        current: current ? Number(current.getAttribute('aria-valuenow')) : null, clipped,
        rect: {x:panel.offsetLeft, y:panel.offsetTop, width:panel.offsetWidth, height:panel.offsetHeight},
        overflow: panel.scrollHeight > panel.clientHeight + 1};
    })()`);
    assert.deepEqual(state.clipped, [], id + " text fits");
    assert.equal(state.overflow, false, id + " panel fits");
    if (["paused", "unavailable", "stale", "finalizing"].includes(id)) assert.equal(state.total, null, id);
    else if (id === "completed") assert.equal(state.total, 100);
    else assert.equal(state.total, Math.min(99, Math.round(100 * fixture.elapsed / (fixture.elapsed + fixture.remaining))));
    if (fixture.prototypeActivity && !fixture.stale) assert.equal(state.current, Math.round(fixture.prototypeActivity.value * 100));
    else assert.equal(state.current, null);
    frames[id] = { label: fixture.label, board: await page.evaluate("document.querySelector('#board').outerHTML") };
    report.push({id, ...state});
    if (["probing", "model"].includes(id)) {
      const screenshot = await page.send("Page.captureScreenshot", { format: "png" });
      await writeFile(new URL("screenshots/prototype-" + id + ".png", import.meta.url), Buffer.from(screenshot.data, "base64"));
    }
  }
  assert.ok(report.find(x => x.id === "revised").total < report.find(x => x.id === "model").total, "Estimate can decrease");
  const css = await page.evaluate("[...document.styleSheets].map(s => [...s.cssRules].map(r => r.cssText).join('\\n')).join('\\n')");
  const thumbnail = "data:image/png;base64," + (await readFile(new URL("fixture-enclosure.png", import.meta.url))).toString("base64");
  for (const frame of Object.values(frames)) frame.board = frame.board.replaceAll(/src="\/api\/operations\/snapmaker-u1\/thumbnail\/[^" ]+"/g, 'src="' + thumbnail + '"');
  const data = JSON.stringify(frames).replaceAll("<", "\\u003c");
  const html = `<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:">
<title>U1 · two independent indicators · offline prototype</title><style>${css}
html,body{width:100%;height:100%;overflow:auto}body{display:block;background:#080e15}#review{font:16px system-ui;color:#dce7ed;padding:12px 20px;box-sizing:border-box;height:96px}#review select{font:inherit;background:#142230;color:inherit;padding:5px;border:1px solid #728494}#review p{margin:8px 0;color:#aabfcd}#stage{position:relative;overflow:hidden}#board{width:1920px!important;height:1080px!important;transform-origin:top left}</style>
<header id="review"><label>Offline design fixture <select id="scenario"></select></label><p>Illustrative fractions · 4 Dec 2026 run 12:43:13–13:44:44 · ~15 min preparation; leveling ~12:52–12:58. No live data.</p></header>
<div id="stage"></div><script>const frames=${data};const menu=document.querySelector('#scenario');const stage=document.querySelector('#stage');for(const [id,f] of Object.entries(frames)){const o=document.createElement('option');o.value=id;o.textContent=f.label;menu.append(o)}function fit(){const scale=Math.min(1,innerWidth/1920);const board=document.querySelector('#board');board.style.transform='scale('+scale+')';stage.style.height=1080*scale+'px'}function show(){stage.innerHTML=frames[menu.value].board;fit()}menu.value='model';menu.addEventListener('change',show);addEventListener('resize',fit);show();</script></html>`;
  await writeFile(new URL("progress-prototype.html", import.meta.url), html);
  await writeFile(new URL("screenshots/prototype-verification.json", import.meta.url), JSON.stringify(report, null, 2));
  // Verify the distributable itself opens without a server or any network reads.
  await page.send("Page.navigate", {url: new URL("progress-prototype.html", import.meta.url).href});
  await eventually(() => page.evaluate("document.querySelector('.prototype-total')?.textContent.includes('57%')"));
  assert.equal(await page.evaluate("performance.getEntriesByType('resource').filter(r=>r.name.startsWith('http')).length"), 0);
  console.log("Verified 10 fixture states at 1920×1080; standalone HTML opens offline with zero HTTP resources.");
} finally {
  if (page) { await page.send("Browser.close").catch(() => {}); page.close(); }
  else browser.kill();
  await closed;
  await preview.close();
  // Only the uniquely created, resolved temp profile can be removed.
  assert.ok(profile.startsWith(temp + "\\") || profile.startsWith(temp + "/"));
  await rm(profile, {recursive:true,force:true,maxRetries:5,retryDelay:200});
}

async function eventually(check) {
  const end = Date.now() + 15000;
  do { const value = await check(); if (value) return value; await wait(60); } while (Date.now() < end);
  throw new Error("Timed out waiting for fixture browser");
}
async function connect(url) {
  const socket = new WebSocket(url);
  await new Promise((resolve,reject) => {socket.addEventListener("open",resolve,{once:true});socket.addEventListener("error",reject,{once:true});});
  let next = 0;
  const pending = new Map();
  socket.addEventListener("message", ({data}) => {const message=JSON.parse(data);const p=pending.get(message.id);if(!p)return;pending.delete(message.id);clearTimeout(p.timer);message.error?p.reject(new Error(message.error.message)):p.resolve(message.result);});
  const send = (method,params={}) => new Promise((resolve,reject)=>{const id=++next;const timer=setTimeout(()=>{pending.delete(id);reject(new Error("DevTools timeout: " + method));},7000);pending.set(id,{resolve,reject,timer});socket.send(JSON.stringify({id,method,params}));});
  return {send,close:()=>socket.close(),async evaluate(expression){const r=await send("Runtime.evaluate",{expression,returnByValue:true});if(r.exceptionDetails)throw new Error(r.exceptionDetails.text);return r.result.value;}};
}
