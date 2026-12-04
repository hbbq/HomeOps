const endpoint = '/api/codex-telemetry/v1';
const number = new Intl.NumberFormat('sv-SE');
const compactNumber = new Intl.NumberFormat('en-US', { notation: 'compact', maximumSignificantDigits: 3 });
const date = new Intl.DateTimeFormat('sv-SE', {
  timeZone: 'Europe/Stockholm',
  month: 'short',
  day: 'numeric',
  hour: '2-digit',
  minute: '2-digit',
  second: '2-digit',
});
const labels = {
  active: 'Aktiv', idle: 'Vilande', notLoaded: 'Ej inläst', systemError: 'Systemfel', unknown: 'Okänt',
  running: 'Arbetar', waitingOnApproval: 'Väntar på godkännande', waitingOnUserInput: 'Väntar på användaren',
  waitingOnAgent: 'Väntar på agent', none: 'Ingen aktivitet', inProgress: 'Påbörjad',
  completed: 'Slutförd', failed: 'Misslyckad', interrupted: 'Avbruten', observed: 'Observerad', closed: 'Stängd',
  root: 'Huvudsession', subagent: 'Subagent', fork: 'Förgrening',
  appServer: 'App-server', sqlite: 'SQLite', sqlitePreview: 'Förhandsvisning från SQLite', jsonl: 'JSONL',
  sessionIndex: 'Sessionsindex', projectConfig: 'Projektkonfiguration',
  userConfig: 'Användarkonfiguration', healthy: 'Aktuell', partial: 'Delvis', stale: 'Inaktuell',
  unavailable: 'Otillgänglig', fresh: 'Aktuell', observedScope: 'Konfigurerad lokal källa',
  complete: 'Verifierad', indexed: 'Indexerat totalvärde', spawn: 'Tilldelat uppdrag',
  followup: 'Uppföljningsuppdrag', followupTask: 'Uppföljningsuppdrag', followup_task: 'Uppföljningsuppdrag',
};
const errors = {
  socketUnavailable: 'Den lokala socketen gick inte att läsa.',
  protocolError: 'App-servern returnerade ett oväntat svar.',
  codexHomeMissing: 'Codex katalog saknas.',
  turnHistoryUnavailable: 'Turhistoriken gick inte att läsa.',
};
const waiting = new Set(['waitingOnApproval', 'waitingOnUserInput', 'waitingOnAgent']);
const terminal = new Set(['completed', 'failed', 'interrupted']);
const shown = value => labels[value] ?? value ?? 'Okänt';
const stamp = value => Number.isFinite(Date.parse(value)) ? date.format(Date.parse(value)) : 'Okänt';
const count = value => Number.isFinite(value) ? number.format(value) : '—';

function verifiedTokens(observation) {
  const value = observation?.value;
  if (value?.coverage !== 'complete' && value?.coverage !== 'partial') return null;
  return Number.isFinite(value.total) && value.total >= 0 ? value : null;
}

function priority(thread) {
  const activity = thread.activity?.value;
  if (activity === 'running') return 0;
  if (waiting.has(activity)) return 1;
  if (thread.threadStatus?.value === 'active') return 2;
  if (thread.lifecycle?.value === 'closed' || terminal.has(thread.latestTurn?.value?.outcome)) return 4;
  return 3;
}

function compareDate(a, b, newestFirst = false) {
  if (!Number.isFinite(a)) return Number.isFinite(b) ? 1 : 0;
  if (!Number.isFinite(b)) return -1;
  return newestFirst ? b - a : a - b;
}

function compareId(a, b) { return a.id === b.id ? 0 : a.id < b.id ? -1 : 1; }

function byStart(a, b) { return compareDate(Date.parse(a.createdAt), Date.parse(b.createdAt)) || compareId(a, b); }

function byCompletion(a, b) {
  return compareDate(Date.parse(a.latestTurn?.value?.endedAt), Date.parse(b.latestTurn?.value?.endedAt), true) || compareId(a, b);
}

