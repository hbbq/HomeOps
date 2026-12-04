const decimal = new Intl.NumberFormat('sv-SE', { maximumFractionDigits: 1 });
const precision = new Intl.NumberFormat('sv-SE', { maximumFractionDigits: 2 });
const sources = {
  homeOps: 'HomeOps', homeOpsHistory: 'HomeOps historik', appServer: 'HomeOps · App Server',
  live: 'HomeOps · App Server', agentController: 'AgentController',
};
const status = {
  observed: 'Observerad', complete: 'Fullständig', partial: 'Partiell', unknown: 'Okänd', ready: 'Tillgänglig',
  available: 'Tillgänglig', unavailable: 'Otillgänglig', pending: 'Väntar på import',
  importing: 'Importerar', imported: 'Importerad', caughtUp: 'I fas',
};
const resetTypes = { ordinary: 'Ordinarie', manual: 'Manuell', global: 'Global', unknown: 'Okänd' };
const transitionTypes = {
  reset: 'Reset observerad', periodChanged: 'Kvotperiod ändrad', windowChange: 'Kvotfönster ändrat',
  definitionChange: 'Bucket-definition ändrad', decrease: 'Användning minskade',
};
const explanations = {
  noSamples: 'Inga kvotobservationer i urvalet.',
  noRecentLiveSample: 'En färsk observation från kontot behövs för en prognos.',
  nextResetUnknown: 'Leverantörens uppgift om nästa reset saknas.',
  insufficientRateHistory: 'För få jämförbara observationer för att uppskatta takten.',
  inventoryPending: 'Källhistoriken håller på att läsas in.',
  sourceUnavailable: 'Minst en källa var otillgänglig.',
  missingSource: 'Källhistorik saknas.',
  partialSource: 'Minst en källa har partiell täckning.',
  noCoverage: 'Täckningen för vald period är okänd.',
  unspecifiedAccount: 'Kontots identitet saknas i källan.',
  pointLimit: 'Diagrammet visar ett urval av observationerna.',
  windowDurationUnknown: 'Fönsterlängden är okänd för en del äldre observationer.',
  accountScopeUnknown: 'Kontokopplingen är okänd för en del observationer.',
  noObservations: 'Inga kvotobservationer i urvalet.',
  homeOpsHistoryPending: 'HomeOps-historiken läses in.',
  homeOpsHistoryMissing: 'HomeOps-historiken saknas.',
  homeOpsHistoryLimit: 'Bara en del av HomeOps-historiken kunde läsas in.',
  homeOpsHistoryUnavailable: 'HomeOps-historiken är otillgänglig.',
  agentControllerHistoryPending: 'AgentController-historiken läses in.',
  agentControllerHistoryMissing: 'AgentController-historiken saknas.',
  agentControllerHistoryPartial: 'AgentController-historiken är delvis importerad.',
  agentControllerHistoryUnavailable: 'AgentController-historiken är otillgänglig.',
  scheduledBoundary: 'Tidsspannet överlappar uppgiven ordinarie reset',
  scheduleAndUsageDrop: 'Kvoten sjönk när den uppgivna perioden löpte ut',
  scheduleCrossed: 'Tidsspannet överlappar tidigare uppgiven reset',
  explicitManual: 'Källan rapporterade en manuell reset',
  explicitGlobal: 'Källan rapporterade en global reset',
  explicitRegular: 'Källan rapporterade en ordinarie reset',
  usageDrop: 'Kvoten sjönk mellan två observationer',
  resetTimeChanged: 'Den uppgivna reset-tiden ändrades',
  bankDecrease: 'Antalet bankade resets minskade',
  durationChanged: 'Leverantören ändrade fönstrets varaktighet',
  windowDurationChanged: 'Leverantören ändrade fönstrets varaktighet',
  windowIdentifierChanged: 'Leverantören ändrade kvotfönstrets identifierare',
  usageDecreasedWithoutScheduleChange: 'Användningen sjönk medan den uppgivna reset-tiden låg kvar',
  scheduledTimeChanged: 'Den uppgivna reset-tiden ändrades',
  scheduledRollover: 'Ny period observerad vid tidigare uppgiven reset',
  earlyRolloverAndBankDecrease: 'Tidig reset och minskat resetsaldo',
  lowerUsageAndNewSchedule: 'Lägre användning och ny uppgiven reset-tid',
};
const scenarioNames = { slow: 'Låg takt', typical: 'Mittentakt', median: 'Mittentakt', normal: 'Mittentakt', fast: 'Hög takt', high: 'Hög takt', low: 'Låg takt' };
const accountNames = {
  configured: 'Konfigurerat konto', configuredAccount: 'Konfigurerat konto',
  localAccount: 'Lokalt konto', local: 'Lokalt konto', unknown: 'Kontokoppling okänd',
  unverified: 'Kontokoppling okänd', unlinked: 'Kontokoppling okänd',
  localSignIn: 'Lokal inloggning', legacyLocalSignIn: 'Äldre lokal inloggning',
};

