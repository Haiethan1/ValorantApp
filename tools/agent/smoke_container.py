#!/usr/bin/env python3
"""Opt-in container smoke check for ValorantApp + Prometheus/Grafana monitoring.

Builds the image, starts the bot against DEV config, starts monitoring, verifies
Discord login, poll tick, Prometheus targets/metrics, and Grafana health/dashboards,
then always tears down.

Windows note: docker.exe must be on PATH.

Usage:
  python -I tools/agent/smoke_container.py [--no-build] [--keep]

Exit codes:
  0  PASS
  1  FAIL (also when VALORANTAPP_ENV != Development or container 'valorantapp' exists)
  3  INCOMPLETE (missing docker, git, or required .env files/keys)
"""
import argparse
import base64
import json
import os
import subprocess
import sys
import time
import urllib.error
import urllib.request

EXIT_PASS, EXIT_FAIL, EXIT_INCOMPLETE = 0, 1, 3


def run(cmd, cwd=None, env=None, timeout=120):
    try:
        r = subprocess.run(cmd, cwd=cwd, env=env, capture_output=True, text=True,
                           encoding="utf-8", errors="replace", timeout=timeout)
        return r.returncode, r.stdout + r.stderr
    except subprocess.TimeoutExpired:
        return 124, f"timed out after {timeout}s: {' '.join(cmd)}"
    except FileNotFoundError:
        return 127, f"command not found: {cmd[0]}"


def parse_env_file(path):
    values = {}
    with open(path, encoding="utf-8") as f:
        for raw in f:
            line = raw.strip()
            if not line or line.startswith("#"):
                continue
            if line.startswith("export "):
                line = line[7:].strip()
            key, sep, val = line.partition("=")
            if not sep:
                continue
            key, val = key.strip(), val.strip()
            if len(val) >= 2 and val[0] == val[-1] and val[0] in ('"', "'"):
                val = val[1:-1]
            values[key] = val
    return values


def check_preconditions(rows):
    if run(["docker", "info"], timeout=20)[0] != 0:
        return EXIT_INCOMPLETE, "docker CLI unavailable (docker info failed)"
    code, out = run(["git", "rev-parse", "--show-toplevel"], timeout=15)
    if code != 0 or not out.strip():
        return EXIT_INCOMPLETE, f"repo root not found ({out.strip() or 'git failed'})"
    root = os.path.normpath(out.strip())

    bot_env_path = os.path.join(root, "valorantapp.env")
    if not os.path.isfile(bot_env_path):
        return EXIT_INCOMPLETE, "missing valorantapp.env in repo root"
    bot_env = parse_env_file(bot_env_path)
    missing_bot = [k for k in ("VALORANTAPP_Discord__BotToken", "VALORANTAPP_Henrik__ApiKey")
                   if not bot_env.get(k, "").strip()]
    if missing_bot:
        return EXIT_INCOMPLETE, "valorantapp.env missing/blank keys: " + ", ".join(missing_bot)

    mon_env_path = os.path.join(root, "monitoring", ".env")
    if not os.path.isfile(mon_env_path):
        return EXIT_INCOMPLETE, "missing monitoring/.env"
    mon_env = parse_env_file(mon_env_path)
    missing_mon = [k for k in ("MONITORING_USER", "GRAFANA_ADMIN_PASSWORD")
                   if not mon_env.get(k, "").strip()]
    if missing_mon:
        return EXIT_INCOMPLETE, "monitoring/.env missing/blank keys: " + ", ".join(missing_mon)

    env_val = bot_env.get("VALORANTAPP_ENV", "").strip()
    if env_val and env_val != "Development":
        return EXIT_FAIL, f"refusing: valorantapp.env sets VALORANTAPP_ENV={env_val} (must be Development or unset)"

    code, out = run(["docker", "ps", "-a", "--filter", "name=^/valorantapp$", "--format", "{{.Names}}"], timeout=15)
    if code != 0:
        return EXIT_INCOMPLETE, "failed to check existing docker containers"
    if "valorantapp" in out.splitlines():
        return EXIT_FAIL, "refusing: container named 'valorantapp' already exists"
    code, out = run(["docker", "ps", "-a", "--filter", "name=shamebot-monitoring", "--format", "{{.Names}}"], timeout=15)
    if code == 0 and out.strip():
        return EXIT_FAIL, "refusing: a shamebot-monitoring stack already exists (teardown would remove it)"

    rows.append(("Preconditions", "ok"))
    print("[ok] preconditions")
    return EXIT_PASS, (root, mon_env)


