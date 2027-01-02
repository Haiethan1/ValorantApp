'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const map = require('./map');
const fixture = name => structuredClone(require(`../../contracts/round-replay/v1/${name}.expected.json`));

test('Lotus site landmarks and axes', () => {
  for (const [x, y, left, right, top, bottom] of [[7735.5396, 5557.309, 855, 952, 270, 390], [6368.0327, 668.18317, 429, 565, 392, 471], [6676.6636, -4265.876, 58, 168, 421, 503]]) {
    const p = map.project('Lotus', { x, y }); assert.ok(p.u * 1024 >= left && p.u * 1024 <= right && p.v * 1024 >= top && p.v * 1024 <= bottom);
  }
  const origin = map.project('Lotus', { x: 0, y: 0 }), x = map.project('Lotus', { x: 1000, y: 0 }), y = map.project('Lotus', { x: 0, y: 1000 });
  assert.ok(Math.abs(x.v - origin.v + .072) < 1e-12); assert.ok(Math.abs(y.u - origin.u - .072) < 1e-12);
  assert.equal(map.project('toString', { x: 0, y: 0 }), null); assert.equal(map.project('Lotus', null), null);
});

test('Lotus kill actors face their victims after projection', () => {
  const round = fixture('lotus-r5-clutch'); let tested = 0;
  for (const e of round.events.filter(e => e.type === 'kill')) {
    const actor = e.snapshots?.find(s => s.player === e.actor);
    if (!actor?.position || actor.facingMilliRad === null || !e.position) continue;
    const a = actor.facingMilliRad / 1000, p = map.project(round.map, actor.position), q = map.project(round.map, { x: actor.position.x + Math.cos(a) * 100, y: actor.position.y + Math.sin(a) * 100 }), v = map.project(round.map, e.position);
    const angle = Math.abs(Math.atan2((q.u-p.u)*(v.v-p.v)-(q.v-p.v)*(v.u-p.u), (q.u-p.u)*(v.u-p.u)+(q.v-p.v)*(v.v-p.v)));
    assert.ok(angle < .15, `angle ${angle}`); tested++;
  }
  assert.ok(tested > 0);
});

test('snapshot preserves absent and missing players and plant knowledge', () => {
  const r = fixture('synthetic-partial-positions');
  let s = map.snapshot(r, 0); assert.equal(s.noPosition[0].ref, 'p0'); assert.equal(s.spike, null);
  s = map.snapshot(r, 1); assert.equal(s.hasSnapshots, false); assert.equal(s.notInSnapshot.length, r.players.length);
  const plant = { ...r.events[0], type: 'plant', timeMs: 15, position: { x: 1, y: 2 } }; r.events.splice(1, 0, plant);
  assert.equal(map.snapshot(r, 0).spike, null); assert.deepEqual(map.snapshot(r, 1).spike, plant.position); assert.deepEqual(map.snapshot(r, 2).spike, plant.position);
  plant.timeMs = null; assert.equal(map.snapshot(r, 2).spike, null); r.events[2].type = 'defuse'; assert.deepEqual(map.snapshot(r, 2).spike, plant.position);
});

test('heatmap counts positions, filters, unknown map and opening ambiguity', () => {
  const r = fixture('synthetic-partial-positions'); r.map = 'Lotus';
  let h = map.heatmap([r], { map: 'Lotus', layer: 'kills' }); assert.equal(h.counts.total, 3); assert.equal(h.counts.missing, 3);
  r.events[0].snapshots[0].position = { x: 0, y: 0 }; r.events[1].position = { x: 999999, y: 0 }; r.events[2].position = null;
  h = map.heatmap([r], { map: 'Lotus', layer: 'deaths' }); assert.deepEqual(h.counts, { total: 3, plotted: 1, missing: 1, outside: 1, ambiguous: 0 });
  assert.equal(map.heatmap([r], { map: 'Lotus', layer: 'kills', player: 'p1' }).counts.total, 0);
  assert.equal(map.heatmap([r], { map: 'Lotus', layer: 'deaths', agent: 'no such agent' }).counts.total, 0);
  r.events[1].timeMs = r.events[0].timeMs; h = map.heatmap([r], { map: 'Lotus', layer: 'openings' }); assert.equal(h.counts.ambiguous, 1); assert.equal(h.counts.total, 0);
  r.events[0].timeMs = null; r.events[1].actor = r.events[1].victim; assert.equal(map.heatmap([r], { map: 'Lotus', layer: 'kills' }).counts.total, 2); h = map.heatmap([r], { map: 'Lotus', layer: 'openings' }); assert.equal(h.counts.total, 1); assert.equal(h.counts.missing, 1);
  r.map = 'Unknown'; h = map.heatmap([r], { map: 'Unknown', layer: 'deaths' }); assert.equal(h.counts.total, 3); assert.equal(h.counts.plotted, 0);
  assert.equal(map.heatmap([r, r], { map: 'Unknown', layer: 'deaths' }).playerAllowed, false);
});
