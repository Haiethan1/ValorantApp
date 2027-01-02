'use strict';
const RoundReplayMapView = (() => {
  const $ = id => document.getElementById(id), api = RoundReplayMap;
  const ns = 'http://www.w3.org/2000/svg';
  let round, selected = '', playbackIndex, callback, replays = [], loadId = 0;
  function option(select, value, label) { const o = document.createElement('option'); o.value = value; o.textContent = label; select.append(o); }
  function shape(svg, tag, attrs) { const el = document.createElementNS(ns, tag); for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, v); svg.append(el); return el; }
  function background(map, prefix) {
    const img = $(`${prefix}-image`), note = $(`${prefix}-map-note`);
    if (!api.calibrated(map)) { img.removeAttribute('src'); img.hidden = true; note.textContent = 'Unknown map: positions are not plotted.'; return; }
    const src = `maps/${RoundReplayCalibration[map].uuid}.png`;
    if (img.getAttribute('src') === src) return;
    img.hidden = true; note.textContent = 'Map image not downloaded (run fetch-maps.js); showing a plain schematic.';
    img.onload = () => { img.hidden = false; note.textContent = ''; };
    img.onerror = () => { img.hidden = true; note.textContent = 'Map image not downloaded (run fetch-maps.js); showing a plain schematic.'; };
    img.src = src;
  }
  function dot(svg, p, color, radius = 12) { if (api.inside(p)) shape(svg, 'circle', { cx: p.u * 1000, cy: p.v * 1000, r: radius, fill: color }); }
  function show(index) {
    selected = index; $('snapshot-event').value = index;
    const svg = $('snapshot-map'), list = $('snapshot-list'); svg.replaceChildren(); list.replaceChildren();
    background(round.map, 'snapshot');
    if (index === '') { $('snapshot-label').textContent = 'Before start. No position data between events.'; return; }
    const event = round.events[Number(index)], snap = api.snapshot(round, Number(index));
    const time = event.timeMs === null ? 'unknown time' : (event.timeMs / 1000).toFixed(1) + ' s';
    $('snapshot-label').textContent = snap.hasSnapshots ? `Snapshot at ${time} (${event.type}). No position data between events.` : `Event at ${time} (${event.type}): no player snapshot recorded.`;
    const add = text => { const li = document.createElement('li'); li.textContent = text; list.append(li); };
    for (const p of snap.players) {
      const roster = round.players.find(r => r.ref === p.ref), label = `${p.ref} ${roster.agent || 'unknown'} (${roster.team})`;
      const point = api.project(round.map, p.position);
      add(`${label}: ${p.position ? `position ${p.position.x}, ${p.position.y}` : 'no position'}; facing ${p.facing === null ? 'unknown' : p.facing + ' mrad'}${point && !api.inside(point) ? ' (outside map)' : ''}`);
      if (!api.inside(point)) continue;
      const color = roster.team === 'blue' ? '#69caff' : '#ff8179'; dot(svg, point, color, 14);
      if (p.facing !== null) {
        const a = p.facing / 1000, next = api.project(round.map, { x: p.position.x + 100 * Math.cos(a), y: p.position.y + 100 * Math.sin(a) });
        const dx = next.u - point.u, dy = next.v - point.v, length = Math.hypot(dx, dy);
        if (length) shape(svg, 'line', { x1: point.u * 1000, y1: point.v * 1000, x2: point.u * 1000 + dx / length * 38, y2: point.v * 1000 + dy / length * 38, stroke: color, 'stroke-width': 8, 'marker-end': 'url(#arrow)' });
      }
      const text = shape(svg, 'text', { x: point.u * 1000 + 18, y: point.v * 1000 - 12, fill: color, 'font-size': 25 }); text.textContent = label;
    }
    const defs = shape(svg, 'defs', {}), marker = shape(defs, 'marker', { id: 'arrow', markerWidth: 3, markerHeight: 3, refX: 2.5, refY: 1.5, orient: 'auto' }); shape(marker, 'path', { d: 'M0,0 L3,1.5 L0,3 Z', fill: 'context-stroke' });
    for (const [name, pos, color] of [...(event.type === 'kill' ? [['Victim', snap.victim, '#ffe06a']] : []), ['Spike', snap.spike, '#e1a5ff']]) {
      if (!pos) { add(`${name}: unknown`); continue; }
      const point = api.project(round.map, pos);
      add(`${name}: ${pos.x}, ${pos.y}${point && !api.inside(point) ? ' (outside map)' : ''}`);
      if (api.inside(point)) {
        dot(svg, point, color, 18);
        const text = shape(svg, 'text', { x: point.u * 1000 + 22, y: point.v * 1000 - 12, fill: color, 'font-size': 25 }); text.textContent = name;
      }
    }
    if (snap.hasSnapshots) {
      add(`not in snapshot: ${snap.notInSnapshot.map(p => `${p.ref} ${p.agent || 'unknown'}`).join(', ') || 'none'}`);
      add(`no position: ${snap.noPosition.map(p => p.ref).join(', ') || 'none'}`);
    }
  }
  function setRound(r) {
    round = r; playbackIndex = undefined; const select = $('snapshot-event'); select.replaceChildren(); option(select, '', 'Before start');
    r.events.forEach((e, i) => option(select, String(i), `${e.timeMs === null ? 'Time unknown' : (e.timeMs / 1000).toFixed(1) + ' s'} · ${e.type} · event ${i + 1}`));
    select.disabled = false; show('');
  }
  function playback(state) {
    let index = ''; state.round.events.forEach((e, i) => { if (e.timeMs !== null && state.timeMs !== null && e.timeMs <= state.timeMs) index = String(i); });
    if (index === playbackIndex) return;
    playbackIndex = index; show(index);
  }
  $('snapshot-event').addEventListener('change', e => callback(e.target.value === '' ? null : Number(e.target.value)));
  function filters() {
    const map = $('heat-map').value, rounds = replays.filter(r => (r.map ?? '') === map);
    const agents = [...new Set(rounds.flatMap(r => r.players.map(p => p.agent).filter(Boolean)))].sort();
    const agent = $('heat-agent'); agent.replaceChildren(); option(agent, '', 'All agents'); agents.forEach(a => option(agent, a, a));
    const result = RoundReplay.assembleMatch(rounds), player = $('heat-player'); player.replaceChildren(); option(player, '', 'All players');
    player.disabled = !!result.error;
    if (!result.error) result.match.players.forEach(p => option(player, p.ref, `${p.ref} ${p.agent || 'unknown'}`));
    $('heat-player-note').textContent = result.error ? 'Player filter unavailable: selected rounds cannot be assembled as one match.' : 'Player numbers assume every file is from the same match.';
    renderHeat();
  }
  function renderHeat() {
    if (!replays.length) return;
    const map = $('heat-map').value || null, result = api.heatmap(replays, { map, layer: $('heat-layer').value, agent: $('heat-agent').value, player: $('heat-player').value });
    background(map, 'heat'); const svg = $('heat-plot'); svg.replaceChildren(); result.points.forEach(p => dot(svg, p, 'rgba(255, 98, 70, 0.3)', 24));
    const c = result.counts; $('heat-counts').textContent = `plotted ${c.plotted} of ${c.total}; ${c.missing} missing position; ${c.outside} outside map; ${c.ambiguous} ambiguous; ${result.rounds} rounds`;
  }
  $('heat-files').addEventListener('change', async e => {
    const id = ++loadId, files = Array.from(e.target.files); if (!files.length) return;
    try {
      const texts = await Promise.all(files.map(f => f.text())); if (id !== loadId) return;
      const parsed = texts.map(RoundReplay.parseReplay), bad = parsed.find(p => p.error);
      if (bad) { $('heat-alert').textContent = `${bad.error} · Nothing changed.`; return; }
      replays = parsed.map(p => p.replay); $('heat-alert').textContent = '';
      const select = $('heat-map'); select.replaceChildren(); [...new Set(replays.map(r => r.map))].forEach(m => option(select, m ?? '', m ?? 'Unknown')); filters();
    } catch (_) { if (id === loadId) $('heat-alert').textContent = 'file_read_error · Nothing changed.'; }
    finally { if (id === loadId) e.target.value = ''; }
  });
  $('heat-map').addEventListener('change', filters);
  for (const id of ['heat-layer', 'heat-agent', 'heat-player']) $(id).addEventListener('change', renderHeat);
  return { round: setRound, playback, select: i => show(i === null ? '' : String(i)), onSelect: fn => { callback = fn; } };
})();
