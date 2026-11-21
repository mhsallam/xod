# PLAN-097: a row code unique in its page

- **Task ID**: `TASK-113`
- **Status**: Done (2026-11-21)
- **Issues**: `ISS-211` (the rest: a new row's code), `ISS-197` (resolved); `ISS-225` filed
- **Related**: `ISS-208` (left out, see section 4), `PLAN-078` (two rows with one code both read), `PLAN-088` (a new
  page's name drawn again)

## 1. The cause

A row is found by its code (`page.row`) within its page. The code is drawn, never checked:
- XOD 1.x drew 9 hex characters of a GUID (36 bits).
- 2.x draws a counter mixed into 36 bits from a random seed per process (`ValueHelper.PickCode`). The mix is a bijection, so
  one process never draws a code twice; a page that holds rows of an earlier process may hold the code drawn.

So a page can hold two rows with one code. Both read in every read of the page's rows (`PLAN-078`), but a lookup by code
names the later, and so do the index entries of both rows: a lookup by the earlier row's key returns the later row. For a
page of n rows a pair has a chance of about n²/2^37. A 1.x database of a thousand full pages has one in about 3%.

## 2. ISS-211: a new row's code drawn again while its page holds it

`IOService.NewRowCode(taken)` is the rule for every new code: drawn again while the page holds it.
- The document writer (`XmlEngine.AddToPage`) knows its page before it draws: `NewRowCode(page)` asks `PageHoldsRow`, the
  page as this context holds it (its cached document, its cached bytes, or the file).
- The raw writer (`IOService.TryAppendRawRowToPage`) draws once before it takes the page, to format its row outside the
  lock. Under the lock, with the page's bytes in hand, a code they hold (`RawPageBuffer.HoldsCode`) is drawn again by
  `NewRowCode`, asking the same bytes, and the row formatted again. The first version asked `PageHoldsRow` by the page's
  name, which went through the general row reader and depended on it never moving the page out of the cache (found by
  the review).

A page this process made holds rows it coded alone, which can't repeat a code it draws (the counter's mix is a bijection;
a cache lives in one context, and one context holds a database): it isn't asked (`RawPageBuffer.CodedHere`), so a page
being filled keeps no row map it didn't keep before. A page read from disk builds its row map once, at the first append.

## 3. ISS-197: the codes a page already repeats, recoded once

A database records that its row codes are unique in each page: `<Database Codes="Unique">`. A new database is made with
it when its folder holds no table. A folder that holds tables and no database file (lost, or not copied) opens as a new
database without it, and is checked: the first version recorded it unchecked (found by the review). An open of one
without the record, holding the database alone, recodes before anything else reads it (`IOService.MakeRowCodesUnique`,
after the sweep of pages no table names):

1. Every page every table names is read. A page in XML without a password is scanned as bytes by `PageRows`, the one reader
   of a page's raw rows; any other is read as a document.
2. In a page that repeats a code, the later row keeps it, as every 2.x lookup resolved it. Each earlier one gets a new
   code no row of the page has (`NewRowCode`).
3. Before the first page is written, every index file is deleted: a derived cache, rebuilt from the pages when next needed.
   One another program holds is left behind a marker no context holds, so every index load distrusts the index files
   until an open alone drops them (`LeaveIndexesBehind`, as `IndexService.DropIndexFiles` does after a commit undone).
   The first version stopped the pass, and each open read every page again (found by the review).
4. Each page is written now (`SaveNow`: outside any buffer, as a whole file replaced by a rename).
5. Once every page is read and every page that needed it written, the database file gets the record, written now.

A crash anywhere before step 5 leaves no record, and the next open runs the pass again: the pages already written repeat
nothing, and the indexes are rebuilt. A table or page that can't be read, or a database file that can't be written,
leaves the database without the record too, and the open goes on: the reads report the damage where they meet it, and
each open reads the pages again until it can record it. A context with no hold on the database (a folder it can't write)
doesn't run it.

**Which row keeps the code.** XOD 2.x resolved a repeated code to the later row (the row map and the document's lookup
both keep the last), and XOD 1.x to the earlier (`Rows().FirstOrDefault(...)`, found by the review). The later row keeps
it: a database 2.x has opened reads as it has read since, and which row a relation 1.x wrote meant isn't recorded.

**Cost.** One read of every page at the first open of each existing database, once.

**What the record can't see.** The record is for the whole database, made by this version:
- an older version doesn't check a new row's code, and one that writes to a recorded database can make a new pair;
- XOD 2.0.0 and 2.0.1 take no hold on the folder, so one could have the database open while the pass rewrites a page;
- pages restored from an older backup into a recorded database aren't checked;
- where file locking is switched off (`ISS-104`), nothing keeps a second context out.

A record per page would see restored pages, at the cost of a write to every page; not done.

## 4. ISS-208: left out

`ISS-208`'s entries (a child two parents list, written before `TASK-100`) need each parent's and child's class, and a
lookup of the parent its keys name. At the open no class is loaded: a table written since 2.0.2 records its relations, but
an older one doesn't, and a lookup by key is a query, which needs the engine the open is still making. A pass that runs
where it can't see every table would record a cleanup it didn't do. The deletes are safe since `TASK-112`; the entries
stay open.

## 5. Two defects the first version met

- **A raw read that missed read the page again.** `IOService.ReadRowColdOrCached` found no row in a page's row map (the
  page's whole list of rows: `PageRows` throws on a row it can't follow) and fell through to a document read, which gave
  the same answer and took the page's bytes out of the cache (`ISS-113`). The first version's raw writer asked it whether
  its page held a code, and then appended its row to bytes no write would save: the row was lost. A miss in the map is the
  answer now. The raw writer asks its own bytes since the review, so no test observes this one any more: it changes no
  reader's answer (the review checked every caller) and saves a page read per miss.
- **A page document's code map missed a row.** `XFile.AddRow` added the row, then the map entry; when a watcher of the
  document's changes threw after the row was in (a transaction's capture of the page failing), the map missed it, and a
  failed statement's undo, looking the row up, left it in the page. Before, the map was built at that lookup, so the row
  was found; the code check built it earlier. `AddRow` and `RemoveRow` keep the map to where the row is, whether or not the
  watcher throws. **A mitigation**: the capture runs in the document's `Changed` event, after the change it guards, so a
  failed capture leaves the change made, which the statement's undo then takes back. Capturing in `Changing`, before the
  change, makes that impossible: filed as `ISS-225`.

