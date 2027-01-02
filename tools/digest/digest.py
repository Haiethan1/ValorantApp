#!/usr/bin/env python3
"""Generate a privacy-safe production health digest from ValorantApp logs and SQLite DB.

Python 3.9+ compatible, stdlib only.
"""

import argparse
import datetime
import json
import os
import re
import sqlite3
import statistics
import sys
import urllib.parse
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence, Set, Tuple

DIGEST_DIR = Path(__file__).resolve().parent
if str(DIGEST_DIR) not in sys.path:
    sys.path.insert(0, str(DIGEST_DIR))

from sitematch import group_id, groups, match_line  # noqa: E402

# Required, never optional: without the privacy backstop the digest must not run (fail closed).
import privacy  # noqa: E402

SCHEMA_VERSION = "v1"
MARKER_LINE = "<!-- prod-digest v1 -->"

SERILOG_LINE_RE = re.compile(
    r"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(?:\.\d{1,7})?) ([+-]\d{2}:\d{2}|Z) \[([A-Z]{3,4})\] (.*)$"
)
HTTP_LOG_RE = re.compile(
    r"^(GET|POST|PUT|DELETE|PATCH|HEAD|OPTIONS)\s+(\S+)\s+-\s+(\d{3})\b"
)
HTTP_FAIL_RE = re.compile(
    r"^(GET|POST|PUT|DELETE|PATCH|HEAD|OPTIONS)\s+(\S+)\s+failed to respond\b"
)
ERROR_CODE_TEXT_RE = re.compile(r"\bcode\s+(\d+)\s*:")
ERROR_CODE_JSON_RE = re.compile(r'"code"\s*:\s*(\d+)')
CONTENT_ALLOWLIST_RE = re.compile(r"^[A-Za-z0-9 :]{1,20}$")  # ':' for e.g. "Gauntlet: Glitched"

KNOWN_ENDPOINTS = (
    "v4/by-puuid/matches",
    "v3/by-puuid/mmr",
    "v2/by-puuid/mmr-history",
    "v2/account",
    "v3/by-puuid/matches",
    "v2/by-puuid/mmr",
    "v1/by-puuid/mmr-history",
    "v1/account",
)


def parse_iso8601_utc(value: str) -> datetime.datetime:
    """Parse an ISO-8601 timestamp string into a UTC-aware datetime (Python 3.9 safe)."""
    s = value.strip()
    if s.endswith("Z") or s.endswith("z"):
        s = s[:-1] + "+00:00"
    if "." in s:
        # Normalize fractional seconds to at most 6 digits for Python 3.9 fromisoformat.
        head, rest = s.split(".", 1)
        tz_idx = len(rest)
        for sep in ("+", "-"):
            idx = rest.find(sep)
            if idx != -1 and idx < tz_idx:
                tz_idx = idx
        frac = rest[:tz_idx][:6].ljust(6, "0")
        tz_part = rest[tz_idx:]
        s = f"{head}.{frac}{tz_part}"
    dt = datetime.datetime.fromisoformat(s)
    if dt.tzinfo is None:
        return dt.replace(tzinfo=datetime.timezone.utc)
    return dt.astimezone(datetime.timezone.utc)


def write_lf(path: Path, text: str) -> None:
    """Write text with LF line endings. Path.write_text has no newline= argument before Python 3.10."""
    with open(str(path), "w", encoding="utf-8", newline="\n") as f:
        f.write(text)


def format_utc(dt: datetime.datetime) -> str:
    """Format a UTC datetime as ISO-8601 with trailing Z."""
    utc_dt = dt.astimezone(datetime.timezone.utc)
    return utc_dt.strftime("%Y-%m-%dT%H:%M:%SZ")


