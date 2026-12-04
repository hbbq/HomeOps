const activityNumber = new Intl.NumberFormat('sv-SE', { maximumFractionDigits: 2 });
const activityColors = {
  turn: '#76c9fa', agentWait: '#e5be79', inputWait: '#f196b2', approvalWait: '#e49272', model: '#c3a3f6',
};
const kinds = {
  turn: 'Tid i aktiv tur', agentWait: 'Väntan på subagent', inputWait: 'Väntan på användarinput',
  approvalWait: 'Väntan på godkännande', model: 'Modellaktivitet', turnStart: 'Tur startade',
  turnEnd: 'Tur avslutades', agentWaitStart: 'Väntan på subagent startade',
  agentWaitEnd: 'Väntan på subagent avslutades', inputWaitStart: 'Väntan på användarinput startade',
  inputWaitEnd: 'Väntan på användarinput avslutades', approvalWaitStart: 'Väntan på godkännande startade',
  approvalWaitEnd: 'Väntan på godkännande avslutades', spawnRequest: 'Delegering begärd',
  spawnResult: 'Delegering bekräftad', followupRequest: 'Uppföljningsuppdrag begärt',
  followupResult: 'Uppföljningsuppdrag bekräftat', slotLimit: 'Platsgräns observerad',
  modelStart: 'Modellaktivitet startade', modelEnd: 'Modellaktivitet avslutades',
  modelResponse: 'Verifierat modellsvar', threadStart: 'Tråd skapad', threadEnd: 'Tråd avslutad',
};
const reasons = {
  activityImportPending: 'Aktivitetsimporten läser fortfarande loggar',
  importPending: 'Aktivitetsimporten läser fortfarande loggar',
  activityLogGap: 'Minst en logg har en lucka',
  logGap: 'Minst en logg har en lucka',
  rolloutGap: 'Minst en logg har en lucka',
  beforeRetention: 'Perioden börjar före sparad aktivitetshistorik',
  beforeAvailableHistory: 'Perioden börjar före tillgänglig historik',
  afterLastObservation: 'Perioden slutar efter senaste observation',
  noObservations: 'Inga observationer i perioden',
  noActivity: 'Aktivitetsunderlag saknas',
  recordLimit: 'Urvalet överskrider visningens datagräns',
  eventLimit: 'Urvalet överskrider visningens datagräns',
  incompleteIntervals: 'Intervall med saknad ändpunkt saknar beräknad tid',
};

function duration(seconds) {
  if (!Number.isFinite(seconds)) return '—';
  if (seconds > 0 && seconds < 1) return '< 1 s';
  if (seconds < 60) return activityNumber.format(seconds) + ' s';
  if (seconds < 3600) return activityNumber.format(seconds / 60) + ' min';
  return activityNumber.format(seconds / 3600) + ' tim';
}

function value(number) {
  return Number.isFinite(number) ? activityNumber.format(number) : '—';
}

function model(modelName, effort) {
  return [modelName, effort].filter(Boolean).join(' · ') || 'Okänd';
}

function kind(value) {
  return Object.hasOwn(kinds, value) ? kinds[value] : 'Övrig händelse';
}

function evidence(value) {
  return value === 'observedBetweenSamples' ? 'Mellan statusobservationer' :
    value === 'reconstructed' ? 'Rekonstruerad logghändelse' : 'Okänt underlag';
}

function scaleCanvas(canvas, height) {
  const width = canvas.clientWidth;
  if (width < 80) return null;
  const dpi = Math.min(2, window.devicePixelRatio || 1);
  const w = Math.round(width * dpi);
  const h = Math.round(height * dpi);
  if (canvas.width !== w) canvas.width = w;
  if (canvas.height !== h) canvas.height = h;
  const context = canvas.getContext('2d');
  context.setTransform(dpi, 0, 0, dpi, 0, 0);
  context.clearRect(0, 0, width, height);
  context.font = '12px system-ui, sans-serif';
  return { context, width };
}

function line(context, color, x1, y1, x2, y2) {
  context.strokeStyle = color;
  context.beginPath();
  context.moveTo(x1, y1);
  context.lineTo(x2, y2);
  context.stroke();
}

