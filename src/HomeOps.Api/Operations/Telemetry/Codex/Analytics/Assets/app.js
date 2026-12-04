import { createCapacityView } from './capacity.js';
import { createActivityView } from './activity.js';

(function analyticsPage() {
  const api = '/api/codex-telemetry/v1/analytics';
  const byId = id => document.getElementById(id);
  const form = byId('filters');
  const field = name => form.elements.namedItem(name);
  const number = new Intl.NumberFormat('sv-SE');
  const compact = new Intl.NumberFormat('sv-SE', { notation: 'compact', maximumFractionDigits: 1 });
  const decimal = new Intl.NumberFormat('sv-SE', { maximumFractionDigits: 1 });
  const creditNumber = new Intl.NumberFormat('sv-SE', { maximumFractionDigits: 2 });
  const order = new Intl.Collator('sv-SE', { numeric: true });
  const zone = 'Europe/Stockholm';
  const stamp = new Intl.DateTimeFormat('sv-SE', { timeZone: zone, dateStyle: 'short', timeStyle: 'short' });
  const inputParts = new Intl.DateTimeFormat('sv-SE', {
    timeZone: zone, year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit',
    second: '2-digit', fractionalSecondDigits: 3, hourCycle: 'h23',
  });
  const dimensions = ['project', 'relation', 'model', 'effort', 'speed', 'role', 'root', 'session'];
  const metrics = {
    total: 'Totala tokens', input: 'Input', uncachedInput: 'Okachad input', cachedInput: 'Cachad input',
    output: 'Output', reasoning: 'Reasoning', responses: 'Verifierade modellsvar', estimatedCredits: 'Uppskattade credits',
  };
  const labels = {
    project: 'Projekt', relation: 'Trådtyp', model: 'Modell', effort: 'Reasoning effort', role: 'Agentroll',
    root: 'Huvudsession', subagent: 'Subagent', fork: 'Sidokonversation', unknown: 'Okänd',
    complete: 'Fullständig', partial: 'Partiell', caughtUp: 'I fas', scanning: 'Inventerar', importing: 'Importerar',
    unavailable: 'Otillgänglig', hour: 'Timme', day: 'Dag', week: 'Vecka', month: 'Månad',
    speed: 'Hastighetsläge', standard: 'Standard', fast: 'Fast', ultrafast: 'Ultrafast', flex: 'Flex', unsupported: 'Övrigt',
  };
  const reasons = {
    afterLastObservation: 'Perioden sträcker sig efter senaste observationen',
    beforeAvailableHistory: 'Perioden börjar före tillgänglig lokal historik',
    beforeRetention: 'Perioden börjar före sparad historik',
    archiveDayBoundary: 'Dagsaggregat kan bara visas för hela UTC-dygn',
    importPending: 'Loggar återstår att läsa',
    inventoryPending: 'Inventeringen pågår',
    inventoryUnavailable: 'Delar av loggkatalogen är otillgängliga',
    inventoryLimit: 'Inventeringen nådde filgränsen',
    rolloutGap: 'Minst en logg har ofullständigt underlag',
    fileUnavailable: 'Minst en verifierad logg kunde inte öppnas',
    missingRollout: 'En tidigare upptäckt logg saknas',
    conflictingResponseId: 'Motstridiga poster för samma svar',
    sealedDayNeedsRebuild: 'Ett äldre UTC-dygn behöver byggas om',
    codexHomeMissing: 'Codex katalog saknas',
    rolloutRootsMissing: 'Inga loggkataloger kunde hittas',
  };
  const state = { view: 'usage', result: null, request: null, query: null, cursor: null, sessionRequest: 0, detailRequest: 0, importer: null, updatingImport: false };
  const capacityView = createCapacityView(byId('capacity-content'), { node, table, time, format });
  const activityView = createActivityView(byId('activity-content'), { node, table, button, time, format, formatCredit, display, get });

  function node(tag, value, className) {
    const item = document.createElement(tag);
    if (value !== undefined) item.textContent = value;
    if (className) item.className = className;
    return item;
  }

  function button(text, onClick) {
    const item = node('button', text);
    item.type = 'button';
    item.addEventListener('click', onClick);
    return item;
  }

  function display(value) {
    return Object.hasOwn(labels, value) ? labels[value] : value ?? 'Okänd';
  }

  function format(value) {
    return value == null ? '—' : number.format(value);
  }

  function formatCredit(value) {
    if (value == null) return '—';
    if (Math.abs(value) > 0 && Math.abs(value) < .01) return value < 0 ? '−<0,01' : '<0,01';
    return creditNumber.format(value);
  }

  function formatMetric(value, metric) {
    return metric === 'estimatedCredits' ? formatCredit(value) : format(value);
  }

  function creditCoverage(totals) {
    if (!totals || totals.responses === 0) return 'Inga svar att prissätta';
    const coverage = `${format(totals.ratedResponses)} av ${format(totals.responses)} svar prissatta`;
    return totals.assumedSpeedResponses > 0
      ? `${coverage} · Standard antaget för ${format(totals.assumedSpeedResponses)} svar` : coverage;
  }

  function metricCell(value, metric, totals) {
    const cell = node('td', formatMetric(value, metric), 'num');
    if (metric === 'estimatedCredits' && totals) cell.title = creditCoverage(totals);
    return cell;
  }

  function time(value) {
    return value == null ? '—' : stamp.format(new Date(value));
  }

  function localInput(value) {
    const p = Object.fromEntries(inputParts.formatToParts(new Date(value)).map(part => [part.type, part.value]));
    return `${p.year}-${p.month}-${p.day}T${p.hour}:${p.minute}:${p.second}.${p.fractionalSecond}`;
  }

  function utcInput(value) {
    if (!value) return null;
    const guessUtc = Date.parse(value + 'Z');
    if (!Number.isFinite(guessUtc)) return null;
    let utc = guessUtc;
    for (let attempt = 0; attempt < 3; attempt++) {
      const shown = Date.parse(localInput(utc) + 'Z');
      if (shown === guessUtc) return new Date(utc).toISOString();
      utc += guessUtc - shown;
    }
    return null;
  }

  function describeReasons(codes) {
    return codes.map(code => reasons[code] ?? 'En del av källunderlaget är osäkert').join(' · ');
  }

  async function get(path, options) {
    const response = await fetch(api + path, { cache: 'no-store', credentials: 'same-origin', ...options });
    if (!response.ok) throw new Error(String(response.status));
    const data = await response.json();
    if (data.schemaVersion !== 1) throw new Error('schema');
    return data;
  }

  function setError(message) {
    byId('error').textContent = message;
    byId('error').hidden = !message;
  }

  function choosePeriod(days, end = Date.now()) {
    field('from').value = localInput(end - days * 86_400_000);
    field('to').value = localInput(end);
  }

  function syncCompare() {
    const enabled = state.view !== 'capacity' && field('compare').checked;
    byId('comparison-fields').hidden = !enabled;
    for (const name of ['compareFrom', 'compareTo']) {
      field(name).disabled = !enabled;
      field(name).required = enabled;
    }
  }

  function previousPeriod() {
    const from = utcInput(field('from').value);
    const to = utcInput(field('to').value);
    if (!from || !to || from >= to) return;
    field('compareFrom').value = localInput(2 * Date.parse(from) - Date.parse(to));
    field('compareTo').value = localInput(from);
  }

  function makeQuery() {
    const query = new URLSearchParams();
    for (const name of ['from', 'to']) {
      const value = utcInput(field(name).value);
      if (!value) throw new Error('Välj en giltig tid i Stockholm.');
      query.set(name, value);
    }
    if (field('compare').checked) {
      const start = utcInput(field('compareFrom').value);
      const end = utcInput(field('compareTo').value);
      if (start && end && start < end) {
        query.set('compareFrom', start);
        query.set('compareTo', end);
      } else if (state.view !== 'capacity') throw new Error('Jämförelseperioden måste sluta efter att den börjar.');
    }
    if (query.get('from') >= query.get('to'))
      throw new Error('Varje period måste sluta efter att den börjar.');
    for (const name of ['metric', 'bucket', ...dimensions]) {
      const value = field(name).value;
      if (value) query.set(name, value);
    }
    if (state.view !== 'usage') query.set('view', state.view);
    return query;
  }

  function renderImport(importer) {
    state.importer = importer;
    const progress = byId('progress');
    progress.max = importer.bytesDiscovered || 1;
    progress.value = Math.min(progress.max, importer.bytesProcessed);
    const mib = value => decimal.format(value / 1_048_576) + ' MiB';
    byId('import-progress').textContent = [
      importer.paused ? 'Pausad' : display(importer.state),
      `${format(importer.filesCaughtUp)} av ${format(importer.filesDiscovered)} filer`,
      `${mib(importer.bytesProcessed)} av ${mib(importer.bytesDiscovered)}`,
      `Databas ${mib(importer.databaseBytes)}`,
    ].join(' · ');
    byId('history-range').textContent = importer.earliestAt
      ? `Observerade svar ${time(importer.earliestAt)} – ${time(importer.latestAt)}` : 'Inga verifierade svar importerade';
    byId('status').textContent = importer.observedAt ? `Lokal logginventering ${time(importer.observedAt)}` : 'Inväntar lokal logginventering';
    const reason = byId('import-reasons');
    reason.textContent = describeReasons(importer.reasons);
    reason.hidden = !reason.textContent;
    byId('pause').textContent = importer.paused ? 'Återuppta import' : 'Pausa import';
    byId('pause').disabled = state.updatingImport;
  }

  async function refreshImport() {
    if (document.hidden || state.updatingImport) return;
    try {
      const importer = (await get('/coverage')).import;
      const newInventory = importer.observedAt !== state.importer?.observedAt;
      renderImport(importer);
      if (newInventory) {
        const filters = await get('/filters').catch(() => null);
        if (filters) updateFilters(filters.values);
      }
    } catch {
      byId('status').textContent = 'Importstatus otillgänglig';
    }
  }

  async function toggleImport() {
    if (!state.importer || state.updatingImport) return;
    state.updatingImport = true;
    byId('pause').disabled = true;
    try {
      const updated = await get('/import', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-HomeOps-Codex-Analytics': '1' },
        body: JSON.stringify({ paused: !state.importer.paused }),
      });
      renderImport(updated.import);
    } catch {
      setError('Det gick inte att ändra historikimporten.');
    } finally {
      state.updatingImport = false;
      byId('pause').disabled = false;
    }
  }

  function metricValue(period, metric) {
    if (!period || period.coverage.status === 'unknown') return null;
    return period.totals[metric] ?? (period.coverage.status === 'complete' && period.totals.responses === 0 ? 0 : null);
  }

  function badge(period, title) {
    const item = node('div', undefined, 'period');
    item.append(node('h3', title), node('p', `${time(period.range.from)} – ${time(period.range.to)}`),
      node('p', `${display(period.coverage.status)} täckning · Lokala Codex-loggar`, 'muted'));
    if (period.coverage.reasons.length)
      item.append(node('p', describeReasons(period.coverage.reasons), 'muted'));
    return item;
  }

  function renderSummary(data) {
    const periods = node('div', undefined, 'periods');
    periods.append(badge(data.primary, 'Vald period'));
    if (data.comparison) periods.append(badge(data.comparison, 'Jämförelseperiod'));
    const output = byId('summary');
    output.replaceChildren(periods);
    for (const [metric, label] of Object.entries(metrics)) {
      const tile = node('div', undefined, metric === data.metric ? 'metric chosen' : 'metric');
      const current = metricValue(data.primary, metric);
      const previous = metricValue(data.comparison, metric);
      tile.append(node('span', label), node('strong', formatMetric(current, metric)));
      const weighted = metric === 'estimatedCredits';
      if (weighted) tile.append(node('small', creditCoverage(data.primary.totals)));
      if (data.comparison) {
        const comparable = [data.primary, data.comparison].every(period =>
          period.coverage.status === 'complete' && (!weighted || period.totals.ratedResponses === period.totals.responses));
        const delta = comparable && current != null && previous != null ? current - previous : null;
        const days = period => (Date.parse(period.range.to) - Date.parse(period.range.from)) / 86_400_000;
        tile.append(node('small', `Jämförelse ${formatMetric(previous, metric)}`));
        if (weighted) tile.append(node('small', creditCoverage(data.comparison.totals)));
        if (delta !== null) {
          const difference = formatMetric(delta, metric);
          const perDay = weighted ? formatCredit : decimal.format;
          tile.append(node('small', `${weighted ? 'Uppskattad skillnad' : 'Skillnad'} ${delta >= .01 ? '+' : ''}${difference}`),
            node('small', `${perDay(current / days(data.primary))} mot ${perDay(previous / days(data.comparison))} per dygn`));
        }
      }
      output.append(tile);
    }
  }

  function renderRateCard(data) {
    const host = byId('credit-method');
    host.hidden = data.metric !== 'estimatedCredits';
    if (host.hidden) return;
    const card = data.rateCard;
    const heading = node('h2', 'Prislista och beräkning');
    const explanation = node('p', 'Uppskattningen använder publicerade priser för köpta Codex-credits. Okachad input, cachad input och output viktas var för sig. Reasoning ingår i output. Faktisk debitering och kontots kvot är separata mått.', 'muted');
    host.replaceChildren(heading, explanation);
    if (!card) {
      host.append(node('p', 'Prislisteinformation saknas.', 'muted'));
      return;
    }
    const metadata = node('p', `Version ${card.version} · verifierad ${card.verifiedOn}`, 'muted');
    if (card.sourceUrl && /^https:\/\/(?:[a-z]+\.)?(?:chatgpt\.com|openai\.com)\//i.test(card.sourceUrl)) {
      const source = node('a', 'OpenAI:s Codex-priser');
      source.href = card.sourceUrl;
      source.rel = 'noreferrer';
      metadata.append(' · ', source);
    }
    const detail = node('details');
    detail.append(node('summary', 'Visa giltighet och credits per miljon token'));
    const wrap = node('div', undefined, 'table-wrap');
    const { output, tbody } = table(['Modell', 'Hastighet', 'Från (UTC)', 'Till (UTC)', 'Okachad input', 'Cachad input', 'Output']);
    const validity = value => value ? value.replace('T', ' ').replace(/(?:\+00:00|Z)$/, '').replace(/ 00:00:00$/, '') : 'Tills vidare';
    for (const rate of card.rates ?? []) {
      const row = node('tr');
      row.append(node('td', rate.model), node('td', display(rate.speed)), node('td', validity(rate.from)), node('td', validity(rate.to)),
        ...[rate.input, rate.cachedInput, rate.output].map(value => metricCell(value, 'estimatedCredits')));
      tbody.append(row);
    }
    wrap.append(output);
    detail.append(wrap);
    host.append(metadata, detail);
  }

  function bucketStart(point, bucket) {
    const date = new Date(point);
    date.setUTCMinutes(0, 0, 0);
    if (bucket !== 'hour') date.setUTCHours(0);
    if (bucket === 'month') date.setUTCDate(1);
    if (bucket === 'week') date.setUTCDate(date.getUTCDate() - ((date.getUTCDay() + 6) % 7));
    return date;
  }

  function bucketSteps(period, metric) {
    if (!period) return [];
    const { bucket, range, coverage } = period;
    const indexed = new Map(period.series.map(point => [point.key, point.totals]));
    const slots = [];
    const start = bucketStart(range.from, bucket);
    const end = Date.parse(range.to);
    for (const step = start; step < end && slots.length < 370;) {
      const iso = step.toISOString();
      const key = bucket === 'hour' ? iso.replace('.000Z', 'Z') : iso.slice(0, 10);
      const totals = indexed.get(key);
      const value = totals ? totals[metric] ?? null : coverage.status === 'complete' ? 0 : null;
      slots.push({ key, value, totals });
      if (bucket === 'hour') step.setUTCHours(step.getUTCHours() + 1);
      else if (bucket === 'month') step.setUTCMonth(step.getUTCMonth() + 1);
      else step.setUTCDate(step.getUTCDate() + (bucket === 'week' ? 7 : 1));
    }
    return slots;
  }

  function table(titles) {
    const output = node('table');
    const header = node('tr');
    for (const title of titles) {
      const th = node('th', title);
      th.scope = 'col';
      header.append(th);
    }
    const thead = node('thead');
    thead.append(header);
    const tbody = node('tbody');
    output.append(thead, tbody);
    return { output, tbody };
  }

  function timeline(data, includeTable) {
    const a = bucketSteps(data.primary, data.metric);
    const b = bucketSteps(data.comparison, data.metric);
    const count = Math.max(a.length, b.length);
    const bucket = data.primary.bucket;
    const slotLabel = slot => slot ? bucket === 'hour' ? time(slot.key) : slot.key : '—';
    if (includeTable) {
      byId('resolution').textContent = display(bucket) + (bucket === 'hour' ? ' · Stockholm i tabellen' : ' · UTC');
      byId('legend').replaceChildren(node('span', 'Vald period'));
      if (data.comparison) byId('legend').append(node('span', 'Jämförelseperiod'));
      byId('chart-note').textContent = data.comparison
        ? 'Staplarna visas parvis från respektive periods start. Tomma stapelplatser kan bero på en kortare period eller en datalucka.'
        : 'Datapunkter med okänt underlag lämnas tomma.';
      const { output, tbody } = table(data.comparison
        ? ['Vald tid', metrics[data.metric], 'Jämförelsetid', metrics[data.metric]] : ['Tid', metrics[data.metric]]);
      for (let index = 0; index < count; index++) {
        const row = node('tr');
        row.append(node('td', slotLabel(a[index])), metricCell(a[index]?.value, data.metric, a[index]?.totals));
        if (data.comparison) row.append(node('td', slotLabel(b[index])), metricCell(b[index]?.value, data.metric, b[index]?.totals));
        tbody.append(row);
      }
      byId('time-table').replaceChildren(output);
    }
    const canvas = byId('timeline');
    const width = canvas.clientWidth;
    const height = canvas.clientHeight;
    if (!width || !height) return;
    const scale = Math.min(2, window.devicePixelRatio || 1);
    canvas.width = width * scale;
    canvas.height = height * scale;
    const drawing = canvas.getContext('2d');
    drawing.scale(scale, scale);
    const left = 51;
    const top = 14;
    const bottom = height - 31;
    const plotWidth = width - left - 12;
    const stepWidth = plotWidth / Math.max(1, count);
    const highest = Math.max(1, ...a.map(slot => slot.value ?? 0), ...b.map(slot => slot.value ?? 0));
    drawing.font = '12px system-ui, sans-serif';
    drawing.textAlign = 'right';
    drawing.fillStyle = '#a6b6ca';
    drawing.strokeStyle = '#35465b';
    for (let index = 0; index <= 4; index++) {
      const y = bottom - (bottom - top) * index / 4;
      drawing.beginPath();
      drawing.moveTo(left, y);
      drawing.lineTo(width - 12, y);
      drawing.stroke();
      drawing.fillText(compact.format(highest * index / 4), left - 7, y + 4);
    }
    const barWidth = Math.min(19, stepWidth * (data.comparison ? .37 : .68));
    for (const [series, fill, offset] of [
      [a, '#76c9fa', data.comparison ? -barWidth : -barWidth / 2], [b, '#c3a3f6', 0],
    ]) {
      drawing.fillStyle = fill;
      series.forEach((slot, index) => {
        if (slot.value == null) return;
        const barHeight = (bottom - top) * slot.value / highest;
        drawing.fillRect(left + stepWidth * (index + .5) + offset, bottom - Math.max(barHeight, 1),
          Math.max(.5, barWidth - .3), Math.max(barHeight, 1));
      });
    }
    drawing.fillStyle = '#a6b6ca';
    drawing.textAlign = 'left';
    drawing.fillText(data.comparison ? 'Periodstart' : slotLabel(a[0]), left, height - 8);
    drawing.textAlign = 'right';
    drawing.fillText(data.comparison ? 'Periodslut' : slotLabel(a.at(-1)), width - 12, height - 8);
  }

  function renderDistributions(data) {
    const container = byId('distributions');
    container.replaceChildren();
    for (const [dimension, points] of Object.entries(data.primary.groups)) {
      const panel = node('section', undefined, 'panel');
      panel.append(node('h2', display(dimension)));
      const previous = new Map((data.comparison?.groups[dimension] ?? []).map(point => [point.key, point.totals]));
      const current = new Map(points.map(point => [point.key, point.totals]));
      const value = totals => totals?.[data.metric] ?? 0;
      const keys = [...new Set([...current.keys(), ...previous.keys()])];
      keys.sort((x, y) => Math.max(value(current.get(y)), value(previous.get(y))) -
        Math.max(value(current.get(x)), value(previous.get(x))) || order.compare(display(x), display(y)) ||
        (x < y ? -1 : x > y ? 1 : 0));
      if (!keys.length) panel.append(node('p', 'Inga verifierade poster i urvalet.', 'muted'));
      const chart = node('ul', undefined, 'breakdown');
      const remainder = node('ul', undefined, 'breakdown');
      const max = Math.max(1, ...Array.from(current.values(), value), ...Array.from(previous.values(), value));
      keys.forEach((key, index) => {
        const row = node('li');
        const text = node('div', undefined, 'row');
        const primary = current.get(key);
        const comparison = previous.get(key);
        // API returns the leading groups of each period; absence need not be zero.
        const groupValue = (totals, period) => totals ? totals[data.metric] ?? null :
          period?.coverage.status === 'complete' && (period.groups[dimension]?.length ?? 0) < 40 ? 0 : null;
        const a = groupValue(primary, data.primary);
        const b = groupValue(comparison, data.comparison);
        const fmt = amount => formatMetric(amount, data.metric);
        const amounts = node('span', data.comparison ? `${fmt(a)} / ${fmt(b)}` : fmt(a), 'values');
        if (data.metric === 'estimatedCredits')
          amounts.title = [primary, comparison].filter(Boolean).map(creditCoverage).join(' / ');
        text.append(node('span', display(key)), amounts);
        row.append(text);
        for (const [amount, css, name] of [[a, 'first', 'Vald period'], [b, 'second', 'Jämförelseperiod']]) {
          if (amount === null) continue;
          const bar = node('progress', undefined, css);
          bar.max = max;
          bar.value = amount;
          bar.setAttribute('aria-label', `${display(key)}, ${name}: ${fmt(amount)}`);
          row.append(bar);
        }
        (index < 8 ? chart : remainder).append(row);
      });
      panel.append(chart);
      if (remainder.childElementCount > 0) {
        const more = node('details');
        more.append(node('summary', `Visa ${format(remainder.childElementCount)} till`), remainder);
        panel.append(more);
      }
      container.append(panel);
    }
  }

  function sessionQuery() {
    const query = new URLSearchParams(state.query);
    if (byId('session-period').value === 'comparison' && query.has('compareFrom')) {
      query.set('from', query.get('compareFrom'));
      query.set('to', query.get('compareTo'));
    }
    query.delete('compareFrom');
    query.delete('compareTo');
    return query;
  }

  function useFilter(name, value) {
    field(name).value = value;
    form.requestSubmit();
  }

  function clearDetail() {
    state.detailRequest++;
    const details = byId('session-details');
    details.replaceChildren();
    details.hidden = true;
  }

  async function showSession(row) {
    const ticket = ++state.detailRequest;
    const details = byId('session-details');
    details.hidden = false;
    details.replaceChildren(node('p', 'Hämtar sessionsdetaljer …'));
    try {
      const data = await get('/sessions/' + encodeURIComponent(row.id) + '?' + sessionQuery());
      if (ticket !== state.detailRequest) return;
      const title = node('h3', `${display(data.session.relation)} · ${display(data.session.project)}`);
      const subheading = node('p', `${data.session.id} · ${time(data.session.createdAt)} · ${display(data.session.role)}`, 'muted');
      const facts = node('p', `${format(data.session.totals.responses)} verifierade modellsvar · ${format(data.session.totals.total)} tokens`);
      const observed = ['model', 'effort'].map(dimension => {
        const values = data.usage.groups[dimension].map(group => display(group.key));
        return display(dimension) + ' · ' + (values.length ? values.join(', ') : '—');
      });
      const filters = node('div', undefined, 'buttons');
      const filterTree = button('Filtrera på agentträd', () => {
        field('session').value = '';
        useFilter('root', data.session.rootId);
      });
      filters.append(filterTree, button('Filtrera på session', () => useFilter('session', data.session.id)), button('Stäng', clearDetail));
      filters.append(button('Visa aktivitet för agentträdet', () => {
        activityView.selectRoot(data.session.rootId, byId('session-period').value);
        selectView('activity');
        form.requestSubmit();
      }));
      if (data.monitorUrl) {
        const link = node('a', 'Öppna i Agent Monitor');
        link.href = data.monitorUrl;
        filters.append(link);
      }
      details.replaceChildren(title, subheading, facts, node('p', observed.join(' / '), 'muted'));
      if (state.result.metric === 'estimatedCredits')
        details.append(node('p', `${formatCredit(data.session.totals.estimatedCredits)} uppskattade credits · ${creditCoverage(data.session.totals)}`, 'muted'));
      details.append(filters);
      details.scrollIntoView({ block: 'nearest' });
    } catch {
      if (ticket === state.detailRequest) details.replaceChildren(node('p', 'Sessionsdetaljen är otillgänglig.'));
    }
  }

  async function loadSessions(append = false) {
    const ticket = ++state.sessionRequest;
    const more = byId('load-more');
    const host = byId('sessions');
    const query = sessionQuery();
    if (append && state.cursor) query.set('cursor', state.cursor);
    else {
      clearDetail();
      host.replaceChildren(node('p', 'Hämtar sessioner …', 'muted'));
      more.hidden = true;
    }
    more.disabled = true;
    try {
      const data = await get('/sessions?' + query);
      if (ticket !== state.sessionRequest) return;
      if (!data.rows.length && !append) {
        host.replaceChildren(node('p', 'Inga verifierade modellsvar i urvalet.', 'muted'));
      } else {
        const metric = state.result.metric;
        let tbody = host.querySelector('tbody');
        if (!append || !tbody) {
          const extraColumn = metric === 'responses' ? 'Start' : 'Verifierade modellsvar';
          const result = table(['Projekt', 'Typ', 'Agentroll', 'Senaste svar', metrics[metric], extraColumn, 'Session']);
          tbody = result.tbody;
          host.replaceChildren(result.output);
        }
        for (const row of data.rows) {
          const item = node('tr');
          item.append(node('td', display(row.project)), node('td', display(row.relation)), node('td', display(row.role)),
            node('td', time(row.lastResponseAt)), metricCell(row.totals[metric], metric, row.totals),
            metric === 'responses' ? node('td', time(row.createdAt)) : node('td', format(row.totals.responses), 'num'));
          const actions = node('td');
          const detail = button('Öppna ' + row.id.slice(0, 8), () => void showSession(row));
          detail.setAttribute('aria-label', 'Öppna session ' + row.id);
          actions.append(detail);
          item.append(actions);
          tbody.append(item);
        }
      }
      state.cursor = data.nextCursor;
      more.hidden = !state.cursor;
    } catch {
      if (ticket === state.sessionRequest && !append) host.replaceChildren(node('p', 'Sessionerna är otillgängliga.'));
      if (ticket === state.sessionRequest && append) setError('Det gick inte att hämta fler sessioner.');
    } finally {
      if (ticket === state.sessionRequest) more.disabled = false;
    }
  }

  async function refreshAnalysis() {
    let query;
    try {
      query = makeQuery();
    } catch (error) {
      setError(error.message);
      return;
    }
    setError('');
    state.request?.abort();
    const request = new AbortController();
    state.request = request;
    const showCapacity = state.view === 'capacity';
    const showActivity = state.view === 'activity';
    const view = byId(showActivity ? 'activity-results' : showCapacity ? 'capacity-results' : 'results');
    view.setAttribute('aria-busy', 'true');
    try {
      if (showCapacity) {
        const range = new URLSearchParams({ from: query.get('from'), to: query.get('to') });
        capacityView.loading();
        const data = await get('/capacity?' + range, { signal: request.signal });
        if (state.request !== request) return;
        capacityView.render(data);
        window.history.replaceState(null, '', '?' + query);
        return;
      }
      if (showActivity) {
        const activityQuery = new URLSearchParams();
        for (const name of ['from', 'to', 'compareFrom', 'compareTo', 'project'])
          if (query.has(name)) activityQuery.set(name, query.get(name));
        activityView.loading();
        const data = await get('/activity?' + activityQuery, { signal: request.signal });
        if (state.request !== request) return;
        activityView.render(data);
        window.history.replaceState(null, '', '?' + query);
        return;
      }
      const data = await get('/usage?' + query, { signal: request.signal });
      if (state.request !== request) return;
      state.result = data;
      state.query = query;
      window.history.replaceState(null, '', '?' + query);
      byId('results').hidden = false;
      byId('session-period-label').hidden = !data.comparison;
      if (!data.comparison) byId('session-period').value = 'primary';
      renderSummary(data);
      renderRateCard(data);
      timeline(data, true);
      renderDistributions(data);
      void loadSessions();
    } catch (error) {
      if (!request.signal.aborted) {
        if (showCapacity) capacityView.unavailable();
        if (showActivity) activityView.unavailable();
        setError(error.message === '400' ? 'Kontrollera perioderna. Analysen stöder upp till två års historik.' :
          showCapacity ? 'Kvothistoriken är otillgänglig just nu.' : showActivity ? 'Aktivitetshistoriken är otillgänglig just nu.' :
            'Analysen är otillgänglig just nu.');
      }
    } finally {
      if (state.request === request) view.removeAttribute('aria-busy');
    }
  }

  function selectView(view) {
    state.request?.abort();
    state.view = view;
    form.dataset.view = view;
    const showCapacity = view === 'capacity';
    const showUsage = view === 'usage';
    const showActivity = view === 'activity';
    if (!showActivity) activityView.deactivate();
    byId('usage-view').setAttribute('aria-pressed', String(showUsage));
    byId('capacity-view').setAttribute('aria-pressed', String(showCapacity));
    byId('activity-view').setAttribute('aria-pressed', String(showActivity));
    byId('usage-controls').hidden = showCapacity;
    byId('usage-metrics').hidden = !showUsage;
    for (const control of document.querySelectorAll('[data-usage-only]')) {
      control.hidden = !showUsage;
      control.firstElementChild.disabled = !showUsage;
    }
    byId('clear-filters').hidden = showCapacity;
    byId('history-import').hidden = showCapacity;
    byId('results').hidden = !showUsage || !state.result;
    byId('results').removeAttribute('aria-busy');
    byId('capacity-results').hidden = !showCapacity;
    byId('capacity-results').removeAttribute('aria-busy');
    byId('activity-results').hidden = !showActivity;
    byId('activity-results').removeAttribute('aria-busy');
    byId('show-analysis').textContent = showCapacity ? 'Visa kvothistorik' : showActivity ? 'Visa agentaktivitet' : 'Visa analys';
    syncCompare();
  }

  function updateFilters(values, saved = new URLSearchParams()) {
    for (const name of dimensions) {
      if (name === 'root' || name === 'session') continue;
      const select = field(name);
      const selected = saved.get(name) || select.value;
      const options = new Set(values[name] ?? []);
      if (selected) options.add(selected);
      select.replaceChildren(select.options[0], ...[...options].map(value => new Option(display(value), value)));
      select.value = selected;
    }
  }

  async function initialize() {
    const saved = new URLSearchParams(window.location.search);
    const [status, filters] = await Promise.allSettled([get('/coverage'), get('/filters')]);
    if (status.status === 'fulfilled') renderImport(status.value.import);
    choosePeriod(7, status.value?.import?.observedAt ? Date.parse(status.value.import.observedAt) : Date.now());
    updateFilters(filters.value?.values ?? {}, saved);
    for (const name of ['from', 'to', 'compareFrom', 'compareTo']) {
      const parsed = Date.parse(saved.get(name));
      if (Number.isFinite(parsed)) field(name).value = localInput(parsed);
    }
    for (const name of ['metric', 'bucket', ...dimensions])
      if (saved.has(name)) field(name).value = saved.get(name);
    field('compare').checked = saved.has('compareFrom') && saved.has('compareTo');
    const savedView = saved.get('view');
    selectView(savedView === 'capacity' || savedView === 'activity' ? savedView : 'usage');
    await refreshAnalysis();
  }

  form.addEventListener('submit', event => { event.preventDefault(); void refreshAnalysis(); });
  for (const [view, id] of [['usage', 'usage-view'], ['capacity', 'capacity-view'], ['activity', 'activity-view']])
    byId(id).addEventListener('click', () => {
      if (state.view === view) return;
      selectView(view);
      form.requestSubmit();
    });
  field('metric').addEventListener('change', () => form.requestSubmit());
  field('compare').addEventListener('change', () => {
    syncCompare();
    if (field('compare').checked) previousPeriod();
  });
  for (const preset of document.querySelectorAll('[data-days]'))
    preset.addEventListener('click', () => {
      const observed = state.importer?.observedAt;
      choosePeriod(Number(preset.dataset.days), observed ? Date.parse(observed) : Date.now());
      if (state.view !== 'capacity' && field('compare').checked) previousPeriod();
      form.requestSubmit();
    });
  byId('previous-period').addEventListener('click', previousPeriod);
  byId('clear-filters').addEventListener('click', () => {
    for (const name of state.view === 'activity' ? ['project'] : dimensions) field(name).value = '';
    form.requestSubmit();
  });
  byId('load-more').addEventListener('click', () => void loadSessions(true));
  byId('session-period').addEventListener('change', () => void loadSessions());
  byId('pause').addEventListener('click', () => void toggleImport());
  new ResizeObserver(() => { if (state.result) timeline(state.result, false); }).observe(byId('timeline'));
  window.setInterval(() => void refreshImport(), 8000);
  void initialize();
})();
