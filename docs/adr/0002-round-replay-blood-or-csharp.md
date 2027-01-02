# ADR 0002: Blood or C# for round replay

Status: Proposed. Issue: #476. Part of #459 and #458.

## Context

Compare the Blood and C# round replay converters before choosing where either belongs. The group has about 30 tracked players and no demonstrated CPU shortage. Separate browser and server choices are possible; a second production engine is not required. Distinguish demonstrated benefits today from hypothetical growth.

## Agreement before timing

The owner agreed on 2027-01-02:

> Bar for choosing Blood: at least 30% lower peak memory OR 20% higher throughput than the best comparable C# baseline.
>
> Use the workload and resource limits of the existing benchmark (#475) and state them in the record.
>
> If a trial cannot be run, say so; do not estimate numbers.
>
> Mark the decision record "Proposed". The owner makes the proceed, revise or stop choice.

Workload: 100, 1,000 and 10,000 synthetic matches, seed 475, generator version 1, five repetitions, six warmups and three measured passes. 100,000 and 1,000,000 are optional stress sizes, not required. Run on a native macOS arm64 development Mac, not the x86-64 NAS. The runner sets a 3,600-second per-process timeout and inherits the shell's rlimits; it sets **no CPU or memory cap**. Record inherited limits and available resources with the results.

## Criteria and method

The following measurement definitions were chosen by the author of this record, not the owner, and are fixed before timing:

- Best comparable C# is the better of `dotnet` (framework-dependent JIT) and `aot` (Native AOT), per metric and size, across the default and sensitivity runs. The runner's printed ratios measure time against JIT only and do not decide the bar.
- Throughput is the warm-phase `matches_per_second` median. Blood meets the throughput bar at >= 1.20 times the best C# median.
- Memory is the `end_to_end` phase `peak_rss_bytes` median. Blood meets the memory bar at <= 0.70 times the best C# median. Report warm RSS but do not judge it: it covers all passes.
- A bar is **met** only at every size run; otherwise report **mixed** and list the sizes that met and missed it.
- Require identical output hashes across implementations, shared conformance cases and committed real match fixtures, with no unexplained failures on valid inputs. Failure voids speed and memory results. The runner checks synthetic hashes and conversion conformance; also check all valid committed real fixture rounds and record the commands and results.

Neither converter was tuned for this comparison. The C# batch path decodes each input file to a UTF-16 string, then `JsonDocument.Parse` re-encodes it; this can cost time and memory. A result favoring Blood that meets a bar is provisional until that cost is removed and the comparison repeated. The runner uses default build flags: Blood release without PGO/LTO, C# Release publish for JIT and Native AOT.

## Reproduction

After this record is committed and before trials, use the prerequisites in the [benchmark README](../../tools/round-replay-bench/README.md). From the repository root, run both trials with the same source and host; the second pre-registered run changes only C# GC behavior. Preserve each result, including failures, before rerunning. These commands build and time the converters:

```sh
env -u DOTNET_gcConcurrent -u DOTNET_GCConserveMemory -u DOTNET_GCgen0size python3 -I tools/round-replay-bench/bench.py --sizes 100,1000,10000 --seed 475 --repetitions 5 --warmups 6 --passes 3 --timeout 3600 --out tools/bin/rr-default
env DOTNET_gcConcurrent=0 DOTNET_GCConserveMemory=9 DOTNET_GCgen0size=0x400000 python3 -I tools/round-replay-bench/bench.py --sizes 100,1000,10000 --seed 475 --repetitions 5 --warmups 6 --passes 3 --timeout 3600 --out tools/bin/rr-sensitivity
```

The runner may refuse a trial based on its internal sample estimate; report that as an unrun trial, not an estimated result. Record exact commands, revisions, compiler versions, host and limits, conformance and fixture checks, and references to raw success or failure JSON in the later results. Review artifacts for private paths and data before publishing.

For one or both successful result files, calculate Blood / best C# ratios per size. With both files, the denominator considers both C# runs; each line uses Blood from its own file. Check equivalence separately before judging the ratios.

```sh
python3 -I - tools/bin/rr-default/latest.json tools/bin/rr-sensitivity/latest.json <<'PY'
import json, sys

files = [(p, json.load(open(p, encoding="utf-8"))) for p in sys.argv[1:]]
if not 1 <= len(files) <= 2 or any(r["status"] != "success" for _, r in files):
    raise SystemExit("provide one or two successful result files")
sizes = set(files[0][1]["sizes"])
if any(set(r["sizes"]) != sizes for _, r in files):
    raise SystemExit("result sizes differ")
for size in sorted(sizes, key=int):
    def median(result, impl, phase, metric):
        return result["sizes"][size]["implementations"][impl][phase]["summary"][metric]["median"]
    speed = max(median(r, i, "warm", "matches_per_second") for _, r in files for i in ("dotnet", "aot"))
    memory = min(median(r, i, "end_to_end", "peak_rss_bytes") for _, r in files for i in ("dotnet", "aot"))
    for path, result in files:
        print(size, path, "throughput", median(result, "blood", "warm", "matches_per_second") / speed,
              "memory", median(result, "blood", "end_to_end", "peak_rss_bytes") / memory)
PY
```

## Results

All four runs succeeded on clean commit `342c08f`. Raw runner output: [default small](0002-evidence/default-small.json), [sensitivity small](0002-evidence/sens-small.json), [default 10k](0002-evidence/default-10k.json), [sensitivity 10k](0002-evidence/sens-10k.json); [runner summaries and load](0002-evidence/trials.log). Paths in JSON were replaced with `<repo>`. Host: Apple M6, 12 cores, 16 GiB memory, macOS 27.3 arm64; Blood 0.0.28 (#43475fb3, store vintage #b6a0044a), .NET SDK 10.0.405, Apple clang 21.0.0 (clang-2100.5.3.3). Address space and CPU rlimits were unlimited; open files soft limit 1,048,576, hard limit unlimited. No CPU or memory cap; timeout 3,600 seconds per process.

Before results, the runs were split into small and 10k invocations so partial results would survive interruption; all other parameters were identical. In order, from the repository root, each wrapped in `caffeinate -i`:

```sh
caffeinate -i env -u DOTNET_gcConcurrent -u DOTNET_GCConserveMemory -u DOTNET_GCgen0size python3 -I tools/round-replay-bench/bench.py --sizes 100,1000 --seed 475 --repetitions 5 --warmups 6 --passes 3 --timeout 3600 --out tools/bin/rr-default-small
caffeinate -i env DOTNET_gcConcurrent=0 DOTNET_GCConserveMemory=9 DOTNET_GCgen0size=0x400000 python3 -I tools/round-replay-bench/bench.py --sizes 100,1000 --seed 475 --repetitions 5 --warmups 6 --passes 3 --timeout 3600 --out tools/bin/rr-sens-small
caffeinate -i env -u DOTNET_gcConcurrent -u DOTNET_GCConserveMemory -u DOTNET_GCgen0size python3 -I tools/round-replay-bench/bench.py --sizes 10000 --seed 475 --repetitions 5 --warmups 6 --passes 3 --timeout 3600 --out tools/bin/rr-default-10k
caffeinate -i env DOTNET_gcConcurrent=0 DOTNET_GCConserveMemory=9 DOTNET_GCgen0size=0x400000 python3 -I tools/round-replay-bench/bench.py --sizes 10000 --seed 475 --repetitions 5 --warmups 6 --passes 3 --timeout 3600 --out tools/bin/rr-sens-10k
```

To reproduce the ratios from the committed files, run the snippet above twice with these arguments: `docs/adr/0002-evidence/default-small.json docs/adr/0002-evidence/sens-small.json`, then `docs/adr/0002-evidence/default-10k.json docs/adr/0002-evidence/sens-10k.json`.

Tables show median (min–max; sample stdev), five repetitions. Warm throughput is matches/s; RSS is decimal MB; end-to-end time is seconds. Warm RSS covers all passes and is not used for the bar.

**100 matches**

| Configuration | Implementation | Warm matches/s | End-to-end peak RSS MB | End-to-end seconds | Warm peak RSS MB |
|---|---|---:|---:|---:|---:|
| default | blood | 1128.7 (1114.5–1137.3; 8.9) | 14.30 (14.30–14.30; 0.00) | 0.093 (0.093–0.097; 0.002) | 14.30 (14.30–14.32; 0.01) |
| default | dotnet | 594.0 (576.4–610.7; 14.5) | 109.00 (108.89–109.05; 0.07) | 0.810 (0.791–0.812; 0.009) | 134.05 (109.10–134.63; 11.23) |
| default | aot | 481.3 (451.7–489.7; 15.0) | 68.86 (68.86–68.86; 0.00) | 0.214 (0.213–0.214; 0.000) | 75.97 (75.97–75.97; 0.00) |
| sensitivity | blood | 1109.1 (1084.1–1130.3; 18.1) | 14.30 (14.30–14.32; 0.01) | 0.095 (0.093–0.096; 0.001) | 14.30 (14.30–14.32; 0.01) |
| sensitivity | dotnet | 592.4 (551.3–605.2; 21.9) | 76.20 (76.01–77.30; 0.52) | 0.805 (0.799–0.823; 0.009) | 85.62 (85.34–85.77; 0.17) |
| sensitivity | aot | 469.0 (441.3–473.2; 13.1) | 37.63 (37.62–37.67; 0.02) | 0.221 (0.220–0.237; 0.007) | 37.65 (37.65–37.67; 0.01) |

**1,000 matches**

| Configuration | Implementation | Warm matches/s | End-to-end peak RSS MB | End-to-end seconds | Warm peak RSS MB |
|---|---|---:|---:|---:|---:|
| default | blood | 1110.3 (1085.9–1114.2; 14.3) | 23.72 (23.72–23.72; 0.00) | 0.922 (0.910–0.928; 0.007) | 23.74 (23.71–26.25; 1.38) |
| default | dotnet | 568.8 (526.9–596.2; 26.9) | 140.53 (121.80–157.83; 12.77) | 3.094 (2.709–3.516; 0.304) | 137.18 (136.27–138.46; 0.90) |
| default | aot | 465.7 (426.4–473.6; 18.7) | 100.19 (95.42–100.20; 2.13) | 2.174 (2.136–2.251; 0.046) | 100.55 (99.88–100.84; 0.39) |
| sensitivity | blood | 1116.0 (1092.1–1120.3; 11.7) | 23.72 (23.71–23.72; 0.01) | 0.922 (0.920–0.968; 0.020) | 23.74 (23.71–25.07; 0.73) |
| sensitivity | dotnet | 579.5 (360.1–590.2; 98.0) | 93.16 (92.95–96.47; 1.47) | 2.857 (2.749–3.023; 0.118) | 84.41 (83.05–85.11; 0.78) |
| sensitivity | aot | 439.7 (422.6–466.8; 17.1) | 38.11 (37.65–38.11; 0.20) | 2.238 (2.149–2.387; 0.097) | 39.19 (39.16–39.19; 0.02) |

**10,000 matches**

| Configuration | Implementation | Warm matches/s | End-to-end peak RSS MB | End-to-end seconds | Warm peak RSS MB |
|---|---|---:|---:|---:|---:|
| default | blood | 1091.7 (917.1–1102.1; 86.4) | 36.72 (36.70–39.08; 1.06) | 9.237 (9.148–10.295; 0.482) | 39.14 (38.16–39.17; 0.53) |
| default | dotnet | 591.3 (556.1–591.5; 15.7) | 147.54 (147.18–155.52; 3.63) | 19.652 (19.064–21.646; 1.067) | 141.49 (140.21–144.06; 1.46) |
| default | aot | 453.9 (364.2–466.6; 42.6) | 104.37 (102.71–105.04; 0.92) | 24.995 (21.504–27.623; 2.706) | 103.97 (102.69–109.84; 2.79) |
| sensitivity | blood | 1089.2 (865.5–1105.3; 116.1) | 36.72 (36.68–39.17; 1.11) | 9.240 (9.162–9.734; 0.251) | 36.72 (36.70–39.26; 1.37) |
| sensitivity | dotnet | 550.5 (522.0–583.2; 23.4) | 93.45 (93.31–94.11; 0.34) | 20.580 (18.357–21.091; 1.080) | 85.39 (84.84–85.62; 0.29) |
| sensitivity | aot | 458.4 (457.2–463.8; 2.7) | 40.08 (40.06–40.08; 0.01) | 21.943 (21.710–26.469; 2.159) | 40.80 (40.78–40.80; 0.01) |

Blood / best C# across both configurations: warm throughput at 100, 1,000, 10,000 is **1.90 / 1.92 / 1.85** default and **1.87 / 1.93 / 1.84** sensitivity; end-to-end peak RSS is **0.38 / 0.62 / 0.92** in both. Throughput meets the bar at every size; memory is mixed (met at 100 and 1,000, missed at 10,000). So Blood clears the throughput number against the C# converter as it exists today. Whether that converter is the best comparable C# baseline is not established, so **the owner's bar is not yet shown to be met**.

Two reasons. The first was noted before timing: the C# batch path decodes each file to UTF-16 and `JsonDocument.Parse` re-encodes it. The second is an observation from reading the code, added after timing: `Converter.cs` builds a dictionary tree, sorts its keys, writes it as text, and then parses and sorts it again to canonicalize it. Blood also re-parses its output to canonicalize it, but writes the first text directly, without the tree or the first sort. The effect of neither was measured. Only one alternative C# GC configuration was tried. At 10,000, AOT median RSS falls from 104.37 MB default to 40.08 MB with sensitivity GC settings, so the memory result at that size depends on how C# is configured. Against the best C# median, Blood saves about 23, 14 and 3 MB at the three sizes.

Warm ranges do not overlap across configurations: lowest Blood versus highest C# is 1,084.1 vs 610.7 matches/s at 100, 1,085.9 vs 596.2 at 1,000, and 865.5 vs 591.5 at 10,000. This is an observed sample range, not a guarantee. Spreads can be wide: at 10,000 default JIT cold time ranges 32.14–128.38 ms (median 48.91); sensitivity JIT ranges 32.04–126.01 ms (median 47.86). The recorded start/end 1-, 5-, and 15-minute load averages were respectively 4.39/3.87/3.46 → 3.50/3.62/3.41, 3.50/3.62/3.41 → 5.48/3.94/3.56, 5.48/3.94/3.56 → 2.86/2.98/3.28, and 2.86/2.98/3.28 → 1.89/2.94/3.28.

Cold start median time / peak RSS ranges across the four runs and sizes: Blood 2.79–10.41 ms / 2.23 MB; JIT 32.13–48.91 ms / 45.69–45.76 MB; AOT 4.45–18.90 ms / 6.59–6.62 MB. Binary sizes: Blood 665,538 bytes, JIT publish directory excluding PDBs 186,546 bytes, AOT executable 2,131,472 bytes. JIT requires the .NET 10 runtime; AOT is self-contained.

**Equivalence.** The runner required identical synthetic hashes and conversion conformance in all four runs. `RoundReplayCli/conformance.py` passed for JIT and AOT, `tools/round-replay-blood/test.sh` passed, and `tools/round-replay-bench/test_bench.py` passed six tests. [Equivalence script](0002-evidence/equivalence.py) and [output](0002-evidence/equivalence.txt): committed real match fixtures produced identical batch output on all three: 162 rounds from `Matches_*` (37 + 104 + 21) and 107 from `Recorded/matches_*` (18 + 26 + 13 + 21 + 8 + 21), 269 in all. The Deathmatch fixtures are rejected by all three because the format requires Red and Blue teams, and the `matches_v4_*` recordings because the format reads v3 input; other non-match JSON is rejected the same way. The commands and pass output for conformance, the Blood tests, the runner tests and the build hashes are in [checks.txt](0002-evidence/checks.txt). Three contract-silent inputs differ: an unpaired surrogate escape in a read field gives different error codes; an unpaired surrogate in an unread field and a leading byte order mark are accepted by C# and rejected by Blood. These are documented in the [Blood README](../../tools/round-replay-blood/README.md); no committed fixture shows them. Error exit codes differ too (Blood 10–15, C# 1). The [format](../round-replay-format.md) does not say how a converter must treat a byte order mark or an unpaired surrogate in its input (its no-BOM rule is for canonical output), so these are not counted as failures of an agreed case. The equivalence script was run on scratch builds and again on the builds the 10k sensitivity run timed (`tools/bin/rr-sens-10k/build`), with the same output. The analyze commands take different inputs and were not compared here; `ValorantAppTests` `RoundReplayAnalysisTests` covers shared cases.

To rebuild the measured layout for the equivalence script on this host, from the repository root (use an existing temporary directory for the second argument):

```sh
mkdir -p tools/bin/rr-equivalence/build
(cd tools/round-replay-blood && blood build round_replay.main --release -o ../../tools/bin/rr-equivalence/build/blood)
dotnet publish RoundReplayCli -c Release -r osx-arm64 -o tools/bin/rr-equivalence/build/jit --self-contained false
dotnet publish RoundReplayCli -c Release -r osx-arm64 -o tools/bin/rr-equivalence/build/aot -p:PublishAot=true
python3 -I docs/adr/0002-evidence/equivalence.py tools/bin/rr-equivalence/build <existing-tmp-dir>
```

**Maintenance and reproducibility.** `wc -l` counts 1,001 lines of non-test Blood and 179 test lines, versus 525 lines in `RoundReplayCli` .cs files; its project also links `RoundRules.cs`, `ModesEnum.cs`, `MatchRoundsJson.cs`, `MatchPlayerJson.cs`, and `RoundReplayContract.cs` (595 more lines, mostly shared with the bot or its tests). The counts are not like for like: Blood's total includes its own validator and `report` command. Blood is outside `ValorantApp.sln`, CI does not build or test it, and it duplicates analysis rules reused from the bot by C#. Blood 0.0.28 is pre-1.0 and pinned in `package.blood`; only this version was tested, so upgrades have no evidence either way. Blood release builds on this Mac with the output named `blood`, including one with `BLOOD_OBJ_CACHE=0` and all four measured builds, had SHA-256 `c8ee6dfe0aa0f48cdd30c5fad5f8b7122e7dee82c947b96b33923ebb2edcfddc`. A different output file name gives a different hash, so compare hashes only for the same name. C# reproducibility was not rechecked here; the [CLI README](../../RoundReplayCli/README.md) records identical hashes on linux/amd64.

Both converters are offline tools, outside the bot's production path. Converting 100 matches took under a second in every implementation in these trials; the group has about 30 players and no demonstrated CPU shortage. Benefits at greater scale are hypothetical.

Not run: native Linux x86-64 or NAS, CPU- or memory-constrained trials, browser or WebAssembly for either language (the local viewer is JavaScript), stress sizes 100,000 and 1,000,000, and other compiler versions. Revisit after a constrained or NAS trial, removal of the C# UTF-16 decode, a Blood toolchain change, a .NET major upgrade, a real production need such as bot or web replay serving, or a browser trial. The evidence folder is a fixed snapshot and does not grow; later trials get a new record.

## Owner's choice

Server: pending

Browser: pending (no evidence yet)

For each, the owner will choose to proceed, revise or stop.
