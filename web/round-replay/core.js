export const HORIZONTAL_FOV = 103 * Math.PI / 180;

export function validate(map, replay) {
  if (map.version !== 1 || replay.version !== 1) throw Error('Unsupported data version');
}

export function transform(map, point) {
  return {
    x: (point.x - map.transform.origin.x) * map.transform.scale,
    z: (point.y - map.transform.origin.y) * map.transform.scale * map.transform.ySign
  };
}

export function facingYaw(map, facing) {
  return Math.atan2(Math.sin(facing) * map.transform.ySign, Math.cos(facing)) || 0;
}

export function forward(yaw) {
  return { x: Math.cos(yaw), z: Math.sin(yaw) };
}

export function snapshotFor(event, id) {
  return event.snapshots?.find(snapshot => snapshot.playerId === id);
}

export function playerPosition(event, id) {
  const snapshot = snapshotFor(event, id);
  if (snapshot?.position != null) return { position: snapshot.position, death: false };
  if (id === event.victimId && event.victimPosition != null) {
    return { position: event.victimPosition, death: true };
  }
  return { position: null, death: false };
}

export function resolveCamera(map, event, mode) {
  const id = mode === 'killer' ? event.killerId : event.victimId;
  const other = mode === 'killer' ? event.victimId : event.killerId;
  const source = playerPosition(event, id);
  const snapshot = snapshotFor(event, id);
  if (source.position == null) return { position: null, yaw: 0, label: 'Position unavailable' };
  const position = transform(map, source.position);
  const target = playerPosition(event, other).position;
  let yaw = 0;
  let label;
  if (snapshot?.facing != null) {
    yaw = facingYaw(map, snapshot.facing);
    label = 'Recorded facing';
  } else if (target != null) {
    const destination = transform(map, target);
    yaw = Math.atan2(destination.z - position.z, destination.x - position.x);
    label = 'Computed look-at';
  } else {
    label = 'Facing unknown';
  }
  return { position, yaw, label: label + (source.death ? ' · victim death position' : '') };
}

export function project(map, point, width, height) {
  const first = transform(map, { x: map.bounds.minX, y: map.bounds.minY });
  const last = transform(map, { x: map.bounds.maxX, y: map.bounds.maxY });
  return {
    x: (point.x - Math.min(first.x, last.x)) / Math.abs(last.x - first.x) * width,
    y: (point.z - Math.min(first.z, last.z)) / Math.abs(last.z - first.z) * height
  };
}

export function projectScreen(point, eye, right, up, front, aspect) {
  const relative = { x: point.x - eye.x, y: point.y - eye.y, z: point.z - eye.z };
  const dot = (a, b) => a.x * b.x + a.y * b.y + a.z * b.z;
  const depth = dot(relative, front);
  if (depth <= 0) return null;
  const horizontalScale = Math.tan(HORIZONTAL_FOV / 2);
  return {
    x: (dot(relative, right) / depth / horizontalScale + 1) * 50,
    y: (1 - dot(relative, up) / depth / (horizontalScale / aspect)) * 50
  };
}

export function deadBefore(replay, index) {
  return new Set(replay.events.slice(0, index).map(event => event.victimId));
}

export function step(index, delta, count) {
  return (index + delta + count) % count;
}

export function sceneBoxes(map) {
  return map.boxes.map(box => {
    const first = transform(map, { x: box.x, y: box.y });
    const last = transform(map, { x: box.x + box.width, y: box.y + box.depth });
    return {
      minX: Math.min(first.x, last.x), maxX: Math.max(first.x, last.x),
      minZ: Math.min(first.z, last.z), maxZ: Math.max(first.z, last.z),
      minY: map.floorHeight, maxY: map.floorHeight + box.height
    };
  });
}

export function visible(start, end, boxes) {
  return !boxes.some(box => {
    let low = 0;
    let high = 1;
    for (const [axis, min, max] of [['x', 'minX', 'maxX'], ['y', 'minY', 'maxY'], ['z', 'minZ', 'maxZ']]) {
      const delta = end[axis] - start[axis];
      if (Math.abs(delta) < 1e-9) {
        if (start[axis] < box[min] || start[axis] > box[max]) return false;
      } else {
        let entry = (box[min] - start[axis]) / delta;
        let exit = (box[max] - start[axis]) / delta;
        if (entry > exit) [entry, exit] = [exit, entry];
        low = Math.max(low, entry);
        high = Math.min(high, exit);
        if (low > high) return false;
      }
    }
    return high > 0 && low < 1;
  });
}