function pct(value) {
  return value == null ? '—' : decimal.format(value) + ' %';
}

function fixed(value) {
  if (value == null) return '—';
  if (value > 0 && value < .01) return '<0,01';
  return precision.format(value);
}

function hours(value) {
  if (value == null) return '—';
  const rounded = Math.round(Math.max(0, value) * 60);
  if (value > 0 && rounded === 0) return '< 1 min';
  if (rounded < 60) return rounded + ' min';
  if (rounded < 24 * 60) return decimal.format(rounded / 60) + ' tim';
  return decimal.format(rounded / 1440) + ' dygn';
}

function sourceName(value) {
  return Object.hasOwn(sources, value) ? sources[value] : 'Källa okänd';
}

function windowName(window) {
  if (window.durationMinutes === 10080) return 'Veckokvot';
  if (window.durationMinutes === 300) return 'Femtimmarskvot';
  if (window.durationMinutes != null) return 'Kvotfönster · ' + hours(window.durationMinutes / 60);
  return 'Kvotfönster · okänd längd';
}

function evidenceText(codes) {
  return (Array.isArray(codes) ? codes : codes ? [codes] : [])
    .map(code => explanations[code] ?? (typeof code === 'string' ? code : ''))
    .filter(Boolean).join(' · ');
}

function recentFirst(rows, key) {
  return rows.toSorted((a, b) => Date.parse(b[key]) - Date.parse(a[key]));
}

