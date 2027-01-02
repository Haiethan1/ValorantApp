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

Results and raw references will be added in a later commit. Report overhead, run-to-run variability, maintenance, compiler stability and reproducibility alongside speed and memory, and explain trade-offs and any unrun trial. Revisit after constrained trials or material compiler changes.

## Owner's choice

Server: pending

Browser: pending

For each, the owner will choose to proceed, revise or stop.
