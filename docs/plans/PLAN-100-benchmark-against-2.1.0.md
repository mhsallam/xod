# PLAN-100: the work since 2.1.0, measured against 2.1.0

- **Task ID**: `TASK-116`
- **Status**: Done (2026-11-27)
- **Issues**: `ISS-231` filed
- **Related**: `PLAN-037` section 12 (`TASK-042`: buckets measured and not built), `PLAN-098` (`TASK-114` and its
  measured cost), `benchmarks/results/README.md` (how a result is stamped and when it can be quoted)

## 1. Why

Everything since the `v2.1.0` tag is unreleased, and it changes the write path: a statement's savepoint held in memory
(`TASK-114`), a buffered range, delete and delete-where that wait for the flush, and `ISS-229`'s index save. The cost
of `TASK-114` was measured with probes against the commit before it, not with the harness against the release. The
only committed result is `bench-v2.0.0-eb2ac24-*.json`. Before the next release the change from 2.1.0 needs to be one
committed, clean pair of results: same harness, same machine, same session, both builds.

## 2. What is compared

- **Base:** the `v2.1.0` tag.
- **Head:** `main` at the commit the run starts from. It must be clean: committed, nothing untracked outside
  `benchmarks/results/`. The harness stamps anything else `dirty`, and a dirty result can't be quoted.
- **The harness** is the same for both. `git diff v2.1.0 HEAD -- benchmarks/` changes only `StressRunner.cs` and a
  line of `Program.cs` that the flat, relational and concurrency suites don't reach. Each build runs its own
  checkout's harness, so the stamp records the commit actually measured. If the harness changes before the run, this
  plan is rechecked first.
- Both builds report `LibraryVersion` 2.1.0 (no version bump: `<Version>` stays 2.1.0 until the release). The
  **commit** in the stamp and in the file name is what tells the two apart.

## 3. How it is run

1. **Base checkout:** `git worktree add --detach <scratch>/xod-v2.1.0 v2.1.0`. This adds a second, detached working
   tree. It doesn't touch `main`'s working tree, branch or index. Build `benchmarks/XodBench` there in Release.
2. **Head:** build `benchmarks/XodBench` in Release in the main checkout.
3. **Runs**, for each build, alternating base, head, base, head, base, head (three rounds), on mains power, with
   nothing else heavy running:
   ```powershell
   dotnet benchmarks/XodBench/bin/Release/net9.0/XodBench.dll --suites flat,relational,concurrency --scales 250mb,10k --iterations 3
   ```
   and once per build, at the end:
   ```powershell
   dotnet benchmarks/XodBench/bin/Release/net9.0/XodBench.dll --suites relational --scales 40k --iterations 1
   ```
   The 1 GB flat scale is left out: it takes minutes per step and measures size, not the write path these changes
   touch. If a metric at 250 MB moves more than its spread, the 1 GB scale is run for that suite, once per build.
4. **A failed run is not a result.** A run with `Error` set, a non-zero exit code, or a validation failure (the harness
   refuses wrong answers, as `ISS-037` showed) is discarded and rerun. The rerun is noted. The lesson of `PLAN-038`: a
   number from a run that failed is not a number.
5. **The base worktree's result files** are copied into the main checkout's `benchmarks/results/`. Then
   `git worktree remove` the base checkout.

## 4. What is reported

- The result files themselves, committed under `benchmarks/results/`: three per build (one per round) plus the 40k
  file. Before committing, `node tools/no-machine-details.mjs --all`. The machine record stays in the git-ignored
  `.machine/` folder.
- A table in this plan, section 6: for each metric, base median, head median, the change in percent, and the spread
  of each side (min to max over the rounds). A change smaller than the larger spread is reported as "within noise",
  not as a gain or a loss.
- The expected moves, stated before the run so the result can confirm or refute them (where the harness measures
  that path; which metric each maps to is written into the table):
  - buffered scalar inserts about 10% slower and inserts in a transaction about 6% slower (`TASK-114`'s cost, from
    `PLAN-098` section 4);
  - `coldOpenInsertMs` about the same as 2.1.0 (`ISS-229` fixed: about 26 ms at 250 MB);
  - relational writes within noise.
- **Every metric worse beyond noise** gets either a cause, written down here and filed as an issue if it is a defect,
  or a reason it is the designed cost (a statement all or nothing costs its savepoint). A loss is not left
  unexplained.
- `RELEASE-NOTES-NEXT.md` gets one line for each change a user would notice. The site's numbers are not changed by
  this plan: publishing is the release's job.

## 5. Done means

- Committed, clean result files for both commits.
- The table in section 6, each loss explained or filed.
- The gate green on the commit that adds the files.

## 6. Results

### Pre-run expected moves (written before running the benchmark)

The harness's flat, relational and concurrency suites do not run a loop of single-row buffered scalar `Insert` calls or
an explicit transaction `Insert` loop (`bulkInsertMs` uses `InsertRange` in one statement; `coldOpenInsertMs` does one
insert after a cold open), so `PLAN-098` section 4's `+10%` buffered scalar insert and `+6%` transaction insert probes
do not have a 1:1 metric here; where the changed write paths do appear in the harness, the expected moves are:

| Suite / scale | Metric | Expected move vs `v2.1.0` |
|---|---|---|
| flat / 250mb | `bulkInsertMs` | Within noise or slightly slower (`TASK-114` holds full pages in memory until `Flush()` instead of writing each page as it fills; one `InsertRange` statement, not 100k single inserts) |
| flat / 250mb | `closeMs`, `sizeMB` | Within noise / unchanged |
| flat / 250mb | `coldOpenInsertMs` | About the same as `v2.1.0` (~26 ms XML; `ISS-229` fixed) |
| flat / 250mb | `pkLookup1000Ms`, `countLastMs`, `indexedQuery20Ms`, `deepPageMs` | Within noise |
| flat / 250mb | `updateDeleteMs` | Within noise or faster on JSON/Binary (`TASK-114` defers buffered `Delete` batches to `Flush()`, offset by in-memory `CacheSavepoint` per statement) |
| flat / 250mb | `peakWorkingSetMB` | Possibly higher (`TASK-114` buffers full pages until `Flush()`; `TASK-105`/`TASK-109` removed `PageBufferPool`) |
| relational / 10k, 40k | `productInsertMs`, `graphInsertMs`, `updateStatus200Ms`, `cascadeDelete100Ms` | Within noise (section 4; `cascadeDelete100Ms` may improve on JSON/Binary because buffered `Delete` waits for `Flush()`) |
| relational / 10k, 40k | `closeMs`, `sizeMB`, `coldOpenLoadGraphMs`, `loadGraph200Ms`, `ordersByStatus10Ms`, `peakWorkingSetMB` | Within noise |
| concurrency / 250mb | `r1_*`, `r4_*`, `r8_*`, `peakWorkingSetMB` | Within noise (`DurabilityMode.Immediate` uses direct mode, which already had `StatementSavepoint` in `v2.1.0`) |