def parse_serilog_files(
    paths: Sequence[Path],
    window_start: datetime.datetime,
    window_end: datetime.datetime,
) -> List[Tuple[datetime.datetime, str, str]]:
    """Parse Serilog files and return sorted (utc_dt, level, message) records in [start, end)."""
    raw_records: List[Tuple[datetime.datetime, int, str, List[str]]] = []
    seq = 0
    for path in sorted(paths):
        text = path.read_text(encoding="utf-8", errors="replace")
        current_dt: Optional[datetime.datetime] = None
        current_lvl: Optional[str] = None
        current_lines: Optional[List[str]] = None

        def flush_current() -> None:
            nonlocal seq
            if current_dt is not None and current_lvl is not None and current_lines is not None:
                if window_start <= current_dt < window_end:
                    raw_records.append((current_dt, seq, current_lvl, current_lines))
                    seq += 1

        for line in text.splitlines():
            m = SERILOG_LINE_RE.match(line)
            if m:
                flush_current()
                ts_str, offset_str, lvl, msg = m.groups()
                current_dt = parse_iso8601_utc(f"{ts_str}{offset_str}")
                current_lvl = lvl
                current_lines = [msg]
            elif current_lines is not None:
                current_lines.append(line)

        flush_current()

    raw_records.sort(key=lambda r: (r[0], r[1]))
    return [(dt, lvl, "\n".join(lines)) for dt, _, lvl, lines in raw_records]


def classify_endpoint(raw_url: str) -> str:
    """Map a HenrikDev URL or relative path to a fixed endpoint name."""
    parsed = urllib.parse.urlsplit(raw_url)
    path = parsed.path.lstrip("/")
    if path.startswith("valorant/"):
        path = path[len("valorant/") :]
    for prefix in KNOWN_ENDPOINTS:
        if path == prefix or path.startswith(prefix + "/"):
            return prefix
    return "other"


def analyze_logs(
    records: Sequence[Tuple[datetime.datetime, str, str]],
    sites: Sequence[Dict[str, Any]],
    window_start: datetime.datetime,
    window_end: datetime.datetime,
) -> Dict[str, Any]:
    """Compute ticks, log-site counts, and daily-report status from log records."""
    # The daily report logs "Starting {nameof(SendDailyReport)}", whose template ("Starting {*}") is shared with other
    # methods, so its group can't identify it. The fixed text check below does.
    daily_report_site_id = None  # type: Optional[str]

    site_levels: Dict[str, str] = {group_id(s): str(s["level"]) for s in sites}
    group_members = groups(sites)
    site_stats: Dict[str, Dict[str, Any]] = {}
    other_count = 0
    tick_times: List[datetime.datetime] = []
    daily_report_ran = False

    for dt_utc, level, message in records:
        site_id = match_line(message, sites, level=level)
        if site_id is not None:
            entry = site_stats.get(site_id)
            if entry is None:
                site_stats[site_id] = {
                    "id": site_id,
                    "sites": group_members.get(site_id, []),
                    "level": site_levels.get(site_id, level),
                    "count": 1,
                    "first_seen_utc": dt_utc,
                    "last_seen_utc": dt_utc,
                }
            else:
                entry["count"] += 1
                if dt_utc < entry["first_seen_utc"]:
                    entry["first_seen_utc"] = dt_utc
                if dt_utc > entry["last_seen_utc"]:
                    entry["last_seen_utc"] = dt_utc

            if daily_report_site_id is not None and site_id == daily_report_site_id:
                daily_report_ran = True
        else:
            other_count += 1

        # The old text still counts, so the first digest after a deploy has no false gap.
        if message.startswith("Poll tick finished in ") or message.strip() == "Starting Send of scheduled messages.":
            tick_times.append(dt_utc)

        if "Starting SendDailyReport" in message:
            daily_report_ran = True

    tick_times.sort()
    gaps_min: List[float] = []
    for i in range(1, len(tick_times)):
        gaps_min.append((tick_times[i] - tick_times[i - 1]).total_seconds() / 60.0)

    # A poller that hangs and stays hung leaves no later tick, so the gaps above can't show it.
    # With no tick at all, the whole window is the lower bound.
    quiet_since = tick_times[-1] if tick_times else window_start

    ticks_data: Dict[str, Any] = {
        "count": len(tick_times),
        "first_utc": format_utc(tick_times[0]) if tick_times else None,
        "last_utc": format_utc(tick_times[-1]) if tick_times else None,
        "median_gap_minutes": round(statistics.median(gaps_min), 2) if gaps_min else None,
        "longest_gap_minutes": round(max(gaps_min), 2) if gaps_min else None,
        "minutes_since_last_tick": round((window_end - quiet_since).total_seconds() / 60.0, 2),
    }

    formatted_sites: List[Dict[str, Any]] = []
    for entry in sorted(site_stats.values(), key=lambda x: (-x["count"], x["id"])):
        formatted_sites.append(
            {
                "id": entry["id"],
                "level": entry["level"],
                "count": entry["count"],
                "first_seen_utc": format_utc(entry["first_seen_utc"]),
                "last_seen_utc": format_utc(entry["last_seen_utc"]),
            }
        )

    return {
        "ticks": ticks_data,
        "log_sites": {
            "sites": formatted_sites,
            "other_count": other_count,
        },
        "daily_report": {
            "ran": daily_report_ran,
        },
    }