function selectionTree(threads, sessionIds) {
  const entries = new Map(threads.map(thread => [thread.id, thread]));
  const children = new Map();
  for (const thread of threads) {
    if (!thread.parentId || !entries.has(thread.parentId) || thread.parentId === thread.id) continue;
    if (!children.has(thread.parentId)) children.set(thread.parentId, []);
    children.get(thread.parentId).push(thread);
  }
  const branch = new Map();
  function branchPriority(thread, seen) {
    if (branch.has(thread.id)) return branch.get(thread.id);
    if (seen.has(thread.id)) return 4;
    seen.add(thread.id);
    let value = priority(thread);
    for (const child of children.get(thread.id) ?? []) {
      const childValue = branchPriority(child, seen);
      if (childValue <= 2) value = Math.min(value, childValue);
    }
    seen.delete(thread.id);
    branch.set(thread.id, value);
    return value;
  }
  for (const thread of threads) branchPriority(thread, new Set());
  const group = id => Math.max(0, branch.get(id) - 2);
  for (const list of children.values()) list.sort((a, b) => group(a.id) - group(b.id) || byStart(a, b));
  const roots = sessionIds.map(id => entries.get(id)).filter(Boolean);
  return { entries, children, branch, roots };
}

function durationLabel(thread, now) {
  const turn = thread.latestTurn?.value;
  if (!turn) return '—';
  let duration = turn.durationMs;
  if (!Number.isFinite(duration)) {
    const start = Date.parse(turn.startedAt);
    const end = Date.parse(turn.endedAt);
    if (Number.isFinite(start) && Number.isFinite(end)) duration = end - start;
    else if (Number.isFinite(start) && turn.outcome === 'inProgress' && priority(thread) <= 2) duration = now - start;
  }
  if (!Number.isFinite(duration) || duration < 0) return '—';
  const seconds = Math.floor(duration / 1000);
  if (seconds < 60) return seconds + ' s';
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return minutes + ' min ' + (seconds % 60) + ' s';
  const hours = Math.floor(minutes / 60);
  return hours + ' h ' + (minutes % 60) + ' min';
}

function age(value, now) {
  const at = Date.parse(value);
  if (!Number.isFinite(at)) return 'Ingen avläsning';
  const seconds = Math.floor(Math.max(0, now - at) / 1000);
  if (seconds < 5) return 'Nyss';
  if (seconds < 60) return seconds + ' s sedan';
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return minutes + ' min sedan';
  return Math.floor(minutes / 60) + ' h sedan';
}