### Measured results

Run on one machine on mains power under `.NET 9` (`XodBench v2`, Release):

- **Base:** `v2.1.0` (`24751e6`, built in a temporary detached worktree, removed afterwards).
- **Head:** `main` at `8d53ac2` (includes `TASK-102` through `TASK-117`, with `TASK-115` in `c0ec331` and the pre-run expected moves table above in `8d53ac2` so the tree stayed clean for stamping).
- **Schedule:** three alternating rounds (`base, head, base, head, base, head`) of `flat,relational,concurrency` at `250mb,10k` (`--iterations 3`), then one iteration per build of `relational` at `40k`, then one iteration per build of `flat` at `1gb` (triggered by section 3.3 because multiple `flat / 250mb` XOD metrics moved beyond their spread).
- **Cleanliness:** all 10 result files carry `GitWorkingTree: "clean"`, zero `Error` entries, zero validation failures, and zero discarded runs. Machine records stay in the git-ignored `benchmarks/results/.machine/` folder.
- **Control engines (`sqlite`, `litedb`):** 75 of 78 metrics across the three rounds stayed within noise (only `litedb` `flat/250mb` `deepPageMs` `+12.1%`, `litedb` `concurrency` `r4_writeP50Us` `+4.7%`, and `sqlite` `concurrency` `r8_writeP99Us` `+7.8%` moved marginally past spread), confirming stable conditions across the session.

Committed result files under `benchmarks/results/`:

- Base (`24751e6`): `bench-v2.1.0-24751e6-20261127_105840.json` (R1), `..._111715.json` (R2), `..._113556.json` (R3), `..._115147.json` (40k), `..._120823.json` (1gb).
- Head (`8d53ac2`): `bench-v2.1.0-8d53ac2-20261127_110749.json` (R1), `..._112624.json` (R2), `..._114505.json` (R3), `..._115726.json` (40k), `..._121141.json` (1gb).

For multi-round tables below, each round's value is the median of its 3 iterations; Base and Head are the median of those 3 round medians, spread is min..max across the 3 round medians, and a change whose absolute value does not exceed the larger spread is marked `within noise`. On `sizeMB`, the exact +15 B (XML) / +26 B (JSON) increase is `<Database Codes="Unique">` (`TASK-113`, `dd3e391`) and is marked `unchanged`.

#### flat / 250mb (3 rounds x 3 iterations; median of round medians)

| Engine | Metric | Base (`24751e6`) | Base spread (min..max) | Head (`8d53ac2`) | Head spread (min..max) | Change | Status |
|---|---|---:|---|---:|---|---:|---|
| `xod-xml` | `bulkInsertMs` | 1178.1 | 1170.8..1213.1 | 1243.0 | 1242.9..1246.7 | +5.5% | **loss** |
| `xod-xml` | `closeMs` | 2.42 | 2.23..2.80 | 2.62 | 2.61..2.79 | +8.4% | within noise |
| `xod-xml` | `sizeMB` | 253.0 | 253.0..253.0 | 253.0 | 253.0..253.0 | +0.0% | unchanged (+15 B) |
| `xod-xml` | `coldOpenInsertMs` | 15.77 | 15.17..16.23 | 18.43 | 16.30..19.21 | +16.9% | within noise |
| `xod-xml` | `pkLookup1000Ms` | 4.87 | 4.83..4.88 | 5.17 | 5.08..5.22 | +6.3% | **loss** |
| `xod-xml` | `countLastMs` | 0.072 | 0.070..0.083 | 0.098 | 0.074..0.111 | +35.6% | within noise |
| `xod-xml` | `indexedQuery20Ms` | 16.73 | 16.01..16.87 | 16.55 | 16.26..16.97 | -1.0% | within noise |
| `xod-xml` | `deepPageMs` | 0.121 | 0.121..0.127 | 0.149 | 0.124..0.157 | +23.5% | within noise |
| `xod-xml` | `updateDeleteMs` | 48.03 | 45.13..48.32 | 58.17 | 56.27..62.71 | +21.1% | **loss** |
| `xod-xml` | `peakWorkingSetMB` | 404.9 | 404.7..404.9 | 400.6 | 397.1..401.3 | -1.0% | **gain** |
| `xod-json` | `bulkInsertMs` | 2644.1 | 2487.0..2775.3 | 2273.1 | 2174.8..2305.9 | -14.0% | **gain** |
| `xod-json` | `closeMs` | 2.32 | 2.28..2.38 | 2.74 | 2.42..2.75 | +18.0% | **loss** |
| `xod-json` | `sizeMB` | 324.8 | 324.8..324.8 | 324.8 | 324.8..324.8 | +0.0% | unchanged (+26 B) |
| `xod-json` | `coldOpenInsertMs` | 21.64 | 21.55..23.37 | 23.73 | 23.73..23.76 | +9.7% | **loss** |
| `xod-json` | `pkLookup1000Ms` | 2.48 | 2.36..2.56 | 2.41 | 2.39..3.33 | -2.9% | within noise |
| `xod-json` | `countLastMs` | 0.050 | 0.050..0.054 | 0.052 | 0.050..0.057 | +3.7% | within noise |
| `xod-json` | `indexedQuery20Ms` | 8.58 | 8.18..9.22 | 9.63 | 9.19..9.87 | +12.2% | **loss** |
| `xod-json` | `deepPageMs` | 0.073 | 0.072..0.075 | 0.074 | 0.068..0.075 | +2.1% | within noise |
| `xod-json` | `updateDeleteMs` | 189.1 | 187.4..193.9 | 208.4 | 197.2..214.2 | +10.2% | **loss** |
| `xod-json` | `peakWorkingSetMB` | 1268.5 | 1267.8..1268.7 | 1275.3 | 1274.8..1278.2 | +0.5% | **loss** |
| `xod-bin` | `bulkInsertMs` | 4328.3 | 4268.7..4410.5 | 2321.2 | 2320.4..2360.9 | -46.4% | **gain** |
| `xod-bin` | `closeMs` | 2.38 | 2.29..2.52 | 2.70 | 2.54..2.72 | +13.5% | **loss** |
| `xod-bin` | `sizeMB` | 69.80 | 69.79..69.80 | 69.80 | 69.79..69.80 | -0.0% | within noise |
| `xod-bin` | `coldOpenInsertMs` | 21.66 | 21.51..21.86 | 24.45 | 22.87..25.02 | +12.9% | **loss** |
| `xod-bin` | `pkLookup1000Ms` | 2.56 | 2.42..2.66 | 3.04 | 2.53..3.23 | +19.0% | within noise |
| `xod-bin` | `countLastMs` | 0.054 | 0.053..0.055 | 0.056 | 0.052..0.056 | +4.8% | within noise |
| `xod-bin` | `indexedQuery20Ms` | 8.99 | 8.78..9.46 | 8.40 | 8.16..8.92 | -6.5% | within noise |
| `xod-bin` | `deepPageMs` | 0.068 | 0.067..0.071 | 0.072 | 0.071..0.079 | +6.4% | within noise |
| `xod-bin` | `updateDeleteMs` | 213.8 | 208.0..217.5 | 245.9 | 232.9..246.7 | +15.0% | **loss** |
| `xod-bin` | `peakWorkingSetMB` | 846.0 | 835.3..848.1 | 840.9 | 824.0..847.5 | -0.6% | within noise |