def analyze_apilogs(
    records: Sequence[Tuple[datetime.datetime, str, str]],
) -> Dict[str, Any]:
    """Compute endpoint/status counts and HenrikDev errors[].code counts from apilogs."""
    endpoint_status: Dict[str, Dict[str, int]] = {}
    error_codes: Dict[str, int] = {}

    for _, _, message in records:
        first_line = message.splitlines()[0] if message else ""
        m_http = HTTP_LOG_RE.match(first_line)
        if m_http:
            endpoint = classify_endpoint(m_http.group(2))
            status = m_http.group(3)
            by_status = endpoint_status.setdefault(endpoint, {})
            by_status[status] = by_status.get(status, 0) + 1
        else:
            m_fail = HTTP_FAIL_RE.match(first_line)
            if m_fail:
                endpoint = classify_endpoint(m_fail.group(2))
                by_status = endpoint_status.setdefault(endpoint, {})
                by_status["error"] = by_status.get("error", 0) + 1

        for code in ERROR_CODE_TEXT_RE.findall(message):
            error_codes[code] = error_codes.get(code, 0) + 1
        for code in ERROR_CODE_JSON_RE.findall(message):
            error_codes[code] = error_codes.get(code, 0) + 1

    sorted_endpoints: Dict[str, Dict[str, int]] = {}
    for ep in sorted(endpoint_status.keys()):
        sorted_endpoints[ep] = {
            st: endpoint_status[ep][st] for st in sorted(endpoint_status[ep].keys())
        }

    sorted_codes = {k: error_codes[k] for k in sorted(error_codes.keys())}
    return {
        "endpoints": sorted_endpoints,
        "error_codes": sorted_codes,
    }


def _parse_db_timestamp_utc(raw_ts: Any, fallback_epoch: Any) -> Optional[datetime.datetime]:
    """Parse Matches.game_start_patched_utc or fallback Matches.game_start epoch to UTC."""
    if raw_ts is not None:
        if isinstance(raw_ts, (int, float)):
            return datetime.datetime.fromtimestamp(float(raw_ts), tz=datetime.timezone.utc)
        if isinstance(raw_ts, str) and raw_ts.strip():
            try:
                return parse_iso8601_utc(raw_ts.strip())
            except ValueError:
                pass
    if fallback_epoch is not None:
        try:
            return datetime.datetime.fromtimestamp(float(fallback_epoch), tz=datetime.timezone.utc)
        except (TypeError, ValueError):
            return None
    return None


