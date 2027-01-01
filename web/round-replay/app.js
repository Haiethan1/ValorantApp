import {
  deadBefore, facingYaw, forward, HORIZONTAL_FOV, playerPosition, project, projectScreen, resolveCamera,
  sceneBoxes, step, transform, validate, visible
} from './core.js';

const $ = id => document.getElementById(id), canvas = $('scene'), mini = $('minimap'), view = $('view');
try {
  const [map, replay] = await Promise.all(['map.json', 'replay.json'].map(async path => {
    const r = await fetch(path);
    if (!r.ok) throw Error(`Could not load ${path}`);
    return r.json()
  }));
  validate(map, replay);
  const {gl, program} = setupWebGL();
  const boxes = sceneBoxes(map), state = {
    index: 0,
    mode: 'killer',
    yaw: 0,
    pitch: 0,
    dirty: false,
    dragStart: null,
    dragAt: null,
    first: null,
    frames: [],
    latencies: [],
    label: '',
    effective: 'killer',
    looked: false
  },
        timeline = $('timeline');
  const metrics = {};
  for (const e of replay.events) {
    const b = document.createElement('button');
    b.textContent = `${(e.timeMs / 1000).toFixed(0)}s`;
    b.style.left = `${5 + 90 * e.timeMs / replay.events.at(-1).timeMs}%`;
    b.dataset.event = e.id;
    b.addEventListener('click', () => select(replay.events.indexOf(e)));
    timeline.append(b)
  }
  function setupWebGL() {
    const gl = canvas.getContext('webgl2', {antialias: true});
    if (!gl) throw Error('WebGL2 is unavailable');
    const shader = (type, source) => {
      const s = gl.createShader(type);
      gl.shaderSource(s, source);
      gl.compileShader(s);
      if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw Error(gl.getShaderInfoLog(s));
      return s
    };
    const program = gl.createProgram();
    gl.attachShader(program, shader(gl.VERTEX_SHADER, `#version 300 es
in vec3 position;
in vec3 color;
uniform vec3 eye;
uniform vec3 right;
uniform vec3 up;
uniform vec3 front;
uniform float aspect;
uniform float fovScale;
out vec3 vcolor;
void main() {
  vec3 delta = position - eye;
  float depth = dot(delta, front);
  float near = 0.05;
  float far = 100.0;
  gl_Position = vec4(dot(delta, right) / fovScale, dot(delta, up) * aspect / fovScale,
    ((far + near) * depth - 2.0 * far * near) / (far - near), depth);
  vcolor = color;
}`));
    gl.attachShader(program, shader(gl.FRAGMENT_SHADER, `#version 300 es
precision mediump float;
in vec3 vcolor;
out vec4 outColor;
void main() {
  outColor = vec4(vcolor, 1.0);
}`));
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS)) throw Error(gl.getProgramInfoLog(program));
    gl.useProgram(program);
    gl.enable(gl.DEPTH_TEST);
    const buffer = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
    for (const [name, offset] of [['position', 0], ['color', 12]]) {
      const loc = gl.getAttribLocation(program, name);
      gl.enableVertexAttribArray(loc);
      gl.vertexAttribPointer(loc, 3, gl.FLOAT, false, 24, offset)
    }
    return {gl, program};
  }
  function select(index) {
    state.index = index;
    state.yaw = state.pitch = 0;
    state.looked = false;
    updateUIState()
  };
  function mode(cameraMode) {
    state.mode = cameraMode;
    state.yaw = state.pitch = 0;
    state.looked = false;
    updateUIState()
  };
  for (const m of ['killer', 'victim', 'overhead']) $(m).onclick = () => mode(m);
  $('reset').onclick = () => {
    state.yaw = state.pitch = 0;
    state.looked = false;
    updateUIState()
  };
  $('previous').onclick = () => select(step(state.index, -1, replay.events.length));
  $('next').onclick = () => select(step(state.index, 1, replay.events.length));
  document.addEventListener('keydown', e => {
    if (e.key === '[' || e.key === ']') {
      select(step(state.index, e.key === '[' ? -1 : 1, replay.events.length));
      e.preventDefault()
    }
  });
  view.addEventListener('keydown', e => {
    const delta = {ArrowLeft: [-.1, 0], ArrowRight: [.1, 0], ArrowUp: [0, .1], ArrowDown: [0, -.1]}[e.key];
    if (delta) {
      state.yaw += delta[0];
      state.pitch = Math.max(-1.3, Math.min(1.3, state.pitch + delta[1]));
      state.looked = true;
      state.dragAt = e.timeStamp;
      updateUIState();
      e.preventDefault()
    }
  });
  view.addEventListener('pointerdown', e => {
    view.focus();
    view.setPointerCapture(e.pointerId);
    state.dragStart = [e.clientX, e.clientY]
  });
  view.addEventListener('pointermove', e => {
    if (!state.dragStart) return;
    state.yaw -= (e.clientX - state.dragStart[0]) * .006;
    state.pitch = Math.max(-1.3, Math.min(1.3, state.pitch + (e.clientY - state.dragStart[1]) * .006));
    state.dragStart = [e.clientX, e.clientY];
    state.looked = true;
    state.dragAt = e.timeStamp;
    updateUIState()
  });
  for (const n of ['pointerup', 'pointercancel', 'lostpointercapture'])
    view.addEventListener(n, () => state.dragStart = null);
  mini.addEventListener('click', e => {
    const rect = mini.getBoundingClientRect(), x = (e.clientX - rect.left) * mini.width / rect.width,
          y = (e.clientY - rect.top) * mini.height / rect.height;
    let best = null, dist = 18;
    replay.events.forEach((event, i) => {
      if (!event.victimPosition) return;
      const p = project(map, transform(map, event.victimPosition), mini.width, mini.height),
            d = Math.hypot(x - p.x, y - p.y);
      if (d < dist) {
        dist = d;
        best = i
      }
    });
    if (best !== null) select(best)
  });
  const colors = {red: [.95, .32, .30], blue: [.27, .67, 1]};
  function updateUIState() {
    const event = replay.events[state.index];
    mini.dataset.selectedEvent = event.id;
    const camera = state.mode === 'overhead' ? null : resolveCamera(map, event, state.mode);
    state.effective = camera && !camera.position ? 'overhead' : state.mode;
    state.label = camera ? camera.label : 'Overhead';
    if (camera && !camera.position) state.label += ' · using overhead';
    if (state.looked && camera?.position) state.label += ' (you\'ve looked away)';
    $('camera-label').textContent = state.label;
    $('selected').textContent = `Selected: ${event.id} · ${(event.timeMs / 1000).toFixed(1)}s`;
    for (const b of timeline.children) b.setAttribute('aria-pressed', String(b.dataset.event === event.id));
    for (const m of ['killer', 'victim', 'overhead'])
      $(m).setAttribute('aria-pressed', String(state.mode === m));
    const missing = $('missing');
    missing.replaceChildren();
    const dead = deadBefore(replay, state.index);
    for (const p of replay.players) {
      if (dead.has(p.id)) continue;
      const s = event.snapshots.find(s => s.playerId === p.id),
            parts = !s ?
          ['snapshot'] :
          [s.position == null ? 'position' : null, s.facing == null ? 'facing' : null].filter(Boolean);
      if (parts.length) {
        const li = document.createElement('li');
        li.textContent = `${p.name}: missing ${parts.join(', ')}`;
        missing.append(li)
      }
    }
    if (!missing.children.length) {
      const li = document.createElement('li');
      li.textContent = 'None';
      missing.append(li)
    }
    schedule()
  }
  function schedule() {
    if (!state.dirty) {
      state.dirty = true;
      requestAnimationFrame(render)
    }
  }
  function drawMinimap(event) {
    const ctx = mini.getContext('2d'), w = mini.width, h = mini.height;
    ctx.clearRect(0, 0, w, h);
    ctx.fillStyle = '#222c36';
    ctx.fillRect(0, 0, w, h);
    for (const b of boxes) {
      const a = project(map, {x: b.minX, z: b.minZ}, w, h), c = project(map, {x: b.maxX, z: b.maxZ}, w, h);
      ctx.fillStyle = '#82909a';
      ctx.fillRect(a.x, a.y, c.x - a.x, c.y - a.y)
    }
    replay.events.forEach((e, i) => {
      if (!e.victimPosition) return;
      const p = project(map, transform(map, e.victimPosition), w, h);
      ctx.strokeStyle = i === state.index ? '#fff' : '#ffd270';
      ctx.lineWidth = i === state.index ? 4 : 2;
      ctx.beginPath();
      ctx.arc(p.x, p.y, 12, 0, 7);
      ctx.stroke();
      ctx.fillStyle = '#fff';
      ctx.font = 'bold 12px sans-serif';
      ctx.fillText(String(i + 1), p.x - 3, p.y + 4)
    });
    for (const p of replay.players) {
      const s = event.snapshots.find(s => s.playerId === p.id), pos = playerPosition(event, p.id).position;
      if (!pos) continue;
      const a = project(map, transform(map, pos), w, h);
      ctx.fillStyle = p.team === 'red' ? '#ff7770' : '#70c2ff';
      ctx.beginPath();
      ctx.arc(a.x, a.y, 6, 0, 7);
      ctx.fill();
      if (state.effective !== 'overhead' &&
          p.id === (state.mode === 'killer' ? event.killerId : event.victimId)) {
        ctx.strokeStyle = '#fff';
        ctx.lineWidth = 2;
        ctx.beginPath();
        ctx.arc(a.x, a.y, 9, 0, Math.PI * 2);
        ctx.stroke()
      }
      ctx.font = 'bold 13px sans-serif';
      ctx.lineWidth = 4;
      ctx.strokeStyle = '#10151e';
      ctx.fillStyle = '#fff';
      const name = p.name + (p.id === event.killerId ? ' K' : p.id === event.victimId ? ' V' : '');
      ctx.strokeText(name, a.x + 9, a.y - 8);
      ctx.fillText(name, a.x + 9, a.y - 8);
      if (s?.facing != null) {
        const yaw = facingYaw(map, s.facing), f = forward(yaw),
              b = project(map, {x: transform(map, pos).x + f.x, z: transform(map, pos).z + f.z}, w, h);
        ctx.strokeStyle = p.team === 'red' ? '#ff7770' : '#70c2ff';
        ctx.lineWidth = 3;
        ctx.beginPath();
        ctx.moveTo(a.x, a.y);
        ctx.lineTo(b.x, b.y);
        ctx.stroke()
      }
    }
  }
  function render() {
    state.dirty = false;
    const start = performance.now();
    const event = replay.events[state.index],
          c = state.mode === 'overhead' ? null : resolveCamera(map, event, state.mode),
          overhead = state.effective === 'overhead', yaw = (overhead ? -.8 : c.yaw) + state.yaw,
          pitch = overhead ? Math.max(-1.5, Math.min(-.05, -.85 + state.pitch)) : state.pitch,
          f = {x: Math.cos(yaw) * Math.cos(pitch), y: Math.sin(pitch), z: Math.sin(yaw) * Math.cos(pitch)},
          right = {x: -Math.sin(yaw), y: 0, z: Math.cos(yaw)},
          up = {x: -Math.cos(yaw) * Math.sin(pitch), y: Math.cos(pitch), z: -Math.sin(yaw) * Math.sin(pitch)},
          centre = transform(
              map, {x: (map.bounds.minX + map.bounds.maxX) / 2, y: (map.bounds.minY + map.bounds.maxY) / 2}),
          eye = overhead ? {x: centre.x - f.x * 18, y: map.floorHeight - f.y * 18, z: centre.z - f.z * 18} :
                           {x: c.position.x, y: map.floorHeight + map.eyeHeight, z: c.position.z};
    const width = Math.max(1, Math.round(canvas.clientWidth * devicePixelRatio)),
          height = Math.max(1, Math.round(canvas.clientHeight * devicePixelRatio));
    if (canvas.width !== width || canvas.height !== height) {
      canvas.width = width;
      canvas.height = height
    }
    gl.viewport(0, 0, width, height);
    gl.clearColor(.12, .16, .21, 1);
    gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
    const data = [];
    function addBox(b, color) {
      const x = b.minX, X = b.maxX, y = b.minY, Y = b.maxY, z = b.minZ, Z = b.maxZ;
      const faces = [
        [[x, Y, z], [X, Y, z], [X, Y, Z], [x, Y, Z], 1], [[x, y, z], [X, y, z], [X, Y, z], [x, Y, z], .75],
        [[X, y, Z], [x, y, Z], [x, Y, Z], [X, Y, Z], .75], [[x, y, Z], [x, y, z], [x, Y, z], [x, Y, Z], .58],
        [[X, y, z], [X, y, Z], [X, Y, Z], [X, Y, z], .58]
      ];
      for (const [a, b, c, d, shade] of faces)
        for (const v of [a, b, c, a, c, d]) data.push(...v, ...color.map(n => n * shade))
    }
    addSceneGeometry();
    drawPlayerLabelsAndGeometry();

    function addSceneGeometry() {
      const bounds = map.bounds, a = transform(map, {x: bounds.minX, y: bounds.minY}),
            b = transform(map, {x: bounds.maxX, y: bounds.maxY});
      addBox(
          {
            minX: Math.min(a.x, b.x),
            maxX: Math.max(a.x, b.x),
            minZ: Math.min(a.z, b.z),
            maxZ: Math.max(a.z, b.z),
            minY: -.08,
            maxY: 0
          },
          [.31, .34, .36]);
      for (let x = Math.ceil(Math.min(a.x, b.x)); x < Math.max(a.x, b.x); x++)
        addBox(
            {
              minX: x,
              maxX: x + .015,
              minZ: Math.min(a.z, b.z),
              maxZ: Math.max(a.z, b.z),
              minY: 0,
              maxY: .005
            },
            [.44, .47, .49]);
      for (let z = Math.ceil(Math.min(a.z, b.z)); z < Math.max(a.z, b.z); z++)
        addBox(
            {
              minX: Math.min(a.x, b.x),
              maxX: Math.max(a.x, b.x),
              minZ: z,
              maxZ: z + .015,
              minY: 0,
              maxY: .005
            },
            [.44, .47, .49]);
      for (const b of boxes) addBox(b, [.62, .65, .66]);
    }

    function drawPlayerLabelsAndGeometry() {
      const labels = $('labels');
      labels.replaceChildren();
      for (const p of replay.players) {
        const s = event.snapshots.find(s => s.playerId === p.id),
              position = playerPosition(event, p.id).position;
        if (!position || (!overhead && p.id === (state.mode === 'killer' ? event.killerId : event.victimId)))
          continue;
        const pos = transform(map, position), col = colors[p.team], top = map.playerHeight;
        addBox(
            {minX: pos.x - .22, maxX: pos.x + .22, minZ: pos.z - .22, maxZ: pos.z + .22, minY: 0, maxY: top},
            col);
        if (s?.facing != null) {
          const angle = facingYaw(map, s.facing), d = forward(angle);
          addBox(
              {
                minX: pos.x + d.x * .33 - .08,
                maxX: pos.x + d.x * .33 + .08,
                minZ: pos.z + d.z * .33 - .08,
                maxZ: pos.z + d.z * .33 + .08,
                minY: 1.3,
                maxY: 1.5
              },
              [1, 1, 1])
        }
        const target = {x: pos.x, y: top + .18, z: pos.z}, bodyTop = {x: pos.x, y: top, z: pos.z},
              screen = projectScreen(target, eye, right, up, f, width / height);
        if (screen && visible(eye, bodyTop, boxes)) {
          const {x, y} = screen;
          if (x >= 0 && x <= 100 && y >= 0 && y <= 100) {
            const el = document.createElement('span');
            el.className = 'label';
            el.textContent = p.name +
                (p.id === event.killerId     ? ' · killer' :
                     p.id === event.victimId ? ' · victim' :
                                               '');
            el.style.left = x + '%';
            el.style.top = y + '%';
            labels.append(el)
          }
        }
      }
    }
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array(data), gl.DYNAMIC_DRAW);
    for (const [name, v] of [['eye', eye], ['right', right], ['up', up], ['front', f]])
      gl.uniform3f(gl.getUniformLocation(program, name), v.x, v.y, v.z);
    gl.uniform1f(gl.getUniformLocation(program, 'aspect'), width / height);
    gl.uniform1f(gl.getUniformLocation(program, 'fovScale'), Math.tan(HORIZONTAL_FOV / 2));
    gl.drawArrays(gl.TRIANGLES, 0, data.length / 6);
    if (state.dragAt != null) {
      state.latencies.push(performance.now() - state.dragAt);
      state.latencies = state.latencies.slice(-120);
      state.dragAt = null
    }
    drawMinimap(event);
    recordMetrics(start, event);
  }

  function recordMetrics(start, event) {
    state.frames.push(performance.now() - start);
    state.frames = state.frames.slice(-120);
    if (state.first === null) state.first = performance.now();
    const pct = (arr, n) => arr.length ? [...arr].sort((a, b) => a - b)[Math.ceil(arr.length * n) - 1] : null;
    const resources = {};
    for (const name of ['map.json', 'replay.json']) {
      const r =
          performance.getEntriesByType('resource').find(e => new URL(e.name).pathname.endsWith('/' + name));
      resources[name] = { encodedBodySize: r?.encodedBodySize ?? null, transferSize: r?.transferSize ?? null }
    }
    Object.assign(metrics, {
      resources,
      firstFrameMs: state.first,
      dragLatency:
          {count: state.latencies.length, p50: pct(state.latencies, .5), p95: pct(state.latencies, .95)},
      frameTime: {p50: pct(state.frames, .5), p95: pct(state.frames, .95)},
      selectedEventId: event.id,
      cameraMode: state.mode,
      cameraLabel: state.label
    });
    $('metrics').textContent = JSON.stringify(metrics, null, 2);
    $('metrics').style.whiteSpace = 'pre-wrap';
    $('metrics').style.overflowWrap = 'anywhere';
  }
  Object.defineProperty(window, '__replay', {get: () => structuredClone(metrics)});
  new ResizeObserver(schedule).observe(view);
  updateUIState();
} catch (error) {
  $('error').textContent = error.message;
  console.error(error)
}
