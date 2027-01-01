# Local round replay viewer

Open `index.html` directly in a browser. Choose one or more round replay JSON files for the same match using **Load round files**; the converter creates one file per round. Use only synthetic or approved local data. No files are uploaded or stored.

The score and scoreboard are derived from the loaded rounds only. The timeline ends at the last timed event; missing times and economy values remain unknown.

Run the logic checks from the repository root with `node --test tools/round-replay-viewer/*.test.js`. Run the browser check with `node tools/round-replay-viewer/browser-check.js` (set `CHROME_PATH` if Chrome is elsewhere). Optionally set `SCREENSHOT_DIR` to save desktop and mobile screenshots.