def _bucket_unknown_strings(
    raw_values: Sequence[str],
    known_lower: Set[str],
    ignore_spaces: bool = False,
) -> Dict[str, Any]:
    """Classify unknown strings into strict-allowlist values and redacted count."""
    allowed: Set[str] = set()
    redacted_count = 0
    for val in raw_values:
        cleaned = val.strip()
        key = cleaned.lower()
        if ignore_spaces:  # ModeFromString does ToLower().Replace(" ", "")
            key = key.replace(" ", "")
        if not cleaned or key in known_lower:
            continue
        if CONTENT_ALLOWLIST_RE.fullmatch(cleaned):
            allowed.add(cleaned)
        else:
            redacted_count += 1
    return {
        "allowed": sorted(allowed),
        "redacted_count": redacted_count,
    }


def analyze_database(
    db_path: Path,
    known_content: Dict[str, List[str]],
    window_start: datetime.datetime,
    window_end: datetime.datetime,
) -> Tuple[Dict[str, Any], Dict[str, Any]]:
    """Query SQLite read-only for matches stored and unknown content strings in the window."""
    if not db_path.exists():
        return (
            {"available": False, "count": None},
            {
                "available": False,
                "agents": {"allowed": [], "redacted_count": 0},
                "maps": {"allowed": [], "redacted_count": 0},
                "modes": {"allowed": [], "redacted_count": 0},
            },
        )

    uri = f"file:{db_path.resolve().as_posix()}?mode=ro"
    conn = sqlite3.connect(uri, uri=True)
    try:
        cur = conn.cursor()
        cur.execute(
            "SELECT match_id, map, mode, game_start, game_start_patched_utc FROM Matches"
        )
        match_ids: List[str] = []
        raw_maps: Set[str] = set()
        raw_modes: Set[str] = set()

        for match_id, map_val, mode_val, game_start, patched_utc in cur.fetchall():
            dt_utc = _parse_db_timestamp_utc(patched_utc, game_start)
            if dt_utc is None or not (window_start <= dt_utc < window_end):
                continue
            if match_id:
                match_ids.append(str(match_id))
            if map_val:
                raw_maps.add(str(map_val))
            if mode_val:
                raw_modes.add(str(mode_val))

        raw_agents: Set[str] = set()
        if match_ids:
            cur.execute(
                "SELECT name FROM sqlite_master WHERE type='table' AND name='MatchStats'"
            )
            if cur.fetchone() is not None:
                chunk_size = 500
                for idx in range(0, len(match_ids), chunk_size):
                    chunk = match_ids[idx : idx + chunk_size]
                    placeholders = ",".join("?" for _ in chunk)
                    cur.execute(
                        f"SELECT DISTINCT character, map, mode FROM MatchStats WHERE match_id IN ({placeholders})",
                        chunk,
                    )
                    for char_val, ms_map, ms_mode in cur.fetchall():
                        if char_val:
                            raw_agents.add(str(char_val))
                        if ms_map:
                            raw_maps.add(str(ms_map))
                        if ms_mode:
                            raw_modes.add(str(ms_mode))
    finally:
        conn.close()

    known_agents = {s.lower() for s in known_content.get("agents", [])}
    known_maps = {s.lower() for s in known_content.get("maps", [])}
    known_modes = {s.lower() for s in known_content.get("modes", [])}

    return (
        {"available": True, "count": len(match_ids)},
        {
            "available": True,
            "agents": _bucket_unknown_strings(sorted(raw_agents), known_agents),
            "maps": _bucket_unknown_strings(sorted(raw_maps), known_maps),
            "modes": _bucket_unknown_strings(sorted(raw_modes), known_modes, ignore_spaces=True),
        },
    )


def daily_report_succeeded_in_window(
    db_path: Path,
    window_start: datetime.datetime,
    window_end: datetime.datetime,
) -> bool:
    """True if `daily_report_status` records a finished report in the window.

    The `daily-report` CronJob (#307) writes no log file, so the database is the only trace of its run.
    """
    if not db_path.exists():
        return False
    conn = sqlite3.connect(f"file:{db_path.resolve().as_posix()}?mode=ro", uri=True)
    try:
        if conn.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='daily_report_status'").fetchone() is None:
            return False
        row = conn.execute("SELECT last_success_unix FROM daily_report_status WHERE id = 1").fetchone()
    finally:
        conn.close()
    return row is not None and window_start.timestamp() <= row[0] < window_end.timestamp()


