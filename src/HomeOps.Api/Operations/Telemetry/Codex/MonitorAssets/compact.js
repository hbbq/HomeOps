const endpoint = '/api/codex-telemetry/v1/compact';
const pollInterval = 2_000;
const staleAfter = 15_000;
const statuses = {
  running: ['working', '●', 'Arbetar'],
  waitingOnApproval: ['waiting', 'Ⅱ', 'Väntar på godkännande'],
  waitingOnUserInput: ['waiting', 'Ⅱ', 'Väntar på användaren'],
  waitingOnAgent: ['waiting', 'Ⅱ', 'Väntar på agent'],
  idle: ['inactive', '○', 'Inaktiv'],
  unknown: ['inactive', '○', 'Okänd status'],
  completed: ['complete', '✓', 'Avslutad'],
  interrupted: ['complete', '×', 'Avbruten'],
  failed: ['failure', '!', 'Misslyckad'],
  systemError: ['failure', '!', 'Systemfel'],
};
const effortLabels = { minimal: 'Min', low: 'L', medium: 'M', high: 'H', xhigh: 'XH', max: 'Max', ultra: 'Ultra' };

const sessions = document.querySelector('#sessions');
const warning = document.querySelector('#warning');
const empty = document.querySelector('#empty');
const sessionViews = new Map();
let snapshot;
let connectionMessage;
let timer;
let request;

function node(tag, className) {
  const element = document.createElement(tag);
  element.className = className;
  return element;
}

function setText(element, value) {
  if (element.textContent !== value) element.textContent = value;
}

function reconcile(parent, desired) {
  let current = parent.firstElementChild;
  for (const element of desired) {
    if (element === current) current = current.nextElementSibling;
    else parent.insertBefore(element, current);
  }
  while (current) {
    const next = current.nextElementSibling;
    current.remove();
    current = next;
  }
}

function createRow(id, agent) {
  const row = node('div', agent ? 'row agent' : 'row root');
  row.dataset.thread = id;
  const status = node('span', 'status');
  status.setAttribute('role', 'img');
  const identity = node('span', 'identity');
  const name = node('strong', agent ? 'agent-name' : 'project');
  const description = node('span', agent ? 'agent-path' : 'session-title');
  identity.append(name, description);
  const role = agent ? node('span', 'role') : null;
  const model = node('span', 'model');
  const runtime = node('span', 'runtime');
  row.append(status, identity);
  if (role) row.append(role);
  row.append(model, runtime);
  return { row, status, name, description, role, model, runtime };
}

function displayModel(model) {
  return (model ?? '').replace(/^gpt-(\d+(?:\.\d+)?)-(sol|astra|terra|luna)$/i,
    (_, version, family) => `${version} ${family[0].toUpperCase()}${family.slice(1).toLowerCase()}`);
}

function updateRow(view, row, name, description) {
  const [tone, symbol, label] = statuses[row.status] ?? statuses.unknown;
  view.row.dataset.tone = tone;
  setText(view.status, symbol);
  view.status.title = label;
  view.status.setAttribute('aria-label', label);
  setText(view.name, name);
  setText(view.description, description);
  if (view.role) setText(view.role, row.role || '—');
  const { model, effort } = row.model ?? {};
  setText(view.model, [displayModel(model), effortLabels[effort] ?? effort].filter(Boolean).join(' ') || '—');
  view.model.title = [model, effort].filter(Boolean).join(' · ');
  view.timeAt = Date.parse(row.timeAt);
  view.elapsed = tone === 'working' || tone === 'waiting';
}

function updateClock(view, now) {
  let text = '—';
  if (Number.isFinite(view.timeAt)) {
    const seconds = Math.max(0, Math.floor((now - view.timeAt) / 1000));
    const minutes = Math.floor(seconds / 60);
    const hours = Math.floor(minutes / 60);
    const pair = value => String(value).padStart(2, '0');
    const duration = hours ? `${hours}:${pair(minutes % 60)}:${pair(seconds % 60)}` : `${minutes}:${pair(seconds % 60)}`;
    text = view.elapsed ? duration : `${duration} sedan`;
  }
  setText(view.runtime, text);
  view.runtime.title = view.elapsed ? 'Körtid' : view.role ? 'Tid sedan avslut' : 'Tid sedan senaste arbete';
}