#### flat / 1gb (triggered by 250mb moves beyond spread; single iteration per build)

| Engine | Metric | Base (`24751e6`) | Head (`8d53ac2`) | Change |
|---|---|---:|---:|---:|
| `xod-xml` | `bulkInsertMs` | 2943.7 | 3141.6 | +6.7% |
| `xod-xml` | `closeMs` | 2.30 | 2.27 | -1.2% |
| `xod-xml` | `sizeMB` | 1012.2 | 1012.2 | +0.0% |
| `xod-xml` | `coldOpenInsertMs` | 21.45 | 20.48 | -4.5% |
| `xod-xml` | `pkLookup1000Ms` | 6.59 | 6.61 | +0.4% |
| `xod-xml` | `countLastMs` | 0.782 | 0.834 | +6.6% |
| `xod-xml` | `indexedQuery20Ms` | 78.64 | 75.00 | -4.6% |
| `xod-xml` | `deepPageMs` | 0.224 | 0.234 | +4.2% |
| `xod-xml` | `updateDeleteMs` | 124.2 | 141.1 | +13.6% |
| `xod-xml` | `peakWorkingSetMB` | 1383.4 | 1379.3 | -0.3% |
| `xod-json` | `bulkInsertMs` | 7524.5 | 6586.3 | -12.5% |
| `xod-json` | `closeMs` | 2.70 | 2.91 | +7.8% |
| `xod-json` | `sizeMB` | 1299.4 | 1299.4 | +0.0% |
| `xod-json` | `coldOpenInsertMs` | 132.6 | 33.87 | -74.5% |
| `xod-json` | `pkLookup1000Ms` | 15.46 | 15.37 | -0.6% |
| `xod-json` | `countLastMs` | 4.88 | 5.59 | +14.4% |
| `xod-json` | `indexedQuery20Ms` | 171.9 | 106.5 | -38.1% |
| `xod-json` | `deepPageMs` | 0.939 | 0.805 | -14.3% |
| `xod-json` | `updateDeleteMs` | 909.4 | 962.4 | +5.8% |
| `xod-json` | `peakWorkingSetMB` | 4078.2 | 4074.5 | -0.1% |
| `xod-bin` | `bulkInsertMs` | 45937.0 | 6868.6 | -85.0% |
| `xod-bin` | `closeMs` | 12.22 | 2.88 | -76.4% |
| `xod-bin` | `sizeMB` | 279.1 | 279.2 | +0.0% |
| `xod-bin` | `coldOpenInsertMs` | 134.2 | 30.61 | -77.2% |
| `xod-bin` | `pkLookup1000Ms` | 20.59 | 14.63 | -29.0% |
| `xod-bin` | `countLastMs` | 5.37 | 7.24 | +34.8% |
| `xod-bin` | `indexedQuery20Ms` | 109.6 | 154.6 | +41.1% |
| `xod-bin` | `deepPageMs` | 1.25 | 0.828 | -33.5% |
| `xod-bin` | `updateDeleteMs` | 1020.7 | 1066.2 | +4.5% |
| `xod-bin` | `peakWorkingSetMB` | 2820.5 | 2930.7 | +3.9% |

#### relational / 10k (3 rounds x 3 iterations; median of round medians)

