# Local round replay viewer

Open `index.html` directly in a browser. Choose one or more round replay JSON files for the same match using **Load round files**; the converter creates one file per round. Use only synthetic or approved local data. No files are uploaded or stored.

To try it, select all files in `samples/`.

The score and scoreboard are derived from the loaded rounds only. The timeline ends at the last timed event; missing times and economy values remain unknown.

Run the logic checks from the repository root with `node --test tools/round-replay-viewer/*.test.js`. Run the browser check with `node tools/round-replay-viewer/browser-check.js` (set `CHROME_PATH` to your browser binary if Chrome is elsewhere; Playwright Chrome or Chrome for Testing works). Set `CHROME_NO_SANDBOX=1` when running inside an outer sandbox. Optionally set `SCREENSHOT_DIR` to save desktop and mobile screenshots.

For calibrated minimaps, run `node tools/round-replay-viewer/fetch-maps.js` with network access. Images go in `tools/round-replay-viewer/maps/`, which the script gitignores before downloading. Never commit the images or screenshots showing them: this repository is public. Storage is bounded to one file per calibrated map; delete the `maps/` folder to clear it. Without images the viewer uses a plain schematic; an unknown map has no plotted positions. The viewer itself stays private and does not upload replay files.

Coordinates use `u = game.y * xMultiplier + xScalarToAdd` and `v = game.x * yMultiplier + yScalarToAdd`, with the origin at the image's top left. Facing is projected from a second point in the game direction. Lotus calibration was checked against landmarks; other maps use Riot's published values.

Heatmaps use one map at a time. Replay files contain no match date, so date filtering is unavailable. Player references are local to a match, so player filtering is disabled when the selected map's rounds cannot be assembled as one match. Compatible rosters and round numbers do not prove a shared match identity; only combine rounds from one match when filtering by player.

Round replay viewer was created under Riot Games' "Legal Jibber Jabber" policy using assets owned by Riot Games. Riot Games does not endorse or sponsor this project.
