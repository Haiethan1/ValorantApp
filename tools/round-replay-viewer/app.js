'use strict';
(() => {
  const api = RoundReplay;
  const $ = id => document.getElementById(id);
  let match = null, state = null, frame = null, lastFrame = null, loadId = 0;
  const value = x => x == null || x === '' ? 'unknown' : String(x);
  const displayTime = ms => ms === null ? 'Before start' : `${(Math.floor(ms / 100) / 10).toFixed(1)} s`;
  function cancel() { if (frame !== null) cancelAnimationFrame(frame); frame = null; lastFrame = null; }
  function cellRow(body, values) {
    const row = document.createElement('tr');
    for (const item of values) { const cell = document.createElement('td'); cell.textContent = value(item); row.append(cell); }
    body.append(row);
  }
  function list(id, items) {
    const el = $(id); el.replaceChildren();
    for (const item of items) { const li = document.createElement('li'); li.textContent = item; el.append(li); }
  }
  function player(ref) {
    if (ref == null) return value(ref);
    const agent = state.round.players.find(p => p.ref === ref)?.agent;
    return agent ? `${ref} ${agent}` : ref;
  }
  function eventText(e) {
    if (e.type === 'kill') return `${player(e.actor)} → ${player(e.victim)} · assistants: ${e.assistants.length ? [...new Set(e.assistants)].map(player).join(', ') : 'none'} · weapon: ${value(e.weapon.name || e.weapon.id)}${e.secondaryFire === true ? ' · secondary fire' : ''}`;
    return `${e.type} · ${player(e.actor)}${e.site ? ` · site ${e.site}` : ''}`;
  }
  function renderMatch() {
    $('match-summary').textContent = `Map: ${value(match.map)} · Score from loaded rounds: Blue ${match.score.blue} / Red ${match.score.red} / unknown ${match.score.unknown}`;
    $('scoreboard').replaceChildren();
    for (const p of match.scoreboard) cellRow($('scoreboard'), [p.ref, p.agent, p.team, p.kills, p.deaths, p.assists]);
    const strip = $('rounds'); strip.replaceChildren();
    const byNumber = new Map(match.rounds.map(r => [r.roundNumber, r]));
    for (let n = 1; n <= match.rounds.at(-1).roundNumber; n++) {
      const round = byNumber.get(n), button = document.createElement('button');
      button.textContent = `Round ${n} · ${round ? round.outcome.winningTeam == null ? 'winner unknown' : `${round.outcome.winningTeam} wins` : 'not loaded'}`;
      button.disabled = !round;
      if (round) { button.dataset.round = n; button.setAttribute('aria-pressed', String(round === state.round)); button.addEventListener('click', () => { cancel(); state = api.switchRound(state, round); renderRound(); }); }
      strip.append(button);
    }
  }
  function renderRound() {
    for (const button of $('rounds').querySelectorAll('[data-round]')) button.setAttribute('aria-pressed', String(Number(button.dataset.round) === state.round.roundNumber));
    $('round-title').textContent = `Round ${state.round.roundNumber} playback`;
    $('outcome').textContent = `Outcome: ${value(state.round.outcome.endType)}`;
    const economy = api.economyRows(state.round); $('economy').replaceChildren();
    for (const r of economy.rows) cellRow($('economy'), [player(r.ref), r.team, r.loadoutValue, r.spent, r.remaining, r.weaponName || r.weaponId, r.armorName || r.armorId]);
    for (const team of ['blue', 'red']) { const t = economy.totals[team]; cellRow($('economy'), [`${team} total`, team, t.loadoutValue, t.spent, t.remaining, '—', '—']); }
    const unknown = api.timeline(state.round).unknown.map(eventText);
    list('unknown-events', unknown.length ? unknown : ['None']);
    RoundReplayMapView.round(state.round);
    renderPlayback();
  }
  function renderPlayback() {
    RoundReplayMapView.playback(state);
    const view = api.currentView(state), hasTime = view.end !== null;
    for (const id of ['play', 'previous', 'next', 'seek']) $(id).disabled = !hasTime;
    $('play').textContent = state.playing ? 'Pause' : 'Play';
    $('seek').max = hasTime ? view.end : 0;
    $('seek').value = state.timeMs === null ? -1 : Math.round(state.timeMs);
    $('seek').setAttribute('aria-valuetext', displayTime(state.timeMs));
    $('time').textContent = displayTime(state.timeMs);
    $('timeline-note').textContent = hasTime ? 'The timeline ends at the last timed event.' : 'Playback unavailable: this round has no timed events.';
    list('kills', view.killFeed.map(eventText));
    const spike = view.spike;
    $('spike').textContent = `${spike.status.replaceAll('_', ' ')}${spike.site ? ` · site ${spike.site}` : ''}${spike.defuseTimeUnknown ? ' · defuse time unknown' : ''}`;
    list('spike-events', api.timeline(state.round).timed.filter(e => e.type !== 'kill' && state.timeMs !== null && e.timeMs <= state.timeMs).map(eventText));
  }
  function schedule() {
    const session = state.session;
    frame = requestAnimationFrame(function advance(now) {
      frame = null;
      if (lastFrame !== null) state = api.tick(state, now - lastFrame, session);
      lastFrame = now; renderPlayback();
      if (state.playing && state.session === session) frame = requestAnimationFrame(advance); else lastFrame = null;
    });
  }
  $('files').addEventListener('change', async e => {
    const id = ++loadId, files = Array.from(e.target.files);
    if (!files.length) return;
    try {
      const texts = await Promise.all(files.map(f => f.text()));
      if (id !== loadId) return;
      const parsed = texts.map(api.parseReplay), bad = parsed.find(p => p.error);
      const result = bad || api.assembleMatch(parsed.map(p => p.replay));
      if (result.error) { $('alert').textContent = `${result.error} · Nothing changed.`; return; }
      cancel(); match = result.match; state = api.initialState(match.rounds[0]); state = api.setSpeed(state, Number($('speed').value));
      $('alert').textContent = ''; renderMatch(); renderRound();
    } catch (_) { if (id === loadId) $('alert').textContent = 'file_read_error · Nothing changed.'; }
    finally { if (id === loadId) e.target.value = ''; }
  });
  RoundReplayMapView.onSelect(index => { cancel(); state = api.pause(state); const event = state.round.events[index]; if (index === null) state = api.seek(state, -1); else if (event && event.timeMs !== null) state = api.seek(state, event.timeMs); renderPlayback(); RoundReplayMapView.select(index); });
  $('play').addEventListener('click', () => { cancel(); state = state.playing ? api.pause(state) : api.play(state); renderPlayback(); if (state.playing) schedule(); });
  for (const [id, dir] of [['previous', -1], ['next', 1]]) $(id).addEventListener('click', () => { cancel(); state = api.step(state, dir); renderPlayback(); });
  $('seek').addEventListener('input', e => { cancel(); state = api.seek(state, Number(e.target.value)); renderPlayback(); if (state.playing) schedule(); });
  $('speed').addEventListener('change', e => { if (state) state = api.setSpeed(state, Number(e.target.value)); });
})();