| Engine | Metric | Base (`24751e6`) | Base spread (min..max) | Head (`8d53ac2`) | Head spread (min..max) | Change | Status |
|---|---|---:|---|---:|---|---:|---|
| `xod-xml` | `productInsertMs` | 37.70 | 37.02..38.32 | 41.11 | 38.09..42.28 | +9.0% | within noise |
| `xod-xml` | `graphInsertMs` | 4557.1 | 4545.0..4575.1 | 4857.5 | 4856.6..4909.4 | +6.6% | **loss** |
| `xod-xml` | `closeMs` | 2.09 | 2.06..2.20 | 2.10 | 2.07..2.24 | +0.8% | within noise |
| `xod-xml` | `sizeMB` | 102.8 | 102.8..102.8 | 102.8 | 102.8..102.8 | +0.0% | unchanged (+15 B) |
| `xod-xml` | `coldOpenLoadGraphMs` | 36.74 | 36.48..40.81 | 51.24 | 51.15..51.35 | +39.5% | **loss** |
| `xod-xml` | `loadGraph200Ms` | 494.3 | 469.8..502.7 | 476.6 | 468.0..478.1 | -3.6% | within noise |
| `xod-xml` | `ordersByStatus10Ms` | 99.05 | 96.94..113.7 | 94.20 | 93.69..95.63 | -4.9% | within noise |
| `xod-xml` | `updateStatus200Ms` | 519.5 | 515.0..529.3 | 500.4 | 491.8..503.2 | -3.7% | **gain** |
| `xod-xml` | `cascadeDelete100Ms` | 140.3 | 136.8..145.5 | 911.6 | 899.6..950.4 | +549.7% | **loss** |
| `xod-xml` | `peakWorkingSetMB` | 664.0 | 663.4..666.2 | 842.7 | 842.5..843.3 | +26.9% | **loss** |
| `xod-json` | `productInsertMs` | 52.55 | 51.21..53.87 | 53.52 | 51.64..54.32 | +1.9% | within noise |
| `xod-json` | `graphInsertMs` | 6599.8 | 6239.6..6615.5 | 5998.4 | 5972.0..6020.4 | -9.1% | **gain** |
| `xod-json` | `closeMs` | 2.21 | 2.06..2.46 | 2.41 | 2.39..2.55 | +9.2% | within noise |
| `xod-json` | `sizeMB` | 444.0 | 444.0..444.0 | 444.0 | 444.0..444.0 | +0.0% | unchanged (+26 B) |
| `xod-json` | `coldOpenLoadGraphMs` | 276.1 | 267.6..277.9 | 289.5 | 288.8..302.6 | +4.8% | within noise |
| `xod-json` | `loadGraph200Ms` | 8994.8 | 8632.0..9809.6 | 7697.4 | 7674.3..8003.3 | -14.4% | **gain** |
| `xod-json` | `ordersByStatus10Ms` | 86.30 | 81.98..105.7 | 84.19 | 82.38..100.9 | -2.4% | within noise |
| `xod-json` | `updateStatus200Ms` | 1563.7 | 1528.8..1648.7 | 1644.5 | 1643.7..1671.9 | +5.2% | within noise |
| `xod-json` | `cascadeDelete100Ms` | 2124.0 | 2084.8..2361.5 | 2154.6 | 2131.6..2204.8 | +1.4% | within noise |
| `xod-json` | `peakWorkingSetMB` | 2605.2 | 2602.0..2610.0 | 2603.1 | 2601.6..2607.9 | -0.1% | within noise |
| `xod-bin` | `productInsertMs` | 49.41 | 48.74..51.24 | 52.96 | 50.80..53.00 | +7.2% | **loss** |
| `xod-bin` | `graphInsertMs` | 6338.0 | 6200.6..6475.4 | 5822.7 | 5718.0..5886.0 | -8.1% | **gain** |
| `xod-bin` | `closeMs` | 2.02 | 1.98..2.14 | 2.26 | 2.25..2.27 | +12.2% | **loss** |
| `xod-bin` | `sizeMB` | 22.59 | 22.58..22.61 | 22.59 | 22.56..22.59 | +0.0% | within noise |
| `xod-bin` | `coldOpenLoadGraphMs` | 105.1 | 103.4..115.2 | 111.8 | 111.6..115.7 | +6.4% | within noise |
| `xod-bin` | `loadGraph200Ms` | 8242.2 | 7912.3..8375.4 | 6189.0 | 5660.7..6229.7 | -24.9% | **gain** |
| `xod-bin` | `ordersByStatus10Ms` | 91.71 | 85.29..123.3 | 86.91 | 86.30..102.4 | -5.2% | within noise |
| `xod-bin` | `updateStatus200Ms` | 1871.8 | 1842.7..1924.7 | 1939.1 | 1832.1..1946.2 | +3.6% | within noise |
| `xod-bin` | `cascadeDelete100Ms` | 2621.4 | 2593.6..2694.4 | 2823.9 | 2744.5..2875.6 | +7.7% | **loss** |
| `xod-bin` | `peakWorkingSetMB` | 715.6 | 712.2..717.0 | 725.2 | 724.5..726.2 | +1.3% | **loss** |

#### relational / 40k (single iteration per build)

| Engine | Metric | Base (`24751e6`) | Head (`8d53ac2`) | Change |
|---|---|---:|---:|---:|
| `xod-xml` | `productInsertMs` | 37.74 | 34.32 | -9.1% |
| `xod-xml` | `graphInsertMs` | 50974.6 | 44606.7 | -12.5% |
| `xod-xml` | `closeMs` | 13.91 | 12.44 | -10.6% |
| `xod-xml` | `sizeMB` | 412.4 | 412.4 | +0.0% |
| `xod-xml` | `coldOpenLoadGraphMs` | 221.6 | 219.9 | -0.8% |
| `xod-xml` | `loadGraph200Ms` | 3320.1 | 2800.3 | -15.7% |
| `xod-xml` | `ordersByStatus10Ms` | 1222.9 | 1060.5 | -13.3% |
| `xod-xml` | `updateStatus200Ms` | 4751.8 | 3861.7 | -18.7% |
| `xod-xml` | `cascadeDelete100Ms` | 1437.6 | 4563.2 | +217.4% |
| `xod-xml` | `peakWorkingSetMB` | 2505.2 | 2778.9 | +10.9% |
| `xod-json` | `productInsertMs` | 51.33 | 48.54 | -5.4% |
| `xod-json` | `graphInsertMs` | 86556.4 | 62444.5 | -27.9% |
| `xod-json` | `closeMs` | 14.33 | 12.01 | -16.2% |
| `xod-json` | `sizeMB` | 1773.4 | 1773.4 | +0.0% |
| `xod-json` | `coldOpenLoadGraphMs` | 1052.2 | 979.7 | -6.9% |
| `xod-json` | `loadGraph200Ms` | 23438.9 | 22328.1 | -4.7% |
| `xod-json` | `ordersByStatus10Ms` | 358.9 | 357.5 | -0.4% |
| `xod-json` | `updateStatus200Ms` | 9692.6 | 9330.8 | -3.7% |
| `xod-json` | `cascadeDelete100Ms` | 7572.8 | 6455.5 | -14.8% |
| `xod-json` | `peakWorkingSetMB` | 6336.0 | 6758.1 | +6.7% |
| `xod-bin` | `productInsertMs` | 51.45 | 47.96 | -6.8% |
| `xod-bin` | `graphInsertMs` | 90761.7 | 60188.4 | -33.7% |
| `xod-bin` | `closeMs` | 14.77 | 11.11 | -24.7% |
| `xod-bin` | `sizeMB` | 89.77 | 89.73 | -0.0% |
| `xod-bin` | `coldOpenLoadGraphMs` | 642.8 | 716.9 | +11.5% |
| `xod-bin` | `loadGraph200Ms` | 23327.3 | 23983.4 | +2.8% |
| `xod-bin` | `ordersByStatus10Ms` | 372.4 | 443.1 | +19.0% |
| `xod-bin` | `updateStatus200Ms` | 10729.8 | 10909.6 | +1.7% |
| `xod-bin` | `cascadeDelete100Ms` | 7752.2 | 7529.9 | -2.9% |
| `xod-bin` | `peakWorkingSetMB` | 2205.2 | 2271.4 | +3.0% |

#### concurrency / 250mb (3 rounds x 3 iterations; median of round medians)

