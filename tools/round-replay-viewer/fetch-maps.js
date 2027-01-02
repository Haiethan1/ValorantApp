'use strict';
const fs = require('node:fs/promises');
const path = require('node:path');
const calibration = require('./calibration');
const limit = 10 * 1024 * 1024;
const magic = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);
async function download(fetcher = fetch, dir = path.join(__dirname, 'maps')) {
  await fs.mkdir(dir, { recursive: true });
  await fs.writeFile(path.join(dir, '.gitignore'), '*\n');
  let failed = false;
  for (const [name, map] of Object.entries(calibration)) {
    const target = path.join(dir, `${map.uuid}.png`), temp = `${target}.${process.pid}.tmp`;
    try {
      const response = await fetcher(`https://media.valorant-api.com/maps/${map.uuid}/displayicon.png`, { signal: AbortSignal.timeout(15000) });
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      if (Number(response.headers.get('content-length')) > limit) throw new Error('too large');
      const chunks = []; let size = 0;
      for await (const chunk of response.body) { size += chunk.length; if (size > limit) throw new Error('too large'); chunks.push(chunk); }
      const data = Buffer.concat(chunks);
      if (data.length < magic.length || !data.subarray(0, magic.length).equals(magic)) throw new Error('not a PNG');
      await fs.writeFile(temp, data); await fs.rename(temp, target);
      console.log(`${name}: downloaded`);
    } catch (e) { failed = true; await fs.rm(temp, { force: true }); console.log(`${name}: failed (${e.message})`); }
  }
  return !failed;
}
module.exports = download;
if (require.main === module) download().then(ok => { if (!ok) process.exitCode = 1; }).catch(e => { console.error(e.message); process.exitCode = 1; });
