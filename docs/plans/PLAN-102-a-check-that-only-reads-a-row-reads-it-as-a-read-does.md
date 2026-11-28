# PLAN-102: a check that only reads a row reads it as a read does

- **Task ID**: `TASK-118`
- **Status**: Done (2026-11-28)
- **Issues**: `ISS-231` (resolved); `ISS-234` (filed for outside-cascade read-only callers)
- **Related**: `PLAN-096` (`TASK-112`: the parent that lists a child, which added the check), `PLAN-100` (where the
  loss was measured), `ISS-113` (the same class of bug, in a raw writer)

## 1. What was measured

`PLAN-100` measured XML cascade deletes against 2.1.0 on one machine. `relational / 10k` `cascadeDelete100Ms` went
from 140 ms to 912 ms, and `peakWorkingSetMB` from 664 MB to 843 MB. At 40k the delete went from 1,438 ms to
4,563 ms. A bisect put it at `db67adc` (`TASK-112`): 152 ms before, 871 ms after. `TASK-114` adds the rest, about
35 ms, which is the designed cost of its savepoint. JSON and Binary don't move: their pages are always documents.

## 2. The cause

*(Updated at checkpoint 1 to cover three gaps found in the audit: R1–R4.)*

A cascade delete asks, for each child, whether another parent lists it (`ChildOfAnotherParent` →
`ListedByAnotherParent`, `XmlEngine.Listing.cs:214`). The check only reads, yet three places on the same read and
delete paths take the writers' opener (`IOService.OpenFileOrCreate<TablePage>`), which on an unencrypted XML database
pulls the page out of the raw page cache (`cachedRawPages`) and parses all of it into a document (`cachedFiles`):

1. `ListedByAnotherParent` (`XmlEngine.Listing.cs:218`, `:227`) and `ParseParent` (`XmlEngine.Relations.cs:434`) read
   through `RowByItemCode` (`XmlEngine.Relations.cs:42`). A probe on `HEAD` saw `cachedFiles` go from 1 to 95 during
   `DeleteCustomersCascade`; the delete that follows then edits documents and flushes full XML pages instead of
   splicing raw bytes.
2. `StoredParentCode` → `ParentRowByStoredKeys` (`XmlEngine.Listing.cs:140`, `:162-178`) and `CodeByEntryKeys`
   (`XmlEngine.Mutations.cs:1384-1403`) call `GetRow` (and `SelectItemsByExample(..., "*")`), opening pages as
   documents only to format an item code (`page.row`). This fires on a pure read whenever a child has no `[Parent]`
   property (convention key only: `ISS-208` cascade delete, `ISS-194` insert) or a list entry carries keys without a
   code.
3. `IOService.TryDeleteRow` (`IOService.RawPages.cs:449-471`) calls `TryGetRowFromRawPage` and, on any `false` return,
   falls through unconditionally to `OpenFileOrCreate`. When a row is already absent from a raw XML page (a self-cascade
   cycle, diamond cascade, or stale entry), that miss converts the raw page into a document just to return `false` —
   the same fall-through bug class as `ISS-113`.

The engine already has cache-preserving readers: `GetRawData` (`XmlEngine.Queries.cs:1153`) →
`IOService.ReadRowColdOrCached` (`IOService.RawPages.cs:235`), `IOService.PageHoldsRow` (`IOService.RowCodes.cs:44`),
and `IOService.PageForReading` (`IOService.Files.cs:287`). They read the cache as it stands without converting a raw
page to a document.

**An XML cascade delete is slow because a read that needs one row, or only its item code, takes the writers' path,
which turns the page from bytes into a document.** The change gives reads their own way in — the row reader
(`GetRawData` / `PageHoldsRow`), one read-only item-code lookup helper, and a raw-page miss answered directly in
`TryDeleteRow` — and names and documents the writers' opener (`RowToChange`) as the way to change a row, so a reading
caller has no reason to reach for it.

This is the second time. `ISS-113` was the same mistake from the other side: a raw writer's "is this row here" check
fell through to the document read and took the page's bytes out of the cache.

## 3. The change

