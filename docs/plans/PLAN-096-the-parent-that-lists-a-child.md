# PLAN-096: the parent that lists a child

- **Task ID**: `TASK-112`
- **Status**: Done (2026-11-21)
- **Issues**: `ISS-095`, `ISS-194` (resolved); `ISS-208` (resolved in part); `ISS-224` filed
- **Related**: `ISS-202` (a moved child leaves the parent its row names), `ISS-187` (the rows a row owns), `ISS-210` (a
  relation's code that finds no row), `ISS-203` (which list a child is in)

## 1. One rule: the relations a child row is listed under

A child row names the parent that lists it by its parent property's element (`<Shelf refType="parent">page.row</Shelf>`)
or by its parent key values (a `[ParentKey]`, or the convention key `{ParentType}{ParentKey}`). Before this change the
code that asked "which parent is this row's" started from the child's parent properties, so a child with none had no
parent at all, and the keys of a `[Children]` list were worked out inline by the writer alone.

- `XmlEngine.ListRelation` is the one rule for a list's parent property and keys: the writer (`ParseChildren`) and every
  reader ask it.
- `XmlEngine.ListingRelations` is the one answer to which lists can list a row of a type: the `[Children]` lists of the
  classes this program has loaded (`PropertyService.ChildrenListsOf`), and those the database's tables record in their
  schema, whose classes it loads. The recorded schemas are read once per context (one context holds a database,
  `PLAN-064`, so a later table is this context's, of a class it has loaded). A class this program doesn't have is left
  out, so is one it refuses (it holds no row this program reads; looked up once, its refusal is reported where the class
  is used), and so is the class of a table written before 2.0.2, which records no schema, unless it is loaded.
- `XmlEngine.StoredParentCode` takes a relation: the parent the element names, else the one the stored keys find.

## 2. ISS-095: a child with no parent property, deleted on its own

**The cause.** The delete's unlink (`RemoveFromParentElements`) looked through the child's parent properties, and a child
with none was a class "with no relations" whose delete didn't ask at all.

**The change.** The unlink goes through `ListingRelations`, and the delete asks it for a class with no relations of its
own too. A child found by its stored keys leaves its parent's list. The update's unlink (`UnlinkFromParentsLeft`) is the
same rule, on every update path: the fast raw path and the slow path of a class with no relations, and the path of one
with relations; it ran for parent properties alone, in the last. It looks a parent up only when the row's element or key
values changed.

**Cost.** A delete of such a child now edits and saves its parent's page (the fix itself). The first delete or update of
a class with no relations in a context reads every table file's schema once.

## 3. ISS-194: a parent inserted with another parent's child

**The cause.** A `[Children]` list links a stored child by its key and writes nothing to the child's row, so the row
still named its old parent and both lists held it.

**The change.** The insert refuses such a child with `ReservedChildException`, as it refuses a child whose own parent key
names another parent (`ParseChildren`), before the parent's row is on its page; no stored row is changed. A parent's
update moves a child instead, as it did (`UpdateRelatedRows`, `ISS-202`).

The first version moved the child at the insert, by a full update of the caller's object. The review reproduced what
that does: it wrote the caller's values over the stored row's (a label set to null), deleted the rows the child owned,
recursed without end through a cycle of `Cascade = Update` references (no guard outside an update), fired the child's
Update trigger (cancelled, both lists held it again), and outlived the undo of an insert that failed later in a
transaction or in buffered mode. Refusing changes no stored row.

## 4. ISS-208: a child two parents list

**The cause.** A database written before `TASK-100` can list a child by a parent its row doesn't name; that parent's
delete took it.

**The change.** A parent's delete, and an update that drops a child from a list, keep a child whose row names another
parent that is there (`ListedByAnotherParent`, by `StoredParentCode`). A row whose key values are the parent's own stored
ones is the parent's without a lookup.

The first version decided by comparing the child's key text with the parent's new row: an update that changed the
parent's key deleted its children (found by the review).

**Still open.** The other parent still reads the child as its own, and its update throws `ReservedChildException`, as
before. A one-time pass at an open that holds the database alone would take such entries out; it is the same machinery
as `ISS-197`'s.

## 5. Filed

- `ISS-224`: a child with no parent property written on its own joins no list: inserted with its parent key, or moved by
  it. The unlink of §2 takes it out of its old parent's list; nothing puts it in the new one. A child with a parent
  property joins through its reference (`ParseReference`).

## 6. Verification

- **Red first.** The tests fail against the code before the change (the review ran them there).
- **Tests** (`XodListedChildTests`): a child with no parent property deleted on its own leaves its parent's list; its
  parent found by the recorded schema of a table whose class this process hadn't loaded; a refused recorded parent class
  doesn't stop the child's update or delete; a parent inserted with another parent's child, by keys or by a parent
  property, is refused and nothing changes; an update changing a parent's key keeps its children; a child moved by its key
  leaves its old parent's list, by the fast path and without indexes; a child two parents list goes with the parent its
  row names.
- **Breaks, all caught:**

  | Break | Tests red |
  |---|---|
  | The delete's gate for a class with relations alone (the code before) | 2 |
  | The recorded schemas not read | 1 |
  | An insert linking another parent's child (the code before) | 2 |
  | A parent's delete taking another parent's child (the code before) | 1 |
  | The update unlinking nothing | 8 |
  | The fast update path not unlinking | 1 |
  | The slow update path not unlinking | 1 |
  | A refused recorded parent class thrown at each child write (the first version) | 1 |

  The first version's key-text check can't be put back by one break: the check decides by the parent's old row and by
  its code, each enough for the parent-key test. The shortcut that skips a lookup when a row names the same parent
  changes no result, only the cost.
- **An independent review** found the first version's insert move (values, owned rows, a cycle, a trigger, an undo), the
  key-text check, the refused class, and comments that claimed more than the code: all fixed and tested, or recorded
  here. It confirmed one rule on every delete and update path, and the claims about the classes only ever added and the
  one context per database.
- **The suites:** the gate; the whole suite on Linux (the .NET 9 SDK container).