export function createCapacityView(host, { node, table, time, format }) {
  let selected = null;
  let observedCanvas;
  const observer = new ResizeObserver(() => observedCanvas?.redraw());

  function panel(title) {
    const section = node('section', undefined, 'panel quota-panel');
    section.append(node('h2', title));
    return section;
  }

  function detail(title, headers, rows, empty) {
    if (!rows.length) return node('p', empty, 'muted');
    const disclosure = node('details');
    disclosure.append(node('summary', title));
    const wrap = node('div', undefined, 'table-wrap');
    const { output, tbody } = table(headers);
    for (const cells of rows) {
      const row = node('tr');
      for (const cell of cells) row.append(node('td', cell));
      tbody.append(row);
    }
    wrap.append(output);
    disclosure.append(wrap);
    return disclosure;
  }

  function quotaMetric(title, value, note) {
    const item = node('div', undefined, 'metric');
    item.append(node('span', title), node('strong', value), node('small', note));
    return item;
  }

  function labelPoint(point) {
    return point ? time(point.at) + ' · ' + sourceName(point.source) : 'Ingen observation i perioden';
  }

  function mostRecent(points, available) {
    return points.filter(available).reduce((newest, point) => !newest || Date.parse(point.at) > Date.parse(newest.at) ? point : newest, null);
  }

  function overview(data) {
    const section = panel('Kontokvot');
    const range = time(data.range.from) + ' – ' + time(data.range.to);
    section.append(node('p', range + ' · Kontomätningar för hela kontot. Sessionsfiltren gäller lokal användning.', 'muted'));
    const summary = node('div', undefined, 'quota-summary');
    for (const [duration, title] of [[10080, 'Veckokvot'], [300, 'Femtimmarskvot']]) {
      const readings = data.windows.filter(window => window.durationMinutes === duration).flatMap(window => window.points);
      const latest = mostRecent(readings, point => point.usedPercent != null);
      summary.append(quotaMetric(title, latest ? pct(latest.usedPercent) : 'Okänd', labelPoint(latest)));
    }
    const bank = mostRecent(data.entitlements, point => point.resetCreditsAvailable != null);
    const balance = mostRecent(data.entitlements, point => point.balance != null || point.unlimited === true);
    summary.append(quotaMetric('Bankade resets', format(bank?.resetCreditsAvailable), labelPoint(bank)));
    summary.append(quotaMetric('Rapporterat creditsaldo', balance?.unlimited ? 'Obegränsat' : fixed(balance?.balance), labelPoint(balance)));
    section.append(summary);
    const coverage = data.coverage;
    const sourceRows = coverage.sources.map(item => [sourceName(item.source), status[item.state] ?? 'Okänd',
      format(item.samples), time(item.earliestAt), time(item.latestAt)]);
    const statusText = status[coverage.status] ?? 'Okänd';
    const reason = evidenceText(coverage.reasons);
    section.append(node('p', statusText + ' täckning' + (reason ? ' · ' + reason : ''), 'muted'),
      detail('Visa källor och täckning', ['Källa', 'Status', 'Observationer', 'Första', 'Senaste'],
        sourceRows, 'Inga källor har rapporterat värden i perioden.'));
    const entitlements = data.entitlements.filter(point => point.resetCreditsAvailable != null || point.balance != null || point.unlimited != null);
    if (entitlements.length) {
      const previous = new Map();
      const changes = recentFirst(entitlements, 'at').filter(point => {
        const key = point.source + '/' + point.accountScope;
        const newer = previous.get(key);
        previous.set(key, point);
        return !newer || ['resetCreditsAvailable', 'balance', 'unlimited'].some(field => point[field] !== newer[field]);
      }).map(point => [time(point.at), sourceName(point.source), format(point.resetCreditsAvailable),
        point.unlimited ? 'Obegränsat' : fixed(point.balance)]);
      section.append(detail('Visa historik för bankade resets och creditsaldo', ['Observerat', 'Källa', 'Bankade resets', 'Creditsaldo'],
        changes, 'Historik över resetsaldo och creditsaldo saknas.'));
    }
    return section;
  }

  function history(window, range) {
    const section = panel('Kvotförbrukning över tid');
    section.append(node('p', 'Linjen bryts vid luckor och nya kvotperioder. Resetens exakta tid kan ligga var som helst i det markerade intervallet.', 'muted'));
    const legend = node('div', undefined, 'legend quota-legend');
    legend.append(node('span', 'Observerad användning', 'usage-key'), node('span', 'Reset eller periodändring', 'reset-key'));
    section.append(legend);
    const canvas = node('canvas', undefined, 'quota-timeline');
    canvas.setAttribute('role', 'img');
    canvas.setAttribute('aria-label', 'Kvotdiagram. Värden, luckor och resettider finns i tabellerna nedan.');
    section.append(canvas);
    const latest = window.points.at(-1);
    const hovered = node('p', latest ? labelPoint(latest) + ' · ' + pct(latest.usedPercent) : 'Inga observationer i perioden.', 'muted');
    section.append(hovered);
    const redraw = () => drawQuota(canvas, range, window.points, window.transitions, time);
    observedCanvas = { canvas, redraw };
    observer.observe(canvas);
    canvas.addEventListener('pointermove', event => {
      if (!latest) return;
      const bounds = canvas.getBoundingClientRect();
      const position = (event.clientX - bounds.left - 46) / (bounds.width - 58);
      const from = Date.parse(range.from);
      const at = from + (Date.parse(range.to) - from) * Math.max(0, Math.min(1, position));
      const nearest = window.points.reduce((best, point) => Math.abs(Date.parse(point.at) - at) < Math.abs(Date.parse(best.at) - at) ? point : best, latest);
      hovered.textContent = labelPoint(nearest) + ' · ' + pct(nearest.usedPercent);
    });
    canvas.addEventListener('pointerleave', () => {
      if (latest) hovered.textContent = labelPoint(latest) + ' · ' + pct(latest.usedPercent);
    });
    section.append(detail('Visa kvotobservationer', ['Observerat', 'Använt', 'Uppgiven reset', 'Källa', 'Täckning'],
      window.points.toReversed().map(point => [time(point.at), pct(point.usedPercent), time(point.resetsAt), sourceName(point.source),
        point.gapBefore ? 'Lucka före observationen' : 'Observerat']), 'Inga kvotobservationer i perioden.'));
    section.append(detail('Visa resets och ändrade periodgränser', ['Senast före', 'Först efter', 'Förändring', 'Resettyp', 'Kvoteffekt', 'Evidens'],
      window.transitions.toReversed().map(change => [time(change.from), time(change.to), transitionTypes[change.kind] ?? 'Kvotförändring',
        change.resetType == null ? '—' : resetTypes[change.resetType] ?? 'Okänd', pct(change.beforePercent) + ' → ' + pct(change.afterPercent),
        evidenceText(change.evidence) || 'Evidensen anger ingen resettyp']), 'Ingen reset eller periodändring observerades i urvalet.'));
    section.append(detail('Visa observerade kvotperioder', ['Första observation', 'Sista observation', 'Uppgiven reset', 'Observerad längd',
      'Startnivå', 'Slutnivå', 'Förbrukat sedan start (pp)', 'Periodtäckning'],
      window.periods.toReversed().map(period => [time(period.from), time(period.to), time(period.resetsAt), hours(period.observedHours),
        pct(period.startPercent), pct(period.endPercent), fixed(period.changePercent), period.complete ? 'Hela kvotperioden' : 'Observerad del']),
      'Underlag för observerade perioder saknas.'));
    return section;
  }

  function forecast(window) {
    const section = panel('Förbrukningstakt och prognos');
    const data = window.forecast;
    if (data.asOf) section.append(node('p', 'Observation ' + time(data.asOf) + ' · Använt ' + pct(data.usedPercent) +
      ' · Uppgiven nästa reset ' + time(data.resetsAt), 'muted'));
    if (data.status === 'exhausted') {
      section.append(node('p', 'Den senaste observationen visar att hela kvoten har använts.'));
      return section;
    }
    if (!data.scenarios.length) {
      section.append(node('p', explanations[data.reason] ?? 'Underlaget räcker inte för en prognos.', 'muted'));
      return section;
    }
    section.append(node('p', 'Scenarierna utgår från en oförändrad takt från senaste observationen fram till nästa ordinarie reset.' +
      (data.rateSamples > 0 ? ` Låg, mitt och hög takt motsvarar 25:e, 50:e och 75:e percentilen i ${format(data.rateSamples)} mätintervall.` : ''), 'muted'));
    const hasBankScenario = data.scenarios.some(item => item.additionalHoursIfFullBanked != null);
    const headings = ['Scenario', 'Procentenheter/timme', 'Procentenheter/dygn', 'Till kvoten tar slut'];
    if (hasBankScenario) headings.push('Extra tid med bankade resets');
    const { output, tbody } = table(headings);
    for (const item of data.scenarios) {
      const row = node('tr');
      const exhaust = item.resetBeforeExhaustion ? 'Ordinarie reset först' : hours(item.hoursUntilExhaustion);
      row.append(node('th', scenarioNames[item.name] ?? 'Takt'), node('td', fixed(item.pointsPerHour), 'num'),
        node('td', fixed(item.pointsPerDay), 'num'), node('td', exhaust));
      row.firstChild.scope = 'row';
      if (hasBankScenario) row.append(node('td', hours(item.additionalHoursIfFullBanked)));
      tbody.append(row);
    }
    const wrap = node('div', undefined, 'table-wrap');
    wrap.append(output);
    section.append(wrap);
    if (hasBankScenario)
      section.append(node('p', `Scenario för ${format(data.availableBankedResets)} bankade resets med en full veckokvot per reset och samma takt.`, 'muted'));
    return section;
  }

  function matching(window) {
    const section = panel('Lokal användning och kontokvot');
    const match = window.matching;
    const line = `${format(match.matchedIntervals)} matchade av ${format(match.candidateIntervals)} möjliga mätintervall.`;
    section.append(node('p', line));
    if (match.sampledIntervals != null && match.sampledIntervals < match.candidateIntervals)
      section.append(node('p', `${format(match.sampledIntervals)} mätintervall granskades för lokal täckning och prissättning.`, 'muted'));
    if (match.medianPointsPer100Credits == null) {
      section.append(node('p', 'Underlaget räcker inte för att uppskatta sambandet.', 'muted'));
    } else {
      section.append(node('p', `Median ${fixed(match.medianPointsPer100Credits)} procentenheter per 100 uppskattade credits · Mittenhälften ${fixed(match.lowPointsPer100Credits)}–${fixed(match.highPointsPer100Credits)}`));
    }
    if (match.assumedSpeedIntervals > 0)
      section.append(node('p', `Standardhastighet antogs för lokala svar i ${format(match.assumedSpeedIntervals)} matchade intervall.`, 'muted'));
    section.append(node('p', 'Uppskattningen täcker lokala svar. Kontots kvot kan även påverkas av annan användning och leverantörens kvotregler.', 'muted'));
    if (match.periods.length)
      section.append(detail('Jämför sambandet mellan kvotperioder', ['Uppgiven reset', 'Matchade intervall', 'Median (procentenheter per 100 credits)'],
        recentFirst(match.periods, 'resetsAt').map(period => [time(period.resetsAt), format(period.intervals), fixed(period.medianPointsPer100Credits)]), ''));
    if (match.samples?.length)
      section.append(detail('Visa matchade mätintervall', ['Från', 'Till', 'Uppskattade credits', 'Kvotändring (procentenheter)', 'Hastighet'],
        recentFirst(match.samples, 'to').map(sample => [time(sample.from), time(sample.to), fixed(sample.estimatedCredits), fixed(sample.changePercent),
          sample.assumedSpeed ? 'Standard antaget' : 'Observerad']), ''));
    return section;
  }

  function assumptions(data) {
    const body = node('div', undefined, 'panel quota-assumptions');
    const more = node('details');
    more.append(node('summary', 'Underlag och antaganden'));
    const list = node('ul');
    for (const assumption of data.assumptions ?? []) {
      const description = evidenceText(assumption);
      if (description) list.append(node('li', description));
    }
    if (!list.childElementCount) return null;
    more.append(list);
    body.append(more);
    return body;
  }

  function clearChart() {
    if (observedCanvas) observer.unobserve(observedCanvas.canvas);
    observedCanvas = null;
  }

  function loading() {
    clearChart();
    host.replaceChildren(node('p', 'Hämtar kvothistorik …', 'panel'));
  }

  function unavailable() {
    clearChart();
    host.replaceChildren();
  }

  function render(data) {
    clearChart();
    host.replaceChildren(overview(data));
    if (!data.windows.length) {
      host.append(node('p', 'Inga kvotfönster kunde beläggas i den valda perioden.', 'panel'));
      return;
    }
    const toolbar = node('div', undefined, 'panel quota-controls');
    const label = node('label', 'Kvotfönster');
    const select = node('select');
    const options = data.windows.map((window, index) => {
      const duplicate = data.windows.some(other => other !== window && other.durationMinutes === window.durationMinutes);
      const scope = accountNames[window.accountScope] ?? 'Rapporterat kontoomfång';
      const last = window.points.at(-1);
      const description = duplicate ? [scope, window.label, last && time(last.at)].filter(Boolean).join(' · ') : scope;
      return new Option(windowName(window) + ' · ' + description, String(index));
    });
    select.append(...options);
    const prior = data.windows.findIndex(window => window.id === selected);
    const weekly = data.windows.findIndex(window => window.durationMinutes === 10080 && window.points.length);
    select.value = String(prior >= 0 ? prior : Math.max(0, weekly));
    label.append(select);
    toolbar.append(label);
    const content = node('div');
    host.append(toolbar, content);
    function showWindow() {
      clearChart();
      const window = data.windows[Number(select.value)];
      selected = window.id;
      const cards = node('div', undefined, 'quota-analysis-grid');
      cards.append(forecast(window), matching(window));
      content.replaceChildren(history(window, data.range), cards);
    }
    select.addEventListener('change', showWindow);
    showWindow();
    const notes = assumptions(data);
    if (notes) host.append(notes);
  }

  return { loading, unavailable, render };
}

