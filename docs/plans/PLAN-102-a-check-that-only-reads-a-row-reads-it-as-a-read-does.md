# PLAN-102: a check that only reads a row reads it as a read does

- **Task ID**: `TASK-118`
- **Status**: Proposed (2026-11-27)
- **Issues**: `ISS-231`
- **Related**: `PLAN-096` (`TASK-112`: the parent that lists a child, which added the check), `PLAN-100` (where the
  loss was measured), `ISS-113` (the same class of bug, in a raw writer)

## 1. What was measured

`PLAN-100` measured XML cascade deletes against 2.1.0 on one machine. `relational / 10k` `cascadeDelete100Ms` went
from 140 ms to 912 ms, and `peakWorkingSetMB` from 664 MB to 843 MB. At 40k the delete went from 1,438 ms to
4,563 ms. A bisect put it at `db67adc` (`TASK-112`): 152 ms before, 871 ms after. `TASK-114` adds the rest, about
35 ms, which is the designed cost of its savepoint. JSON and Binary don't move: their pages are always documents.

## 2. The cause

A cascade delete asks, for each child, whether another parent lists it (`ChildOfAnotherParent` →
`ListedByAnotherParent`, `XmlEngine.Listing.cs:214`). The check only reads. But it reads the child row through
`RowByItemCode` (`XmlEngine.Relations.cs:42`), the writers' opener: `IOService.OpenFileOrCreate<TablePage>`. On an
unencrypted XML database that takes the page out of the raw page cache (`cachedRawPages`) and parses all of it into a
document (`cachedFiles`). The delete that follows then edits the document and the flush writes the whole page as XML,
where it spliced the page's bytes before. A probe on `HEAD` saw `cachedFiles` go from 1 page to 95 during the
delete.

The engine already has a reader for this: `GetRawData` (`XmlEngine.Queries.cs:1153`) →
`IOService.ReadRowColdOrCached` (`IOService.RawPages.cs:235`). It reads the cache as it stands: a page held as a
document is read from the document, a raw page from its bytes, and neither is converted. `IOService.PageHoldsRow`
(`IOService.RowCodes.cs:44`) answers "is this row there" the same way.

**An XML cascade delete is slow because a check that only reads a row opens its page the way a writer does, which
turns the page from bytes into a document. The change makes that impossible by giving each purpose its own way in:
code that reads a row goes through the cache's reader, and the writers' opener is named and documented as the way to
change a row, so a reading caller has no reason to reach for it.**

This is the second time. `ISS-113` was the same mistake from the other side: a raw writer's "is this row here" check
fell through to the document read and took the page's bytes out of the cache.

## 3. The change

1. **Every caller of `RowByItemCode` is sorted into "reads" or "changes the row".** Known today:
   - Reads: `ListedByAnotherParent` (`XmlEngine.Listing.cs:218`, the child row; `:227`, whether the named parent
     exists) and the parent's list write (`XmlEngine.Relations.cs:434`, whether an entry's key names a row).
   - Changes: `RemoveChildEntry(RowByItemCode(...))` at `XmlEngine.Listing.cs:201` and `XmlEngine.Mutations.cs:1419`.

   Search again for every `OpenFileOrCreate<TablePage>` and `GetRowByCode` in `src/Xod/Engines` and sort those too.
   A caller that reads goes to step 2. The list goes into section 7.
2. **Reads use the cache's reader.** A row that is read: `GetRawData(code)`. A row whose existence is asked:
   `IOService.PageHoldsRow` (or a small helper on the engine that takes an item code and calls it). Neither converts
   a page.
3. **The writers' opener says what it is for.** Rename `RowByItemCode` to say it opens the row to change it (for
   example `RowToChange`). Its doc comment says that on XML it turns the page into a document, and that a caller that
   only reads uses `GetRawData` or `PageHoldsRow`. No second opener is added.
4. **What a read hands back must not be changed.** A raw read returns a parsed copy, so a change to it is lost
   silently. Check that no moved caller changes the element it reads. `ListedByAnotherParent` only reads
   (`NamedParentElement`, `StoredText`, `StoredParentCode`).

The reader sees what the context holds, writes still waiting included: `ReadRowColdOrCached` reads the cached
document or the cached bytes, not the disk. So inside a cascade, a child an earlier step changed is read as changed,
as it is today.

## 4. Tests

Written first and seen red against the current code. In `XodCascadeDeleteTests`, or a new class beside it.

- **The guard, at the owner.** On an unencrypted XML database, a cascade delete of a parent whose children are on raw
  pages leaves those pages as raw bytes: no page enters the document cache. The test reads the cache through an
  internal count on `IOService` (tests see internals: `InternalsVisibleTo Xod.Tests`). Red today, because the check
  converts every child page it reads.
- **Behaviour doesn't move.** In direct mode, buffered mode and a transaction, each checked after the delete, after
  the flush or commit, and after a reopen:
  - a cascade delete takes every child of the deleted parent;
  - a child that two parents list goes with the parent its row names, not the other (`ISS-208`, `ISS-194`);
  - a cascade that fails part way is undone whole (`TASK-114`), with the pages read as bytes.
- **The same on an encrypted database and on JSON and Binary,** where the raw path is off and the reader opens the
  document itself.
- **Breaks, each turning a test red:** put `RowByItemCode` back in `ListedByAnotherParent`; make `ReadRowColdOrCached`
  open a raw page as a document.

The existing suites stay green: `XodCascadeDeleteTests`, `XodSelfCascadeDeleteTests`, `XodBufferedStatementTests`,
and the listing tests of `PLAN-096`.

## 5. Measurement

Same harness, same machine, one session, three alternating rounds of the fix's commit against its parent:

```powershell
dotnet benchmarks/XodBench/bin/Release/net9.0/XodBench.dll --suites relational --scales 10k --iterations 3
```

Then `--suites relational --scales 40k --iterations 1` once per build. Both trees clean, as in `PLAN-100`.

Expected: `xod-xml` `cascadeDelete100Ms` at 10k back near 2.1.0's 140 ms plus `TASK-114`'s ~35 ms, and
`peakWorkingSetMB` near 664 MB plus the savepoint's share. JSON and Binary within noise. The numbers go into
section 7, with the commit pair. The result files are committed under `benchmarks/results/`, with clean stamps, as
in `PLAN-100`.

## 6. Done means

- The callers sorted, the reads moved, the opener renamed and documented.
- The guard red first, then green; each break caught.
- A fresh review of the diff (persistence and the cache are high-risk areas): is the cause removed, where are second
  copies, what can still convert a page on a read.
- The measurement in section 7. `ISS-231` resolved with its before and after numbers. The release note's
  "known regression" line replaced by nothing, or by the cost that is left if any.
- The gate green.

## 7. As built

Not done yet.
