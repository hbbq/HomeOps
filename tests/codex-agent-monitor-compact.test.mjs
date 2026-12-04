import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { basename, dirname, join, resolve } from 'node:path';
import { setTimeout as wait } from 'node:timers/promises';

const assets = new URL('../src/HomeOps.Api/Operations/Telemetry/Codex/MonitorAssets/', import.meta.url);
const base = '/operations/codex-agent-monitor/compact/';
const paths = new Map([
  [base, ['compact.html', 'text/html']],
  [base + 'app.js', ['compact.js', 'text/javascript']],
  [base + 'styles.css', ['compact.css', 'text/css']],
]);
const now = Date.now();
const ago = milliseconds => new Date(now - milliseconds).toISOString();
const model = { model: 'gpt-6.2-sol', effort: 'medium' };
const row = (id, status, extra = {}) => ({ id, status, model, timeAt: ago(255_000), ...extra });
const agents = [
  row('zeno', 'running', { agentName: 'Zeno', agentPath: '/root/browser_validation', role: 'implementer' }),
  row('hypatia', 'waitingOnUserInput', { agentName: 'Hypatia', agentPath: '/root/review', role: 'reviewer',
    model: { model: 'gpt-6.2-astra', effort: 'high' } }),
  row('euclid', 'completed', { agentName: 'Euclid', agentPath: '/root/data_collection', role: 'explorer',
    model: { model: 'gpt-6-luna', effort: 'low' }, timeAt: ago(33_000) }),
  row('ada', 'idle', { agentName: 'Ada', agentPath: '/root/verification', role: 'tester' }),
  row('turing', 'failed', { agentName: 'Turing', agentPath: '/root/failed_check', role: 'tester' }),
];
const sessions = [
  { id: 'main', project: 'HomeOps', title: 'Kompakt Codex Agent Monitor', active: true,
    row: row('main', 'running'), agents },
  { id: 'second', project: 'HomeOps', title: 'Förbättra telemetri och sessionsrelationer', active: true,
    row: row('second', 'waitingOnAgent'), agents: [row('plato', 'running', {
      agentName: 'Plato', agentPath: '/root/telemetry', role: 'implementer', model: { model: 'gpt-6.1-sol', effort: 'medium' },
    })] },
  { id: 'recent', project: 'AgentController', title: 'Verifiera avslutad körning', active: false,
    row: row('recent', 'completed', { timeAt: ago(90_000) }), agents: [] },
];
let mode = 'normal';
let liveReads = 0;
let pendingRequests = 0;
let overlaps = 0;
let modified = false;
const server = createServer(async (req, res) => {
  const path = new URL(req.url, 'http://127.0.0.1').pathname;
  if (paths.has(path)) {
    const [file, type] = paths.get(path);
    res.writeHead(200, { 'Content-Type': type + '; charset=utf-8' }).end(await readFile(new URL(file, assets)));
    return;
  }
  if (path === '/api/codex-telemetry/v1/compact') {
    liveReads++;
    pendingRequests++;
    if (pendingRequests > 1) overlaps++;
    await wait(80);
    pendingRequests--;
    if (mode === 'failure' || mode === 'denied') {
      res.writeHead(mode === 'failure' ? 503 : 403).end();
      return;
    }
    const snapshotSessions = structuredClone(sessions);
    if (modified) snapshotSessions[0].title = 'Uppdaterad sessionstitel';
    if (mode === 'long') {
      snapshotSessions[0].title = 'Lång sessionstitel med viktig information '.repeat(12) + '<img src=x>';
      snapshotSessions[0].agents[0].agentPath = '/root/' + 'browser_validation_med_långt_logiskt_id_'.repeat(12);
    }
    res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({
      generatedAt: mode === 'stale' ? ago(120_000) : new Date().toISOString(),
      sources: [{ source: 'appServer', state: mode === 'unavailable' ? 'unavailable' : 'healthy' },
        { source: 'sqlite', state: mode === 'partial' ? 'partial' : mode === 'unavailable' ? 'unavailable' : 'healthy' },
        { source: 'jsonl', state: mode === 'unavailable' ? 'unavailable' : 'healthy' }],
      sessions: mode === 'empty' ? [] : snapshotSessions,
    }));
    return;
  }
  res.writeHead(404).end();
});