def build_image(root, no_build, rows):
    if no_build:
        rows.append(("Build", "skipped (--no-build)"))
        print("[ok] build skipped (--no-build)")
        return True
    code, out = run(["docker", "build", "-t", "ghcr.io/haiethan1/valorantapp:dev", "."], cwd=root, timeout=600)
    if code != 0:
        print(f"[fail] build failed (exit {code}):\n" + "\n".join(out.splitlines()[-15:]))
        rows.append(("Build", f"fail (exit {code})"))
        return False
    rows.append(("Build", "ok"))
    print("[ok] built ghcr.io/haiethan1/valorantapp:dev")
    return True


def start_and_verify_bot(root, compose_env, rows):
    code, out = run(["docker", "compose", "up", "-d"], cwd=root, env=compose_env, timeout=120)
    if code != 0:
        print(f"[fail] bot compose up failed:\n{out.strip()}")
        rows.append(("Bot startup", "fail"))
        return False

    deadline = time.monotonic() + 120
    last_lines = []
    while time.monotonic() < deadline:
        code, logs = run(["docker", "compose", "logs", "--no-color"], cwd=root, env=compose_env, timeout=30)
        if code == 0:
            last_lines = logs.splitlines()
            if any(" FTL] " in l or "Unhandled exception" in l for l in last_lines):
                print("[fail] fatal error in bot logs:\n" + "\n".join(last_lines[-20:]))
                rows.append(("Bot startup", "fail (fatal log)"))
                return False
            if any("is connected!" in l for l in last_lines) and any("Poll tick finished" in l for l in last_lines):
                rows.append(("Bot startup", "ok"))
                print("[ok] bot connected and completed poll tick")
                return True
        time.sleep(3)

    print("[fail] timed out waiting for bot logs (last 20 lines):\n" + "\n".join(last_lines[-20:]))
    rows.append(("Bot startup", "fail (timeout)"))
    return False


def http_get_json(url, headers=None, timeout=15):
    req = urllib.request.Request(url, headers=headers or {})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def start_and_verify_monitoring(mon_dir, mon_env, rows):
    code, out = run(["docker", "compose", "up", "-d"], cwd=mon_dir, timeout=120)
    if code != 0:
        print(f"[fail] monitoring compose up failed:\n{out.strip()}")
        rows.append(("Monitoring", "fail (compose up)"))
        return False

    prom_exec = ["docker", "compose", "exec", "-T", "prometheus", "wget", "-qO-"]
    up = False
    for _ in range(18):  # up to ~90 s for the first scrape
        time.sleep(5)
        c1, o1 = run(prom_exec + ["http://localhost:9090/api/v1/targets"], cwd=mon_dir, timeout=30)
        try:
            targets = json.loads(o1).get("data", {}).get("activeTargets", []) if c1 == 0 else []
            up = any(t.get("labels", {}).get("job") == "valorantapp" and t.get("health") == "up" for t in targets)
        except (ValueError, AttributeError):
            up = False
        if up:
            break
    if not up:
        print("[fail] prometheus target job 'valorantapp' is not up")
        rows.append(("Prometheus", "fail (target down)"))
        return False

    c2, o2 = run(prom_exec + ["http://localhost:9090/api/v1/query?query=valorantapp_players_tracked"],
                 cwd=mon_dir, timeout=30)
    try:
        qd = json.loads(o2) if c2 == 0 else {}
        has_metric = qd.get("status") == "success" and len(qd.get("data", {}).get("result", [])) > 0
    except (ValueError, AttributeError):
        has_metric = False
    if not has_metric:
        print("[fail] prometheus query valorantapp_players_tracked returned no results")
        rows.append(("Prometheus", "fail (no metric)"))
        return False
    rows.append(("Prometheus", "ok"))
    print("[ok] prometheus target up and valorantapp_players_tracked present")

    port = mon_env.get("GRAFANA_PORT", "").strip() or "3002"
    try:
        health = http_get_json(f"http://localhost:{port}/api/health")
        if health.get("database") != "ok":
            raise ValueError(f"database={health.get('database')}")
        token = base64.b64encode(f"admin:{mon_env['GRAFANA_ADMIN_PASSWORD']}".encode("utf-8")).decode("ascii")
        dashboards = http_get_json(f"http://localhost:{port}/api/search?query=Shamebot",
                                   headers={"Authorization": f"Basic {token}"})
        if not isinstance(dashboards, list) or len(dashboards) < 1:
            raise ValueError("no Shamebot dashboard found")
    except (urllib.error.URLError, ValueError, KeyError) as exc:
        print(f"[fail] grafana check failed: {exc}")
        rows.append(("Grafana", "fail"))
        return False

    rows.append(("Grafana", "ok"))
    print("[ok] grafana healthy and Shamebot dashboard present")
    return True


