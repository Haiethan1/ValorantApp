#!/bin/sh
# All checks: Blood unit and conformance tests, then the built CLI's stdout and exit codes.
set -eu
cd "$(dirname "$0")"
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT
blood test
blood build round_replay.main -o "$out/rr"
c=../../contracts/round-replay/v1
fail=0

# expect <exit code> <exact stdout> <arguments...>
expect() {
    want=$1 body=$2
    shift 2
    got=0
    "$out/rr" "$@" >"$out/stdout" 2>"$out/stderr" || got=$?
    printf '%s' "$body" >"$out/want"
    if [ "$got" != "$want" ] || ! cmp -s "$out/stdout" "$out/want"; then
        echo "FAIL: $* -> exit $got, wanted $want"
        fail=1
    fi
}
error() { printf '{"error":"%s"}' "$1"; }

expect 10 "$(error invalid_json)" convert $c/invalid-json.input.json 0 1
expect 11 "$(error invalid_input)" convert $c/invalid-input.input.json 0 1
expect 12 "$(error round_not_found)" convert $c/round-not-found.input.json 0 99
expect 13 "$(error unknown_player)" convert $c/unknown-player.input.json 0 1
expect 14 "$(error unsupported_schema_version)" validate $c/unsupported-version.replay.json
expect 15 "$(error invalid_replay)" validate $c/missing-version.replay.json
head -c 500 $c/synthetic-ties-and-missing-time.input.json >"$out/truncated.json"
expect 10 "$(error invalid_json)" convert "$out/truncated.json" 0 1
expect 3 "" convert "$out/missing.json" 0 1
expect 2 "" convert $c/invalid-input.input.json zero 1
expect 2 ""
expect 0 "" validate $c/lotus-r5-clutch.expected.json
expect 1 "" compare $c/lotus-r5-clutch.expected.json $c/lotus-swapped.actual.json
expect 1 "" compare $c/synthetic-ties-and-missing-time.expected.json $c/ties-swapped.actual.json

# Two runs of the same conversion are byte-identical and have no trailing newline.
in=../../ValorantAppTests/MockJsonResponse/Matches_10_31_2023.json
"$out/rr" convert $in 3 5 >"$out/first"
"$out/rr" convert $in 3 5 >"$out/second"
cmp "$out/first" "$out/second"
[ "$(tail -c 1 "$out/first")" = "}" ]
expect 0 "" compare "$out/first" $c/lotus-r5-clutch.expected.json

# Coverage counted by hand from the raw file: 3 kills, all with a death location; 2 snapshots, 1 with a location.
expect 0 '{"file":"synthetic-partial-positions.input.json","matchIndex":0,"rounds":1,"converted":1,"failures":{},"canonicalBytes":1196,"gzipBytes":394,"events":3,"eventsWithPosition":3,"snapshots":2,"snapshotsWithPosition":1}
' report $c/synthetic-partial-positions.input.json
expect 0 '{"clutchers":["p3"],"opener":"p7","victim":"p0"}' analyze $c/lotus-r5-clutch.expected.json

# A leading byte order mark is rejected; U+FEFF inside a string is ordinary text.
printf '\357\273\277{"data":[]}' >"$out/bom.json"
expect 10 "$(error invalid_json)" convert "$out/bom.json" 0 1
printf '{"data":[{"metadata":{"map":"\357\273\277"},"players":{"all_players":[]},"rounds":[{"player_stats":[]}]}]}' >"$out/feff.json"
"$out/rr" convert "$out/feff.json" 0 1 >/dev/null

fixture="$(cd "$c" && pwd)/synthetic-partial-positions.input.json"
printf '%s\n' "$fixture" >"$out/list"
"$out/rr" convert "$fixture" 0 1 >"$out/want-batch"
printf '\n' >>"$out/want-batch"
"$out/rr" batch 3 "$out/list" >"$out/batch" 2>"$out/timings"
cmp "$out/want-batch" "$out/batch"
[ "$(grep -c '^pass_ns [0-9][0-9]*$' "$out/timings")" = 3 ]
expect 2 "" batch 0 "$out/list"
expect 2 "" batch bad "$out/list"
printf '%s\n' "$(cd "$c" && pwd)/invalid-json.input.json" >"$out/list"
expect 10 "$(error invalid_json)" batch 1 "$out/list"

[ "$fail" = 0 ] && echo "CLI checks passed"