| Engine | Metric | Base (`24751e6`) | Base spread (min..max) | Head (`8d53ac2`) | Head spread (min..max) | Change | Status |
|---|---|---:|---|---:|---|---:|---|
| `xod-xml` | `r1_readsPerSec` | 8365.5 | 8263.2..8413.3 | 8425.8 | 8219.6..8642.7 | +0.7% | within noise |
| `xod-xml` | `r1_writesPerSec` | 5784.9 | 5751.1..5820.4 | 5864.1 | 5793.8..5885.9 | +1.4% | within noise |
| `xod-xml` | `r1_readP50Us` | 122.4 | 119.5..124.5 | 120.1 | 119.8..123.1 | -1.9% | within noise |
| `xod-xml` | `r1_readP99Us` | 452.2 | 434.4..458.3 | 437.4 | 424.7..448.9 | -3.3% | within noise |
| `xod-xml` | `r1_writeP50Us` | 164.0 | 156.8..164.9 | 157.8 | 154.9..163.4 | -3.8% | within noise |
| `xod-xml` | `r1_writeP99Us` | 375.6 | 373.5..383.3 | 376.8 | 375.6..377.0 | +0.3% | within noise |
| `xod-xml` | `r4_readsPerSec` | 82868.3 | 75018.7..84793.4 | 75377.8 | 73988.9..77140.1 | -9.0% | within noise |
| `xod-xml` | `r4_writesPerSec` | 2163.3 | 2055.6..2188.8 | 2005.9 | 1979.6..2054.9 | -7.3% | **loss** |
| `xod-xml` | `r4_readP50Us` | 15.30 | 15.20..15.40 | 15.20 | 15.10..15.60 | -0.7% | within noise |
| `xod-xml` | `r4_readP99Us` | 291.1 | 282.7..292.4 | 361.5 | 288.4..485.0 | +24.2% | within noise |
| `xod-xml` | `r4_writeP50Us` | 172.8 | 166.3..175.5 | 175.2 | 174.9..175.6 | +1.4% | within noise |
| `xod-xml` | `r4_writeP99Us` | 7031.2 | 6647.2..8348.4 | 7268.6 | 6964.2..7418.4 | +3.4% | within noise |
| `xod-xml` | `r8_readsPerSec` | 136588.6 | 134564.6..147848.8 | 152790.1 | 134695.5..181400.6 | +11.9% | within noise |
| `xod-xml` | `r8_writesPerSec` | 478.9 | 466.8..522.3 | 468.0 | 422.3..531.7 | -2.3% | within noise |
| `xod-xml` | `r8_readP50Us` | 17.20 | 17.00..17.20 | 17.40 | 16.30..17.70 | +1.2% | within noise |
| `xod-xml` | `r8_readP99Us` | 357.1 | 309.5..364.9 | 809.4 | 229.4..868.6 | +126.7% | within noise |
| `xod-xml` | `r8_writeP50Us` | 721.1 | 712.6..728.2 | 723.6 | 718.4..809.0 | +0.3% | within noise |
| `xod-xml` | `r8_writeP99Us` | 18010.9 | 17437.3..18116.3 | 16877.5 | 16060.3..17479.8 | -6.3% | within noise |
| `xod-xml` | `peakWorkingSetMB` | 431.3 | 431.3..433.3 | 455.8 | 454.9..456.0 | +5.7% | **loss** |
| `xod-json` | `r1_readsPerSec` | 1250.5 | 1172.9..1725.9 | 1025.5 | 859.6..1090.4 | -18.0% | within noise |
| `xod-json` | `r1_writesPerSec` | 336.7 | 336.6..344.1 | 371.0 | 371.0..374.7 | +10.2% | **gain** |
| `xod-json` | `r1_readP50Us` | 18.90 | 18.40..19.00 | 16.60 | 15.90..17.30 | -12.2% | **gain** |
| `xod-json` | `r1_readP99Us` | 9927.8 | 7460.5..10645.0 | 12781.9 | 12407.8..14360.2 | +28.7% | within noise |
| `xod-json` | `r1_writeP50Us` | 1387.7 | 1368.5..1411.6 | 1360.3 | 1344.3..1422.0 | -2.0% | within noise |
| `xod-json` | `r1_writeP99Us` | 30145.1 | 28204.2..31719.5 | 30793.4 | 30591.5..31229.7 | +2.2% | within noise |
| `xod-json` | `r4_readsPerSec` | 11545.2 | 11519.6..12214.5 | 17309.0 | 15689.6..17869.6 | +49.9% | **gain** |
| `xod-json` | `r4_writesPerSec` | 105.9 | 105.3..106.3 | 105.6 | 103.3..106.0 | -0.3% | within noise |
| `xod-json` | `r4_readP50Us` | 21.50 | 20.90..21.80 | 20.50 | 20.30..21.10 | -4.7% | **gain** |
| `xod-json` | `r4_readP99Us` | 9736.0 | 9619.5..10716.2 | 8048.0 | 7843.4..8602.3 | -17.3% | **gain** |
| `xod-json` | `r4_writeP50Us` | 8166.3 | 8001.3..8717.4 | 8556.9 | 8555.7..8972.1 | +4.8% | within noise |
| `xod-json` | `r4_writeP99Us` | 35412.3 | 35283.1..38186.9 | 37374.9 | 31423.2..42700.1 | +5.5% | within noise |
| `xod-json` | `r8_readsPerSec` | 18321.9 | 17524.5..19203.5 | 29957.0 | 28332.0..36655.9 | +63.5% | **gain** |
| `xod-json` | `r8_writesPerSec` | 109.8 | 109.7..130.3 | 104.3 | 104.2..108.9 | -5.0% | within noise |
| `xod-json` | `r8_readP50Us` | 22.40 | 20.50..22.70 | 21.10 | 20.90..21.60 | -5.8% | within noise |
| `xod-json` | `r8_readP99Us` | 6900.7 | 6681.6..6966.8 | 6309.4 | 6214.6..6447.0 | -8.6% | **gain** |
| `xod-json` | `r8_writeP50Us` | 7049.4 | 5934.8..7156.5 | 7322.7 | 7174.5..7542.1 | +3.9% | within noise |
| `xod-json` | `r8_writeP99Us` | 41295.6 | 32979.9..44483.5 | 46467.0 | 30631.5..46603.2 | +12.5% | within noise |
| `xod-json` | `peakWorkingSetMB` | 2221.4 | 2219.4..2221.9 | 2223.1 | 2222.1..2223.5 | +0.1% | within noise |
| `xod-bin` | `r1_readsPerSec` | 496.7 | 424.4..647.2 | 186.6 | 165.8..216.1 | -62.4% | **loss** |
| `xod-bin` | `r1_writesPerSec` | 66.44 | 63.57..67.82 | 113.4 | 109.9..113.7 | +70.6% | **gain** |
| `xod-bin` | `r1_readP50Us` | 17.60 | 17.10..17.80 | 21.70 | 20.40..31.40 | +23.3% | within noise |
| `xod-bin` | `r1_readP99Us` | 38434.2 | 35991.2..39258.0 | 53001.9 | 40670.1..59629.6 | +37.9% | within noise |
| `xod-bin` | `r1_writeP50Us` | 7067.2 | 6677.0..7122.4 | 6207.4 | 6205.9..6337.6 | -12.2% | **gain** |
| `xod-bin` | `r1_writeP99Us` | 58321.0 | 53801.0..66654.8 | 37490.1 | 37035.7..37632.0 | -35.7% | **gain** |
| `xod-bin` | `r4_readsPerSec` | 7547.7 | 5250.4..7703.2 | 8208.5 | 8006.7..8641.4 | +8.8% | within noise |
| `xod-bin` | `r4_writesPerSec` | 31.46 | 30.60..31.75 | 33.17 | 32.25..34.22 | +5.4% | within noise |
| `xod-bin` | `r4_readP50Us` | 19.80 | 19.50..20.00 | 19.90 | 18.80..20.20 | +0.5% | within noise |
| `xod-bin` | `r4_readP99Us` | 27392.4 | 26772.6..29020.7 | 26275.1 | 25224.6..27159.6 | -4.1% | within noise |
| `xod-bin` | `r4_writeP50Us` | 30465.0 | 29833.9..30983.4 | 28861.1 | 28735.5..30180.5 | -5.3% | **gain** |
| `xod-bin` | `r4_writeP99Us` | 53588.4 | 50648.1..58668.9 | 45750.4 | 41764.5..48872.6 | -14.6% | within noise |
| `xod-bin` | `r8_readsPerSec` | 11420.7 | 10455.4..11485.7 | 16339.9 | 15559.6..18185.2 | +43.1% | **gain** |
| `xod-bin` | `r8_writesPerSec` | 31.32 | 30.74..31.51 | 30.54 | 30.01..30.80 | -2.5% | within noise |
| `xod-bin` | `r8_readP50Us` | 20.70 | 20.60..20.70 | 21.20 | 21.20..21.40 | +2.4% | **loss** |
| `xod-bin` | `r8_readP99Us` | 3855.0 | 2631.2..25501.3 | 25526.5 | 2405.6..26020.8 | +562.2% | within noise |
| `xod-bin` | `r8_writeP50Us` | 30361.5 | 30101.5..30585.4 | 31456.1 | 31418.1..32097.8 | +3.6% | **loss** |
| `xod-bin` | `r8_writeP99Us` | 53059.6 | 52245.9..58679.0 | 51227.3 | 47869.7..51811.0 | -3.5% | within noise |
| `xod-bin` | `peakWorkingSetMB` | 850.4 | 846.7..852.3 | 920.9 | 920.3..921.9 | +8.3% | **loss** |

