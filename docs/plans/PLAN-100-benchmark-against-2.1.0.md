# PLAN-100: the work since 2.1.0, measured against 2.1.0

- **Task ID**: `TASK-116`
- **Status**: Proposed (2026-11-27)
- **Issues**: none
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

Not run yet.