def analyze_journal(journal_path: Optional[Path]) -> Dict[str, Any]:
    """Count unhandled exceptions and systemd scheduled restarts in a journalctl output file."""
    if journal_path is None:
        return {
            "provided": False,
            "unhandled_exceptions": None,
            "scheduled_restarts": None,
        }

    text = journal_path.read_text(encoding="utf-8", errors="replace")
    unhandled = 0
    restarts = 0
    for line in text.splitlines():
        # "the process is exiting" is the app's own console line for the same crash the runtime already reports.
        if "unhandled exception" in line.lower() and "the process is exiting" not in line:
            unhandled += 1
        if "Scheduled restart job" in line:
            restarts += 1

    return {
        "provided": True,
        "unhandled_exceptions": unhandled,
        "scheduled_restarts": restarts,
    }


def analyze_log_crashes(records: Sequence[Tuple[datetime.datetime, str, str]]) -> Dict[str, Any]:
    """Count fatal exceptions and starts without a preceding clean shutdown."""
    if not records:
        return {"provided": False, "unhandled_exceptions": None, "scheduled_restarts": None}

    unhandled = 0
    restarts = 0
    shutdown_seen = False
    for index, (_, level, message) in enumerate(records):
        if level == "FTL" and message.startswith("Unhandled exception, the process is exiting."):
            unhandled += 1
        if message.startswith("Shutdown: "):
            shutdown_seen = True
        elif message == "Starting ValorantApp":
            if index > 0 and not shutdown_seen:
                restarts += 1
            shutdown_seen = False

    return {"provided": True, "unhandled_exceptions": unhandled, "scheduled_restarts": restarts}


def load_messages(sites: Sequence[Dict[str, Any]]) -> Dict[str, str]:
    """group id -> message pattern, made safe for a table cell. The text comes from the committed source only."""
    out: Dict[str, str] = {}
    for s in sites:
        text = " ".join(s["template"].split()).replace("`", "'").replace("|", "\\|")
        out[group_id(s)] = text if len(text) <= 100 else text[:97] + "..."
    return out


def _site_table(rows: Sequence[Dict[str, Any]], messages: Dict[str, str]) -> List[str]:
    lines = ["| Level | Count | Message | Last Seen (UTC) |", "|---|---|---|---|"]
    for s in sorted(rows, key=lambda r: -r["count"]):
        lines.append(f"| {s['level']} | {s['count']} | `{messages.get(s['id'], s['id'])}` | {s['last_seen_utc']} |")
    return lines