const temp = await realpath(process.env.CODEX_MONITOR_TEST_TEMP ?? tmpdir());
const profile = await mkdtemp(join(temp, 'homeops-compact-browser-'));
const edge = process.env.CODEX_MONITOR_EDGE ?? 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
const browser = spawn(edge, [
  '--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
  '--remote-debugging-port=0', '--user-data-dir=' + profile, 'about:blank',
], { windowsHide: true, stdio: 'ignore' });
const exited = new Promise(done => browser.once('close', done));
let startError;
browser.on('error', error => { startError = error; });
let ws;

try {
  await new Promise((ok, fail) => server.listen(0, '127.0.0.1', ok).once('error', fail));
  const portFile = await until(async () => {
    if (startError) throw startError;
    return readFile(join(profile, 'DevToolsActivePort'), 'utf8').catch(() => undefined);
  }, 'Edge debugger starts');
  const pages = await fetch('http://127.0.0.1:' + portFile.split(/\r?\n/)[0] + '/json/list',
    { signal: AbortSignal.timeout(5000) }).then(response => response.json());
  ws = new WebSocket(pages.find(page => page.type === 'page').webSocketDebuggerUrl);
  const responses = new Map();
  let nextId = 0;
  ws.addEventListener('message', event => {
    const message = JSON.parse(event.data);
    const callback = responses.get(message.id);
    if (!callback) return;
    responses.delete(message.id);
    callback(message);
  });
  await new Promise((ok, fail) => {
    ws.addEventListener('open', ok, { once: true });
    ws.addEventListener('error', fail, { once: true });
  });
  const call = (method, params = {}) => new Promise((ok, fail) => {
    const id = ++nextId;
    responses.set(id, message => message.error ? fail(new Error(message.error.message)) : ok(message.result));
    ws.send(JSON.stringify({ id, method, params }));
  });
  const execute = async expression => {
    const response = await call('Runtime.evaluate', { expression, returnByValue: true });
    assert.ok(!response.exceptionDetails, response.exceptionDetails?.exception?.description);
    return response.result.value;
  };
  const setSize = (width, height) => call('Emulation.setDeviceMetricsOverride',
    { width, height, deviceScaleFactor: 1, mobile: false });
  const refreshUntil = async (nextMode, check, label) => {
    mode = nextMode;
    await until(() => execute(check), label);
  };
  await setSize(1440, 900);
  await call('Page.navigate', { url: 'http://127.0.0.1:' + server.address().port + base });
  await until(() => execute("document.querySelector('[data-thread=zeno]') !== null"), 'agents show without interaction');
  assert.deepEqual(await execute("[...document.querySelectorAll('[data-thread]')].map(e => e.dataset.thread)"),
    ['main', 'zeno', 'hypatia', 'euclid', 'ada', 'turing', 'second', 'plato', 'recent']);
  assert.equal(await execute("document.body.innerText.match(/HomeOps/g).length"), 2);
  for (const text of ['Zeno', '/root/browser_validation', 'implementer', '6.2 Sol', ' M'])
    assert.equal(await execute("document.querySelector('[data-thread=zeno]').textContent.includes(" + JSON.stringify(text) + ')'), true, text);
  assert.equal(await execute("getComputedStyle(document.querySelector('[data-thread=zeno] strong')).fontWeight >= 600"), true);
  assert.equal(await execute("document.querySelector('[data-thread=zeno] .model').title.includes('gpt-6.2-sol')"), true);
  assert.equal(await execute("[...document.querySelectorAll('.status')].every(e => e.getAttribute('role') === 'img' && e.getAttribute('aria-label') && e.title)"), true);
  assert.equal(await execute("document.querySelector('[data-thread=zeno]').getBoundingClientRect().height >= 22 && document.querySelector('[data-thread=zeno]').getBoundingClientRect().height <= 26"), true);
  assert.equal(await execute("document.documentElement.scrollWidth <= innerWidth"), true);
  assert.equal(await execute("document.querySelector('h1, nav, button, table thead') === null"), true);
  await execute(`(() => {
    const nodes = [...document.querySelectorAll('[data-thread]')];
    window.beforeUpdate = { nodes, runtime: document.querySelector('[data-thread=zeno] .runtime').textContent, moves: [] };
    beforeUpdate.observer = new MutationObserver(records => {
      for (const record of records) for (const node of [...record.addedNodes, ...record.removedNodes])
        if (node.matches?.('[data-thread]')) beforeUpdate.moves.push(node.dataset.thread);
    });
    beforeUpdate.observer.observe(document.querySelector('#sessions'), { childList: true, subtree: true });
  })()`);
  modified = true;
  await until(() => execute("document.body.textContent.includes('Uppdaterad sessionstitel')"), 'live title update');
  await until(() => execute("document.querySelector('[data-thread=zeno] .runtime').textContent !== beforeUpdate.runtime"), 'running timer advances');
  assert.equal(await execute("[...document.querySelectorAll('[data-thread]')].every((node, i) => node === beforeUpdate.nodes[i])"), true);
  assert.deepEqual(await execute('beforeUpdate.moves'), []);
  await execute('beforeUpdate.observer.disconnect()');
  const screenshotDirectory = resolve(process.argv[2] ?? 'bin');
  await mkdir(screenshotDirectory, { recursive: true });
  const { data } = await call('Page.captureScreenshot', { format: 'png' });
  await writeFile(join(screenshotDirectory, 'codex-agent-monitor-compact.png'), Buffer.from(data, 'base64'));
  await refreshUntil('long', "document.body.textContent.includes('Lång sessionstitel')", 'long values load');
  assert.equal(await execute("document.querySelector('[data-thread=main] img') === null"), true);
  for (const width of [1440, 768, 380, 280]) {
    await setSize(width, 760);
    assert.equal(await execute("document.documentElement.scrollWidth <= innerWidth"), true, 'no horizontal overflow at ' + width);
    assert.equal(await execute("[...document.querySelectorAll('[data-thread]')].every(e => e.scrollWidth <= e.clientWidth)"), true, 'rows contain long text at ' + width);
  }
  await refreshUntil('stale', "!document.querySelector('#warning').hidden && document.querySelector('#warning').textContent.length > 0", 'stale data warning');
  await refreshUntil('normal', "document.querySelector('#warning').hidden", 'fresh data clears warning');
  await refreshUntil('partial', "!document.querySelector('#warning').hidden", 'partial source warning');
  await refreshUntil('normal', "document.querySelector('#warning').hidden", 'recovered partial source');
  await refreshUntil('unavailable', "!document.querySelector('#warning').hidden", 'unavailable sources warning');
  await refreshUntil('normal', "document.querySelector('#warning').hidden", 'recovered sources');
  await refreshUntil('failure', "!document.querySelector('#warning').hidden", 'failed poll warning');
  assert.equal(await execute("document.querySelector('[data-thread=zeno]') !== null"), true, 'last known data retained with warning');
  await refreshUntil('normal', "document.querySelector('#warning').hidden", 'poll recovers');
  await refreshUntil('empty', "document.querySelector('[data-thread]') === null", 'empty snapshot removes rows');
  assert.equal(await execute("document.body.innerText.trim()"), 'Ingen aktuell Codex-aktivitet');
  await refreshUntil('normal', "document.querySelector('[data-thread=zeno]') !== null", 'activity returns automatically');
  await refreshUntil('denied', "document.querySelector('[data-thread]') === null && !document.querySelector('#warning').hidden", 'denied access clears rows');
  assert.equal(overlaps, 0);
  assert.ok(liveReads > 4);
  console.log('Compact Codex Agent Monitor browser fixture passed. Synthetic screenshot at ' + join(screenshotDirectory, 'codex-agent-monitor-compact.png'));
} finally {
  ws?.close();
  server.close();
  if (browser.exitCode === null) browser.kill();
  await exited;
  assert.equal(dirname(profile), temp);
  assert.ok(basename(profile).startsWith('homeops-compact-browser-'));
  await rm(profile, { recursive: true, force: true, maxRetries: 4, retryDelay: 200 });
}

async function until(check, label) {
  for (let attempt = 0; attempt < 160; attempt++) {
    const value = await check();
    if (value) return value;
    await wait(100);
  }
  throw new Error('Timed out waiting until ' + label);
}