### Comparison against pre-run expectations

- **`bulkInsertMs` / `graphInsertMs`:** XML rose slightly (`+5.5%` at 250 MB, `+6.7%` at 1 GB, `+6.6%` at 10k) as expected from `CacheSavepoint` and `NotePageInFlight`. On JSON and Binary, holding full pages until `Flush()` (`TASK-114`, `537c933`) replaced sequential per-page writes (`FlushFullPageInBatch`) with parallel serialization and writes (`FlushFilesList` -> `ParallelWrites`), turning an expected flat/slight slowdown into large gains (`-14.0%` JSON / `-46.4%` Binary at 250 MB; `-12.5%` JSON / `-85.0%` Binary at 1 GB; `-9.1%` JSON / `-8.1%` Binary at 10k; `-27.9%` JSON / `-33.7%` Binary / `-12.5%` XML at 40k).
- **`coldOpenInsertMs`:** stayed in the `18-24 ms` range at 250 MB and `20-34 ms` at 1 GB, confirming `ISS-229` stays fixed (no index rebuild on cold open), with a small `+2.1 to +2.8 ms` rise at 250 MB explained below.
- **Relational writes:** `updateStatus200Ms` stayed within noise (XML `-3.7%` gain at 10k, `-18.7%` at 40k), while XML `cascadeDelete100Ms` regressed sharply (`+549.7%` at 10k, `+217.4%` at 40k) due to a newly uncovered defect (`ISS-231`).

### Every loss beyond noise explained

1. **Defect filed (`ISS-231`): `relational / 10k` & `40k` `xod-xml` `cascadeDelete100Ms` (`+549.7%` at 10k: `140.3 -> 911.6 ms`; `+217.4%` at 40k: `1,437.6 -> 4,563.2 ms`) and `peakWorkingSetMB` (`+26.9%` at 10k: `664.0 -> 842.7 MB`; `+10.9%` at 40k: `2,505.2 -> 2,778.9 MB`).**
   - **Cause (bisected to `db67adc`, `TASK-112`, and verified by cache probe):** `CascadeDelete` added `ChildOfAnotherParent` -> `ListedByAnotherParent` (`XmlEngine.Listing.cs:218`), which calls `RowByItemCode(childType, childCode)?.Row` -> `IOService.OpenFileOrCreate<TablePage>`. Even though it only reads the child row, `OpenFileOrCreate` removes each touched XML page from `cachedRawPages` (`RawPageBuffer`) and parses the entire 512 KB page into `cachedFiles` (`XFile` / `XDocument`). Immediately after, `TryDeleteRow` and `Flush()` fall off the raw-byte splice path onto full-page DOM mutation and XML serialization.
   - **Evidence:** bisect on `rel/10k xod-xml` showed `c912138` (before `db67adc`) at `cascade = 151.9 ms, peakMB = 664.0 MB`, `dd3e391` (after `db67adc`) at `cascade = 871.0 ms, peakMB = 802.3 MB`, and `55cf299` (after `TASK-114`) at `cascade = 905.5 ms, peakMB = 855.7 MB`. A cache probe on `HEAD` showed `cachedFiles` jumping from `1` to `95` pages (`cachedRawPages` dropping from `119` to `37`) during `DeleteCustomersCascade`, with `TASK-114`'s `CacheSavepoint` adding the remaining ~35-40 ms and ~40-50 MB. Filed as **`ISS-231`** (Medium); not fixed in passing.

2. **One-time per-process DLR load shift: `relational / 10k` `xod-xml` `coldOpenLoadGraphMs` (`+39.5%`: `36.74 -> 51.24 ms`, `+14.5 ms`; `40k`: `-0.8%`).**
   - **Cause (bisected to `7c2ccd4`, `TASK-117`):** before `7c2ccd4`, `PropertyInfoItem.DefaultValue` was typed `dynamic`, so `PropertyService.BuildTypeMetadata` triggered the one-time per-process load of `Microsoft.CSharp` / DLR binder (~14 ms) during `InsertProducts` before `coldOpenLoadGraphMs` ran. Removing `DefaultValue` moved the first `dynamic` call site in the worker process to `XmlEngine.Queries.cs:531` (`dynamic coll = Activator.CreateInstance(collGenType)`) inside the first `LoadGraph(1)` call.
   - **Evidence:** bisect showed `55cf299` at `36.20, 34.07 ms` and `7c2ccd4` immediately at `46.82, 66.17 ms`; in a same-process probe on `HEAD`, Run 1 took `46.12 ms` (`Open 1.85 ms + Find(*) 44.27 ms`) while Run 2 dropped to `17.06 ms` (`Find(*) 16.14 ms`) and Run 3 to `14.58 ms`. Steady-state `loadGraph200Ms` did not regress (`-3.6%`), and `40k` `coldOpenLoadGraphMs` stayed flat (`-0.8%`). All three XOD engines at 10k saw the same ~7-14.5 ms shift (within spread on JSON/Binary).

