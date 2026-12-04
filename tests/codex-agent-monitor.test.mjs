import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { basename, dirname, join, resolve } from 'node:path';
import { setTimeout as wait } from 'node:timers/promises';

const assets = new URL('../src/HomeOps.Api/Operations/Telemetry/Codex/MonitorAssets/', import.meta.url);
const base = '/operations/codex-agent-monitor/';
const api = '/api/codex-telemetry/v1';
const readOnlyAssets = new Map([
  [base, ['index.html', 'text/html']],
  [base + 'app.js', ['app.js', 'text/javascript']],
  [base + 'styles.css', ['styles.css', 'text/css']],
]);
const now = new Date();
const minutesAgo = minutes => new Date(now.getTime() - minutes * 60_000).toISOString();
const recent = minutesAgo(60);
const evidence = { source: 'appServer', freshness: 'fresh', observedAt: now.toISOString() };
const signal = value => ({ value, evidence });
const tokenSignal = (total, coverage = 'complete', source = 'jsonl') => ({
  value: { total, coverage }, evidence: { ...evidence, source },
});
const workingFolder = 'D:\\example\\ProjectActuate\\src';
const originalTitle = 'Sessionstitel <img src=x> ' + 'Ett långt avsnitt '.repeat(15);
const agentPath = '/root/' + 'en_mycket_lang_agentvag_'.repeat(14);
function thread(id, name, extra = {}) {
  return {
    id, project: 'Test Project', agentName: name, role: 'reviewer', relation: 'subagent', parentId: 'live',
    model: signal({ model: 'gpt-test', effort: 'high' }),
    threadStatus: signal('active'), activity: signal('running'), lifecycle: signal('observed'),
    latestTurn: signal({ outcome: 'inProgress', startedAt: recent }), ...extra,
  };
}
const live = thread('live', 'Pågående huvudsession', {
  parentId: null, relation: 'root', role: null, project: 'ProjectActuate', cwd: workingFolder, createdAt: recent,
  title: signal(originalTitle), tokens: tokenSignal(21_300_000), treeTokens: tokenSignal(1_240_000_000, 'partial'),
});
const oldestLive = thread('oldest', 'Första huvudsessionen', { parentId: null, relation: 'root', createdAt: minutesAgo(90) });
const noTimeLive = thread('no-time', 'Huvudsession utan tider', { parentId: null, relation: 'root', latestTurn: null });
const done = (id, name, extra = {}) => thread(id, name, {
  threadStatus: signal('notLoaded'), activity: signal('unknown'), latestTurn: signal({
    outcome: 'completed', startedAt: recent, endedAt: now.toISOString(), durationMs: 42_000,
  }),
  ...extra,
});
const previous = done('previous', 'Avslutad huvudsession', {
  parentId: null, relation: 'root', role: null, project: null, cwd: 'Z:\\outside\\notes',
  title: { value: 'Äldre förhandsvisning', evidence: { ...evidence, source: 'sqlitePreview' } },
});
const archived = done('finished', 'Tidigare agent', { createdAt: minutesAgo(25), tokens: tokenSignal(721_000, 'indexed', 'sqlite') });
const firstArchived = done('z-finished', 'Första avslutade agenten', { createdAt: minutesAgo(75) });
const pending = thread('waiting', 'Väntande agent', { createdAt: minutesAgo(10), activity: signal('waitingOnAgent') });
const active = thread('active', 'Arbetande agent', {
  cwd: workingFolder + '\\nested', agentPath, title: signal('Subagenttitel'), tokens: tokenSignal(840_000), createdAt: minutesAgo(50),
});
const nested = done('nested', 'Nästlad agent', { parentId: 'active', agentPath: agentPath + '/nested' });
const filler = Array.from({ length: 28 }, (_, index) =>
  done('r' + index, 'Tidigare session ' + index, { parentId: null, relation: 'root', role: null,
    latestTurn: signal({ outcome: 'completed', startedAt: recent, endedAt: minutesAgo(index + 1), durationMs: 42_000 }) }));
