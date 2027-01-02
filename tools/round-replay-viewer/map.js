/* Map projection and event-derived positions; no browser or network required. */
(function (root, factory) {
  const api = typeof module !== 'undefined' ? factory(require('./calibration'), require('./replay')) : factory(root.RoundReplayCalibration, root.RoundReplay);
  if (typeof module !== 'undefined') module.exports = api;
  else root.RoundReplayMap = api;
})(typeof globalThis !== 'undefined' ? globalThis : this, function (calibration, replay) {
  'use strict';
  const calibrated = map => Object.hasOwn(calibration, map);
  function project(map, position) {
    if (!position || !calibrated(map)) return null;
    const c = calibration[map];
    return { u: position.y * c.xMultiplier + c.xScalarToAdd, v: position.x * c.yMultiplier + c.yScalarToAdd };
  }
  const inside = p => p && p.u >= 0 && p.u <= 1 && p.v >= 0 && p.v <= 1;
  function snapshot(round, eventIndex) {
    const event = round.events[eventIndex];
    if (!event) return null;
    const players = (event.snapshots || []).map(s => ({ ref: s.player, position: s.position, facing: s.facingMilliRad }));
    const present = new Set(players.map(p => p.ref));
    const plant = round.events.find(e => e.type === 'plant');
    const planted = plant && (event === plant || event.type === 'defuse' || event.timeMs !== null && plant.timeMs !== null && event.timeMs >= plant.timeMs);
    return { players, victim: event.type === 'kill' ? event.position : null, spike: planted ? plant.position : null,
      notInSnapshot: round.players.filter(p => !present.has(p.ref)), noPosition: players.filter(p => !p.position), hasSnapshots: event.snapshots !== null && event.snapshots.length > 0 };
  }
  function heatmap(replays, { map, layer, agent = '', player = '' }) {
    const rounds = replays.filter(r => r.map === map), points = [];
    const counts = { total: 0, plotted: 0, missing: 0, outside: 0, ambiguous: 0 };
    const playerAllowed = !replay.assembleMatch(rounds).error;
    for (const round of rounds) {
      const roster = ref => round.players.find(p => p.ref === ref);
      const enemy = e => e.type === 'kill' && roster(e.actor) && roster(e.victim) && roster(e.actor).team !== roster(e.victim).team;
      let events = round.events.filter(e => layer === 'kills' ? enemy(e) : e.type === 'kill' && e.victim !== null);
      if (layer === 'openings') {
        events = round.events.filter(e => e.timeMs !== null && enemy(e));
        if (events.length) {
          const first = Math.min(...events.map(e => e.timeMs));
          events = events.filter(e => e.timeMs === first);
          if (events.length > 1) { counts.ambiguous++; continue; }
        }
      }
      for (const e of events) {
        const who = roster(layer === 'kills' ? e.actor : e.victim);
        if (agent && who.agent !== agent || player && playerAllowed && who.ref !== player) continue;
        counts.total++;
        const position = layer === 'kills' ? e.snapshots?.find(s => s.player === e.actor)?.position : e.position;
        if (!position) { counts.missing++; continue; }
        const p = project(map, position);
        if (!p) continue;
        if (!inside(p)) { counts.outside++; continue; }
        points.push(p); counts.plotted++;
      }
    }
    return { points, counts, rounds: rounds.length, playerAllowed };
  }
  return { calibrated, project, inside, snapshot, heatmap };
});