def teardown(root, mon_dir, compose_env, rows):
    ok = True
    for label, cmd, cwd, env in (
        ("monitoring", ["docker", "compose", "down"], mon_dir, None),
        ("bot", ["docker", "compose", "down"], root, compose_env),
    ):
        c, o = run(cmd, cwd=cwd, env=env, timeout=120)
        if c != 0:
            print(f"[fail] {label} teardown failed:\n{o.strip()}")
            ok = False
    rows.append(("Teardown", "ok" if ok else "fail"))
    if ok:
        print("[ok] teardown complete")
    return ok


def print_verdict(verdict, rows):
    print(f"\n### Container smoke: {verdict}\n\n| Step | Result |\n| --- | --- |")
    for step, result in rows:
        print(f"| {step} | {result} |")


def main():
    parser = argparse.ArgumentParser(description="Container smoke check for ValorantApp.")
    parser.add_argument("--keep", action="store_true", help="Skip docker compose down teardown")
    parser.add_argument("--no-build", action="store_true", help="Skip docker build")
    args = parser.parse_args()

    rows = []
    status, payload = check_preconditions(rows)
    if status != EXIT_PASS:
        if status == EXIT_INCOMPLETE:
            print(f"INCOMPLETE: {payload}")
            rows.append(("Preconditions", f"incomplete ({payload})"))
            print_verdict("INCOMPLETE", rows)
        else:
            print(f"[fail] {payload}")
            rows.append(("Preconditions", f"fail ({payload})"))
            print_verdict("FAIL", rows)
        return status

    root, mon_env = payload
    mon_dir = os.path.join(root, "monitoring")
    compose_env = os.environ.copy()
    compose_env["VALORANTAPP_TAG"] = "dev"
    compose_env["VALORANTAPP_ENV"] = "Development"
    # Never inherit these from the caller's shell: the bot must start with the files this script checked, in a fixed project
    # (monitoring/compose.yaml joins the network valorantapp_default, which a worktree folder name would otherwise change).
    compose_env["VALORANTAPP_ENV_FILE"] = os.path.join(root, "valorantapp.env")
    compose_env["COMPOSE_PROJECT_NAME"] = "valorantapp"
    for inherited in ("VALORANTAPP_DATA", "VALORANTAPP_USER"):
        compose_env.pop(inherited, None)

    passed = False
    try:
        if build_image(root, args.no_build, rows) and start_and_verify_bot(root, compose_env, rows):
            passed = start_and_verify_monitoring(mon_dir, mon_env, rows)
    except KeyboardInterrupt:
        print("[fail] interrupted")
        rows.append(("Interrupted", "fail"))
        passed = False
    finally:
        if args.keep:
            rows.append(("Teardown", "skipped (--keep)"))
            print("[ok] teardown skipped (--keep)")
        elif not teardown(root, mon_dir, compose_env, rows):
            passed = False

    print_verdict("PASS" if passed else "FAIL", rows)
    return EXIT_PASS if passed else EXIT_FAIL


if __name__ == "__main__":
    sys.exit(main())
