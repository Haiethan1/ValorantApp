# Round replay reference CLI

This offline tool reads local Henrik v3 JSON and implements [round replay v1](../docs/round-replay-format.md). It is independent of the bot, credentials, databases and network, and is not included in production jobs or images.

```
dotnet run --project RoundReplayCli -- convert input.json 0 1
dotnet run --project RoundReplayCli -- analyze input.json 0 1
dotnet run --project RoundReplayCli -- validate replay.json
dotnet run --project RoundReplayCli -- compare expected.json actual.json
dotnet run --project RoundReplayCli -- batch <passes> <listfile>
```

Conversion and analysis write canonical UTF-8 JSON without a newline. Validate and compare are silent on success; compare also returns 1 for unequal replays. Contract errors return 1 with `{"error":"code"}` on stdout; usage and file errors return 2 and a diagnostic on stderr.

Analysis is outside contract v1: `{"clutches":[],"openingDuel":{"actor":"p0","timeMs":123,"victim":"p5"},"roundNumber":1,"schemaVersion":1}`. Clutches is null when locations are unavailable or the mode is excluded; otherwise it contains the clutched player refs. Opening duel is null for Deathmatch or no qualifying kill. Ties retain source order, and event team values determine eligibility: a kill without distinct `killer_team` and `victim_team` is never the opening duel. Times beyond the model's Int32 range are rejected in analysis.

Build on a Docker host (the pinned SDK image and apt packages must be available):

```
RoundReplayCli/build-linux.sh /tmp/round-replay-build
python3 -I RoundReplayCli/conformance.py 'dotnet /tmp/round-replay-build/release/RoundReplayCli.dll' '/tmp/round-replay-build/aot/RoundReplayCli'
```

For isolated Linux runtime validation on any Docker host, use the SDK image for the managed build and the .NET runtime-deps image for the AOT executable:

```
ROOT=$(pwd)
python3 -I RoundReplayCli/conformance.py \
  "docker run --rm --network none --platform linux/amd64 -v $ROOT:/repo:ro -v /tmp/round-replay-build:/out:ro -w /repo mcr.microsoft.com/dotnet/sdk:10.0.405-noble dotnet /out/release/RoundReplayCli.dll" \
  "docker run --rm --network none --platform linux/amd64 -v $ROOT:/repo:ro -v /tmp/round-replay-build:/out:ro -w /repo mcr.microsoft.com/dotnet/runtime-deps:10.0-noble /out/aot/RoundReplayCli"
```

The release output is framework-dependent; AOT is self-contained. Both target linux-x64, so run these commands on Linux x64 or invoke each through a compatible Linux runtime container with `--network none`, mounting the repository and output read-only at the same paths. Build uses a read-only source mount and copies only linked source files; host build artifacts cannot affect it.

Conversion uses `JsonDocument` and explicit JSON writing, with the shared contract validator/canonicalizer; no reflection serializer is used. Native AOT and trimming are enabled for the AOT publish, with invariant globalization in both builds. Only integer replay numbers are supported; angle conversion uses double precision. `convert` and `analyze` handle one selected round (`batch` converts all of them and times each pass). The CLI does not implement historical aggregation or heatmaps; aggregation and heatmaps are deferred because equivalent algorithms do not exist yet. Managed MSTest coverage runs in CI; AOT parity is a separate manual conformance check.

Unsupported features:

- Real Deathmatch matches are rejected as `invalid_input` by every command that reads a match, because their teams are not Red or Blue. The Deathmatch exclusion in `analyze` only matters for input that has Red/Blue teams.

## Release and AOT differences

Measured on 2027-01-01 with SDK 10.0.405 (noble, linux/amd64 emulated on an arm64 Mac):

- Output and error categories: identical in both builds for every `conformance.py` case, run with `--network none`.
- Trimming and AOT: no IL or AOT warnings. Nothing is trimmed from the framework-dependent Release build.
- Packaging: Release is a 60 KB DLL that needs the .NET 10 runtime; AOT is a 2.1 MB self-contained executable (plus a separate `.dbg` symbol file) that needs only the base system libraries.
- Reproducibility: two clean builds gave the same SHA-256 for `release/RoundReplayCli.dll` and for `aot/RoundReplayCli`. The apt packages (`clang`, `zlib1g-dev`) are not version-pinned, so a later image refresh can change the AOT hash.
- The script copies the sources into the container without `.git`, so the binaries carry no source revision.


`batch <passes> <listfile>` converts every round in each listed input, reporting pass timings on stderr. See [benchmark](../tools/round-replay-bench/README.md).
