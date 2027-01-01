import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {test} from 'node:test';

import {
  deadBefore, facingYaw, forward, HORIZONTAL_FOV, project, projectScreen, resolveCamera, step, transform,
  validate, visible
} from './core.js';

const map = JSON.parse(readFileSync(new URL('./map.json', import.meta.url)));
const replay = JSON.parse(readFileSync(new URL('./replay.json', import.meta.url)));
const event = {
  killerId: 'a',
  victimId: 'b',
  victimPosition: {x: 100, y: 0},
  snapshots: [{playerId: 'a', position: {x: 0, y: 0}, facing: 0}]
};
test('camera rows and zero values', () => {
  let c = resolveCamera(map, event, 'killer');
  assert.equal(c.label, 'Recorded facing');
  assert.equal(c.position.x, 0);
  assert.equal(c.yaw, 0);
  c = resolveCamera(map, event, 'victim');
  assert.match(c.label, /Computed look-at.*death position/);
  const e = {
    ...event,
    victimPosition: null,
    snapshots: [{playerId: 'a', position: {x: 0, y: 0}, facing: null}]
  };
  assert.equal(resolveCamera(map, e, 'killer').label, 'Facing unknown');
  assert.equal(resolveCamera(map, e, 'victim').position, null);
  e.victimPosition = {x: 100, y: 0};
  assert.equal(resolveCamera(map, e, 'killer').label, 'Computed look-at');
});
test('facing and positions share the transform on scene and minimap', () => {
  const c = resolveCamera(map, event, 'killer'), a = transform(map, {x: 0, y: 0}),
        b = transform(map, {x: 100, y: 0}), f = forward(c.yaw);
  assert.ok((b.x - a.x) * f.x + (b.z - a.z) * f.z > 0.99);
  const p = project(map, a, 400, 400), q = project(map, b, 400, 400),
        d = project(map, {x: a.x + f.x, z: a.z + f.z}, 400, 400);
  assert.ok((q.x - p.x) * (d.x - p.x) + (q.y - p.y) * (d.y - p.y) > 0);
});
test('visibility and stepping', () => {
  assert.equal(
      visible(
          {x: 0, y: 1, z: 0}, {x: 4, y: 1, z: 0}, [{minX: 1, maxX: 2, minY: 0, maxY: 2, minZ: -1, maxZ: 1}]),
      false);
  assert.equal(
      visible(
          {x: 0, y: 3, z: 0}, {x: 4, y: 3, z: 0}, [{minX: 1, maxX: 2, minY: 0, maxY: 2, minZ: -1, maxZ: 1}]),
      true);
  assert.equal(step(0, -1, 3), 2)
});
test('fixture contract', () => {
  validate(map, replay);
  assert.throws(() => validate({...map, version: 2}, replay), /version/i);
  assert.throws(() => validate(map, {...replay, version: 2}), /version/i);
  assert.equal(replay.events.length, 3);
  assert.equal(new Set(replay.events.map(e => e.id)).size, 3);
  const ids = new Set(replay.players.map(p => p.id));
  assert.ok(replay.events.some(e => e.victimPosition === null));
  assert.ok(replay.events.some(e => !e.snapshots.some(s => s.playerId === e.victimId)));
  assert.ok(replay.events.some(e => e.snapshots.some(s => s.position === null)));
  assert.ok(replay.events.some(e => e.snapshots.some(s => s.facing === null)));
  assert.ok(replay.events.some(
      e => replay.players.some(p => p.id !== e.victimId && !e.snapshots.some(s => s.playerId === p.id))));
  for (const e of replay.events) {
    assert.ok(ids.has(e.killerId) && ids.has(e.victimId));
    assert.ok(e.snapshots.some(
        s => s.team === replay.players.find(p => p.id === e.killerId).team && s.playerId !== e.killerId));
    for (const s of e.snapshots) {
      assert.ok(ids.has(s.playerId));
      assert.equal(s.team, replay.players.find(p => p.id === s.playerId).team)
    }
    for (const p of [e.victimPosition, ...e.snapshots.map(s => s.position)].filter(Boolean)) {
      assert.ok(Number.isInteger(p.x) && Number.isInteger(p.y));
      for (const b of map.boxes)
        assert.ok(!(p.x >= b.x && p.x <= b.x + b.width && p.y >= b.y && p.y <= b.y + b.depth));
    }
  }
});


test('off-axis facing agrees with scene and minimap directions', () => {
  for (const target of [{x: 0, y: 100}, {x: 100, y: 100}]) {
    const angle = Math.atan2(target.y, target.x);
    const direction = forward(facingYaw(map, angle));
    const origin = transform(map, {x: 0, y: 0});
    const destination = transform(map, target);
    const length = Math.hypot(destination.x - origin.x, destination.z - origin.z);
    assert.ok(
        ((destination.x - origin.x) * direction.x + (destination.z - origin.z) * direction.z) / length >
        0.999);
    const start = project(map, origin, 400, 400);
    const end = project(map, destination, 400, 400);
    const arrow = project(map, {x: origin.x + direction.x, z: origin.z + direction.z}, 400, 400);
    const dot = (end.x - start.x) * (arrow.x - start.x) + (end.y - start.y) * (arrow.y - start.y);
    const norms =
        Math.hypot(end.x - start.x, end.y - start.y) * Math.hypot(arrow.x - start.x, arrow.y - start.y);
    assert.ok(dot / norms > 0.999);
    const camera = resolveCamera(
        map, {...event, snapshots: [{playerId: 'a', position: {x: 0, y: 0}, facing: angle}]}, 'killer');
    assert.equal(camera.yaw, facingYaw(map, angle));
  }
});

test('screen projection uses horizontal FOV and aspect', () => {
  const eye = {x: 0, y: 0, z: 0};
  const right = {x: 1, y: 0, z: 0};
  const up = {x: 0, y: 1, z: 0};
  const front = {x: 0, y: 0, z: 1};
  const edge = Math.tan(HORIZONTAL_FOV / 2);
  assert.deepEqual(projectScreen({x: 0, y: 0, z: 1}, eye, right, up, front, 2), {x: 50, y: 50});
  const corner = projectScreen({x: edge, y: edge / 2, z: 1}, eye, right, up, front, 2);
  assert.ok(Math.abs(corner.x - 100) < 1e-9 && Math.abs(corner.y) < 1e-9);
  assert.equal(projectScreen({x: 0, y: 0, z: -1}, eye, right, up, front, 2), null);
});

test('dead players never appear or act in later events', () => {
  const dead = new Set();
  for (const current of replay.events) {
    assert.ok(!dead.has(current.killerId));
    assert.ok(!dead.has(current.victimId));
    for (const snapshot of current.snapshots) assert.ok(!dead.has(snapshot.playerId));
    dead.add(current.victimId);
  }
});


test('a living player can have no snapshot', () => {
  const first = replay.events[0];
  assert.ok(replay.players.some(
      player => player.id !== first.victimId &&
          !first.snapshots.some(snapshot => snapshot.playerId === player.id)));
});

test('players who died earlier are not reported as missing', () => {
  assert.deepEqual([...deadBefore(replay, 0)], []);
  assert.deepEqual([...deadBefore(replay, 2)], ['b1', 'r2']);
});

test('an event without snapshots still resolves both cameras', () => {
  const bare = {killerId: 'a', victimId: 'b', victimPosition: {x: 100, y: 0}};
  assert.equal(resolveCamera(map, bare, 'killer').position, null);
  assert.equal(resolveCamera(map, bare, 'victim').label, 'Facing unknown · victim death position');
});