def render_markdown(data: Dict[str, Any], messages: Optional[Dict[str, str]] = None) -> str:
    """Render the digest markdown with marker line, sections, and JSON <details> block."""
    lines: List[str] = [
        MARKER_LINE,
        "",
        f"## Production Digest ({data['schema_version']})",
        f"- **Window (UTC):** `{data['window']['start_utc']}` to `{data['window']['end_utc']}` ({data['window']['hours']}h)",
        "",
        "### Ticks",
    ]

    ticks = data["ticks"]
    lines.append(f"- **Count:** {ticks['count']}")
    lines.append(f"- **First (UTC):** {ticks['first_utc'] or 'none'}")
    lines.append(f"- **Last (UTC):** {ticks['last_utc'] or 'none'}")
    lines.append(
        f"- **Median gap (min):** {ticks['median_gap_minutes'] if ticks['median_gap_minutes'] is not None else 'n/a'}"
    )
    lines.append(
        f"- **Longest gap (min):** {ticks['longest_gap_minutes'] if ticks['longest_gap_minutes'] is not None else 'n/a'}"
    )

    lines.append(f"- **Since last tick (min):** {ticks['minutes_since_last_tick']}")

    lines.extend(["", "### Log sites"])
    log_sites = data["log_sites"]
    routine = [s for s in log_sites["sites"] if s["level"] in ("VRB", "DBG", "INF")]
    problems = [s for s in log_sites["sites"] if s not in routine]
    if problems:
        lines.extend(_site_table(problems, messages or {}))
    else:
        lines.append("- No warnings or errors.")
    lines.append("")
    lines.append(f"- **Other (unmatched):** {log_sites['other_count']}")
    if routine:
        lines.extend(["", "<details>", "<summary>Info lines</summary>", ""])
        lines.extend(_site_table(routine, messages or {}))
        lines.extend(["", "</details>"])

    lines.extend(["", "### HenrikDev"])
    henrik = data["henrikdev"]
    if henrik["endpoints"]:
        lines.append("| Endpoint | Status | Count |")
        lines.append("|---|---|---|")
        for ep, statuses in henrik["endpoints"].items():
            for st, cnt in statuses.items():
                lines.append(f"| `{ep}` | {st} | {cnt} |")
    else:
        lines.append("- No API requests recorded.")

    if henrik["error_codes"]:
        codes_str = ", ".join(f"`{k}`: {v}" for k, v in henrik["error_codes"].items())
        lines.append(f"- **Error codes (`errors[].code`):** {codes_str}")
    else:
        lines.append("- **Error codes (`errors[].code`):** none")

    lines.extend(["", "### Daily report"])
    lines.append(f"- **Ran:** {'yes' if data['daily_report']['ran'] else 'no'}")

    lines.extend(["", "### Matches stored"])
    matches = data["matches_stored"]
    if matches["available"]:
        lines.append(f"- **Count (by match start time):** {matches['count']}")
    else:
        lines.append("- **Count:** not available (no database)")

    lines.extend(["", "### Content gaps"])
    gaps = data["content_gaps"]
    if not gaps["available"]:
        lines.append("- not available (no database)")
    else:
        for category in ("agents", "maps", "modes"):
            cat_data = gaps[category]
            allowed = ", ".join(f"`{v}`" for v in cat_data["allowed"]) if cat_data["allowed"] else "none"
            lines.append(
                f"- **{category}:** {allowed} (redacted: {cat_data['redacted_count']})"
            )

    lines.extend(["", "### Crashes"])
    crashes = data["crashes"]
    if not crashes["provided"]:
        lines.append("- not provided")
    else:
        lines.append(f"- **Unhandled exceptions:** {crashes['unhandled_exceptions']}")
        lines.append(f"- **Unplanned restarts:** {crashes['scheduled_restarts']}")

    json_blob = json.dumps(data, indent=2, sort_keys=True)
    lines.extend(
        [
            "",
            "<details>",
            "<summary>Digest JSON</summary>",
            "",
            "```json",
            json_blob,
            "```",
            "",
            "</details>",
            "",
        ]
    )
    return "\n".join(lines)