const all = [live, previous, pending, archived, active, nested, firstArchived, oldestLive, noTimeLive, ...filler];
const sessionIds = [noTimeLive.id, live.id, oldestLive.id, ...filler.map(row => row.id).reverse(), previous.id];
let readLive = 0;
let readDetail = 0;
let failureStatus;
let exerciseLiveUpdate = false;
let exerciseActiveToFinished = false;
let overlaps = 0;
let pendingRequests = 0;
const server = createServer(async (req, res) => {
  const path = new URL(req.url, 'http://127.0.0.1').pathname;
  if (readOnlyAssets.has(path)) {
    const [file, type] = readOnlyAssets.get(path);
    res.writeHead(200, { 'Content-Type': type + '; charset=utf-8' }).end(await readFile(new URL(file, assets)));
    return;
  }
  if (path === api + '/live') {
    readLive++;
    pendingRequests++;
    if (pendingRequests > 1) overlaps++;
    await wait(120);
    pendingRequests--;
    if (failureStatus) { res.writeHead(failureStatus).end(); return; }
    const threads = all.map(row => {
      if (!exerciseLiveUpdate) return row;
      if (row.id === live.id) return { ...row, title: signal('Ny sessionstitel') };
      if (row.id === noTimeLive.id) return { ...row, latestTurn: signal({ outcome: 'inProgress', startedAt: minutesAgo(120) }) };
      if (row.id === pending.id) return { ...row, activity: signal('running') };
      if (row.id === active.id) {
        if (exerciseActiveToFinished) return { ...row, ...done(active.id, active.agentName) };
        return { ...row, activity: signal('waitingOnAgent'), tokens: tokenSignal(910_000),
          latestTurn: signal({ ...row.latestTurn.value, durationMs: 153_000 }) };
      }
      return row;
    });
    res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({
      schemaVersion: 1, revision: String(readLive), generatedAt: new Date().toISOString(), recentHours: 24,
      taskTextEnabled: true, coverage: { status: 'partial' },
      summary: { activeSessions: 3, workingAgents: 1, waitingAgents: 1 },
      sources: [{ source: 'appServer', state: 'healthy', observedAt: now.toISOString() },
        { source: 'sqlite', state: 'stale', observedAt: recent }, { source: 'jsonl', state: 'partial' }],
      sessionIds: exerciseLiveUpdate ? [...sessionIds].reverse() : sessionIds,
      threads: exerciseLiveUpdate ? threads.reverse() : threads,
    }));
    return;
  }
  if (path.startsWith(api + '/threads/')) {
    readDetail++;
    const row = all.find(thread => thread.id === path.split('/').at(-1));
    if (!row) { res.writeHead(404).end(); return; }
    res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({
      ...row, tasks: [{ kind: 'spawn', at: now.toISOString(), evidence, text: '<img src=x onerror="globalThis.injected=true">' }],
    }));
    return;
  }
  res.writeHead(404).end();
});