function renderSessions(rows) {
  const currentIds = new Set(rows.map(session => session.id));
  for (const id of sessionViews.keys()) if (!currentIds.has(id)) sessionViews.delete(id);
  const desired = rows.map(session => {
    let view = sessionViews.get(session.id);
    if (!view) {
      const group = node('section', 'session');
      const root = createRow(session.id, false);
      const agents = node('div', 'agents');
      group.append(root.row, agents);
      view = { group, root, agents, agentViews: new Map() };
      sessionViews.set(session.id, view);
    }
    view.group.dataset.active = session.active;
    updateRow(view.root, session.row, session.project || 'Okänt projekt', session.title || 'Namnlös session');
    const agentIds = new Set(session.agents.map(agent => agent.id));
    for (const id of view.agentViews.keys()) if (!agentIds.has(id)) view.agentViews.delete(id);
    reconcile(view.agents, session.agents.map(agent => {
      if (!view.agentViews.has(agent.id)) view.agentViews.set(agent.id, createRow(agent.id, true));
      const agentView = view.agentViews.get(agent.id);
      updateRow(agentView, agent, agent.agentName || 'Namnlös agent', agent.agentPath || '—');
      return agentView.row;
    }));
    return view.group;
  });
  reconcile(sessions, desired);
  tick();
}

function snapshotMessage(now) {
  if (!snapshot) return '';
  if (now - Date.parse(snapshot.generatedAt) >= staleAfter || snapshot.sources.some(source => source.state === 'stale'))
    return 'Codex-data är föråldrad.';
  if (!snapshot.sources.some(source => source.state === 'healthy' || source.state === 'partial'))
    return 'Codex-data är otillgänglig.';
  if (snapshot.sources.some(source => source.state !== 'healthy'))
    return 'Codex-data är ofullständig.';
  return '';
}

function tick() {
  const now = Date.now();
  const message = connectionMessage || snapshotMessage(now);
  setText(warning, message);
  warning.hidden = !message;
  empty.hidden = Boolean(message) || !snapshot || sessionViews.size !== 0;
  const displayTime = message && snapshot && (connectionMessage || now - Date.parse(snapshot.generatedAt) >= staleAfter)
    ? Date.parse(snapshot.generatedAt) : now;
  for (const view of sessionViews.values()) {
    updateClock(view.root, displayTime);
    for (const agent of view.agentViews.values()) updateClock(agent, displayTime);
  }
}

async function refresh() {
  if (request || document.hidden) return;
  clearTimeout(timer);
  request = new AbortController();
  const timeout = setTimeout(() => request.abort(), 5_000);
  try {
    const response = await fetch(endpoint, { cache: 'no-store', credentials: 'same-origin',
      headers: { Accept: 'application/json' }, signal: request.signal });
    if (!response.ok) throw new Error(String(response.status));
    const result = await response.json();
    if (!Number.isFinite(Date.parse(result.generatedAt)) || !Array.isArray(result.sources) || !Array.isArray(result.sessions))
      throw new Error('schema');
    snapshot = result;
    connectionMessage = '';
    renderSessions(snapshot.sessions);
  } catch (error) {
    if (document.hidden) return;
    if (error.message === '403') {
      snapshot = undefined;
      connectionMessage = 'Codex-data kräver lokal åtkomst.';
      renderSessions([]);
    } else {
      connectionMessage = snapshot ? 'Codex-data uppdateras inte. Senaste avläsningen visas.' : 'Codex-data är otillgänglig.';
    }
    tick();
  } finally {
    clearTimeout(timeout);
    request = undefined;
    if (!document.hidden) timer = setTimeout(refresh, pollInterval);
  }
}

document.addEventListener('visibilitychange', () => {
  if (document.hidden) {
    clearTimeout(timer);
    request?.abort();
  } else {
    tick();
    void refresh();
  }
});

setInterval(() => { if (!document.hidden) tick(); }, 1_000);
void refresh();
