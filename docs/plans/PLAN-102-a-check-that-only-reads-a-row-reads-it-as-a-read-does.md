# PLAN-102: a check that only reads a row reads it as a read does

- **Task ID**: `TASK-118`
- **Status**: Proposed (2026-11-27)
- **Issues**: `ISS-231` (`ISS-234` filed for outside-cascade read-only callers)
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

*(In progress — code, tests, breaks and caller sort complete for checkpoint 3; measurement and final verdict pending checkpoint 4.)*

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