## 6. Verification

- **Red first.** The tests failed against the code before (7 of the first 9; the other two guard a break).
- **Tests** (`XodRowCodeTests`): a page read from disk holding the code drawn gets a new row with another code, by the raw
  writer and by the document writer; a page this process made takes rows without being asked; a new database is made with
  the record; a page that repeats a code (three rows on one code) is recoded at the open, the later row keeping it, and the
  database recorded; an index written before the recode is dropped; one another program holds doesn't stop the recode
  (Windows); JSON, Binary (through the migrator) and encrypted pages; a page write that fails leaves no record and the
  next open finishes; a page that isn't there leaves the database unrecorded; a database made beside tables is checked;
  an open with no hold leaves the page as it is (Linux, a read-only mount: the gate on Windows skips it); a page
  document's map follows it when a watcher throws.
- **Breaks, all caught but two that change only the cost:**

  | Break | Tests red |
  |---|---|
  | The raw writer not checking its code (the code before) | 1 |
  | The document writer not checking its code (the code before) | 1 |
  | A page read from disk taken as made here | 1 |
  | The page map missing a row a watcher threw on (the code before) | 3 |
  | The page map keeping a row a watcher threw on (the code before) | 1 |
  | No pass at the open | 9 |
  | The indexes not dropped | 2 |
  | The earlier row keeping the code | 1 |
  | A failed page write ignored, the record written | 2 |
  | A failed page write failing the open | 2 |
  | A new database beside tables recorded unchecked (the first version) | 1 |
  | A held index stopping the pass (the first version) | 1 |
  | A held index left trusted | 1 |
  | A page that can't be read counted as read | 1 |
  | The pass run by a context with no hold (Linux) | 1 |

  Cost only: a raw read that misses falling through to the document (section 5); a new database made without the record,
  which the pass at its first open then writes, one more write of the database file. A page made here asked anyway
  (`CodedHere` ignored) keeps a row map for a page being filled.
- **An independent review** confirmed the cause removed for new rows on every insert path (transactions, buffered mode,
  encrypted, JSON and Binary, pages evicted and reloaded), `CodedHere` true wherever a page buffer is made, no false record
  at any crash point, and the change to `ReadRowColdOrCached` changing no reader's answer. Its findings: XOD 1.x read the
  earlier row (section 3, stated); a database made beside tables recorded unchecked (fixed, tested); the raw writer asking
  through the general reader (fixed); a held index stopping the pass each open (fixed, tested); the `XFile` map change a
  mitigation (labelled, `ISS-225` filed); the plan claiming an encrypted test that didn't exist (added, with Binary); and
  the limits of one record per database (section 3).
- **The suites:** the gate; the whole suite on Linux (the .NET 9 SDK container).