1. **Every caller of `RowByItemCode`, `OpenFileOrCreate<TablePage>` and `GetRowByCode` in `src/Xod/Engines` is sorted
   into "reads" or "changes the row".**
   - `RowByItemCode` reads: `ListedByAnotherParent` (`XmlEngine.Listing.cs:218`, the child row; `:227`, whether the
     named parent exists) and the parent's list write (`XmlEngine.Relations.cs:434`, whether an entry's key names a
     row).
   - `RowByItemCode` changes: `RemoveChildEntry(RowByItemCode(...))` at `XmlEngine.Listing.cs:201` and
     `XmlEngine.Mutations.cs:1419`.
   - Other read-only callers and duplicate item-code lookups outside the cascade path (`GetStats` at
     `XmlEngine.Maintenance.cs:81`, `WriteItem` at `XmlEngine.Mutations.cs:893`, the unindexed/keyless `Delete`
     fallback at `XmlEngine.Mutations.cs:1067`, `ParseChildren` at `XmlEngine.Relations.cs:181`, `SetChildItem` at
     `XmlEngine.Relations.cs:244-257`, `ParseParent` at `XmlEngine.Relations.cs:383`, `ReferenceMap` at
     `XmlEngine.Relations.cs:535`, `ValidateUniqueAndPrimaryConstraints` at `XmlEngine.Validation.cs:164,226`, and
     `RemoveFromParentElements`' probe at `XmlEngine.Mutations.cs:1417`) are filed as one separate Low issue
     (`ISS-234`); whole-table scans (`StoredRows`, `TableRows`, backward `Select`, `HighestInRows`) are noted out of
     scope in section 7.
2. **Row reads, existence checks, and raw deletes share one cache-lookup primitive (R4, R15).** Add one private
   primitive on `IOService` (`LocatePageUnlocked`, `IOService.RawPages.cs`) that resolves how this context holds a page
   (`Document`, `Raw`, or `Cold`) without converting a raw XML page into a document. `ReadRowColdOrCached`,
   `PageHoldsRow`, and `TryDeleteRow` all go through it (no duplicate copies of the cache/format check). A row that is
   read uses `GetRawData(code)`. A row whose existence is asked uses `RowExists(code)` → `IOService.PageHoldsRow`.
   Because `RawPageBuffer.HoldsCode` skips pages created by the current process (`CodedHere == true`) for `NewRowCode`,
   `PageHoldsRow` takes `bool forNewCode = false`: `NewRowCode` passes `true` (`rawPage.HoldsCode`), while existence
   checks pass `false` (`rawPage.TryFindRow`, checking the row map without parsing XML). Neither converts a page.
3. **One item-code lookup helper, used by the moved callers (R1, R2, R14, R17).** Add `ItemCodeByKeys` on `XmlEngine`
   (the other callers are filed in `ISS-234`): uses the index (`TryLookupCodesByProperties`, verified via `RowExists` /
   `IndexedRawRow`, keeping raw XML pages raw), and when unindexed scans through `StoredRows` (default cached opener).
   An unindexed key lookup is a table scan, and a per-call uncached `PageForReading` copy cost 19–34x on repeated
   lookups; scanning through the cached opener caches each page once and reuses it (as `2.1.0` did), while indexing
   keeps lookups raw and cheap. Used by both `StoredParentCode` (`ParentCodeByStoredKeys`, replacing
   `ParentRowByStoredKeys`'s `SelectItemsByExample(..., "*")` + `GetRow`) and `CodeByEntryKeys`
   (`XmlEngine.Mutations.cs:1384`). `RemoveFromParentElements` (`XmlEngine.Mutations.cs:1417,1421`) calls `RowToChange`
   only when it actually changes that parent. Because indexes and cached pages are updated in place on each mutation,
   the helper sees earlier changes in the same statement, buffer or transaction.
4. **Raw-page misses in `IOService.TryDeleteRow` stay raw (R3, R15).** Through `LocatePageUnlocked`, when the page is
   `Raw` and `!rawPage.TryFindRow(...)`, return `false` without falling through to `OpenFileOrCreate`. Keep the
   cold-page `OpenFileOrCreate` fallback when `Cold` (encrypted, JSON, Binary — needed by `ISS-037`).
5. **The writers' opener says what it is for.** Rename `RowByItemCode(Type, string)` to `RowToChange(string)` (dropping
   the unused `Type` parameter). Its doc comment says that on XML it turns the page into a document, and that a caller
   that only reads uses `GetRawData`, `RowExists`, or the item-code lookup helper. No second opener is added.
6. **What a read hands back must not be changed.** A raw read returns a parsed copy, so a change to it is lost
   silently. Check that no moved caller changes the element it reads. `ListedByAnotherParent` only reads
   (`NamedParentElement`, `StoredText`, `StoredParentCode`).

The reader sees what the context holds, writes still waiting included: `ReadRowColdOrCached`, `PageHoldsRow` and
`PageForReading` read the cached document or the cached bytes, not the disk. So inside a cascade, buffer or
transaction, a row an earlier step changed or deleted is read as changed or gone, as it is today.

## 4. Tests

Written first and seen red against the current code, in `tests/Xod.Tests/XodReadLeavesPageRawTests.cs` beside
`XodCascadeDeleteTests`.

- **The guards, at the owners.** Inspect `ioService`'s `cachedFiles` (filtered to `.xpag`, since `.xod` and `.xtab`
  live there too) and `cachedRawPages` via the existing reflection pattern used by `XodFileCacheCostTests` and
  `XodPageBufferLifetimeTests` (no test-only member on `IOService`). Reopen after seeding so pages start off-document.
  On an unencrypted XML database:
  - a cascade delete of a parent with children and grandchildren (direct, buffered, transaction) leaves 0 `.xpag` pages
    in `cachedFiles` and keeps the touched pages in `cachedRawPages`;
  - `ISS-208` (two parents listing the same child, both with `[Parent]` and with a convention key only — indexed and
    unindexed) and `ISS-194` (insert linking another parent's convention-key child) leave the read pages raw;
  - `CodeByEntryKeys` on a key-only legacy list entry leaves 0 `.xpag` pages in `cachedFiles`;
  - `TryDeleteRow` on an already-gone row on a live raw page (a stale list entry and a self-referencing cascade cycle)
    leaves 0 `.xpag` pages in `cachedFiles`;
  - `ParseParent`'s stale list entry check (`XmlEngine.Relations.cs:434`) leaves the checked child page raw.
- **Behaviour and statement/transaction visibility (R2).** In direct mode, buffered mode and a transaction, each
  checked after the delete, after the flush or commit, and after a reopen:
  - a cascade delete takes every child of the deleted parent;
  - a child that two parents list goes with the parent its row names, not the other (`ISS-208`, `ISS-194`);
  - in buffered mode and a transaction (indexed and unindexed), updating a parent's key and then cascade-deleting it,
    and the `ISS-208` case where the owning parent's key is updated before deleting the non-owning parent;
  - a cascade that fails part way is undone whole (`TASK-114`), with pages staying raw on XML.
- **Unindexed key-lookup reuse guard (R14).** Across repeated unindexed `ItemCodeByKeys` lookups during a cascade
  delete (8 shared children on XML and JSON), wrapping `IOService.StorageSerializer` verifies the parent page is
  deserialized once (cached and reused), not once per child.
- **Encrypted XML, JSON and Binary (`ISS-037`).** Where the raw path is off and the reader opens the document itself:
  encrypted XML and Binary test cold-page cascade delete and self-cascade cycle; JSON additionally tests a hand-edited
  `ISS-208` shared child and a stale child entry on a live page.
- **Breaks, each turning a test red:** put `RowToChange` back in `ListedByAnotherParent` (`:216` and `:225`) and
  `ParseParent` (`:439`); put `GetRow` back in `ParentCodeByStoredKeys` / `CodeByEntryKeys`; pass `PageForReading` in
  `ItemCodeByKeys` (caught by the deserialization-count guard); fall through to `OpenFileOrCreate` on a raw-page miss
  in `TryDeleteRow`; skip the raw path in `LocatePageUnlocked`; use `HoldsCode` unconditionally in `PageHoldsRow`.

The existing suites stay green: `XodCascadeDeleteTests`, `XodSelfCascadeDeleteTests`, `XodBufferedStatementTests`,
and the listing tests of `PLAN-096`.

## 5. Measurement

Same harness, same machine, one session, three alternating rounds of the fix's commit against its parent:

```powershell
dotnet benchmarks/XodBench/bin/Release/net9.0/XodBench.dll --suites relational --scales 10k --iterations 3
```

Then `--suites relational --scales 40k --iterations 1` once per build. Both trees clean, as in `PLAN-100`.

Expected: `xod-xml` `cascadeDelete100Ms` at 10k back near 2.1.0's 140 ms plus `TASK-114`'s ~35 ms, and
`peakWorkingSetMB` near 664 MB plus the savepoint's share. JSON and Binary within noise on this cascade benchmark.
The numbers go into section 7, with the commit pair. The result files are committed under `benchmarks/results/`, with
clean stamps, as in `PLAN-100`.

## 6. Done means

- The callers sorted, the reads moved, the opener renamed and documented.
- The guard red first, then green; each break caught.
- A fresh review of the diff (persistence and the cache are high-risk areas): is the cause removed, where are second
  copies, what can still convert a page on a read.
- The measurement in section 7. `ISS-231` resolved with its before and after numbers. The release note's
  "known regression" line replaced by nothing, or by the cost that is left if any.
- The gate green.

## 7. As built

- **Verdict:** **clean with named debt** — the cause is removed at the owners for the cascade/listing read paths and raw-page delete misses (`LocatePageUnlocked`, `GetRawData`, `RowExists`, `ItemCodeByKeys`, `RowToChange`), while outside-cascade read-only / duplicate item-code callers are filed in `ISS-234` and remaining internal copies in `XmlEngine` and `IOService` are named below.
- **Commits:** `0fd7281` (implementation, tests, caller sort, `ISS-234`), followed by the checkpoint 4 commit adding the benchmark results and closing records.

### Caller sort (`RowToChange`, `OpenFileOrCreate<TablePage>`, `GetRowByCode` in `src/Xod/Engines`)

| Location | Caller | Kind | Disposition |
|---|---|---|---|
| `XmlEngine.Listing.cs:216` | `ListedByAnotherParent` (child row) | Read | Moved to `GetRawData` |
| `XmlEngine.Listing.cs:225` | `ListedByAnotherParent` (named parent exists) | Read | Moved to `RowExists` (`PageHoldsRow`) |
| `XmlEngine.Relations.cs:439` | `ParseParent` (stale entry check) | Read | Moved to `!RowExists` (`PageHoldsRow`) |
| `XmlEngine.Listing.cs:140,174` | `StoredParentCode` → `ParentCodeByStoredKeys` | Read | Moved to `ItemCodeByKeys` (R1, R14: indexed stays raw; unindexed scans cached `StoredRows`) |
| `XmlEngine.Mutations.cs:1400` | `CodeByEntryKeys` (inside `OwnedRows`) | Read | Moved to `ItemCodeByKeys` (R1) |
| `XmlEngine.Listing.cs:199` | `UnlinkFromParentsLeft` → `RemoveChildEntry` | Change | Kept on `RowToChange` (`XmlEngine.Relations.cs:47`) |
| `XmlEngine.Mutations.cs:1417,1421` | `RemoveFromParentElements` → `RemoveChildEntry` | Change | Kept on `RowToChange` (second fallback only opens if `byKeysCode != parentCode`; `:1417` probe when parent doesn't list child filed in `ISS-234`) |
| `XmlEngine.Mutations.cs:167` | `AddToPage` (non-standalone row insert) | Change | Kept (`OpenFileOrCreate(..., typeof(TablePage))`) |
| `XmlEngine.Queries.cs:1015,1086,1141-1142` | `GetRowByExampleObject`, `GetTree`, `IndexedRow` (called by `UpdateItem` `Mutations.cs:621` and `ParseParent` `Relations.cs:383`) | Change | Kept for mutating callers; `ParseParent`'s unconditional open on unchanged entries and read-only code-extracting callers filed as `ISS-234` |
| `XmlEngine.Queries.cs:155` | `Count` | Read | Already guarded by `full/count` + `TryCountRowsInRawPage` |
| `XmlEngine.Queries.cs:91` | `Select(skip, take, backward)` | Read | Forward already guarded by raw slice; backward whole-page scan out of scope (R6) |
| `XmlEngine.Maintenance.cs:81` | `GetStats` (non-full page count) | Read | Outside cascade path; filed as `ISS-234` (R5) |
| `XmlEngine.Mutations.cs:893` | `WriteItem` (`GetRow` for `refCode`) | Read | Outside cascade path; filed as `ISS-234` (R5) |
| `XmlEngine.Mutations.cs:1067` | `Delete` fallback (`GetTree` for `itemCodes`) | Read | Outside cascade path; filed as `ISS-234` (R5) |
| `XmlEngine.Relations.cs:181,244-257,383,535` | `ParseChildren`, `SetChildItem`, `ParseParent`, `ReferenceMap` | Read / mixed | Outside cascade path; filed as `ISS-234` (R5, R17) |
| `XmlEngine.Validation.cs:164,226` | `ValidateUniqueAndPrimaryConstraints` (unindexed `GetRow` / `GetRowByExampleObject`) | Read | Outside cascade path; filed as `ISS-234` (R5) |
| `XmlEngine.Queries.cs:405,955`; `XmlEngine.Autonumber.cs:66` | `StoredRows`, `TableRows`, `HighestInRows` | Read (whole-table scan) | Out of scope (R6) |

### Design notes and named debt (checkpoint 3)

- **Unindexed key lookup (R14):** an unindexed `ItemCodeByKeys` call scans through `StoredRows` (default cached opener)
  by design. Using `PageForReading` inside `ItemCodeByKeys` deserialized a fresh document on every call and regressed
  repeated unindexed parent-key lookups 19–34x (reviewer probe: 2,000 parents, 300 linked children — XML 188 ms →
  3,616 ms, JSON 177 ms → 6,038 ms). With cached `StoredRows`, 3 alternating rounds of the same probe (3 runs/round,
  one machine) stay within noise against `9fdcdcf`: XML 83.9 ms (82.0..111.5) → 89.9 ms (84.5..114.6), JSON 133.8 ms
  (132.1..149.2) → 129.8 ms (125.0..149.6). Guarded deterministically by wrapping `IOService.StorageSerializer` in
  `Unindexed_parent_key_lookup_reuses_cached_pages_across_children` (exact `== tagPageCount` deserializations on both
  XML and JSON; Break 6 fails both when `PageForReading` is restored).
- **`TryDeleteRow` cold-path type (`ISS-037`):** `IOService.TryDeleteRow`'s cold fallback (`IOService.RawPages.cs:493`)
  changed from `OpenFileOrCreate(pageFileName, type: null, openOnly: true)` to
  `OpenFileOrCreate(normalizedName, typeof(TablePage), openOnly: true)` so the cached page carries the same
  `TablePage` type as every other page open; encrypted XML, JSON and Binary cold cascade tests pass with it.
- **`CodedHere` trap (R16):** `PageHoldsRow_finds_live_row_on_page_created_by_current_process_without_promoting_page`
  calls `IOService.PageHoldsRow` via reflection and guards a trap not currently reachable through the public API (only
  plain standalone rows live on `CodedHere` pages today); Break 9 proves the guard catches using `HoldsCode`
  unconditionally.
- **Named debt (R17):** `ItemCodeByKeys` repeats `SelectItemsByExample`'s index-then-check shape
  (`XmlEngine.Queries.cs:902-922`), leaving four implementations of finding a row by example (`SelectItemsByExample`,
  `GetRowByExampleObject`, `GetTree`, `ItemCodeByKeys`). `TableRows` (`XmlEngine.Queries.cs:949`) is an older second
  copy of `StoredRows`' walk. Inside `IOService`, `TryGetRowFromRawPage` (`IOService.RawPages.cs:411`, still used by
  `UpdateItem` at `XmlEngine.Mutations.cs:580`) and `RawPageForRead` (`IOService.RawPages.cs:310`, five callers) still
  decide on their own how the cache holds a page. Outside-cascade read-only / duplicate code-lookup callers are tracked
  in `ISS-234`.

### Tests, guard breaks and review

- **Tests first, seen red:** `tests/Xod.Tests/XodReadLeavesPageRawTests.cs` ran against `9fdcdcf` before production edits:
  **17 failed, 8 passed, 25 total** (all 17 raw-page guard cases red; all 8 baseline behaviour cases green). After
  revisions (`R14–R16`), the final suite has **27 cases** (all green on `net8.0` and `net9.0`).
- **Guard breaks (9/9 caught, each restored cleanly):**
  1. `ListedByAnotherParent` child read (`XmlEngine.Listing.cs:216`) back to `RowToChange(childCode)?.Row`: 15 failed.
  2. `ListedByAnotherParent` named parent check (`XmlEngine.Listing.cs:225`) back to `RowToChange(named) != null`: 6 failed.
  3. `ParseParent` stale entry check (`XmlEngine.Relations.cs:439`) back to `RowToChange(byKey.Value)?.Row == null`: 1 failed (`ParseParent_stale_entry_check_leaves_checked_child_page_raw`).
  4. `ParentCodeByStoredKeys` (`XmlEngine.Listing.cs:174`) back to `GetRow`: 3 failed.
  5. `CodeByEntryKeys` (`XmlEngine.Mutations.cs:1400`) back to `GetRow`: 1 failed (`Cascade_delete_of_key_only_legacy_child_entry_leaves_pages_raw`).
  6. `ItemCodeByKeys` (`XmlEngine.Queries.cs:1212`) switched to uncached `PageForReading` on unindexed scan: 2 failed (`Unindexed_parent_key_lookup_reuses_cached_pages_across_children` on both `Xml` and `Json`).
  7. `IOService.TryDeleteRow` (`IOService.RawPages.cs:462`) falling through to `OpenFileOrCreate` on a `PageLookupKind.Raw` miss: 2 failed (`Cascade_delete_with_stale_child_entry_on_live_raw_page_leaves_page_raw`, `Self_cascade_cycle_leaves_node_page_raw`).
  8. `IOService.LocatePageUnlocked` skipping the raw path: 17 failed (all 17 raw-page guard cases).
  9. `IOService.PageHoldsRow` (`IOService.RowCodes.cs:54`) using `rawPage.HoldsCode(rowCode)` unconditionally: 1 failed (`PageHoldsRow_finds_live_row_on_page_created_by_current_process_without_promoting_page`).
- **Independent review (`R1–R17`):** caught the unindexed `PageForReading` 19–34x regression (`R14`, resolved by keeping
  unindexed `ItemCodeByKeys` on cached `StoredRows` with a deterministic deserialization-count guard), unified the three
  cache-lookup paths under `LocatePageUnlocked` (`R15`), documented the `CodedHere` guard (`R16`), expanded `ISS-234`
  with duplicated stale-index semantics and remaining callers (`R17`), and named remaining `IOService` copies and the
  `TryDeleteRow` `typeof(TablePage)` cold-fallback type above.

### Benchmark results (`9fdcdcf` vs `0fd7281`)

Measured on one machine on mains power under `.NET 9` (`XodBench v2`, Release), both commits built in sibling detached
worktrees (removed afterwards).

- **Base:** `9fdcdcf` (parent of the fix commit).
- **Head:** `0fd7281` (fix commit).
- **Schedule:** three alternating rounds (`base, head, base, head, base, head`) of `relational / 10k` (`--iterations 3`),
  followed by one iteration per build of `relational / 40k` (`--iterations 1`).
- **Discarded earlier attempts:** (1) an initial run was discarded after a runner script stdout-capture bug dropped the
  four base JSON files before worktree removal; (2) a second run completed all 8 files cleanly but was discarded because
  a mid-session host power-state shift caused ~3x bimodal swings across rounds (`xod-json`, `xod-bin`) and shifted
  control engine `litedb` by `-51%` to `-86%` between the 40k base and head runs.
- **Cleanliness:** all 8 committed result files below carry `GitWorkingTree: "clean"` and zero `Error` entries.
- **Control engines (`sqlite`, `litedb`):** at `10k`, 19/20 metrics stayed within noise (only `sqlite` `productInsertMs`
  moved `10.27 -> 8.61 ms` with overlapping spreads `9.21..10.29` vs `7.92..9.34`); at `40k`, controls remained steady
  (`sqlite` `graphInsertMs` `-0.6%`, `litedb` `graphInsertMs` `-2.8%`).

Committed result files under `benchmarks/results/`:

- Base (`9fdcdcf`): `bench-v2.1.0-9fdcdcf-20261128_163229.json` (R1), `..._163659.json` (R2), `..._164053.json` (R3),
  `..._164429.json` (40k).
- Head (`0fd7281`): `bench-v2.1.0-0fd7281-20261128_163436.json` (R1), `..._163901.json` (R2), `..._164241.json` (R3),
  `..._164615.json` (40k).

#### relational / 10k (3 rounds x 3 iterations; median of round medians)

| Engine | Metric | Base (`9fdcdcf`) | Base spread (min..max) | Head (`0fd7281`) | Head spread (min..max) | Change | Status |
|---|---|---:|---|---:|---|---:|---|
| `xod-xml` | `productInsertMs` | 45.29 | 40.81..45.49 | 40.84 | 38.60..46.13 | -9.8% | within noise |
| `xod-xml` | `graphInsertMs` | 5368.1 | 4998.8..5716.0 | 5310.3 | 4897.8..6106.1 | -1.1% | within noise |
| `xod-xml` | `closeMs` | 2.58 | 2.46..2.83 | 2.50 | 2.35..2.97 | -3.0% | within noise |
| `xod-xml` | `sizeMB` | 102.8 | 102.8..102.8 | 102.8 | 102.8..102.8 | +0.0% | within noise |
| `xod-xml` | `coldOpenLoadGraphMs` | 54.39 | 53.74..59.99 | 55.45 | 51.29..65.27 | +1.9% | within noise |
| `xod-xml` | `loadGraph200Ms` | 539.0 | 514.8..625.8 | 522.5 | 485.7..627.7 | -3.1% | within noise |
| `xod-xml` | `ordersByStatus10Ms` | 124.7 | 114.0..127.6 | 124.7 | 95.75..147.4 | +0.0% | within noise |
| `xod-xml` | `updateStatus200Ms` | 542.9 | 528.8..593.7 | 584.9 | 504.7..602.8 | +7.7% | within noise |
| `xod-xml` | `cascadeDelete100Ms` | 986.5 | 975.9..1027.6 | 186.7 | 182.1..189.1 | -81.1% | **gain** |
| `xod-xml` | `peakWorkingSetMB` | 843.8 | 842.9..845.1 | 738.4 | 737.3..738.6 | -12.5% | **gain** |
| `xod-json` | `productInsertMs` | 65.15 | 61.12..66.58 | 55.95 | 53.50..64.68 | -14.1% | within noise |
| `xod-json` | `graphInsertMs` | 6738.9 | 6123.7..7277.5 | 6571.1 | 6002.7..6684.2 | -2.5% | within noise |
| `xod-json` | `closeMs` | 2.85 | 2.50..2.99 | 2.59 | 2.47..2.95 | -9.0% | within noise |
| `xod-json` | `sizeMB` | 444.0 | 444.0..444.0 | 444.0 | 444.0..444.0 | +0.0% | within noise |
| `xod-json` | `coldOpenLoadGraphMs` | 355.2 | 304.0..364.3 | 327.2 | 298.5..373.0 | -7.9% | within noise |
| `xod-json` | `loadGraph200Ms` | 2897.6 | 2797.8..3128.2 | 2900.3 | 2707.9..3216.6 | +0.1% | within noise |
| `xod-json` | `ordersByStatus10Ms` | 15.32 | 13.31..16.08 | 15.31 | 13.88..16.21 | -0.1% | within noise |
| `xod-json` | `updateStatus200Ms` | 455.7 | 390.5..465.2 | 453.1 | 395.1..502.9 | -0.6% | within noise |
| `xod-json` | `cascadeDelete100Ms` | 649.5 | 575.6..665.1 | 673.9 | 559.0..682.5 | +3.7% | within noise |
| `xod-json` | `peakWorkingSetMB` | 2603.5 | 2599.6..2606.2 | 2601.1 | 2598.3..2601.4 | -0.1% | within noise |
| `xod-bin` | `productInsertMs` | 63.03 | 57.87..64.98 | 63.21 | 55.61..68.70 | +0.3% | within noise |
| `xod-bin` | `graphInsertMs` | 6965.3 | 5867.2..7180.3 | 6765.2 | 5825.4..7009.7 | -2.9% | within noise |
| `xod-bin` | `closeMs` | 2.91 | 2.46..2.92 | 2.48 | 2.38..2.78 | -14.6% | within noise |
| `xod-bin` | `sizeMB` | 22.58 | 22.58..22.59 | 22.58 | 22.58..22.60 | -0.0% | within noise |
| `xod-bin` | `coldOpenLoadGraphMs` | 133.1 | 119.1..144.5 | 133.1 | 122.5..134.8 | -0.0% | within noise |
| `xod-bin` | `loadGraph200Ms` | 2917.9 | 2716.5..3090.4 | 2903.9 | 2663.4..3130.6 | -0.5% | within noise |
| `xod-bin` | `ordersByStatus10Ms` | 14.43 | 12.48..16.31 | 16.15 | 13.26..16.17 | +11.9% | within noise |
| `xod-bin` | `updateStatus200Ms` | 482.3 | 477.6..565.9 | 500.5 | 468.5..574.2 | +3.8% | within noise |
| `xod-bin` | `cascadeDelete100Ms` | 773.7 | 707.6..841.5 | 764.6 | 712.7..769.0 | -1.2% | within noise |
| `xod-bin` | `peakWorkingSetMB` | 725.5 | 724.5..726.9 | 724.2 | 723.6..728.7 | -0.2% | within noise |
| `sqlite` | `graphInsertMs` | 691.2 | 626.7..740.3 | 688.5 | 620.4..764.4 | -0.4% | within noise |
| `sqlite` | `cascadeDelete100Ms` | 14.60 | 12.17..16.10 | 12.61 | 11.57..16.55 | -13.6% | within noise |
| `litedb` | `graphInsertMs` | 2675.7 | 2528.7..2968.2 | 2717.2 | 2485.4..2994.8 | +1.5% | within noise |
| `litedb` | `cascadeDelete100Ms` | 103.7 | 101.2..113.5 | 102.3 | 87.82..106.6 | -1.4% | within noise |

#### relational / 40k (single iteration per build)

| Engine | Metric | Base (`9fdcdcf`) | Head (`0fd7281`) | Change |
|---|---|---:|---:|---:|
| `xod-xml` | `productInsertMs` | 39.03 | 37.52 | -3.9% |
| `xod-xml` | `graphInsertMs` | 14506.1 | 14413.7 | -0.6% |
| `xod-xml` | `closeMs` | 2.57 | 2.41 | -6.1% |
| `xod-xml` | `sizeMB` | 412.4 | 412.4 | +0.0% |
| `xod-xml` | `coldOpenLoadGraphMs` | 54.79 | 64.98 | +18.6% |
| `xod-xml` | `loadGraph200Ms` | 1089.9 | 1117.1 | +2.5% |
| `xod-xml` | `ordersByStatus10Ms` | 418.9 | 416.6 | -0.6% |
| `xod-xml` | `updateStatus200Ms` | 1013.9 | 993.4 | -2.0% |
| `xod-xml` | `cascadeDelete100Ms` | 942.9 | 280.8 | -70.2% |
| `xod-xml` | `peakWorkingSetMB` | 2912.8 | 2914.5 | +0.1% |
| `xod-json` | `graphInsertMs` | 20003.4 | 20317.1 | +1.6% |
| `xod-json` | `cascadeDelete100Ms` | 1689.9 | 1803.1 | +6.7% |
| `xod-json` | `peakWorkingSetMB` | 6786.2 | 6601.0 | -2.7% |
| `xod-bin` | `graphInsertMs` | 19359.8 | 19188.4 | -0.9% |
| `xod-bin` | `cascadeDelete100Ms` | 2088.9 | 2014.1 | -3.6% |
| `xod-bin` | `peakWorkingSetMB` | 2273.5 | 2267.8 | -0.2% |
| `sqlite` | `graphInsertMs` | 2255.1 | 2242.3 | -0.6% |
| `sqlite` | `cascadeDelete100Ms` | 19.71 | 18.16 | -7.9% |
| `litedb` | `graphInsertMs` | 8839.0 | 8594.9 | -2.8% |
| `litedb` | `cascadeDelete100Ms` | 114.2 | 123.3 | +8.0% |

#### Reading the numbers

- **`xod-xml` `cascadeDelete100Ms`:** at `10k`, drops from `986.5 ms` (`975.9..1027.6`) to `186.7 ms` (`182.1..189.1`,
  **`-81.1%`**, 5.3x faster), matching the expected `2.1.0` baseline (~140 ms) plus `TASK-114`'s ~35 ms savepoint cost.
  At `40k`, drops from `942.9 ms` to `280.8 ms` (**`-70.2%`**, 3.4x faster, matching `PLAN-100`'s ~3.2x `ISS-231` ratio).
- **`xod-xml` `peakWorkingSetMB`:** at `10k`, drops from `843.8 MB` (`842.9..845.1`) to `738.4 MB` (`737.3..738.6`,
  **`-105.4 MB`**, `-12.5%`). At `40k`, peak working set stays flat (`2912.8 -> 2914.5 MB`, `+0.1%`) because the 40k peak
  is reached during `graphInsertMs` before `cascadeDelete100Ms` runs.
- **No regressions:** all 8 other `xod-xml` metrics and all 20 `xod-json` / `xod-bin` metrics at `10k` are within noise.
  At `40k` (single iteration), `xod-xml` `coldOpenLoadGraphMs` (`54.79 -> 64.98 ms`) falls inside the normal `51..65 ms`
  cold-open spread seen at `10k`.