def build_digest(
    app_dir: Path,
    now_utc: datetime.datetime,
    hours: float,
    journal_path: Optional[Path] = None,
    db_path: Optional[Path] = None,
) -> Tuple[str, Dict[str, Any], Path]:
    """Collect digest data and render markdown. Returns (markdown, data, resolved_db_path)."""
    window_end = now_utc.astimezone(datetime.timezone.utc)
    window_start = window_end - datetime.timedelta(hours=hours)

    sites = json.loads((DIGEST_DIR / "log_sites.json").read_text(encoding="utf-8"))
    known_content = json.loads((DIGEST_DIR / "known_content.json").read_text(encoding="utf-8"))

    log_files = sorted(app_dir.glob("logs*.txt"))
    apilog_files = sorted(app_dir.glob("apilogs*.txt"))

    log_records = parse_serilog_files(log_files, window_start, window_end)
    apilog_records = parse_serilog_files(apilog_files, window_start, window_end)

    log_summary = analyze_logs(log_records, sites, window_start, window_end)
    henrik_summary = analyze_apilogs(apilog_records)

    resolved_db = db_path if db_path is not None else (app_dir / "myDatabase.db")
    matches_summary, content_gaps = analyze_database(
        resolved_db, known_content, window_start, window_end
    )
    crashes_summary = analyze_journal(journal_path) if journal_path is not None else analyze_log_crashes(log_records)
    daily_report_ran = log_summary["daily_report"]["ran"] or daily_report_succeeded_in_window(
        resolved_db, window_start, window_end
    )

    data: Dict[str, Any] = {
        "schema_version": SCHEMA_VERSION,
        "window": {
            "start_utc": format_utc(window_start),
            "end_utc": format_utc(window_end),
            "hours": hours,
        },
        "ticks": log_summary["ticks"],
        "log_sites": log_summary["log_sites"],
        "henrikdev": henrik_summary,
        "daily_report": {"ran": daily_report_ran},
        "matches_stored": matches_summary,
        "content_gaps": content_gaps,
        "crashes": crashes_summary,
    }
    return render_markdown(data, load_messages(sites)), data, resolved_db


def _write_error_latest(app_dir: Optional[Path], error_type: str) -> None:
    """Write only the error type name to digest-latest.md on non-privacy failures."""
    target_dir = app_dir if (app_dir is not None and app_dir.is_dir()) else Path.cwd()
    try:
        (target_dir / "digest-latest.md").write_text(f"{error_type}\n", encoding="utf-8")
    except OSError:
        # /data is mounted read-only in the k8s CronJob; avoid turning a handled error into a traceback.
        pass


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(
        description="Generate privacy-safe production health digest."
    )
    parser.add_argument("--app-dir", required=True, help="Directory containing logs and DB.")
    parser.add_argument(
        "--now",
        default=None,
        help="ISO-8601 UTC timestamp for window end (defaults to current UTC time).",
    )
    parser.add_argument(
        "--hours",
        type=float,
        default=24.0,
        help="Lookback window in hours (default: 24).",
    )
    parser.add_argument(
        "--journal",
        default=None,
        help="Optional path to journalctl -u valorantapp output.",
    )
    parser.add_argument("--stdout", action="store_true", help="Write digest markdown to stdout.")
    parser.add_argument("--out", default=None, help="Write digest markdown to FILE.")
    parser.add_argument(
        "--db",
        default=None,
        help="Optional override path to SQLite DB (defaults to <app-dir>/myDatabase.db).",
    )
    args = parser.parse_args(argv)

    app_dir = Path(args.app_dir)
    try:
        if not app_dir.is_dir():
            raise FileNotFoundError("app-dir does not exist")

        now_utc = (
            parse_iso8601_utc(args.now)
            if args.now is not None
            else datetime.datetime.now(datetime.timezone.utc)
        )
        journal_path = Path(args.journal) if args.journal is not None else None
        db_path = Path(args.db) if args.db is not None else None

        full_output, data, resolved_db = build_digest(
            app_dir=app_dir,
            now_utc=now_utc,
            hours=args.hours,
            journal_path=journal_path,
            db_path=db_path,
        )

        # Always runs. A missing or unreadable DB is itself a finding, so the digest aborts (fail closed).
        # Checked without the message patterns: they are public source text, and a player named like a word in one
        # would otherwise block every digest.
        findings = privacy.find_leaks(render_markdown(data), str(resolved_db))
        if findings:
            print(
                f"digest aborted: privacy check failed ({len(findings)} findings)",
                file=sys.stderr,
            )
            return 3

        if args.out is not None:
            write_lf(Path(args.out), full_output)
        if args.stdout:
            sys.stdout.write(full_output)
        if args.out is None and not args.stdout:
            write_lf(app_dir / "digest-latest.md", full_output)
        return 0
    except Exception as exc:
        _write_error_latest(app_dir, type(exc).__name__)
        return 1


if __name__ == "__main__":
    sys.exit(main())