function drawQuota(canvas, range, points, transitions, time) {
  const width = canvas.clientWidth;
  const height = canvas.clientHeight;
  if (width < 85 || !height) return;
  const ratio = Math.min(2, window.devicePixelRatio || 1);
  canvas.width = width * ratio;
  canvas.height = height * ratio;
  const pen = canvas.getContext('2d');
  pen.scale(ratio, ratio);
  const start = Date.parse(range.from);
  const end = Date.parse(range.to);
  const x = at => 46 + (width - 58) * ((Date.parse(at) - start) / (end - start));
  const top = 14;
  const bottom = height - 33;
  const high = Math.max(100, ...points.map(point => point.usedPercent ?? 0));
  const ceiling = Math.ceil(high / 25) * 25;
  const y = percent => bottom - (bottom - top) * percent / ceiling;
  pen.font = '12px system-ui, sans-serif';
  pen.fillStyle = '#a6b6ca';
  pen.textAlign = 'right';
  pen.strokeStyle = '#35465b';
  for (let index = 0; index < 5; index++) {
    const percent = ceiling * index / 4;
    pen.beginPath();
    pen.moveTo(46, y(percent));
    pen.lineTo(width - 12, y(percent));
    pen.stroke();
    pen.fillText(decimal.format(percent) + '%', 41, y(percent) + 4);
  }
  pen.save();
  pen.beginPath();
  pen.rect(46, top, width - 58, bottom - top + 1);
  pen.clip();
  pen.strokeStyle = '#f3bd76';
  pen.fillStyle = '#f3bd7628';
  pen.setLineDash([4, 4]);
  for (const change of transitions) {
    const before = x(change.from);
    const after = x(change.to);
    pen.fillRect(before, top, Math.max(1, after - before), bottom - top);
    pen.beginPath();
    pen.moveTo(after, top);
    pen.lineTo(after, bottom);
    pen.stroke();
  }
  pen.setLineDash([]);
  pen.fillStyle = '#76c9fa';
  pen.strokeStyle = '#76c9fa';
  pen.lineWidth = 1.5;
  let previous = null;
  let lastDot = -1;
  for (const point of points) {
    if (point.usedPercent == null) { previous = null; continue; }
    const column = x(point.at);
    const row = y(point.usedPercent);
    if (previous && !point.gapBefore && previous.resetsAt === point.resetsAt) {
      pen.beginPath();
      pen.moveTo(x(previous.at), y(previous.usedPercent));
      pen.lineTo(column, row);
      pen.stroke();
    }
    if (!previous || column - lastDot > 4 || point.gapBefore) {
      pen.beginPath();
      pen.arc(column, row, 2, 0, 2 * Math.PI);
      pen.fill();
      lastDot = column;
    }
    previous = point;
  }
  pen.restore();
  pen.fillStyle = '#a6b6ca';
  pen.textAlign = 'left';
  pen.fillText(time(range.from), 46, height - 8);
  pen.textAlign = 'right';
  pen.fillText(time(range.to), width - 12, height - 8);
}
