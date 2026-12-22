#!/usr/bin/env bash
# Fetches raw HenrikDev responses for building test fixtures. Saves to ~/henrik-fixtures-raw (outside the repo).
# Run on macOS (bash 3.2) or Git Bash:  bash tools/fixtures/fetch_henrik_fixtures.sh <name> <tag> <puuid> [affinity] [platform]
# It asks for the API key (input hidden) so the key is never written to a file or shell history.
# Then scrub with tools/fixtures/scrub_henrik_fixtures.py. Never commit the raw files.
set -u
[ $# -lt 3 ] && { echo "usage: $0 <name> <tag> <puuid> [affinity=na] [platform=pc]"; exit 2; }
NAME=$1; TAG=$2; P=$3; AFF=${4:-na}; PLAT=${5:-pc}

OUT="$HOME/henrik-fixtures-raw"
if [ -d "$OUT" ] && [ -n "$(ls -A "$OUT" 2>/dev/null)" ]; then
  echo "Raw directory is not empty: $OUT (remove or empty it first)"
  exit 1
fi

if command -v python3 >/dev/null 2>&1 && python3 -c "import urllib.parse" >/dev/null 2>&1; then
  PY=python3
elif command -v python >/dev/null 2>&1 && python -c "import urllib.parse" >/dev/null 2>&1; then
  PY=python
else
  echo "python3 or python is required to URL-encode name and tag"
  exit 1
fi
ENC_NAME=$("$PY" -c 'import sys, urllib.parse; print(urllib.parse.quote(sys.argv[1], safe=""))' "$NAME") || exit 1
ENC_TAG=$("$PY" -c 'import sys, urllib.parse; print(urllib.parse.quote(sys.argv[1], safe=""))' "$TAG") || exit 1

read -rsp "HenrikDev API key: " HENRIK_KEY; echo
[ -z "$HENRIK_KEY" ] && { echo "No key entered"; exit 1; }

mkdir -p "$OUT" && cd "$OUT" || exit 1

B=https://api.henrikdev.xyz/valorant

get() {
  local esc_key=${HENRIK_KEY//\\/\\\\}
  esc_key=${esc_key//\"/\\\"}
  code=$(printf 'header = "Authorization: %s"\n' "$esc_key" | curl -s -K - -o "$1.json" -w '%{http_code}' "$B/$2")
  if [ "$code" = "429" ]; then
    echo "429  $1 (rate limited; waiting 30s and retrying)"
    sleep 30
    code=$(printf 'header = "Authorization: %s"\n' "$esc_key" | curl -s -K - -o "$1.json" -w '%{http_code}' "$B/$2")
  fi
  echo "$code  $1"
  sleep 2
}

MODES="competitive unrated swiftplay deathmatch teamdeathmatch spikerush escalation premier custom replication snowball newmap"

# The exact calls the bot makes
get account            "v1/account/$ENC_NAME/$ENC_TAG"
get mmr                "v2/by-puuid/mmr/$AFF/$P"
get mmr_history        "v1/by-puuid/mmr-history/$AFF/$P"
get matches_latest     "v3/by-puuid/matches/$AFF/$P?size=1"
get matches_latest10   "v3/by-puuid/matches/$AFF/$P?size=10"

# One match per game mode (empty "data" just means no recent game in that mode)
for m in $MODES; do
  get "matches_$m" "v3/by-puuid/matches/$AFF/$P?mode=$m&size=1"
done

# Error-response shape
get account_notfound   "v1/account/zzznotarealuser999/zzz1"

# New HenrikDev endpoint versions (v2/v3/v4)
get account_v2          "v2/account/$ENC_NAME/$ENC_TAG"
get mmr_v3              "v3/by-puuid/mmr/$AFF/$PLAT/$P"
get mmr_history_v2      "v2/by-puuid/mmr-history/$AFF/$PLAT/$P"
get matches_v4_latest   "v4/by-puuid/matches/$AFF/$PLAT/$P?size=1"
get matches_v4_latest10 "v4/by-puuid/matches/$AFF/$PLAT/$P?size=10"

for m in $MODES; do
  get "matches_v4_$m" "v4/by-puuid/matches/$AFF/$PLAT/$P?mode=$m&size=1"
done

echo
echo "Saved to: $OUT"
ls -la "$OUT"
