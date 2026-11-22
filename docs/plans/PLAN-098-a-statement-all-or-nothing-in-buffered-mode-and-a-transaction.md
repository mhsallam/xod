# PLAN-098: a statement all or nothing in buffered mode and in a transaction

- **Task ID**: `TASK-114`
- **Status**: Done (2026-11-22)
- **Issues**: `ISS-089`, `ISS-090`, `ISS-062`, `ISS-091` resolved; `ISS-131`, `ISS-133`, `ISS-176`, `ISS-178` resolved in
  the other modes too; `ISS-226` filed and resolved; `ISS-227` filed; `ISS-229` (a regression it made) resolved
- **Related**: `PLAN-067` (the statement savepoint in direct mode), `PLAN-053` (the created rows' undo)

## 1. The cause

A write statement changes the context's cached pages and table files as it goes. In direct mode its savepoint
(`PLAN-067`) notes each data file on disk before the statement first changes it, and a failed statement puts the files
back and forgets everything the context holds: nothing else is waiting to be written, so the disk is the whole truth.

In buffered mode and in a transaction that can't be done: the cache holds the writes of earlier statements that haven't
reached the disk (the buffer, the transaction's batch), and forgetting it would lose them. So a failed statement there
had only its own undo of the rows it created (`ISS-062`, `XmlEngine.TakeStatementBack`): a changed row kept its change,
a deleted row stayed deleted, a child an update dropped stayed dropped, and the next flush or the commit wrote them. In a
transaction a caller that caught the failure and committed committed half a statement.

**A failed statement in buffered mode or a transaction leaves part of itself because nothing records what it changed in
the cache. The change makes that impossible by a savepoint held in memory, noted before each first change to a file and
put back file by file, and by keeping the disk out of the statement: no data file reaches the disk while it is open, so
the cache is the only place the statement's changes are, and putting the cache back is the whole undo.**

The second half came from the review (section 5): the first version assumed nothing reached the disk inside a buffered
statement, and three things did. A statement's batch was written when it ended (an `InsertRange`, a `Delete`, a
`DeleteWhere`), a range wrote each page as it filled (`FlushFullPageInBatch`), and a trigger could call `Flush`,
`ClearCache` or `GetStatistics`, which flush, or `Commit` and `Rollback`. The first version tried to make up for those
writes ("a file written in the middle waits to be written again"), and missed a file the statement made, a delete of a
page never read, and a transaction a trigger ended.

## 2. The change

`IOService.BeginStatement` opens a savepoint in every mode: on disk in direct mode (`StatementSavepoint`, as before), in
memory otherwise (`CacheSavepoint`). Every change to a data file the context holds (a table or a page, `IsTableOrPage`)
passes one of a few places, which note it:

- **A cached page's bytes** (`RawPagePendingUnlocked`, before each change from an offset): the page, its bytes from that
  offset to its end (an append notes only its closing tags), its length, row count, what of it waits to be written, and
  whether it was waiting before the statement. A later change lower down notes the bytes between.
- **A document** (a page or a table file held as XML): its changes, as they happen, as the inverse of each (a node added
  is removed, a node removed is put back where it was, a value or a name set back), from the document's `Changing` and
  `Changed` events (`IOService.Watch`, where its writes are already followed), hints included. A document's whole
  content isn't copied: a page held as a document can be large, and a statement changes a few nodes of it. Outside a
  statement held in memory the `Changing` handler returns before it takes the lock.
- **A file made** by the statement (a page, a table file): dropped.
- **A file deleted** (`DeleteUnlocked`): what the context held of it, and whether its delete already waited; a file the
  context never read is noted too, so its delete is forgotten.

A failed statement (`UndoWriteStatement`, as in direct mode) puts each file back in the cache in the form it was noted
in (a document or a page's bytes; the other form, if the statement made one, is dropped), waiting to be written where it
waited before the statement, and forgets the deletes it queued. The indexes it changed are dropped and rebuilt from the
pages (`IndexService.ForgetStatement`, reading the pages as the cache holds them), and the counters stay where it left
them (`ISS-083`). The created rows' undo (`ISS-062`) goes: the savepoint covers it.

What keeps the disk out of the statement, each at its owner:

- **`IOService.RefuseEarlyWrite`** (was `RefuseWriteInsideTransaction`) refuses a write or a delete of a data file while
  a statement held in memory is under way, as it refused one inside a transaction: every writer of a page or a table
  passes it (`FlushFileToDiskCore`, `FlushRawPagesList`, the deletes of `WriteInOrderUnlocked` and `DeleteUnlocked`).
  Index files and the database file are outside it, as they are outside every journal: an index has its own undo, and
  a data key made inside a statement is written at once and kept (`PropertyKeyService`).
- **A batch that ends inside such a statement joins the buffer** (`EndBatch`), as one that ended unwritten did
  (`EndBatchUnwritten`, now the same `BatchJoinsBufferUnlocked`). In buffered mode an `InsertRange`, a `Delete` and a
  `DeleteWhere` then wait for the flush, as every other buffered write does.
- **A full page stays in its batch** (`FlushFullPageInBatch`) inside such a statement.
- **The engine refuses, from inside one of its own writes** (a trigger): `Flush`, `ClearCache` and `GetStatistics` in
  buffered mode or a transaction (`RefuseFlushInsideStatementHeldInMemory`, `InvalidOperationException`), and a commit
  or a rollback in every mode (`TransactionException`, as a transaction begun there is). In direct mode a trigger's flush
  is still allowed: the savepoint there is on disk and notes what the flush writes.

Also, found on the way: a file left the cache of documents in five places, and two of them didn't take its cost out of
the cache's count (a delete, and a file cached again under a name it held), so the cache evicted sooner than it needed
to (`ISS-226`). `ForgetCachedFileUnlocked` is now the one removal, and `CacheFile` takes out what it replaces.

## 3. What it doesn't do

- **Not across a crash**, as in direct mode: buffered writes are lost at a crash anyway.
- **A trigger that catches a nested statement's failure** keeps what that statement did: the savepoint is the
  outermost statement's, as in direct mode.
- **`ISS-227`** (Low): the undo of a removed node puts the same node object back, so a change made to it after its
  removal would come back with it (no engine path does that); and the undo of an element's change from `<a></a>` to
  `<a/>` writes `<a/>`, the same value written differently.
- **The behaviour changes** (release notes): a trigger can no longer flush, clear the cache or read the statistics in
  buffered mode or a transaction, nor commit or roll back in any mode; a buffered range, delete or delete-where waits
  for the flush.

## 4. Verification

- **Red first:** 9 of the first 11 tests failed against the code before. `XodBufferedStatementTests` now holds 39 cases,
  in buffered mode and in a transaction, each checked in the context, after the flush or the commit, and after a reopen:
  - an update, a delete, an insert, a range and an update of scalars, a last row's delete, a delete-where, a page
    changed twice, a drop, a drop of a table never read, a longer update and the rows after it;
  - a page turned into a document in the middle of the statement;
  - a first insert into a new table, and a trigger's range into one;
  - a buffered range failing after its batch (a fault at `batch-written`), and one on small pages;
  - a trigger's flush, statistics and cache clear refused, and its commit and rollback refused;
  - a data key made by a failed statement, the values after it readable after a reopen.
- **Breaks, each caught by a test failing:**
  - the cache not put back; a document's changes not undone; a page's bytes not put back; the bytes below a first
    note not noted; a file not waiting as it did; a file the statement made kept; a deleted file not noted; a file never
    read not noted at its delete; the deletes it queued kept; a document made from a page kept; a page's change not
    noted; a document's change not noted; the row map not forgotten; the row index not rebuilt; a made file not noted;
  - a batch ending inside the statement written; a full page written inside it; a trigger's flush not refused; a
    trigger's commit not refused;
  - the owner's refusal (`RefuseEarlyWrite`), which no public path reaches while the engine refuses first: with the
    engine's flush refusal broken, a buffered trigger's flush is still refused by the owner, and the statement still
    fails whole;
  - `ISS-226`: a delete, and a file cached again, each keeping its cost.
- **The review** (independent, of the first version) found the three ways to the disk in section 1, a transaction a
  trigger rolled back coming back, the context and the disk disagreeing after a trigger's cache clear, and the second
  copies (two undo strategies disagreeing, a second rule for batch or buffer, five cache removals). Each finding was
  reproduced by its probes and is fixed above, or is `ISS-227`. Its reading of the System.Xml.Linq events (each change's
  sender and when it is raised, net9.0 documentation of `XObjectChange` and of LINQ to XML events) matches `Inverse`.
- **The cost**, median of five runs, three rounds alternating with the code before, on one machine: buffered inserts of
  a parent and two children, and buffered updates, within the runs' spread; 20,000 inserts of scalars, about 10% slower
  in buffered mode (half a microsecond each) and about 6% in a transaction. A statement uses the one savepoint again,
  rather than allocating one.
- **The gate**, and the suite on Linux.
- **Missed, and fixed after the commit (`ISS-229`):** the cost measured above left out a cold open after a buffered
  range. The range still saved its indexes at its end, before the pages now waiting in the buffer, so the next open
  built them again from every page (`coldOpenInsertMs` 1,612 ms at 250 MB, against about 26 ms). The range now saves
  them only when its batch was written; otherwise the flush saves them after the pages.
