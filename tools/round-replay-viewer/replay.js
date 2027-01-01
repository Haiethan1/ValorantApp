/* Round replay v1: all functions are independent of the browser and clock. */
(function (root, factory) {
  const api = factory();
  if (typeof module !== 'undefined') module.exports = api;
  else root.RoundReplay = api;
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';
  const keys = (o, names) => o !== null && typeof o === 'object' && !Array.isArray(o) && Object.keys(o).length === names.length && names.every(k => Object.hasOwn(o, k));
  const str = x => x === null || typeof x === 'string';
  // shortcut: JSON.parse cannot detect duplicate keys or distinguish 1.0 from 1.
  // Safe integers avoid silently changing Int64 values in JavaScript.
  const num = x => x === null || Number.isSafeInteger(x);
  const bool = x => x === null || typeof x === 'boolean';
  const pos = x => x === null || keys(x, ['x', 'y']) && Number.isSafeInteger(x.x) && Number.isSafeInteger(x.y);
  const cmp = (a, b) => { for (let i = 0; i < a.length; i++) { if (a[i] < b[i]) return -1; if (a[i] > b[i]) return 1; } return 0; };
  function parseReplay(text) {
    let r;
    try { r = JSON.parse(text); } catch (_) { return { error: 'invalid_replay' }; }
    const invalid = () => ({ error: 'invalid_replay' });
    if (!r || typeof r !== 'object' || Array.isArray(r) || !Object.hasOwn(r, 'schemaVersion')) return invalid();
    if (r.schemaVersion !== 1) return { error: 'unsupported_schema_version' };
    if (!keys(r, ['schemaVersion', 'map', 'roundNumber', 'players', 'outcome', 'economy', 'events']) || !str(r.map) || !Number.isSafeInteger(r.roundNumber) || r.roundNumber < 1 || !Array.isArray(r.players) || !Array.isArray(r.economy) || !Array.isArray(r.events)) return invalid();
    if (!r.players.every((p, i) => keys(p, ['ref', 'team', 'agent']) && p.ref === `p${i}` && ['blue', 'red'].includes(p.team) && str(p.agent))) return invalid();
    const ref = x => typeof x === 'string' && /^p(0|[1-9]\d*)$/.test(x) && Number(x.slice(1)) < r.players.length;
    const refNum = x => x === null ? Infinity : Number(x.slice(1));
    const sorted = a => Array.isArray(a) && a.every((x, i) => ref(x) && (!i || refNum(a[i - 1]) <= refNum(x)));
    const o = r.outcome;
    if (!keys(o, ['winningTeam', 'endType', 'bombPlanted', 'bombDefused']) || ![null, 'blue', 'red'].includes(o.winningTeam) || ![null, 'eliminated', 'defused', 'detonated', 'time_expired', 'unknown'].includes(o.endType) || !bool(o.bombPlanted) || !bool(o.bombDefused)) return invalid();
    if (r.economy.length !== r.players.length || !r.economy.every((e, i) => keys(e, ['player', 'loadoutValue', 'spent', 'remaining', 'weaponId', 'weaponName', 'armorId', 'armorName']) && e.player === `p${i}` && ['loadoutValue', 'spent', 'remaining'].every(k => num(e[k])) && ['weaponId', 'weaponName', 'armorId', 'armorName'].every(k => str(e[k])))) return invalid();
    let previous = null;
    for (const e of r.events) {
      if (!keys(e, ['type', 'timeMs', 'actor', 'victim', 'assistants', 'weapon', 'secondaryFire', 'site', 'position', 'snapshots'])) return invalid();
      const rank = ['kill', 'plant', 'defuse'].indexOf(e.type);
      if (rank < 0 || !num(e.timeMs) || e.timeMs !== null && e.timeMs < 0 || !(e.actor === null || ref(e.actor)) || !(e.victim === null || ref(e.victim)) || !sorted(e.assistants) || !bool(e.secondaryFire) || !str(e.site) || !pos(e.position)) return invalid();
      if (e.type === 'kill' ? !keys(e.weapon, ['id', 'name']) || !str(e.weapon.id) || !str(e.weapon.name) || e.site !== null : e.weapon !== null || e.victim !== null || e.assistants.length !== 0 || e.secondaryFire !== null || e.type !== 'plant' && e.site !== null) return invalid();
      if (e.snapshots !== null && (!Array.isArray(e.snapshots) || !e.snapshots.every((s, i, a) => keys(s, ['player', 'position', 'facingMilliRad']) && ref(s.player) && (!i || refNum(a[i - 1].player) <= refNum(s.player)) && pos(s.position) && num(s.facingMilliRad)))) return invalid();
      const order = [e.timeMs === null ? 1 : 0, e.timeMs || 0, rank, refNum(e.actor), refNum(e.victim)];
      if (previous && cmp(previous, order) > 0) return invalid();
      previous = order;
    }
    return { replay: r };
  }
  function assembleMatch(replays) {
    if (!Array.isArray(replays) || !replays.length) return { error: 'invalid_replay' };
    const rounds = [];
    for (const value of replays) {
      let parsed;
      try { parsed = parseReplay(JSON.stringify(value)); } catch (_) { return { error: 'invalid_replay' }; }
      if (parsed.error) return parsed;
      // Real matches are far shorter than 200 rounds; bound viewer gaps and buttons.
      if (parsed.replay.roundNumber > 200) return { error: 'invalid_replay' };
      rounds.push(parsed.replay);
    }
    rounds.sort((a, b) => a.roundNumber - b.roundNumber);
    const first = rounds[0];
    if (rounds.some((r, i) => r.map !== first.map || r.players.length !== first.players.length || r.players.some((p, n) => p.ref !== first.players[n].ref || p.team !== first.players[n].team || p.agent !== first.players[n].agent) || i && r.roundNumber === rounds[i - 1].roundNumber)) return { error: 'incompatible_replays' };
    const score = { blue: 0, red: 0, unknown: 0 };
    const scoreboard = first.players.map(p => ({ ...p, kills: 0, deaths: 0, assists: 0 }));
    for (const r of rounds) {
      score[r.outcome.winningTeam || 'unknown']++;
      for (const e of r.events) if (e.type === 'kill') {
        const actor = e.actor === null ? null : scoreboard[Number(e.actor.slice(1))];
        const victim = e.victim === null ? null : scoreboard[Number(e.victim.slice(1))];
        if (victim) victim.deaths++;
        if (actor && victim && actor.team !== victim.team) actor.kills++;
        for (const assistant of new Set(e.assistants)) scoreboard[Number(assistant.slice(1))].assists++;
      }
    }
    const loaded = new Set(rounds.map(r => r.roundNumber));
    const gaps = []; for (let n = 1; n < rounds[rounds.length - 1].roundNumber; n++) if (!loaded.has(n)) gaps.push(n);
    return { match: { map: first.map, players: first.players, rounds, gaps, score, scoreboard } };
  }
  function timeline(round) {
    const timed = round.events.filter(e => e.timeMs !== null);
    return { timed, unknown: round.events.filter(e => e.timeMs === null), end: timed.length ? timed[timed.length - 1].timeMs : null };
  }
  // timeMs null means before the first event, including an event at zero.
  function initialState(round, session = 0) { return { round, timeMs: null, playing: false, speed: 1, session }; }
  function switchRound(state, round) { return { ...initialState(round, state.session + 1), speed: state.speed }; }
  function play(state) {
    const end = timeline(state.round).end;
    if (end === null || state.playing) return state;
    return { ...state, timeMs: state.timeMs !== null && state.timeMs >= end ? null : state.timeMs, playing: true, session: state.session + 1 };
  }
  function pause(state) { return state.playing ? { ...state, playing: false, session: state.session + 1 } : state; }
  function setSpeed(state, speed) { return Number.isFinite(speed) && speed > 0 ? { ...state, speed } : state; }
  function seek(state, timeMs) {
    const end = timeline(state.round).end;
    if (end === null || !Number.isFinite(timeMs)) return state;
    const time = timeMs < 0 ? null : Math.min(end, timeMs);
    return { ...state, timeMs: time, playing: time === end ? false : state.playing, session: state.session + 1 };
  }
  function step(state, direction) {
    const times = [...new Set(timeline(state.round).timed.map(e => e.timeMs))];
    if (!times.length || !direction) return state;
    let time;
    if (direction > 0) time = times.find(t => state.timeMs === null || t > state.timeMs);
    else time = [...times].reverse().find(t => state.timeMs !== null && t < state.timeMs);
    if (time === undefined && direction > 0) return pause(state);
    return { ...state, timeMs: time === undefined ? null : time, playing: false, session: state.session + 1 };
  }
  function tick(state, elapsedMs, session) {
    if (!state.playing || session !== state.session || !Number.isFinite(elapsedMs) || elapsedMs < 0) return state;
    const end = timeline(state.round).end;
    if (end === null) return state;
    const time = Math.min(end, (state.timeMs === null ? 0 : state.timeMs) + Math.min(elapsedMs, 250) * state.speed);
    return { ...state, timeMs: time, playing: time < end };
  }
  function currentView(state) {
    const { timed, unknown, end } = timeline(state.round);
    const visible = timed.filter(e => state.timeMs !== null && e.timeMs <= state.timeMs);
    let spike = { status: state.round.outcome.bombPlanted === null && !state.round.events.some(e => e.type === 'plant') ? 'unknown' : 'not_planted', site: null };
    for (const e of visible) {
      if (e.type === 'plant') spike = { status: 'planted', site: e.site };
      if (e.type === 'defuse') spike = { status: 'defused', site: spike.site ?? unknown.find(event => event.type === 'plant')?.site ?? null };
    }
    if (spike.status === 'not_planted' || spike.status === 'unknown') {
      const plant = unknown.find(e => e.type === 'plant');
      if (plant || state.round.outcome.bombPlanted === true && !state.round.events.some(e => e.type === 'plant')) spike = { status: 'planted_unknown_time', site: plant ? plant.site : null };
    }
    spike.defuseTimeUnknown = !timed.some(e => e.type === 'defuse') && (state.round.outcome.bombDefused === true || unknown.some(e => e.type === 'defuse'));
    return { end, unknownEvents: unknown, killFeed: visible.filter(e => e.type === 'kill'), spike };
  }
  function economyRows(round) {
    const rows = round.players.map((p, i) => ({ ...p, ...round.economy[i] }));
    const totals = {};
    for (const team of ['blue', 'red']) {
      const members = rows.filter(r => r.team === team);
      totals[team] = Object.fromEntries(['loadoutValue', 'spent', 'remaining'].map(k => [k, members.some(r => r[k] === null) ? null : members.reduce((sum, r) => sum + r[k], 0)]));
    }
    return { rows, totals };
  }
  return { parseReplay, assembleMatch, timeline, initialState, switchRound, play, pause, setSpeed, seek, step, tick, currentView, economyRows };
});
