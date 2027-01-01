'use strict';
// Standalone CDP smoke test. No browser automation packages or server required.
const { spawn } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const assert = require('node:assert/strict');
const chromePath = process.env.CHROME_PATH || '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome';
const dir = __dirname;
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
async function main() {
  if (!fs.existsSync(chromePath)) throw new Error(`Chrome not found: ${chromePath}; set CHROME_PATH`);
  const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'round-replay-chrome-'));
  let chrome, socket;
  const errors = [];
  try {
    chrome = spawn(chromePath, ['--headless=new', '--remote-debugging-port=0', `--user-data-dir=${profile}`, '--no-first-run', '--no-default-browser-check', ...(process.env.CHROME_NO_SANDBOX === '1' ? ['--no-sandbox'] : []), 'about:blank'], { stdio: ['ignore', 'ignore', 'pipe'] });
    let startup = '';
    chrome.stderr.on('data', b => { startup += b.toString(); });
    chrome.on('error', e => errors.push(String(e)));
    const portFile = path.join(profile, 'DevToolsActivePort');
    const deadline = Date.now() + 10000;
    while (!fs.existsSync(portFile)) {
      if (chrome.exitCode !== null || errors.length) throw new Error(`Chrome failed to start: ${errors.join(' ')} ${startup}`);
      if (Date.now() > deadline) throw new Error(`Chrome startup timed out: ${startup}`);
      await delay(50);
    }
    const port = fs.readFileSync(portFile, 'utf8').split('\n')[0];
    const tabs = await (await fetch(`http://127.0.0.1:${port}/json`)).json();
    socket = new WebSocket(tabs[0].webSocketDebuggerUrl);
    await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = () => reject(new Error('CDP connection failed')); setTimeout(() => reject(new Error('CDP connection timed out')), 5000).unref(); });
    let nextId = 0; const pending = new Map();
    socket.onmessage = ({ data }) => {
      const msg = JSON.parse(data);
      if (msg.id) { const p = pending.get(msg.id); if (!p) return; pending.delete(msg.id); clearTimeout(p.timer); msg.error ? p.reject(new Error(msg.error.message)) : p.resolve(msg.result); }
      if (msg.method === 'Runtime.exceptionThrown') errors.push(`Page exception: ${msg.params.exceptionDetails.text}`);
      if (msg.method === 'Runtime.consoleAPICalled' && msg.params.type === 'error') errors.push('Console error: ' + msg.params.args.map(a => a.value || a.description).join(' '));
      if (msg.method === 'Log.entryAdded' && msg.params.entry.level === 'error') errors.push('Browser log: ' + msg.params.entry.text);
    };
    const cdp = (method, params = {}) => new Promise((resolve, reject) => {
      const id = ++nextId, timer = setTimeout(() => { pending.delete(id); reject(new Error(`CDP timeout: ${method}`)); }, 5000);
      pending.set(id, { resolve, reject, timer }); socket.send(JSON.stringify({ id, method, params }));
    });
    const evalJS = async expression => { const r = await cdp('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true }); if (r.exceptionDetails) throw new Error(r.exceptionDetails.text); return r.result.value; };
    const check = async (expression, message) => assert.ok(await evalJS(expression), message);
    const key = async (key, code = key, extra = {}) => { const codes = { Enter: 13, Space: 32, Tab: 9, ArrowRight: 39, End: 35 }; const texts = { Enter: '\r', Space: ' ' }; const base = { key, code, windowsVirtualKeyCode: codes[code], ...(texts[code] ? { text: texts[code] } : {}), ...extra }; await cdp('Input.dispatchKeyEvent', { type: 'keyDown', ...base }); await cdp('Input.dispatchKeyEvent', { type: 'keyUp', ...base }); };
    const tab = () => key('Tab');
    const focusByTab = async selector => {
      for (let i = 0; i < 40; i++) { if (await evalJS(`document.activeElement.matches(${JSON.stringify(selector)})`)) return; await tab(); }
      throw new Error(`Tab did not reach ${selector}`);
    };
    const tap = async selector => {
      const box = await evalJS(`(() => { const e = document.querySelector(${JSON.stringify(selector)}); e.scrollIntoView({block:'center',inline:'center'}); const r=e.getBoundingClientRect(); return {x:r.x+r.width/2,y:r.y+r.height/2}; })()`);
      await cdp('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [box] });
      await cdp('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
    };
    const load = async files => {
      const doc = await cdp('DOM.getDocument');
      const input = await cdp('DOM.querySelector', { nodeId: doc.root.nodeId, selector: '#files' });
      await cdp('DOM.setFileInputFiles', { nodeId: input.nodeId, files });
      await delay(150);
    };
    await cdp('Page.enable'); await cdp('Runtime.enable'); await cdp('Log.enable'); await cdp('DOM.enable');
    await cdp('Page.navigate', { url: pathToFileURL(path.join(dir, 'index.html')).href });
    for (let i = 0; i < 100 && !(await evalJS("document.readyState === 'complete' && !!document.querySelector('#files')")); i++) await delay(50);
    const samples = fs.readdirSync(path.join(dir, 'samples')).sort().map(f => path.join(dir, 'samples', f));
    await load(samples);
    await check("document.querySelectorAll('[data-round]').length === 5", 'sample rounds did not load');
    await check("document.querySelector('[data-round=\"3\"]').textContent.includes('winner unknown') && document.querySelector('#economy').textContent.includes('p0 Aster')", 'winner or player labels incorrect');
    await check("document.querySelectorAll('#unknown-events li').length === 1 && document.querySelector('#unknown-events li').textContent === 'None' && !document.querySelector('#spike').textContent.includes('defuse time unknown')", 'empty unknown events or timed defuse incorrect');
    await focusByTab('[data-round="1"]'); await key('Enter');
    await focusByTab('#play'); await key('Enter'); await check("document.querySelector('#play').textContent === 'Pause'", 'Enter did not play');
    await key(' ', 'Space'); await check("document.querySelector('#play').textContent === 'Play'", 'Space did not pause');
    await focusByTab('#previous'); await key('Enter');
    await focusByTab('#next'); await key(' ', 'Space'); await check("document.querySelectorAll('#kills li').length === 1", 'Space did not step');
    await check("document.querySelector('#kills').textContent.includes('p0 Aster') && document.querySelector('#kills').textContent.includes('p1 Bramble')", 'kill feed player labels incorrect');
    await check("document.querySelector('#kills').textContent.match(/p1 Bramble/g).length === 1", 'duplicate assistant in kill feed');
    await focusByTab('#seek'); const beforeArrow = await evalJS("Number(document.querySelector('#seek').value)"); await key('ArrowRight'); await check(`Number(document.querySelector('#seek').value) > ${beforeArrow} + 100`, 'arrow did not seek far enough');
    await key('End'); await check("Number(document.querySelector('#seek').value) === Number(document.querySelector('#seek').max)", 'End did not reach the last event');
    await evalJS("document.querySelector('#seek').value = Number(document.querySelector('#seek').max) / 2; document.querySelector('#seek').dispatchEvent(new Event('input', {bubbles:true}))");
    if (process.env.SCREENSHOT_DIR) {
      fs.mkdirSync(process.env.SCREENSHOT_DIR, { recursive: true });
      await cdp('Emulation.setDeviceMetricsOverride', { width: 1200, height: 900, deviceScaleFactor: 1, mobile: false });
      await evalJS("document.querySelector('#round-title').scrollIntoView({block:'start'})");
      fs.writeFileSync(path.join(process.env.SCREENSHOT_DIR, 'desktop.png'), Buffer.from((await cdp('Page.captureScreenshot')).data, 'base64'));
    }
    await cdp('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 1, mobile: true });
    await cdp('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 1 });
    await tap('[data-round="1"]'); await tap('#play'); await delay(120); await check("document.querySelector('#play').textContent === 'Pause'", 'playback did not start before switching rounds'); await tap('[data-round="2"]'); await delay(200);
    await check("document.querySelector('#play').textContent === 'Play' && document.querySelector('#time').textContent === 'Before start' && !document.querySelector('#kills li') && !document.querySelector('#spike-events li')", 'switching rounds did not stop and reset');
    await tap('#next'); await check("document.querySelectorAll('#kills li').length === 1 && document.querySelectorAll('#spike-events li').length === 1", 'tied events did not appear together');
    await tap('[data-round="1"]'); await tap('#seek'); await check("document.querySelector('#seek').value !== '-1'", 'touch did not seek');
    if (process.env.SCREENSHOT_DIR) { await evalJS("document.querySelector('#round-title').scrollIntoView({block:'start'})"); fs.writeFileSync(path.join(process.env.SCREENSHOT_DIR, 'mobile.png'), Buffer.from((await cdp('Page.captureScreenshot')).data, 'base64')); }
    await tap('[data-round="5"]');
    await check("['play','previous','next','seek'].every(id => document.getElementById(id).disabled) && document.querySelectorAll('#unknown-events li').length === 1", 'untimed round controls or events incorrect');
    await check("document.querySelector('#economy').textContent.includes('unknown') && document.querySelector('#economy').textContent.includes('0')", 'economy missing unknown or zero');
    await load([path.resolve(dir, '../../contracts/round-replay/v1/unsupported-version.replay.json')]);
    await check("document.querySelector('#alert').textContent.includes('unsupported_schema_version') && document.querySelector('[data-round=\"5\"]').getAttribute('aria-pressed') === 'true'", 'unsupported replay replaced match or missed error');
    await check("document.querySelector('#rounds').scrollWidth > document.querySelector('#rounds').clientWidth && new Set([...document.querySelector('#rounds').children].map(b => b.offsetTop)).size === 1", 'round strip is not a single scrollable row');
    await check('document.documentElement.scrollWidth <= window.innerWidth', 'horizontal page overflow at 390px');
    assert.deepEqual(errors, [], 'page errors');
    console.log('Browser check passed.');
  } finally {
    if (socket) socket.close();
    if (chrome) { chrome.kill('SIGKILL'); await Promise.race([new Promise(resolve => chrome.once('exit', resolve)), delay(2000)]); }
    fs.rmSync(profile, { recursive: true, force: true, maxRetries: 3 });
  }
}
main().catch(e => { console.error(`Browser check failed: ${e.stack || e}`); process.exitCode = 1; });