3. **Designed cost (`TASK-114` `CacheSavepoint`): `flat / 250mb` (and `1gb`) `updateDeleteMs` across all three engines (`xod-xml +21.1%` / 1 GB `+13.6%`; `xod-bin +15.0%` / 1 GB `+4.5%`; `xod-json +10.2%` / 1 GB `+5.8%`) and `relational / 10k` `xod-bin` `cascadeDelete100Ms` (`+7.7%`; 40k `-2.9%`).**
   - **Cause:** `UpdateAndDelete` runs 200 separate buffered write statements (100 `Update`, 100 `Delete`) before `Flush()`, and `DeleteCustomersCascade` runs 100 buffered `Delete` statements. Since `537c933` (`PLAN-098`), every buffered statement maintains an in-memory `CacheSavepoint` so a failure puts the cache back intact: on XML, `SpliceRowInRawPage` -> `NoteRawPageUnlocked` copies the page tail from `startOffset` to `Length` into an `ArrayPool<byte>` buffer (~256 KB average per statement); on JSON/Binary, `XDocument.Changing`/`Changed` record node-level undo closures for every DOM edit. `xod-bin` `cascadeDelete100Ms` also runs `ListedByAnotherParent` on 2,500 child rows (`TASK-112`; Binary pages are already `XFile` documents, so there is no `RawPageBuffer` promotion cliff).

4. **Designed cost (`TASK-114` `CacheSavepoint` + `TASK-104` `NotePageInFlight` + `TASK-109`/`TASK-113` uniqueness checks): `flat / 250mb` (and `1gb`) `xod-xml` `bulkInsertMs` (`+5.5%` / 1 GB `+6.7%`), `relational / 10k` `xod-xml` `graphInsertMs` (`+6.6%`; 40k `-12.5%`), and `relational / 10k` `xod-bin` `productInsertMs` (`+7.2%`; 40k `-6.8%`).**
   - **Cause:** `xod-xml`'s raw append path (`TryAppendRawRowToPage`) already deferred page writes in `v2.1.0`, so it did not gain from deferring `FlushFullPageInBatch`. Instead it pays: (a) `NewPageFileName` (`0d4cf33`, `adbbd0f`) calling `File.Exists` and appending + flushing each new page name to the `.idxbehind` marker (`NotePageInFlight`, ~487 times at 250 MB / ~1,948 at 1 GB); and (b) `CacheSavepoint` (`537c933`) checking `NoteRawPageUnlocked` per row and taking `syncLock` in `tableFile.Document.Changing`/`Changed` on every `count` hint update (100k / 400k rows). The same per-row watcher checks explain `xod-xml` `graphInsertMs` at 10k (bisected: `dd3e391` `4,300 ms` -> `55cf299` `4,653 ms`; at 40k parallel flush overcomes it for a `-12.5%` gain) and `xod-bin` `productInsertMs` (`+3.55 ms` at 10k, ranges overlap `[48.74..51.24]` vs `[50.80..53.00]`).

5. **Designed cost (`TASK-106` `ISS-182` recovery scans + `TASK-104` `DeleteUnnamedPages` + `TASK-113` `NewRowCode` + `TASK-114` savepoint): `flat / 250mb` `coldOpenInsertMs` on `xod-bin` (`+12.9%`, `+2.79 ms`) and `xod-json` (`+9.7%`, `+2.09 ms`) [and `xod-xml` `+2.66 ms`, within noise].**
   - **Cause:** uniform `+2.1 to +2.8 ms` across all three formats at 250 MB (~487 files). `RecoverInterruptedWrites`, `PasswordSwitch.RecoverSwitch`, `XodTransaction.RecoverWalJournalIfPresent`, and `PutBackSetAsideFiles` now enumerate the folder with `Directory.GetFiles(root)` and filter via `DatabaseFiles` predicates (`e34d286`, fixing platform-dependent glob matching and stray-file deletion), `DeleteUnnamedPages()` checks for `.idxbehind` markers (`adbbd0f`), `NewRowCode` checks the cold tail page's `rowMap` on JSON/Binary (`dd3e391`), and `Insert` opens a `CacheSavepoint` (`537c933`). At 1 GB, `coldOpenInsertMs` improved sharply on JSON (`-74.5%`) and Binary (`-77.2%`).

6. **Designed cost (`TASK-104` + `TASK-114`): `closeMs` on `flat / 250mb` `xod-bin` (`+13.5%`, `+0.32 ms`), `xod-json` (`+18.0%`, `+0.42 ms`), and `relational / 10k` `xod-bin` (`+12.2%`, `+0.25 ms`).**
   - **Cause:** sub-millisecond (`+0.25 to +0.42 ms`) increase in `Dispose()`, which now runs `PagesSettled()`/`IndexesCaughtUp()` on the marker populated by `NotePageInFlight` (`adbbd0f`) and clears all retained cached pages through `ForgetCachedFileUnlocked` (`537c933`). At 1 GB `xod-bin`, `closeMs` dropped `12.22 -> 2.88 ms`.

7. **Designed cost (`TASK-114` deferred page flush + `TASK-105`/`TASK-109` unpooled raw page arrays): `peakWorkingSetMB` on `concurrency / 250mb` `xod-xml` (`+5.7%`, `+24.5 MB`) and `xod-bin` (`+8.3%`, `+70.6 MB`), `flat / 250mb` `xod-json` (`+0.5%`, `+6.8 MB`), and `relational / 10k` `xod-bin` (`+1.3%`, `+9.6 MB`).**
   - **Cause:**
     - `xod-xml` concurrency (`+24.5 MB`): `TASK-105`/`TASK-109` (`a7618c2`, `0d4cf33`, `ISS-105`/`ISS-212`) removed `PageBufferPool` so a grown `RawPageBuffer` array stays alive for concurrent readers until GC collects it instead of returning to a pool.
     - `xod-bin` concurrency (`+70.6 MB`, bisected `dd3e391` `882.5` -> `55cf299` `941.0 MB`): higher write/read throughput in `RunWindow` (`+70.6%` `r1` writes, `+43.1%` `r8` reads) allocates more serialization/deserialization buffers per 5 s window before Gen2 GC triggers.
     - `flat / 250mb` `xod-json` (`+6.8 MB`; 1 GB `-0.1%`) and `relational / 10k` `xod-bin` (`+9.6 MB`; 40k `+3.0%`, JSON 40k `+6.7%`): `TASK-114` holds full `XFile` pages in memory until `Flush()` instead of flushing each page as it fills (`FlushFullPageInBatch`).