function drawConcurrency(canvas, period, source, max, time) {
  const height = canvas.clientHeight;
  const surface = scaleCanvas(canvas, height);
  if (!surface) return;
  const { context: ctx, width } = surface;
  const left = 35, right = width - 12, top = 14, bottom = height - 31;
  const start = Date.parse(period.range.from), end = Date.parse(period.range.to);
  const x = t => left + (t - start) / Math.max(1, end - start) * (right - left);
  const y = n => bottom - n / max * (bottom - top);
  const scale = [...new Set([0, ...[1, 2, 3].map(step => Math.round(step * max / 3))])];
  ctx.fillStyle = '#a6b6ca';
  ctx.textAlign = 'right';
  for (const tick of scale) {
    line(ctx, '#35465b', left, y(tick), right, y(tick));
    ctx.fillText(value(tick), left - 6, y(tick) + 4);
  }
  ctx.lineWidth = 2;
  for (const [field, color] of [['averageParents', '#76c9fa'], ['averageSubagents', '#c3a3f6']]) {
    let previous;
    for (const bucket of period.series) {
      const count = bucket[source]?.[field];
      if (!Number.isFinite(count)) {
        previous = null;
        continue;
      }
      const from = Math.max(start, Date.parse(bucket.from));
      const to = Math.min(end, Date.parse(bucket.to));
      if (previous?.to === from) line(ctx, color, x(from), y(previous.count), x(from), y(count));
      line(ctx, color, x(from), y(count), x(to), y(count));
      previous = { to, count };
    }
  }
  ctx.textAlign = 'left';
  ctx.fillText(time(period.range.from), left, height - 8);
  ctx.textAlign = 'right';
  if (width >= 280) ctx.fillText(time(period.range.to), right, height - 8);
}

function drawTimeline(canvas, data, time) {
  const laneHeight = 24;
  const height = 37 + data.tracks.length * laneHeight;
  const surface = scaleCanvas(canvas, height);
  if (!surface) return;
  const { context: ctx, width } = surface;
  const left = Math.min(140, width * .26), right = width - 13;
  const start = Date.parse(data.range.from), end = Date.parse(data.range.to);
  const x = stamp => left + (Math.max(start, Math.min(end, Date.parse(stamp))) - start) /
    Math.max(1, end - start) * (right - left);
  ctx.textAlign = 'left';
  ctx.fillStyle = '#a6b6ca';
  ctx.fillText(time(data.range.from), left, 16);
  ctx.textAlign = 'right';
  ctx.fillText(time(data.range.to), right, 16);
  ctx.textAlign = 'left';
  for (const [index, track] of data.tracks.entries()) {
    const y = 28 + laneHeight * index;
    const intervals = track.intervals.toSorted((a, b) => Number(b.kind === 'turn') - Number(a.kind === 'turn'));
    ctx.fillStyle = index % 2 ? '#0c141f' : '#101a28';
    ctx.fillRect(left, y, right - left, laneHeight - 2);
    ctx.fillStyle = '#a6b6ca';
    const name = track.thread.role || (track.thread.relation === 'root' ? 'Huvudsession' : 'Subagent');
    const label = `${name.length > 15 ? name.slice(0, 15) + '…' : name} · ${track.thread.id.slice(0, 5)}`;
    ctx.fillText(label, 1, y + 15, left - 7);
    for (const item of intervals) {
      const from = x(item.from), to = x(item.to);
      if (!Number.isFinite(from + to) || to <= from) continue;
      const color = activityColors[item.kind] ?? '#8290a1';
      const offset = item.kind === 'turn' ? 3 : 6;
      const band = item.kind === 'turn' ? 16 : 10;
      if (item.evidence === 'observedBetweenSamples') {
        ctx.strokeStyle = color;
        ctx.setLineDash([3, 2]);
        ctx.strokeRect(from, y + offset, Math.max(1, to - from), band);
        ctx.setLineDash([]);
      } else {
        ctx.fillStyle = color;
        ctx.globalAlpha = item.kind === 'turn' ? .4 : .95;
        ctx.fillRect(from, y + offset, Math.max(1, to - from), band);
        ctx.globalAlpha = 1;
      }
    }
    for (const item of track.events) {
      const px = x(item.at);
      if (!Number.isFinite(px)) continue;
      const isModel = item.kind === 'modelResponse' || item.kind === 'modelEnd';
      ctx.fillStyle = isModel ? activityColors.model : '#87a1b9';
      ctx.fillRect(px - .5, y + (isModel ? 4 : 16), 1.5, isModel ? 10 : 4);
    }
  }
}

