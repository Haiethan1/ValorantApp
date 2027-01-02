'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const download = require('./fetch-maps');
const maps = require('./calibration');

test('downloads atomically, ignores maps, and continues after invalid PNG', async () => {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'round-maps-')); let calls = 0;
  try {
    const fetcher = async () => { calls++; assert.equal(await fs.readFile(path.join(dir, '.gitignore'), 'utf8'), '*\n'); return new Response(calls === 2 ? 'bad' : Buffer.from([137,80,78,71,13,10,26,10,1])); };
    assert.equal(await download(fetcher, dir), false); assert.equal(calls, Object.keys(maps).length);
    const entries = await fs.readdir(dir); assert.equal(entries.length, calls); assert.ok(!entries.includes(`${Object.values(maps)[1].uuid}.png`)); assert.ok(entries.includes(`${Object.values(maps).at(-1).uuid}.png`));
  } finally { await fs.rm(dir, { recursive: true, force: true }); }
});
