# Local round replay viewer

Open `index.html` directly in a browser. Choose one or more round replay JSON files for the same match using **Load round files**; the converter creates one file per round. Use only synthetic or approved local data. No files are uploaded or stored.

To try it, select all files in `samples/`.

The score and scoreboard are derived from the loaded rounds only. The timeline ends at the last timed event; missing times and economy values remain unknown.

Run the logic checks from the repository root with `node --test tools/round-replay-viewer/*.test.js`. Run the browser check with `node tools/round-replay-viewer/browser-check.js` (set `CHROME_PATH` to your browser binary if Chrome is elsewhere; Playwright Chrome or Chrome for Testing works). Set `CHROME_NO_SANDBOX=1` when running inside an outer sandbox. Optionally set `SCREENSHOT_DIR` to save desktop and mobile screenshots.