export function createActivityView(host, { node, table, button, time, format, formatCredit, display, get }) {
  const drawables = new Map();
  const observer = new ResizeObserver(changes => {
    for (const { target } of changes) drawables.get(target)?.();
  });
  let source = 'reconstructed';
  let detailPeriod = 'primary';
  let group = 'project';
  let selectedRoot;
  let pendingRoot;
  let timelineRequest;

  function watch(target, draw) {
    drawables.set(target, draw);
    observer.observe(target);
    draw();
  }

  function unwatch(region) {
    for (const target of drawables.keys()) {
      if (!region.contains(target)) continue;
      observer.unobserve(target);
      drawables.delete(target);
    }
  }

  function panel(title, className = '') {
    const result = node('section', undefined, 'panel activity-panel ' + className);
    result.append(node('h2', title));
    return result;
  }

  function select(labelText, options, selected, onchange) {
    const label = node('label', labelText);
    const control = node('select');
    for (const [val, name] of options) control.append(new Option(name, val));
    control.value = selected;
    control.addEventListener('change', () => onchange(control.value));
    label.append(control);
    return label;
  }

  function tableNode(headers, rows, empty) {
    if (!rows.length) return node('p', empty, 'muted');
    const wrap = node('div', undefined, 'table-wrap');
    const { output, tbody } = table(headers);
    for (const cells of rows) {
      const row = node('tr');
      for (const item of cells) {
        const cell = node('td');
        cell.append(item instanceof Node ? item : String(item ?? '—'));
        row.append(cell);
      }
      tbody.append(row);
    }
    wrap.append(output);
    return wrap;
  }

  function coverage(period) {
    const info = period.coverage;
    const notes = new Set((info.reasons ?? []).map(code => reasons[code] ?? 'Delar av underlaget är osäkra'));
    if (info.filesPending > 0) notes.add(`${format(info.filesPending)} loggar återstår att läsa`);
    if (info.filesWithGap > 0) notes.add(`${format(info.filesWithGap)} loggar med luckor`);
    if (info.truncated) notes.add('Avgränsa perioden eller välj ett projekt för fler detaljer');
    return node('p', [`${display(info.status)} täckning`, ...notes].join(' · '), 'muted');
  }

  function legend(items) {
    const bar = node('div', undefined, 'legend activity-legend');
    for (const [label, css] of items) bar.append(node('span', label, css));
    return bar;
  }

  function stats(period, heading) {
    const summary = panel(heading);
    summary.append(node('p', `${time(period.range.from)} – ${time(period.range.to)}`, 'muted'), coverage(period));
    const current = period[source];
    const metrics = [
      ['Huvudsessioner · snitt / max', `${value(current.averageParents)} / ${value(current.peakParents)}`],
      ['Subagenter · snitt / max', `${value(current.averageSubagents)} / ${value(current.peakSubagents)}`],
      [source === 'reconstructed' ? 'Tid i aktiv tur' : 'Tid med aktiv status', duration(current.turnSeconds)],
      ['Väntan på subagenter', duration(current.agentWaitSeconds)],
      ['Huvudsessioners väntan på subagenter', duration(current.parentAgentWaitSeconds)],
      ['Väntan på användarinput', duration(current.inputWaitSeconds)],
      ['Väntan på godkännande', duration(current.approvalWaitSeconds)],
      ['Modellaktivitet · tid', duration(current.modelSeconds)],
      [source === 'reconstructed' ? 'Verifierade modellsvar' : 'Tid mellan statusprov',
        source === 'reconstructed' ? format(current.modelResponses) : duration(current.coveredSeconds)],
    ];
    if (source === 'reconstructed') metrics.push(['Delegeringar / uppföljningar',
      `${format(period.spawnCount)} / ${format(period.followupCount)}`]);
    const tiles = node('div', undefined, 'activity-metrics');
    for (const [label, measure] of metrics) {
      const tile = node('div', undefined, 'metric');
      tile.append(node('span', label), node('strong', measure));
      tiles.append(tile);
    }
    summary.append(tiles);
    const extra = ['Underlag för tidsvägt snitt ' + duration(current.coveredSeconds)];
    if (period.unknownEvents > 0 && source === 'reconstructed')
      extra.push(`${format(period.unknownEvents)} händelser med ofullständigt intervall`);
    summary.append(node('p', extra.join(' · '), 'muted'));
    if (source === 'reconstructed') {
      const slots = period.slots;
      summary.append(node('p', Number.isFinite(slots?.utilization)
        ? `Platsutnyttjande ${value(slots.utilization * 100)} % · ${duration(slots.usedSlotSeconds)} av ${duration(slots.availableSlotSeconds)} platstid · gräns verifierad under ${duration(slots.coveredSeconds)}`
        : 'Historiskt utnyttjande av subagentplatser är okänt där effektiv platsgräns saknas.', 'muted'));
    }
    return summary;
  }

  function concurrency(period, heading, max) {
    const result = panel(heading);
    result.append(legend([['Huvudsessioner', 'activity-parents'], ['Subagenter', 'activity-agents']]));
    const canvas = node('canvas', undefined, 'activity-series');
    canvas.setAttribute('role', 'img');
    canvas.setAttribute('aria-label', 'Samtidighet över tid. Samma värden finns i tabellen nedan.');
    result.append(canvas);
    const details = node('details');
    details.append(node('summary', 'Visa tidsvägt snitt, max och täckning per delperiod'));
    details.append(tableNode(['Start', 'Slut', 'Huvudsessioner, snitt', 'Huvudsessioner, max', 'Subagenter, snitt',
      'Subagenter, max', 'Täckningstid'], period.series.map(row => {
      const item = row[source];
      return [time(row.from), time(row.to), value(item?.averageParents), value(item?.peakParents),
        value(item?.averageSubagents), value(item?.peakSubagents), duration(item?.coveredSeconds)];
    }), 'Underlag per delperiod saknas.'));
    result.append(details);
    requestAnimationFrame(() => {
      if (result.isConnected && !host.closest('[hidden]')) watch(canvas, () => drawConcurrency(canvas, period, source, max, time));
    });
    return result;
  }

  function breakdown(period) {
    const result = panel('Fördelning av tid och explicit väntan');
    result.append(node('p', 'Rekonstruerade intervall. Samtidiga agenter bidrar var för sig till total tid.', 'muted'));
    const target = node('div');
    const names = { project: 'Projekt', role: 'Agentroll', model: 'Modell', thread: 'Agent', agent: 'Agent' };
    const options = ['project', 'role', 'model', 'thread', 'agent']
      .filter(id => period.groups.some(row => row.dimension === id)).map(id => [id, names[id]]);
    function render() {
      const rows = period.groups.filter(row => row.dimension === group);
      target.replaceChildren(tableNode([names[group] ?? 'Grupp', 'Tid i aktiv tur', 'På subagent', 'På användarinput',
        'På godkännande', 'Modellaktivitet'], rows.slice(0, 60).map(row =>
        [display(row.key), duration(row.turnSeconds), duration(row.agentWaitSeconds), duration(row.inputWaitSeconds),
          duration(row.approvalWaitSeconds), duration(row.modelSeconds)]), 'Inga rekonstruerade intervall i urvalet.'));
      if (rows.length > 60) target.append(node('p', 'Visar de 60 första raderna. Avgränsa perioden eller välj ett projekt för mer detaljer.', 'muted'));
    }
    if (options.length) {
      if (!options.some(([id]) => id === group)) group = options[0][0];
      result.append(select('Gruppera efter', options, group, id => { group = id; render(); }));
    }
    result.append(target);
    render();
    return result;
  }

  function delegations(period) {
    const result = panel('Delegeringsmatris');
    result.append(node('p', 'Förälderns inställning avser delegeringstillfället. Subagentens modell och effort kommer från egen loggad aktivitet. Begärd konfiguration visas när den finns.', 'muted'));
    result.append(node('p', 'Subagentens egna tokens och uppskattade credits i perioden hör till den första delegeringen. Uppföljningar redovisas som uppdrag på den befintliga agenten.', 'muted'));
    const rows = period.delegations.map(row => [
      display(row.project), model(row.parentModel, row.parentEffort), model(row.childModel, row.childEffort),
      row.requestedModel || row.requestedEffort ? model(row.requestedModel, row.requestedEffort) : 'Ej loggad',
      display(row.role), format(row.spawns), format(row.followups), format(row.children),
      format(row.totals?.total), formatCredit(row.totals?.estimatedCredits),
      row.totals?.responses ? `${format(row.totals.ratedResponses)} / ${format(row.totals.responses)}` : '—',
    ]);
    result.append(tableNode(['Projekt', 'Förälder vid anrop', 'Observerad subagent', 'Begärd subagent',
      'Agentroll', 'Delegeringar', 'Uppföljningar', 'Subagenter', 'Tokens', 'Uppskattade credits', 'Prissatta svar'],
      rows, 'Inga loggade delegeringar i perioden.'));
    if (rows.length === 160) result.append(node('p', 'Matrisen visar upp till 160 kategorier. Välj ett projekt eller en kortare period för fler detaljer.', 'muted'));
    return result;
  }

  function timelinePanel(period, autoOpen) {
    const section = panel('Tidslinje för huvudsession och subagenter');
    const slot = node('div');
    const roots = period.roots;
    if (!selectedRoot || (!autoOpen && !roots.some(row => row.id === selectedRoot))) selectedRoot = '';
    const options = [['', 'Välj huvudsession'], ...roots.map(row =>
      [row.id, `${display(row.project)} · ${time(row.createdAt)} · ${row.id.slice(0, 8)}`])];
    if (selectedRoot && !options.some(([id]) => selectedRoot === id))
      options.push([selectedRoot, 'Vald huvudsession · ' + selectedRoot.slice(0, 8)]);

    async function open(id, offset = 0) {
      timelineRequest?.abort();
      unwatch(slot);
      selectedRoot = id;
      if (!id) {
        slot.replaceChildren();
        return;
      }
      const controller = new AbortController();
      timelineRequest = controller;
      slot.replaceChildren(node('p', 'Hämtar tidslinje …', 'muted'));
      slot.setAttribute('aria-busy', 'true');
      try {
        const { from, to } = period.range;
        const query = new URLSearchParams({ root: id, from, to, offset, limit: 24 });
        const data = await get('/activity/timeline?' + query, { signal: controller.signal });
        if (controller.signal.aborted) return;
        const choice = roots.find(row => row.id === id);
        const info = node('div');
        if (choice) info.append(node('p', `Subagenttid ${duration(choice.subagentSeconds)} · förfluten tid i huvudsessionen ${duration(choice.elapsedSeconds)} · förhållande ${Number.isFinite(choice.subagentShare) ? value(choice.subagentShare) + '×' : '—'}`, 'muted'));
        info.append(coverage(data));
        if (data.tracks.length) {
          info.append(legend([
            ['Aktiv tur', 'activity-parents'], ['På subagent', 'activity-agent-wait'], ['På användarinput', 'activity-input-wait'],
            ['På godkännande', 'activity-approval-wait'], ['Modellaktivitet', 'activity-agents'], ['Status mellan prov', 'activity-sampled'],
          ]));
          const wrap = node('div', undefined, 'activity-lanes-wrap');
          const canvas = node('canvas', undefined, 'activity-lanes');
          canvas.setAttribute('role', 'img');
          canvas.setAttribute('aria-label', 'Parallella aktiviteter per tråd. Intervall och händelser finns också i tabellen.');
          wrap.append(canvas);
          info.append(wrap);
          requestAnimationFrame(() => {
            if (canvas.isConnected && !host.closest('[hidden]')) watch(wrap, () => drawTimeline(canvas, data, time));
          });
        }
        const controls = node('div', undefined, 'buttons activity-pages');
        if (offset > 0) controls.append(button('Föregående trådar', () => void open(id, Math.max(0, offset - 24))));
        if (data.nextOffset != null) controls.append(button('Nästa trådar', () => void open(id, data.nextOffset)));
        controls.append(node('span', data.tracks.length
          ? `Trådar ${format(offset + 1)}–${format(offset + data.tracks.length)} av ${format(data.totalTracks)}`
          : 'Inga trådar i tidslinjen.', 'muted'));
        info.append(controls);
        const all = node('details', undefined, 'activity-track-details');
        all.append(node('summary', 'Visa enskilda intervall och logghändelser'));
        all.addEventListener('toggle', () => {
          if (!all.open || all.childElementCount > 1) return;
          for (const track of data.tracks) {
            const thread = track.thread;
            const title = [display(thread.relation), thread.role, thread.id.slice(0, 8),
              thread.parentId ? 'förälder ' + thread.parentId.slice(0, 8) : null].filter(Boolean).join(' · ');
            const detail = node('details');
            detail.append(node('summary', title));
            detail.addEventListener('toggle', () => {
              if (!detail.open || detail.childElementCount > 1) return;
              detail.append(tableNode(['Start', 'Slut', 'Tillstånd', 'Underlag', 'Modell'],
                track.intervals.slice(0, 300).map(row => [time(row.from), time(row.to), kind(row.kind),
                  evidence(row.evidence), model(row.model, row.effort)]), 'Inga verifierbara intervall på tråden.'));
              detail.append(tableNode(['Tidpunkt', 'Händelse', 'Berörd tråd'],
                track.events.slice(0, 300).map(row => [time(row.at), kind(row.kind), row.relatedId?.slice(0, 8)]),
                'Inga logghändelser på tråden.'));
              if (track.intervals.length > 300 || track.events.length > 300)
                detail.append(node('p', 'Visar de första 300 raderna per tabell. Välj en kortare period för resten.', 'muted'));
            });
            all.append(detail);
          }
        });
        if (data.tracks.length) info.append(all);
        slot.replaceChildren(info);
      } catch {
        if (!controller.signal.aborted) slot.replaceChildren(node('p', 'Tidslinjen är otillgänglig för urvalet.', 'muted'));
      } finally {
        if (timelineRequest === controller) slot.removeAttribute('aria-busy');
      }
    }

    section.append(node('p', 'En lucka betyder att underlaget saknas. Öppna en tråd i tabelldelen för att se exakta intervall och enskilda händelser.', 'muted'));
    if (options.length > 1) section.append(select('Huvudsession', options, selectedRoot, id => void open(id)));
    else section.append(node('p', 'Ingen huvudsession med aktivitetsunderlag i urvalet.', 'muted'));
    section.append(slot);
    if (autoOpen && selectedRoot) void open(selectedRoot);
    return section;
  }

  function deactivate() {
    timelineRequest?.abort();
    observer.disconnect();
    drawables.clear();
  }

  function render(data) {
    deactivate();
    if (!data.comparison) detailPeriod = 'primary';
    const controls = panel('Agentaktivitet', 'activity-controls');
    const selector = node('div', undefined, 'fields');
    const totals = node('div');
    const detail = node('div');
    selector.append(select('Underlag för samtidighet och översikt', [
      ['reconstructed', 'Rekonstruerad från sessionsloggar'],
      ['observed', 'Direkt observerade statusprov'],
    ], source, id => { source = id; showSummary(); }));
    if (data.comparison) selector.append(select('Period för fördelning, delegering och tidslinje',
      [['primary', 'Vald period'], ['comparison', 'Jämförelseperiod']], detailPeriod, id => {
        detailPeriod = id;
        showDetails(false);
      }));
    controls.append(selector, node('p', 'Aktiv tur kan innehålla väntan och verktygskörning. Modellens körtid visas när start och slut finns i underlaget. Tidsvägt snitt använder respektive källas täckta tid.', 'muted'));
    host.replaceChildren(controls, totals, detail);

    function showSummary() {
      unwatch(totals);
      const columns = node('div', undefined, 'activity-columns');
      const entries = [[data.primary, 'Vald period'], ...(data.comparison ? [[data.comparison, 'Jämförelseperiod']] : [])];
      const peak = Math.max(1, ...entries.flatMap(([period]) =>
        [period[source].peakParents ?? 0, period[source].peakSubagents ?? 0]));
      for (const [period, heading] of entries) {
        const column = node('div');
        column.append(stats(period, heading), concurrency(period,
          source === 'reconstructed' ? 'Samtidighet i tur' : 'Samtidighet mellan statusprov', peak));
        columns.append(column);
      }
      totals.replaceChildren(node('p', source === 'reconstructed'
        ? 'Loggserier bygger på avslutade intervall med båda ändpunkterna dokumenterade.'
        : 'Statusprov kommer från Agent Monitor. Tiden mellan närliggande prov inom samma generation är en uppskattning.', 'muted activity-method'), columns);
    }

    function showDetails(autoOpen) {
      timelineRequest?.abort();
      unwatch(detail);
      const period = data[detailPeriod] ?? data.primary;
      detail.replaceChildren(breakdown(period), delegations(period), timelinePanel(period, autoOpen));
    }

    if (pendingRoot) {
      selectedRoot = pendingRoot;
      pendingRoot = null;
      showDetails(true);
    } else showDetails(false);
    showSummary();
  }

  return {
    render, deactivate,
    selectRoot(id, period) { pendingRoot = id; detailPeriod = period; },
    loading() {
      deactivate();
      host.replaceChildren(node('p', 'Hämtar aktivitetshistorik …', 'panel muted'));
    },
    unavailable() {
      deactivate();
      host.replaceChildren(node('p', 'Aktivitetshistoriken är otillgänglig för urvalet.', 'panel muted'));
    },
  };
}
