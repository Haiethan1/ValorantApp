# Round replay comparison

From the repository root, run a small comparison:

```sh
python3 -I tools/round-replay-bench/bench.py
```

Requires Python 3.9+, Blood 0.0.28, .NET 10 SDK, and a native toolchain for Native AOT. The runner builds each CLI for the host. Use `--skip-build` to reuse builds; `--impl name='command ...'` replaces a binary. `--sizes 100,1000,10000` runs larger datasets. `--sizes 100000,1000000 --stress --estimate` prints sample-based disk and time estimates; omit `--estimate` to run after checking free disk. Ratios are the `dotnet` median divided by the implementation's median, so above 1 means faster than .NET. Ratios are the `dotnet` median divided by the implementation's median, so above 1 means faster than .NET. Allow substantial time and disk space for stress runs.

Cold measures a fresh process on one round after a discarded launch; it does not flush the disk cache. Warm measures internal pass times after warmups (`--warmups`, default 6: the .NET JIT was still speeding up until about the fifth pass over 100 matches) in a fresh process. End-to-end measures a fresh process over the whole dataset, including output. For warm runs, the stored `elapsed_ns`, `cpu_ns` and peak memory cover the whole process (startup and every pass), while `score_ns` is one pass, so do not compare them directly. Generation and hashing are outside timed intervals. Implementations run sequentially in rotated order; conformance and identical outputs are required before speed ratios are reported. Results are local and are not run in CI. No container image is built, so image sizes are unavailable. `latest.json` retains the last successful result and `latest-failed.json` records the last failure; temporary files older than 24 hours are removed on startup.

`--timeout` defaults to 3600 seconds per process. A warm process includes every warmup and measured pass (nine by default). Before generating comparison datasets, the runner refuses to proceed if the sample-based estimate for a warm process exceeds the timeout. `--estimate` reports the longest process estimate for each size and the configured timeout without checking space for the full dataset. For a stress run, set `--timeout` above the largest estimate and allow headroom for differences between implementations.

Run the runner tests without either compiler: `python3 -I tools/round-replay-bench/test_bench.py`.
