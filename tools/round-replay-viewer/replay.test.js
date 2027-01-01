'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const api = require('./replay.js');
const root = path.resolve(__dirname, '../..');
const read = p => fs.readFileSync(path.join(root, p), 'utf8');
const samples = fs.readdirSync(path.join(__dirname, 'samples')).map(f => JSON.parse(fs.readFileSync(path.join(__dirname, 'samples', f), 'utf8')));
const sample = n => samples.find(r => r.roundNumber === n);
const copy = x => structuredClone(x);

test('contract read cases and every expected replay', () => {
  const manifest = JSON.parse(read('contracts/round-replay/v1/manifest.json'));
  for (const c of manifest.readCases) assert.equal(api.parseReplay(read(c.replay)).error, c.error, c.id);
  for (const file of fs.readdirSync(path.join(root, 'contracts/round-replay/v1')).filter(f => f.endsWith('.expected.json'))) assert.ok(api.parseReplay(read('contracts/round-replay/v1/' + file)).replay, file);
  for (const r of samples) assert.deepEqual(api.parseReplay(JSON.stringify(r)), { replay: r });
  assert.equal(api.parseReplay('{').error, 'invalid_replay');
  assert.equal(api.parseReplay('{"schemaVersion":2,"extra":true}').error, 'unsupported_schema_version');
  assert.equal(api.parseReplay('{}').error, 'invalid_replay');
});

test('strict validation of shapes, references, types and event ordering', () => {
  const mutations = [r => delete r.map, r => r.extra = 0, r => r.players[0].ref = 'p9', r => r.economy[0].spent = 1.5, r => r.events[0].actor = 'p9', r => r.events[0].assistants = ['p2', 'p1'], r => r.events.reverse(), r => r.events[0].timeMs = -1, r => r.events[0].weapon = null, r => r.events[1].site = 1, r => r.events[0].snapshots = [{player:'p0',position:{x:0},facingMilliRad:null}]];
  for (const mutate of mutations) { const r = copy(sample(1)); mutate(r); assert.equal(api.parseReplay(JSON.stringify(r)).error, 'invalid_replay'); }
});

test('match aggregation, unknowns, gaps, teamkills and atomic errors', () => {
  const result = api.assembleMatch([...samples].reverse());
  const m = result.match;
  assert.deepEqual(m.rounds.map(r => r.roundNumber), [1, 2, 3, 5, 6]);
  assert.deepEqual(m.gaps, [4]);
  assert.deepEqual(m.score, {blue:2, red:2, unknown:1});
  assert.deepEqual(m.scoreboard.map(p => [p.kills,p.deaths,p.assists]), [[2,1,0],[0,1,1],[0,0,0],[1,3,0],[0,0,0],[0,0,0]]);
  assert.equal(api.assembleMatch([sample(1), sample(1)]).error, 'incompatible_replays');
  const other = copy(sample(2)); other.players[0].agent = 'Other';
  assert.deepEqual(api.assembleMatch([sample(1), other]), {error:'incompatible_replays'});
  assert.equal(m.rounds.length, 5);
  const reordered = copy(sample(2)); reordered.players[0] = {agent: reordered.players[0].agent, team:'blue', ref:'p0'};
  assert.ok(api.assembleMatch([sample(1), reordered]).match);
});

test('match assembly bounds round numbers without changing the replay contract', () => {
  const r = copy(sample(1)); r.roundNumber = 200;
  assert.ok(api.assembleMatch([r]).match);
  r.roundNumber = 201;
  assert.deepEqual(api.parseReplay(JSON.stringify(r)), { replay: r });
  assert.deepEqual(api.assembleMatch([sample(1), r]), { error: 'invalid_replay' });
});

