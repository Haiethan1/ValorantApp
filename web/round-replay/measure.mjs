import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {mkdir, mkdtemp, readFile, rm, writeFile} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {gzipSync} from 'node:zlib';

const chrome = process.env.CHROME_PATH, out = process.env.OUT_DIR,
      url = process.argv[2] ?? 'http://127.0.0.1:8000/';
if (!chrome || !out) throw Error('Set CHROME_PATH and OUT_DIR');
const dir = await mkdtemp(join(tmpdir(), 'round-replay-'));
let child, ws;
const errors = [];
try {
  await mkdir(out, {recursive: true});
  child = spawn(
      chrome, ['--headless=new', '--remote-debugging-port=0', `--user-data-dir=${dir}`, 'about:blank'],
      {stdio: 'ignore'});
  let exited = false;
  child.on('exit', () => exited = true);
  let port;
  for (let i = 0; i < 200; i++) {
    try {
      port = (await readFile(join(dir, 'DevToolsActivePort'), 'utf8')).split('\n')[0];
      break
    } catch {
      if (exited) throw Error('Chromium exited before DevTools started');
      await new Promise(r => setTimeout(r, 50))
    }
  }
  if (!port) throw Error('DevTools port not available');
  const base = `http://127.0.0.1:${port}`, version = await (await fetch(base + '/json/version')).json(),
        target = await (await fetch(base + '/json/list')).json();
  ws = new WebSocket(target[0].webSocketDebuggerUrl);
  await new Promise((resolve, reject) => {
    ws.onopen = resolve;
    ws.onerror = reject
  });
  let next = 0;
  const pending = new Map();
  ws.onmessage = e => {
    const msg = JSON.parse(e.data);
    if (msg.id) {
      const p = pending.get(msg.id);
      pending.delete(msg.id);
      if (msg.error)
        p.reject(Error(msg.error.message));
      else
        p.resolve(msg.result)
    } else if (msg.method === 'Runtime.exceptionThrown')
      errors.push(msg.params.exceptionDetails.text);
    else if (msg.method === 'Runtime.consoleAPICalled' && msg.params.type === 'error')
      errors.push(msg.params.args.map(a => a.value ?? a.description).join(' '));
    else if (msg.method === 'Log.entryAdded' && msg.params.entry.level === 'error')
      errors.push(msg.params.entry.text)
  };
  ws.onclose = () => {
    for (const request of pending.values()) request.reject(Error('Browser closed the DevTools connection'));
    pending.clear();
  };
  const send = (method, params = {}) => new Promise((resolve, reject) => {
    const id = ++next;
    pending.set(id, {resolve, reject});
    ws.send(JSON.stringify({id, method, params}))
  });
  const evaluate = async expression => {
    const r = await send('Runtime.evaluate', {expression, returnByValue: true, awaitPromise: true});
    if (r.exceptionDetails) throw Error(r.exceptionDetails.text);
    return r.result.value
  };
  const wait = async expression => {
    for (let i = 0; i < 200; i++) {
      if (await evaluate(expression)) return;
      await new Promise(r => setTimeout(r, 50))
    }
    throw Error('Timed out waiting for ' + expression)
  };
  const click = async (x, y) => {
    await send('Input.dispatchMouseEvent', {type: 'mouseMoved', x, y});
    await send('Input.dispatchMouseEvent', {type: 'mousePressed', x, y, button: 'left', clickCount: 1});
    await send('Input.dispatchMouseEvent', {type: 'mouseReleased', x, y, button: 'left', clickCount: 1})
  };
  const element = async selector => {
    const rect = await evaluate(`(() => {
      const element = document.querySelector(${JSON.stringify(selector)});
      if (!element) throw Error('Missing element');
      const rect = element.getBoundingClientRect();
      return {x: rect.x + rect.width / 2, y: rect.y + rect.height / 2};
    })()`);
    await click(rect.x, rect.y)
  };
  const screenshot = async name => {
    await send('Page.captureScreenshot', {
      format: 'png'
    }).then(r => writeFile(join(out, name + '.png'), Buffer.from(r.data, 'base64')))
  };
  await send('Runtime.enable');
  await send('Page.enable');
  await send('Log.enable');
  await send('Network.enable');
  await send('Network.setCacheDisabled', {cacheDisabled: true});
  await send(
      'Emulation.setDeviceMetricsOverride', {width: 1280, height: 900, deviceScaleFactor: 1, mobile: false});
  await send('Page.navigate', {url});
  await wait('window.__replay?.firstFrameMs != null');
  const initial = await evaluate('window.__replay');
  const renderer = await evaluate(`(() => {
    const gl = document.querySelector('#scene').getContext('webgl2');
    const extension = gl.getExtension('WEBGL_debug_renderer_info');
    return extension ? gl.getParameter(extension.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER);
  })()`);
  assert.equal(initial.selectedEventId, 'kill-1');
  assert.equal(initial.cameraLabel, 'Recorded facing');
  await screenshot('killer');
  await element('#victim');
  await wait(`window.__replay.cameraMode==='victim'`);
  assert.match(await evaluate('window.__replay.cameraLabel'), /Computed look-at/);
  await element('#killer');
  await wait(`window.__replay.cameraMode==='killer'`);
  const marker = await evaluate(`(async () => {
    const [map, replay] = await Promise.all(['map.json', 'replay.json'].map(path => fetch(path).then(r => r.json())));
    const point = replay.events[1].victimPosition;
    const bounds = map.bounds;
    const rect = document.querySelector('#minimap').getBoundingClientRect();
    const x = (point.x - bounds.minX) / (bounds.maxX - bounds.minX);
    const y = map.transform.ySign < 0 ? (bounds.maxY - point.y) / (bounds.maxY - bounds.minY) :
      (point.y - bounds.minY) / (bounds.maxY - bounds.minY);
    return {x: rect.x + x * rect.width, y: rect.y + y * rect.height, id: replay.events[1].id};
  })()`);
  await click(marker.x, marker.y);
  await wait(`window.__replay.selectedEventId===${JSON.stringify(marker.id)}`);
  assert.equal(
      await evaluate(`document.querySelector('[data-event="${marker.id}"]').getAttribute('aria-pressed')`),
      'true');
  await element('#victim');
  await wait(`window.__replay.cameraMode==='victim'`);
  await screenshot('victim');
  await element('#overhead');
  await wait(`window.__replay.cameraMode==='overhead'`);
  await screenshot('overhead');
  await element('#killer');
  await wait(`window.__replay.cameraMode==='killer'`);
  const pos = await evaluate(`(() => {
    const rect = document.querySelector('#view').getBoundingClientRect();
    return {x: rect.x + rect.width / 2, y: rect.y + rect.height / 2};
  })()`);
  await send('Input.dispatchMouseEvent', {type: 'mousePressed', ...pos, button: 'left', clickCount: 1});
  for (let index = 1; index <= 60; index++) {
    await send(
        'Input.dispatchMouseEvent',
        {type: 'mouseMoved', x: pos.x + index, y: pos.y + index / 4, button: 'left', buttons: 1});
    await evaluate('new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))');
  }
  await send(
      'Input.dispatchMouseEvent',
      {type: 'mouseReleased', x: pos.x + 60, y: pos.y + 15, button: 'left', clickCount: 1});
  await wait(`window.__replay.cameraLabel.includes("looked away")`);
  await element('#next');
  await wait(`window.__replay.selectedEventId==='kill-3'`);
  await element('#victim');
  await wait(`window.__replay.cameraLabel.includes('Position unavailable')`);
  assert.match(await evaluate('window.__replay.cameraLabel'), /using overhead/);
  await screenshot('missing-data');
  await element('#previous');
  await wait(`window.__replay.selectedEventId==='kill-2'`);
  await element('[data-event="kill-1"]');
  await wait(`window.__replay.selectedEventId==='kill-1'`);
  assert.equal(
      await evaluate(`document.querySelector('[data-event="kill-1"]').getAttribute('aria-pressed')`), 'true');
  assert.equal(await evaluate(`document.querySelector('#minimap').dataset.selectedEvent`), 'kill-1');
  await send(
      'Emulation.setDeviceMetricsOverride', {width: 390, height: 844, deviceScaleFactor: 1, mobile: false});
  await evaluate('new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))');
  assert.equal(await evaluate('document.documentElement.scrollWidth <= window.innerWidth'), true);
  await screenshot('narrow');
  const result = await evaluate('window.__replay'), sizes = {};
  for (const name of ['map.json', 'replay.json']) {
    const data = await readFile(new URL(name, import.meta.url));
    sizes[name] = {raw: data.length, gzip: gzipSync(data).length}
  }
  assert.ok(result.dragLatency.p50 != null);
  assert.ok(result.dragLatency.count >= 55);
  assert.deepEqual(errors, []);
  console.log(JSON.stringify(
      {
        browserVersion: version.Browser,
        webglRenderer: renderer,
        fileSizes: sizes,
        resourceSizes: initial.resources,
        serverNote: 'python http.server serves uncompressed',
        loadToFirstFrameMs: initial.firstFrameMs,
        dragLatency: result.dragLatency,
        frameTime: result.frameTime
      },
      null, 2));
} finally {
  if (ws) ws.close();
  if (child) {
    child.kill();
    await Promise.race([new Promise(r => child.once('exit', r)), new Promise(r => setTimeout(r, 3000))])
  }
  await rm(dir, {recursive: true, force: true})
}