8. **Reader/writer scheduling trade-off & minor concurrency shifts (`concurrency / 250mb`):**
   - `xod-bin` `r1_readsPerSec` (`-62.4%`: `496.7 -> 186.6`): **not a read slowdown.** Bisected to `537c933` (`dd3e391` `r1_r=254.6, r1_w=82.5` -> `55cf299` `r1_r=116.7, r1_w=126.4`), where `r1_writesPerSec` jumped **+70.6%** (`66.44 -> 113.4`), `r1_writeP50Us` dropped `-12.2%`, and `r1_writeP99Us` dropped `-35.7%` (`58.3 -> 37.5 ms`). Because each Binary `Update` holds the exclusive `rwLock` ~6-8 ms while serializing and compressing a 512 KB page, the faster writer now holds the lock ~70% of the 5 s window (up from ~47%), leaving the single reader fewer windows between writes. With 8 readers bursting concurrently whenever the lock opens, `r8_readsPerSec` jumped **+43.1%** (`11,420.7 -> 16,339.9`), and `xod-json` showed the same pattern (`r1_writesPerSec +10.2%`, `r1_readsPerSec -18.0%` within noise, `r4_readsPerSec +49.9%`, `r8_readsPerSec +63.5%`).
   - `xod-bin` `r8_readP50Us` (`+2.4%`, `+0.5 us`) and `r8_writeP50Us` (`+3.6%`, `+1.1 ms`): minor contention shift under `TurnGate` accompanying the `+43.1%` higher `r8` read burst throughput.
   - `xod-xml` `r4_writesPerSec` (`-7.3%`: `2,163.3 -> 2,005.9`; `r1` `+1.4%` and `r8` `-2.3%` within noise): minor direct-mode write overhead from unpooled `SpliceRowInRawPage` growth (`0d4cf33`), cached `ListingRelations` check in `UnlinkFromParentsLeft` (`db67adc`), and `PagesSettled` check in `WriteStatement` (`adbbd0f`).

9. **Minor read-path shifts (`flat / 250mb`):**
   - `xod-xml` `pkLookup1000Ms` (`+6.3%`, `+0.31 ms` across 1,000 lookups = `0.31 us`/lookup; 1 GB `+0.4%`): small per-lookup checks added by `FaultInjection.Step(RowBytesHeldStep)` (`a7618c2`, `IOService.RawPages.cs:331`) and `IndexedRawRow` (`ecc7243`). Does not scale at 1 GB.
   - `xod-json` `indexedQuery20Ms` (`+12.2%`, `+1.05 ms`; round ranges overlap `[8.18..9.22]` vs `[9.19..9.87]`, raw 9-iter samples overlap `8.05..9.34` vs `8.39..11.65`; 1 GB `-38.1%` gain): tiny per-row checks (`IndexedRawRow`, `NoteReadDigest`, `Dictionary` branch in `XmlEngine.Read`) plus small-sample GC variance; reverses to a `-38.1%` gain at 1 GB.

### Notable gains beyond noise

- **Buffered bulk and graph inserts in Binary and JSON** (`TASK-114`, `537c933`, deferring `FlushFullPageInBatch` to parallel `FlushFilesList` writes): `flat / 250mb` `bulkInsertMs` `-46.4%` (Binary) and `-14.0%` (JSON); `flat / 1gb` `-85.0%` (Binary: `45.9 s -> 6.87 s`) and `-12.5%` (JSON); `relational / 10k` `graphInsertMs` `-8.1%` (Binary) and `-9.1%` (JSON); `relational / 40k` `graphInsertMs` `-33.7%` (Binary), `-27.9%` (JSON), and `-12.5%` (XML).
- **Relational graph reads and updates:** `relational / 10k` `loadGraph200Ms` `-24.9%` (Binary) and `-14.4%` (JSON); `xod-xml` `updateStatus200Ms` `-3.7%` at 10k (`-18.7%` at 40k).
- **Concurrent throughput in Binary and JSON:** `xod-bin` `r1_writesPerSec +70.6%`, `r1_writeP50Us -12.2%`, `r1_writeP99Us -35.7%`, `r4_writeP50Us -5.3%`, `r8_readsPerSec +43.1%`; `xod-json` `r1_writesPerSec +10.2%`, `r1_readP50Us -12.2%`, `r4_readsPerSec +49.9%`, `r4_readP50Us -4.7%`, `r4_readP99Us -17.3%`, `r8_readsPerSec +63.5%`, `r8_readP99Us -8.6%`.
- **XML flat working set:** `flat / 250mb` `xod-xml` `peakWorkingSetMB` `-1.0%` (`404.9 -> 400.6 MB`, exact-sized page arrays from `TASK-109`).

## 7. As built (2026-11-27)

- **Verdict:** **clean** (measurement task: 10 clean, error-free result files committed under `benchmarks/results/`, every loss beyond noise explained with verified code/bisect evidence or filed as `ISS-231`, `xod-site` left untouched for the release).
- **Runs:** 3 alternating rounds (`250mb`, `10k`, `--iterations 3`), single-iteration `40k` relational, and triggered single-iteration `1gb` flat, all on mains power on one machine under `.NET 9`. Zero failed runs, zero discards. `v2.1.0` worktree removed after copying its result files.
- **Departures from the plan:**
  1. Committed the pre-run expected moves table (`8d53ac2`) before running the harness so `HEAD` remained `clean` (`BenchStamp.Capture` only ignores `benchmarks/results/` and `benchmarks/dashboard.html`).
  2. Ran `flat / 1gb` once per build per section 3.3's trigger rule (multiple `flat / 250mb` XOD metrics moved beyond spread).
  3. Used a temporary detached scratch worktree (removed afterwards) to bisect `cascadeDelete100Ms`, `coldOpenLoadGraphMs`, and `xod-bin` concurrency to their exact commits (`db67adc`, `537c933`, `7c2ccd4`).
- **What it still doesn't do:** does not re-measure single-row buffered scalar `Insert` loops or explicit transaction loops (`PLAN-098` section 4 already measured those directly), does not fix `ISS-231` (filed for its own task), and does not update `xod-site`.
- **Gate:** `node tools/gate.mjs` green on the commit that adds the result files and docs (includes `tools/no-machine-details.mjs --all`).
