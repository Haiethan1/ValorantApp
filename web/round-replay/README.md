# Round replay prototype

A standalone synthetic graybox round. Select a kill on the timeline or a numbered death marker on the minimap; use the camera buttons, drag the view, or focus it and use the arrow keys. `[` and `]` step between kills. A kill without a death position has no minimap marker but remains on the timeline.

From the repository root:

```sh
python3 -m http.server 8000 --bind 127.0.0.1 --directory web/round-replay
```

Open http://127.0.0.1:8000/ in a WebGL2 browser. In another terminal, run:

```sh
node --test web/round-replay/core.test.js
CHROME_PATH=/path/to/chromium OUT_DIR=/path/to/output node web/round-replay/measure.mjs http://127.0.0.1:8000/
```

The measurement script launches its own headless Chromium, uses a fresh temporary profile and saves five screenshots to `OUT_DIR`. It reports raw and locally gzipped fixture sizes; Python's HTTP server serves the files uncompressed. It requires Node 24 and a Chromium binary.

## Data and conventions

`map.json` and `replay.json` are independently versioned at 1; unsupported versions are rejected. The map defines bounds and box footprints in integer game units, an origin and scale to metres, a Y-axis sign, floor height, approximate eye and player heights, and box heights in metres. The same transform applies to positions and facing in the 3D scene and minimap. Scene X follows game X; scene Z follows game Y with the configured sign.

The replay contains invented players and exactly three round-relative kill events. A snapshot can omit position or facing with `null`; an absent snapshot is distinct. Victim death position is independent of snapshots and is used as a fallback for that victim. Camera facing uses a snapshot when recorded, otherwise looks toward the other party when possible; the UI identifies computed and unavailable data. Facing is a **fixture convention**: radians, zero points along +game X and positive turns toward +game Y. #463 and #466 must confirm this against real data, and should integrate the shared format as it settles.

The 103° horizontal field of view is an approximation; vertical FOV varies with the viewport aspect ratio. All heights and geometry are approximate. There is no elevation, recorded pitch, movement path, or shot trajectory. Player locations represent only event snapshots, not continuous movement. Missing data does not mean a player was absent from the round.

## Viewer measurements (not converter benchmarks)

Measured by `measure.mjs` on an Apple M6 Mac (macOS 27.3), headless Chrome for Testing 160.0.8195.19, WebGL renderer
`ANGLE Metal Renderer: Apple M6`, 1280x900 viewport, local `http.server`, HTTP cache disabled. The browser ran with
`--no-sandbox` because the measuring environment blocked Chromium's own sandbox.

| Measure | Value |
| --- | --- |
| `map.json` | 720 bytes (270 gzip); 1,020 bytes transferred with headers |
| `replay.json` | 2,650 bytes (429 gzip); 2,950 bytes transferred with headers |
| Navigation to first rendered frame | 147 ms and 533 ms in two runs |
| Drag input to frame submitted (60 samples) | p50 16-17 ms, p95 21-23 ms |
| Frame render and submit | p50 0.5-0.6 ms, p95 1.0-1.1 ms |

The server sends the files uncompressed; the gzip sizes are computed locally. Frame time is CPU-side only, not GPU time.
A headless browser on localhost says nothing about a real network, a phone or a visible display.