const temp = await realpath(process.env.CODEX_MONITOR_TEST_TEMP ?? tmpdir());
const profile = await mkdtemp(join(temp, 'homeops-codex-browser-'));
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
  const pages = await fetch('http://127.0.0.1:' + portFile.split(/\r?\n/)[0] + '/json/list', { signal: AbortSignal.timeout(5000) }).then(response => response.json());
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
  await call('Emulation.setDeviceMetricsOverride', { width: 1440, height: 900, deviceScaleFactor: 1, mobile: false });
  await call('Page.navigate', { url: 'http://127.0.0.1:' + server.address().port + base });
  await until(() => execute("document.querySelector('[data-thread=active]') !== null"), 'active agent is shown');
  assert.equal(await execute("document.querySelector('#sessions').innerText.includes('Tidigare agent')"), false);
  assert.equal(await execute("document.querySelector('#active-count').textContent"), '3');
  assert.equal(await execute("document.querySelector('#recent-window').textContent.includes('24 h')"), true);
  assert.equal(await execute("document.querySelector('#sources').textContent.includes('Inaktuell')"), true);
  assert.equal(await execute("document.querySelector('.table-heading span:nth-child(4)').textContent"), 'Tokens');
  assert.equal(await execute("document.querySelector('[data-thread=live] .label-button .primary').textContent"), 'ProjectActuate');
  assert.equal(await execute("document.querySelector('[data-thread=live] .thread-path').textContent"), workingFolder);
  assert.equal(await execute("document.querySelector('[data-thread=live] .session-title').title"), originalTitle);
  assert.equal(await execute("document.querySelector('[data-thread=live] .session-title').scrollWidth > document.querySelector('[data-thread=live] .session-title').clientWidth"), true);
  assert.equal(await execute("document.querySelector('[data-thread=live] .session-title img') === null"), true);
  assert.equal(await execute("document.querySelector('[data-thread=previous] .label-button .primary').textContent"), 'notes');
  assert.equal(await execute("document.querySelector('[data-thread=previous] .session-title').textContent"), 'Förhandsvisning · Äldre förhandsvisning');
  assert.deepEqual(await execute("[...document.querySelectorAll('[data-thread=live] .token-line')].map(e => e.textContent)"), ['Egen21.3M', 'Träd1.24B*']);
  assert.equal(await execute("document.querySelector('[data-thread=live] .token-line:last-child').title.includes('Partiell täckning')"), true);
  assert.equal(await execute("document.querySelector('[data-thread=active] .row-tokens').textContent"), '840K');
  assert.equal(await execute("document.querySelector('[data-thread=active] .token-line').title.includes('840\u00a0000')"), true);
  assert.equal(await execute("document.querySelector('[data-thread=active] .thread-path').title"), agentPath);
  assert.equal(await execute("document.querySelector('[data-thread=active] .session-title').textContent"), 'Subagenttitel');
  assert.equal(await execute("document.querySelector('[data-thread=active]').textContent.includes('gpt-test')"), true);
  assert.equal(await execute("document.querySelector('[data-thread=active]').textContent.includes('reviewer')"), true);
  assert.equal(await execute("document.querySelector('[data-thread=active]').textContent.includes('high')"), true);
  assert.equal(await execute("document.querySelector('[data-thread=active] .runtime').textContent !== '—'"), true);
  assert.equal(readDetail, 0);
  assert.deepEqual(await execute("[...document.querySelectorAll('.session-section:first-child .thread-row.root')].map(e => e.dataset.thread)"),
    ['oldest', 'live', 'no-time']);
  assert.deepEqual(await execute("[...document.querySelectorAll('.session-section:nth-child(2) .thread-row.root')].slice(0, 3).map(e => e.dataset.thread)"),
    ['previous', 'r0', 'r1']);
  assert.deepEqual(await execute("[...document.querySelector('[data-thread=live]').parentElement.querySelectorAll('[data-depth=\"1\"].thread-row')].map(e => e.dataset.thread)"),
    ['active', 'waiting']);
  await execute("document.querySelector('[data-action=select][data-id=live]').click()");
  assert.equal(await execute("document.querySelector('#details').textContent.includes('Hela agentträdets tokenförbrukning')"), true);
  assert.equal(await execute("document.querySelector('#details').textContent.includes('1\u00a0240\u00a0000\u00a0000')"), true);
  assert.equal(await execute("document.querySelector('#details').textContent.includes(" + JSON.stringify(workingFolder) + ")"), true);
  await execute("document.querySelector('.close-details').click()");
  await execute("document.querySelector('[data-action=completed][data-id=live]').click()");
  assert.equal(await execute("document.querySelector('[data-thread=finished]') !== null"), true);
  assert.equal(await execute("document.querySelector('[data-thread=finished] .row-tokens').textContent"), '—');
  assert.deepEqual(await execute("[...document.querySelector('[data-thread=live]').parentElement.querySelectorAll('[data-depth=\"1\"].thread-row')].map(e => e.dataset.thread)"),
    ['active', 'waiting', 'z-finished', 'finished']);
  await execute("document.querySelector('[data-action=completed][data-id=live]').click()");
  await execute("document.querySelector('[data-action=expand][data-id=active]').click()");
  await execute("document.querySelector('[data-action=expand][data-id=active]').click()");
  await execute("document.querySelector('[data-action=completed][data-id=active]').click()");
  assert.equal(await execute("document.querySelector('[data-thread=nested]').dataset.depth"), '2');
  assert.equal(await execute("document.querySelector('[data-thread=nested] .row-tokens').textContent"), '—');
  await execute("document.querySelector('[data-action=select][data-id=active]').click()");
  await until(() => execute("document.querySelector('.task-text') !== null"), 'selected agent details are loaded');
  assert.equal(await execute("document.querySelector('.task-text').textContent.startsWith('<img')"), true);
  assert.equal(await execute("document.querySelector('.task-text img') === null && globalThis.injected !== true"), true);
  assert.equal(await execute("document.querySelector('#details').textContent.includes(" + JSON.stringify(active.cwd) + ")"), true);
  assert.equal(await execute("document.querySelector('#details').textContent.includes('840\u00a0000')"), true);
  await execute("document.querySelector('#session-scroll').scrollTop = 90");
  await execute(`(() => {
    const root = document.querySelector('#sessions');
    const nodes = [...root.querySelectorAll('[data-thread]')];
    const token = root.querySelector('[data-thread=active] .token-amount');
    const moves = [];
    const observer = new MutationObserver(records => {
      for (const record of records) {
        for (const node of [...record.addedNodes, ...record.removedNodes]) {
          if (node.matches?.('.thread-row, .session-entry, .session-section, .history-button')) moves.push(node.className);
        }
      }
    });
    observer.observe(root, { childList: true, subtree: true });
    window.beforeUpdate = { nodes, token, moves, observer };
  })()`);
  exerciseLiveUpdate = true;
  await until(() => execute("document.querySelector('[data-thread=active] .token-amount').textContent === '910K'"),
    'token, status and runtime values update after input order changes');
  assert.equal(await execute("document.querySelector('[data-thread=active] .runtime').textContent"), '2 min 33 s');
  assert.equal(await execute("document.querySelector('[data-thread=active] .status-label').textContent"), 'Väntar på agent');
  assert.equal(await execute("document.querySelector('[data-thread=waiting] .status-label').textContent"), 'Arbetar');
  assert.equal(await execute("document.querySelector('[data-thread=live] .session-title').textContent"), 'Ny sessionstitel');
  assert.equal(await execute(`(() => {
    const current = [...document.querySelectorAll('#sessions [data-thread]')];
    return current.length === beforeUpdate.nodes.length && current.every((node, i) => node === beforeUpdate.nodes[i]) &&
      document.querySelector('[data-thread=active] .token-amount') === beforeUpdate.token;
  })()`), true);
  assert.deepEqual(await execute('beforeUpdate.moves'), []);
  assert.equal(await execute("document.querySelector('#session-scroll').scrollTop"), 90);
  await execute('beforeUpdate.observer.disconnect()');
  exerciseActiveToFinished = true;
  await until(() => execute("document.querySelector('[data-thread=active] .runtime').textContent === '42 s'"),
    'selected agent becomes completed on the next poll');
  assert.equal(await execute("document.querySelector('[data-thread=active]').dataset.selected"), 'true');
  assert.equal(await execute("document.querySelector('[data-action=completed][data-id=live]').getAttribute('aria-expanded')"), 'true');
  assert.equal(await execute("document.querySelector('[data-action=completed][data-id=active]').getAttribute('aria-expanded')"), 'true');
  assert.equal(await execute("document.querySelector('[data-thread=nested]').dataset.depth"), '2');
  assert.equal(await execute("document.querySelector('[data-thread=active]') === beforeUpdate.nodes.find(node => node.dataset.thread === 'active')"), true);
  assert.equal(await execute("document.querySelector('[data-thread=live] .session-title').textContent"), 'Ny sessionstitel');
  assert.equal(await execute("document.querySelector('#session-scroll').scrollTop"), 90);
  assert.equal(await execute("document.querySelector('#details').textContent.includes('Slutförd')"), true,
    'Live status wins over an older detail snapshot');
  assert.equal(overlaps, 0);

  const screenshotDirectory = process.argv[2];
  if (screenshotDirectory) {
    await mkdir(resolve(screenshotDirectory), { recursive: true });
    const { data } = await call('Page.captureScreenshot', { format: 'png' });
    await writeFile(join(resolve(screenshotDirectory), 'codex-agent-monitor.png'), Buffer.from(data, 'base64'));
  }

  failureStatus = 503;
  await until(() => execute("document.querySelector('#connection').textContent === 'Väntar på telemetri'"),
    'a source failure leaves the last snapshot explicitly marked');
  assert.equal(await execute("document.querySelector('[data-thread=active]').dataset.selected"), 'true');
  await call('Emulation.setDeviceMetricsOverride', { width: 380, height: 760, deviceScaleFactor: 1, mobile: true });
  assert.equal(await execute("document.documentElement.scrollWidth <= window.innerWidth"), true);
  failureStatus = 403;
  await until(() => execute("document.querySelector('#connection').textContent === 'Lokal åtkomst krävs'"), 'denied access');
  assert.equal(await execute("document.querySelector('[data-thread=live]') === null && !document.querySelector('#details').textContent.includes('Subagenttitel')"), true);
  console.log('Codex Agent Monitor browser fixture passed.');
} finally {
  ws?.close();
  server.close();
  if (browser.exitCode === null) browser.kill();
  await exited;
  assert.equal(dirname(profile), temp);
  assert.ok(basename(profile).startsWith('homeops-codex-browser-'));
  await rm(profile, { recursive: true, force: true, maxRetries: 4, retryDelay: 200 });
}

async function until(check, label) {
  for (let attempt = 0; attempt < 120; attempt++) {
    const value = await check();
    if (value) return value;
    await wait(100);
  }
  throw new Error('Timed out waiting until ' + label);
}