function start() {
  const byId = id => document.getElementById(id);
  const sessions = byId('sessions');
  const details = byId('details');
  const sessionScroll = byId('session-scroll');
  const detailScroll = byId('detail-scroll');
  const expanded = new Map();
  const completed = new Map();
  const rowNodes = new Map();
  const entryNodes = new Map();
  const groupNodes = new Map();
  const sectionNodes = new Map();
  const linkedThread = new URLSearchParams(globalThis.location?.search).get('thread');
  const state = {
    snapshot: null, tree: null, selected: /^[0-9a-f]{24}$/.test(linkedThread ?? '') ? linkedThread : null,
    detail: null, detailError: false, connected: false,
    inFlight: false, timer: null, request: null, detailRequested: false, now: Date.now(),
  };
  const displayName = thread => thread.parentId
    ? thread.agentName || thread.agentPath?.split('/').filter(Boolean).at(-1) || 'Namnlös agent'
    : thread.project || thread.cwd?.split(/[\\/]/).filter(Boolean).at(-1) || 'Huvudsession';
  const open = (thread, root) => expanded.get(thread.id) ?? (!thread.parentId || state.tree.branch.get(thread.id) < 3 || root);
  const rootRole = thread => thread.role || (thread.parentId ? 'Roll okänd' : shown(thread.relation === 'unknown' ? 'root' : thread.relation));
  const unavailable = element('p', 'empty', 'Inga sessioner i den aktuella lägesbilden.');

  function element(tag, className, value) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (value !== undefined) node.textContent = value;
    return node;
  }

  function button(className, text, key, action, id) {
    const node = element('button', className, text);
    node.type = 'button';
    node.dataset.action = action;
    node.dataset.id = id;
    node.dataset.focus = key;
    return node;
  }

  function updateText(node, text) {
    if (node.textContent !== text) node.textContent = text;
  }

  function updateAttribute(node, name, value) {
    if (node.getAttribute(name) !== value) node.setAttribute(name, value);
  }

  function updateVisible(node, visible) {
    if (node.hidden === visible) node.hidden = !visible;
  }

  function updateLabel(node, value) {
    updateVisible(node, Boolean(value));
    updateText(node, value ?? '');
    updateAttribute(node, 'title', value ?? '');
  }

  function reconcileChildren(parent, desired) {
    const retained = new Set(desired);
    for (const child of [...parent.children]) if (!retained.has(child)) child.remove();
    let cursor = parent.firstElementChild;
    for (const child of desired) {
      if (child === cursor) cursor = cursor.nextElementSibling;
      else parent.insertBefore(child, cursor);
    }
  }

  function setText(id, value) {
    updateText(byId(id), value);
  }

  function displayConnection(message, tone) {
    setText('connection', message);
    byId('connection-dot').dataset.tone = tone;
  }

  function renderHeader(snapshot) {
    const coverage = snapshot.coverage?.status ?? snapshot.summary?.coverage;
    const complete = coverage === 'observedScope';
    const coverageText = {
      observedScope: 'Aktuell täckning för den konfigurerade lokala Codex-källan.',
      partial: 'Delvis täckning. Antalen avser bekräftad aktivitet.',
      unknown: 'Aktuell täckning är okänd.',
    }[coverage] ?? 'Aktuell täckning är okänd.';
    setText('coverage', state.connected ? coverageText : 'Visar senaste tillgängliga lägesbild.');
    setText('updated', 'Lägesbild ' + age(snapshot.generatedAt, Date.now()).toLocaleLowerCase('sv-SE'));
    byId('updated').title = stamp(snapshot.generatedAt) + ' Stockholm';
    setText('active-count', count(snapshot.summary?.activeSessions));
    setText('running-count', count(snapshot.summary?.workingAgents));
    setText('waiting-count', count(snapshot.summary?.waitingAgents));
    setText('recent-window', 'Nyligen avslutade · ' + count(snapshot.recentHours) + ' h');
    const fragment = document.createDocumentFragment();
    for (const source of snapshot.sources ?? []) {
      const status = source.state ?? 'unknown';
      const sourceNode = element('div', 'source');
      const dot = element('span', 'dot');
      dot.dataset.tone = status === 'healthy' && state.connected ? 'working' :
        status === 'unavailable' ? 'failure' : 'waiting';
      const timing = element('span', 'source-age', age(source.observedAt, Date.now()));
      if (source.observedAt) timing.title = stamp(source.observedAt) + ' Stockholm';
      const reason = errors[source.reason];
      if (reason) sourceNode.title = reason;
      sourceNode.append(dot, element('span', 'source-name', shown(source.source)),
        element('span', null, state.connected ? shown(status) : 'Senast ' + shown(status).toLocaleLowerCase('sv-SE')), timing);
      fragment.append(sourceNode);
    }
    if (!fragment.childNodes.length) {
      fragment.append(element('span', 'source-age', 'Ingen källstatus tillgänglig.'));
    }
    byId('sources').replaceChildren(fragment);
    if (state.connected) displayConnection(complete ? 'Uppdateras' : 'Uppdateras · delvis täckning', complete ? 'working' : 'waiting');
  }

  function createRow(id) {
    const row = element('div');
    row.dataset.thread = id;
    const name = element('div', 'thread-name');
    const disclosure = button('disclosure', '', 'tree-' + id, 'expand', id);
    const space = element('span', 'disclosure-space');
    const label = button('label-button', undefined, 'select-' + id, 'select', id);
    const nameText = element('span', 'primary label-line');
    const title = element('span', 'secondary session-title label-line');
    const path = element('span', 'secondary thread-path label-line');
    const subtitle = element('span', 'secondary label-line');
    label.append(nameText, title, path, subtitle);
    name.append(disclosure, space, label);
    const status = element('div');
    const stateLabel = element('span');
    const stateDetails = element('span', 'secondary');
    status.append(stateLabel, stateDetails);
    const model = element('div');
    const modelName = element('span', 'primary');
    const effort = element('span', 'secondary');
    model.append(modelName, effort);
    const usage = element('div', 'row-tokens');
    const ownTokens = createTokenLine('Egen');
    const treeTokens = createTokenLine('Träd');
    usage.append(ownTokens.line, treeTokens.line);
    const runtime = element('span', 'runtime');
    runtime.title = 'Körtid för senaste turen';
    row.append(name, status, model, usage, runtime);
    return { row, disclosure, space, label, nameText, title, path, subtitle, stateLabel, stateDetails, modelName, effort,
      runtime, ownTokens, treeTokens };
  }

  function renderRow(thread, depth, hasChildren) {
    if (!rowNodes.has(thread.id)) rowNodes.set(thread.id, createRow(thread.id));
    const view = rowNodes.get(thread.id);
    updateAttribute(view.row, 'class', 'thread-row row-grid ' + (depth ? 'agent' : 'root'));
    updateAttribute(view.row, 'data-depth', String(Math.min(depth, 4)));
    updateAttribute(view.row, 'data-selected', String(state.selected === thread.id));
    updateVisible(view.disclosure, hasChildren);
    updateVisible(view.space, !hasChildren);
    const name = displayName(thread);
    if (hasChildren) {
      const isOpen = open(thread, depth === 0);
      updateText(view.disclosure, isOpen ? '▾' : '▸');
      updateAttribute(view.disclosure, 'aria-expanded', String(isOpen));
      updateAttribute(view.disclosure, 'aria-label', (isOpen ? 'Fäll ihop ' : 'Fäll ut ') + name);
    }
    updateAttribute(view.label, 'aria-pressed', String(state.selected === thread.id));
    updateLabel(view.nameText, name);
    const title = thread.title?.value;
    updateLabel(view.title, title && thread.title.evidence?.source === 'sqlitePreview' ? 'Förhandsvisning · ' + title : title);
    updateLabel(view.path, depth ? thread.agentPath : thread.cwd);
    let subtitle = rootRole(thread);
    if (!depth && thread.concurrency) {
      const { running, waiting: pending, unknown, configuredLimit } = thread.concurrency;
      const parts = [count(running) + ' arbetar', count(pending) + ' väntar'];
      if (unknown > 0) parts.push(count(unknown) + ' okända');
      if (configuredLimit) parts.push('Gräns ' + count(configuredLimit.value));
      subtitle = parts.join(' · ');
    }
    updateLabel(view.subtitle, subtitle);

    const activity = thread.activity?.value ?? 'unknown';
    const status = thread.threadStatus?.value ?? 'unknown';
    const outcome = thread.latestTurn?.value?.outcome;
    const mainStatus = activity !== 'none' && activity !== 'unknown' ? activity :
      status === 'systemError' ? status : terminal.has(outcome) ? outcome : status;
    const tone = mainStatus === 'running' || mainStatus === 'active' ? 'working' :
      waiting.has(mainStatus) ? 'waiting' : /^(failed|systemError)$/.test(mainStatus) ? 'failure' : '';
    updateAttribute(view.stateLabel, 'class', 'primary status-label ' + tone);
    updateText(view.stateLabel, shown(mainStatus));
    const extras = [];
    if (mainStatus !== status) extras.push('Tråd ' + shown(status).toLocaleLowerCase('sv-SE'));
    if (outcome && mainStatus !== outcome && outcome !== 'unknown') extras.push('Tur ' + shown(outcome).toLocaleLowerCase('sv-SE'));
    updateVisible(view.stateDetails, extras.length > 0);
    updateText(view.stateDetails, extras.join(' · '));
    updateText(view.modelName, thread.model?.value?.model ?? 'Okänd modell');
    updateText(view.effort, thread.model?.value?.effort ?? 'Okänt effort');
    const ownTokens = thread.tokens?.evidence?.source === 'jsonl' ? thread.tokens : null;
    updateTokenLine(view.ownTokens, ownTokens, depth === 0);
    updateVisible(view.treeTokens.line, depth === 0);
    if (!depth) updateTokenLine(view.treeTokens, thread.treeTokens, true);
    updateText(view.runtime, durationLabel(thread, state.now));
    return view.row;
  }

  function createTokenLine(label) {
    const line = element('span', 'token-line');
    const caption = element('span', 'token-label');
    const amount = element('span', 'token-amount');
    const quantity = element('span');
    const marker = element('sup', 'token-partial');
    amount.append(quantity, marker);
    line.append(caption, amount);
    return { line, caption, quantity, marker, label };
  }

  function updateTokenLine(view, observation, showLabel) {
    const tokens = verifiedTokens(observation);
    const suffix = tokens ? count(tokens.total) + ' verifierade tokens' : 'Okänt antal tokens';
    const partial = observation?.value?.coverage === 'partial';
    const title = view.label + ' · ' + suffix + (partial ? ' · Partiell täckning' : '');
    updateAttribute(view.line, 'title', title);
    updateAttribute(view.line, 'aria-label', title);
    updateVisible(view.caption, showLabel);
    updateText(view.caption, showLabel ? view.label : '');
    updateText(view.quantity, tokens ? compactNumber.format(tokens.total) : '—');
    updateVisible(view.marker, partial);
    updateText(view.marker, partial ? '*' : '');
  }

  function visiblePath() {
    if (!state.selected || !state.tree) return;
    let entry = state.tree.entries.get(state.selected);
    const seen = new Set();
    while (entry?.parentId && !seen.has(entry.id)) {
      seen.add(entry.id);
      if (state.tree.branch.get(entry.id) === 4) completed.set(entry.parentId, true);
      expanded.set(entry.parentId, true);
      entry = state.tree.entries.get(entry.parentId);
    }
  }

  function preserveView(container, render) {
    const top = container.scrollTop;
    const left = container.scrollLeft;
    const active = document.activeElement;
    const focus = container.contains(active) && active.dataset.focus;
    render();
    if (focus && document.activeElement?.dataset.focus !== focus) {
      for (const node of container.querySelectorAll('[data-focus]')) {
        if (node.dataset.focus === focus) { node.focus({ preventScroll: true }); break; }
      }
    }
    if (container.scrollTop !== top) container.scrollTop = top;
    if (container.scrollLeft !== left) container.scrollLeft = left;
  }

  function renderSessions() {
    const tree = state.tree;
    preserveView(sessionScroll, () => {
      if (!tree?.roots.length) {
        reconcileChildren(sessions, [unavailable]);
        return;
      }
      const active = [];
      const recent = [];
      const other = [];
      const cutoff = state.now - state.snapshot.recentHours * 3_600_000;
      for (const thread of tree.roots) {
        const turn = thread.latestTurn?.value;
        if (tree.branch.get(thread.id) < 3) active.push(thread);
        else if (terminal.has(turn?.outcome) && Date.parse(turn.endedAt) >= cutoff) recent.push(thread);
        else other.push(thread);
      }
      const desired = [];
      if (active.length) desired.push(renderSection('Aktiva huvudsessioner', active.sort(byStart)));
      if (recent.length) desired.push(renderSection('Nyligen avslutade', recent.sort(byCompletion)));
      if (other.length) desired.push(renderSection('Övriga observerade sessioner', other.sort(byStart)));
      reconcileChildren(sessions, desired);
    });

    function renderSection(title, roots) {
      if (!sectionNodes.has(title)) sectionNodes.set(title, {
        section: element('section', 'session-section'), heading: element('h3', 'session-section-title'),
      });
      const { section, heading } = sectionNodes.get(title);
      updateText(heading, title + ' · ' + count(roots.length));
      const desired = [heading];
      for (const root of roots) {
        if (!entryNodes.has(root.id)) entryNodes.set(root.id, element('div', 'session-entry'));
        const entry = entryNodes.get(root.id);
        const rows = [];
        appendBranch(rows, root, 0, new Set());
        reconcileChildren(entry, rows);
        desired.push(entry);
      }
      reconcileChildren(section, desired);
      return section;
    }

    function appendBranch(target, thread, depth, ancestors) {
      if (ancestors.has(thread.id)) return;
      const children = tree.children.get(thread.id) ?? [];
      target.push(renderRow(thread, depth, children.length > 0));
      if (!children.length || !open(thread, depth === 0)) return;
      ancestors.add(thread.id);
      const current = children.filter(child => tree.branch.get(child.id) < 4);
      const previous = children.filter(child => tree.branch.get(child.id) === 4);
      for (const child of current) appendBranch(target, child, depth + 1, ancestors);
      if (previous.length) {
        const isOpen = completed.get(thread.id) ?? false;
        if (!groupNodes.has(thread.id)) {
          const toggle = button('history-button', undefined, 'completed-' + thread.id, 'completed', thread.id);
          const arrow = element('span');
          const summary = document.createTextNode('');
          toggle.append(arrow, summary);
          groupNodes.set(thread.id, { toggle, arrow, summary });
        }
        const { toggle, arrow, summary } = groupNodes.get(thread.id);
        updateAttribute(toggle, 'data-depth', String(Math.min(depth, 4)));
        updateText(arrow, isOpen ? '▾' : '▸');
        updateText(summary, 'Tidigare avslutade · ' + count(previous.length));
        updateAttribute(toggle, 'aria-expanded', String(isOpen));
        target.push(toggle);
        if (isOpen) for (const child of previous) appendBranch(target, child, depth + 1, ancestors);
      }
      ancestors.delete(thread.id);
    }
  }

  function renderDetails() {
    preserveView(detailScroll, () => {
      if (!state.selected) {
        details.replaceChildren(element('p', 'empty', 'Välj en session eller agent för att se detaljer.'));
        return;
      }
      const thread = state.tree?.entries.get(state.selected) ?? state.detail;
      const content = element('div', 'detail-content');
      const heading = element('div', 'detail-title');
      const close = button('close-details', '×', 'close-details', 'close', state.selected);
      close.setAttribute('aria-label', 'Stäng detaljer');
      heading.append(element('h3', null, thread ? displayName(thread) : 'Tråden finns inte i den aktuella lägesbilden'), close);
      content.append(heading);
      if (!thread) {
        details.replaceChildren(content);
        return;
      }
      const facts = element('dl');
      const turn = thread.latestTurn?.value;
      fact(facts, 'Projekt', thread.project ?? 'Okänt', thread.identityEvidence);
      if (thread.title?.value) {
        const label = thread.title.evidence?.source === 'sqlitePreview' ? 'Förhandsvisning' : 'Titel';
        fact(facts, label, thread.title.value, thread.title.evidence);
      }
      fact(facts, 'Arbetskatalog', thread.cwd ?? 'Okänd', thread.cwdEvidence ?? thread.identityEvidence);
      if (thread.agentPath) fact(facts, 'Agentväg', thread.agentPath, thread.identityEvidence);
      fact(facts, 'Roll', rootRole(thread), thread.identityEvidence);
      fact(facts, 'Trådstatus', shown(thread.threadStatus?.value), thread.threadStatus?.evidence);
      fact(facts, 'Aktivitet', shown(thread.activity?.value), thread.activity?.evidence);
      fact(facts, 'Senaste tur', shown(turn?.outcome), thread.latestTurn?.evidence);
      fact(facts, 'Livscykel', shown(thread.lifecycle?.value), thread.lifecycle?.evidence);
      fact(facts, 'Modell', thread.model?.value?.model ?? 'Okänd', thread.model?.evidence);
      fact(facts, 'Reasoning effort', thread.model?.value?.effort ?? 'Okänt', thread.model?.evidence);
      fact(facts, 'Tråden skapades', stamp(thread.createdAt), thread.identityEvidence);
      fact(facts, 'Turen startade', stamp(turn?.startedAt), thread.latestTurn?.evidence);
      if (turn?.endedAt) fact(facts, 'Turen slutade', stamp(turn.endedAt));
      fact(facts, 'Körtid', durationLabel(thread, state.now));
      fact(facts, 'Senaste aktivitet', stamp(thread.lastActivity?.value), thread.lastActivity?.evidence);
      if (thread.concurrency?.configuredLimit) {
        fact(facts, 'Konfigurerad gräns', count(thread.concurrency.configuredLimit.value), thread.concurrency.configuredLimit.evidence);
      }
      const ownTokens = thread.tokens?.evidence?.source === 'jsonl' ? thread.tokens : null;
      content.append(facts, renderTokens('Egen tokenförbrukning', ownTokens));
      if (!thread.parentId) content.append(renderTokens('Hela agentträdets tokenförbrukning', thread.treeTokens));
      content.append(renderTasks(state.detail?.tasks));
      if (state.detailError) content.append(element('p', 'details-note', 'Detaljerna kunde inte uppdateras.'));
      details.replaceChildren(content);
    });
  }

  function fact(list, title, value, evidence) {
    const row = element('div', 'fact');
    const data = element('dd', null, value);
    if (evidence) {
      const parts = [shown(evidence.source), shown(evidence.freshness)];
      if (evidence.eventAt ?? evidence.observedAt) parts.push(stamp(evidence.eventAt ?? evidence.observedAt));
      const note = element('span', 'evidence', parts.join(' · '));
      if (evidence.observedAt) note.title = 'Avläst ' + stamp(evidence.observedAt) + ' Stockholm';
      data.append(note);
    }
    row.append(element('dt', null, title), data);
    list.append(row);
  }

  function renderTokens(title, observation) {
    const section = element('section');
    section.append(element('h3', null, title));
    const tokens = verifiedTokens(observation);
    if (!tokens) {
      section.append(element('p', 'details-note', observation?.value?.coverage === 'partial'
        ? 'Partiell täckning. Inget verifierat totalvärde är tillgängligt.' : 'Tokenförbrukning är okänd.'));
      return section;
    }
    const list = element('dl');
    fact(list, 'Totalt', count(tokens.total), observation.evidence);
    if (tokens.responses != null) fact(list, 'Svar', count(tokens.responses));
    if (tokens.input != null) fact(list, 'Input', count(tokens.input));
    if (tokens.cachedInput != null) fact(list, 'Varav cachad', count(tokens.cachedInput));
    if (tokens.output != null) fact(list, 'Output', count(tokens.output));
    if (tokens.reasoning != null) fact(list, 'Varav reasoning', count(tokens.reasoning));
    fact(list, 'Täckning', tokens.coverage === 'partial' ? 'Partiell täckning' : 'Verifierad');
    section.append(list);
    return section;
  }

  function renderTasks(tasks) {
    const section = element('section');
    section.append(element('h3', null, 'Uppdrag'));
    if (!tasks?.length) {
      const message = state.snapshot.taskTextEnabled && !state.detail && !state.detailError ? 'Hämtar uppdrag …' :
        state.snapshot.taskTextEnabled ? 'Inga uppdrag kunde länkas till tråden.' : 'Uppdragstext är avstängd.';
      section.append(element('p', 'details-note', message));
      return section;
    }
    const list = element('ul', 'task-list');
    for (const task of tasks) {
      const item = element('li', 'task');
      item.append(element('p', 'task-title', shown(task.kind) + ' · ' + stamp(task.at)),
        element('p', 'evidence', [shown(task.evidence?.source), shown(task.evidence?.freshness)].join(' · ')));
      if (state.snapshot.taskTextEnabled && task.text) item.append(element('p', 'task-text', task.text));
      list.append(item);
    }
    section.append(list);
    return section;
  }

  function select(id) {
    state.selected = id;
    state.detail = null;
    state.detailError = false;
    state.detailRequested = Boolean(id);
    renderSessions();
    renderDetails();
    if (id && !state.inFlight && !document.hidden) void refresh(false);
  }

  sessions.addEventListener('click', event => {
    const control = event.target.closest('button[data-action]');
    if (!control || !state.tree) return;
    const { action, id } = control.dataset;
    if (action === 'expand') expanded.set(id, !open(state.tree.entries.get(id), false));
    else if (action === 'completed') completed.set(id, !completed.get(id));
    else if (action === 'select') { select(id); return; }
    renderSessions();
  });
  details.addEventListener('click', event => {
    if (event.target.closest('button[data-action="close"]')) {
      const previous = state.selected;
      select(null);
      [...sessions.querySelectorAll('button[data-action="select"]')]
        .find(node => node.dataset.id === previous)?.focus({ preventScroll: true });
    }
  });

  async function getJson(path, signal) {
    const response = await fetch(endpoint + path, {
      method: 'GET', cache: 'no-store', credentials: 'same-origin', headers: { Accept: 'application/json' }, signal,
    });
    if (!response.ok) throw new Error(String(response.status));
    return response.json();
  }

  async function refresh(pollLive = true) {
    if (state.inFlight || document.hidden) return;
    clearTimeout(state.timer);
    state.inFlight = true;
    const request = new AbortController();
    state.request = request;
    const timeout = setTimeout(() => request.abort('timeout'), 5000);
    try {
      if (pollLive) {
        let snapshot;
        try {
          snapshot = await getJson('/live', request.signal);
          if (snapshot.schemaVersion !== 1 || !Array.isArray(snapshot.threads) || !Array.isArray(snapshot.sessionIds))
            throw new Error('schema');
        } catch (error) {
          if (document.hidden) return;
          state.connected = false;
          if (error.message === '403') {
            state.snapshot = null;
            state.tree = null;
            state.detail = null;
            for (const views of [rowNodes, entryNodes, groupNodes, sectionNodes]) views.clear();
            renderDetails();
          }
          displayConnection(error.message === '403' ? 'Lokal åtkomst krävs' :
            error.message === '503' ? 'Väntar på telemetri' : 'Uppdatering pausad', 'waiting');
          if (state.snapshot) renderHeader(state.snapshot);
          else sessions.replaceChildren(element('p', 'empty', 'HomeOps har ingen tillgänglig lägesbild just nu.'));
          return;
        }
        const selectedWasVisible = rowNodes.get(state.selected)?.row.isConnected;
        const previousRevision = state.snapshot?.revision;
        state.snapshot = snapshot;
        state.tree = selectionTree(snapshot.threads, snapshot.sessionIds);
        for (const views of [rowNodes, entryNodes, groupNodes]) {
          for (const id of views.keys()) if (!state.tree.entries.has(id)) views.delete(id);
        }
        state.now = Date.parse(snapshot.generatedAt);
        if (!Number.isFinite(state.now)) state.now = Date.now();
        state.connected = true;
        if (selectedWasVisible || (previousRevision === undefined && state.selected)) visiblePath();
        renderHeader(snapshot);
        renderSessions();
        if (state.selected) {
          state.detailRequested ||= previousRevision !== snapshot.revision;
          if (!snapshot.taskTextEnabled) state.detail = null;
        }
        renderDetails();
      }

      if (state.detailRequested && state.snapshot && state.selected && !document.hidden) {
        const selected = state.selected;
        state.detailRequested = false;
        try {
          const detail = await getJson('/threads/' + encodeURIComponent(selected), request.signal);
          if (state.selected === selected && detail.id === selected) {
            state.detail = detail;
            state.detailError = false;
          }
        } catch (error) {
          if (state.selected === selected && !document.hidden) {
            if (error.message === '404' || error.message === '403') state.detail = null;
            state.detailError = true;
          }
        }
        if (!document.hidden) renderDetails();
      }
    } finally {
      clearTimeout(timeout);
      state.inFlight = false;
      state.request = null;
      if (!document.hidden) {
        state.timer = setTimeout(() => { void refresh(!state.detailRequested || !state.connected); },
          state.detailRequested && state.connected ? 0 : 2000);
      }
    }
  }

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      clearTimeout(state.timer);
      state.request?.abort('hidden');
      return;
    }
    void refresh();
  });
  void refresh();
}

if (typeof document !== 'undefined') start();