test('playback handles zero, ties, end, speed, seeking and stale sessions', () => {
  let s = api.initialState(sample(1));
  assert.equal(api.currentView(s).killFeed.length, 0);
  s = api.step(s, 1); assert.equal(s.timeMs, 0); assert.equal(api.currentView(s).killFeed.length, 1);
  s = api.step(s, -1); assert.equal(s.timeMs, null);
  s = api.play(s); const session = s.session;
  s = api.setSpeed(s, 2); assert.equal(s.timeMs, null);
  for (let i = 0; i < 20; i++) s = api.tick(s, 250, session); assert.equal(s.timeMs, 10000); assert.equal(api.currentView(s).spike.status, 'planted');
  for (let i = 0; i < 20; i++) s = api.tick(s, 250, session); assert.equal(s.timeMs, 20000); assert.equal(s.playing, false); assert.equal(api.currentView(s).spike.status, 'defused');
  s = api.play(s); assert.equal(s.timeMs, null); assert.equal(s.playing, true);
  const old = s.session; s = api.switchRound(s, sample(2)); assert.equal(s.playing, false); assert.equal(s.timeMs, null);
  s = api.play(s); assert.deepEqual(api.tick(s, 100, old), s);
  s = api.step(s, 1); assert.equal(s.timeMs, 25000); assert.equal(api.currentView(s).killFeed.length, 1); assert.equal(api.currentView(s).spike.status, 'planted');
  s = api.step(s, -1); assert.equal(s.timeMs, null);
  s = api.seek(s, 99999); assert.equal(s.timeMs, 25000);
  s = api.seek(s, -1); assert.equal(s.timeMs, null); assert.equal(api.currentView(s).killFeed.length, 0);
  const empty = api.initialState(sample(5)); assert.equal(api.play(empty), empty); assert.equal(api.seek(empty, 0), empty); assert.equal(api.currentView(empty).unknownEvents.length, 1);
});

test('playback caps a long frame before applying speed', () => {
  let s = api.setSpeed(api.play(api.initialState(sample(1))), 2);
  s = api.tick(s, 5000, s.session);
  assert.equal(s.timeMs, 500);
});

test('timed defuse retains the site of an untimed plant', () => {
  const r = copy(sample(1));
  const plant = r.events.find(e => e.type === 'plant');
  plant.timeMs = null; plant.site = 'A';
  r.events = [...r.events.filter(e => e !== plant), plant];
  assert.ok(api.parseReplay(JSON.stringify(r)).replay);
  const view = api.currentView(api.seek(api.initialState(r), 20000));
  assert.equal(view.spike.status, 'defused');
  assert.equal(view.spike.site, 'A');
});

test('spike uncertainty and economy preserve missing values', () => {
  assert.equal(api.currentView(api.initialState(sample(3))).spike.status, 'planted_unknown_time');
  assert.equal(api.currentView(api.initialState(sample(5))).spike.status, 'unknown');
  const e = api.economyRows(sample(1));
  assert.equal(e.rows[0].spent, 0); assert.equal(e.rows[1].spent, null); assert.equal(e.totals.blue.spent, null);
  const r = copy(sample(1)); for (const row of r.economy) row.spent = 0;
  assert.equal(api.economyRows(r).totals.blue.spent, 0);
});

test('defuse time is unknown only when no timed defuse exists', () => {
  const timed = copy(sample(1));
  assert.equal(api.currentView(api.initialState(timed)).spike.defuseTimeUnknown, false);
  assert.equal(api.currentView(api.seek(api.initialState(timed), 10000)).spike.defuseTimeUnknown, false);
  assert.equal(api.currentView(api.seek(api.initialState(timed), 20000)).spike.defuseTimeUnknown, false);
  const missing = copy(timed); missing.events = missing.events.filter(e => e.type !== 'defuse');
  assert.equal(api.currentView(api.initialState(missing)).spike.defuseTimeUnknown, true);
  missing.outcome.bombDefused = false;
  assert.equal(api.currentView(api.initialState(missing)).spike.defuseTimeUnknown, false);
  const untimed = copy(timed.events.find(e => e.type === 'defuse')); untimed.timeMs = null;
  missing.events.push(untimed);
  assert.equal(api.currentView(api.initialState(missing)).spike.defuseTimeUnknown, true);
  timed.events.push(untimed);
  assert.equal(api.currentView(api.initialState(timed)).spike.defuseTimeUnknown, false);
});

test('classic browser script exposes a single global', () => {
  const context = vm.createContext({}); vm.runInContext(fs.readFileSync(path.join(__dirname, 'replay.js'), 'utf8'), context);
  assert.equal(typeof context.RoundReplay.parseReplay, 'function');
});
