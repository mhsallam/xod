# Release notes: XOD 2.2.0 (2026-11-28)

What changed for users from 2.1.0, collected as each fix landed. Each item links the plan that records it. Before
upgrading, read [Upgrading](https://xod.sabaeon.com/docs/upgrading) or the section below.

**Release 2.2.0** (`TASK-119`): tagged `v2.2.0` and published to NuGet from the GitHub release by the `publish`
workflow, which runs the tests on both frameworks first. A minor version: `DatabaseOptions.Legacy1xDigests`, CLI
password input flags and stored map comparers are added, three no-op public types are marked obsolete, and the file
format stays compatible with 2.1.0.

## Upgrading from 2.1.0

Back up the database folder, and close every context of 2.1.0 before the first open with 2.2.0: one database is
never open from two versions at once. The file format is compatible: 2.2.0 opens 2.1.0 databases directly (reading
every page once on the first open to check for duplicate row codes, and marking the database file), and 2.1.0 reads
databases written with stored map comparers under its default comparers.

### Code that no longer builds cleanly

- **`[Inherited]`, `LazyLoadFilter` and `ReservedPropertyType` are obsolete** (warning CS0618, an error in a build
  that treats warnings as errors). They did nothing.

### What can now throw

- **A map property XOD can't construct or whose keys/values aren't scalars** (`Dictionary<string, object>`, or a map of
  a class, an interface or a `Uri`, or a map type with no parameterless constructor, entries constructor or known
  factory) is refused when its class is first used. A 2.0.x row written for an `IDictionary<K, V>` property throws
  `DatabaseFileException` naming the row and property (SQL reads `NULL` with warning `XQ014`).
- **An `object` property holding a collection, string, number, date, `Guid` or struct** (without
  `[GenericTypeProperty]` naming the full type), or a **`List<object>` holding a collection, string, number or struct**,
  is refused when written (and in a query by example).
- **An undefined `StorageFormat`** throws `ArgumentOutOfRangeException` in a context, `XodMigrator` and `xod convert`.
- **A missing page file named by a table, or an index entry whose row isn't on its page**, throws
  `DatabaseFileException` instead of skipping rows silently.
- **Inserting a parent with a child another parent lists** throws `ReservedChildException`.
- **Inside a trigger (`BeforeAction`/`AfterAction`),** `Flush`, `ClearCache`/`ClearCaches` and `GetStatistics` throw
  `InvalidOperationException` in buffered mode or a transaction, and `Commit`/`Rollback` throw `TransactionException`
  in every mode.
- **Reading a map whose stored culture is unavailable on the reading machine** (including globalization-invariant mode)
  throws `DatabaseFileException` naming the culture.

### Behaviour to check

- **A derived class inherits XOD attributes from `virtual` base properties it overrides** (`[PrimaryKey]`,
  `[UniqueKey]`, `[Property]`, `[NotMapped]`, relations). Check derived classes that relied on base attributes being
  ignored on overrides.
- **A `Guid? Id` gets a new `Guid` when inserted null** (autonumber by convention). Existing rows keep their stored key.
- **In `DurabilityMode.Buffered`, `InsertRange`, `Delete` and `DeleteWhere` wait for `Flush()`**, as every other
  buffered write does, and every failed write in buffered mode or a transaction leaves nothing of itself.
- **Self-referencing and mutually-referencing `[ForeignKey]` relations** now follow `Cascade = Update` and
  `Cascade = Delete`.
- **String-keyed built-in maps store and restore their `StringComparer`**, and sorted string maps without a stored
  comparer read back in ordinal order rather than the current culture's order.
- **The first open of an existing database reads every page once** to check for duplicate row codes, recodes any it
  finds (rebuilding indexes if needed), and records that check in the database file.

## New

- **`xod` takes a password from an environment variable or the standard input**: `--password-env NAME` or `--password-stdin`, besides `--password`, which other processes on the machine can read. ([`PLAN-095`](plans/PLAN-095-what-an-object-holds-a-keyed-row-in-a-list-of-object-the-cli-password.md))

- **`DatabaseOptions.Legacy1xDigests`, for a database that holds XOD 1.x `[Crypto]` digests.** With it on, an MD5 or SHA1 digest read from it stays a digest when that value is written: inserted into another database, given to another row, or written again with its parent. A copy of it as new text (serialized and back) is still hashed. Off, as before, only an update of its own row keeps it, and any other write hashes it again, so it no longer verifies. Leave it off for a database that may store `[Crypto]` values as plain text, where digits read the same as a 1.x digest. ([`PLAN-089`](plans/PLAN-089-page-bytes-stay-a-readers-and-a-read-digest-stays-a-digest.md))

## Behaviour changes

- **A derived class takes the XOD attributes of the base properties it overrides.** A `[PrimaryKey]`, `[Property(...)]`, `[UniqueKey]`, `[NotMapped]` or relation declared on a `virtual` property now applies to an `override` too; before, it did nothing there. An override that declares an attribute of its own replaces the base property's of that kind. A class that relied on the old behaviour stores differently: check derived classes whose base properties carry attributes. ([`PLAN-091`](plans/PLAN-091-six-small-fixes-inherited-attributes-no-value-rule-password-owner-map-as-list-self-cascade-char-key.md))
- **A `[ForeignKey]` reference to the row's own type, or between two types that reference each other, follows `Cascade = Update`.** An update now writes the referenced row's values when the reference declares it, as for any other reference; before, it was skipped. ([`PLAN-091`](plans/PLAN-091-six-small-fixes-inherited-attributes-no-value-rule-password-owner-map-as-list-self-cascade-char-key.md))
- **A `Guid? Id` gets a new `Guid` when it is inserted null**, as an `int? Id` gets a number: by convention it is an autonumber now. Before, every row inserted with a null `Id` kept a null key. Rows already stored keep theirs. ([`PLAN-090`](plans/PLAN-090-four-small-fixes-stray-files-interface-maps-snapshot-failures-guid-ids.md))
- **A map property of a type XOD can't make is refused when its class is first used**: a class with no parameterless constructor, no public constructor that takes its entries, and no factory XOD knows. Before, it was accepted, read back null when it was null, and threw when it held a value. ([`PLAN-090`](plans/PLAN-090-four-small-fixes-stray-files-interface-maps-snapshot-failures-guid-ids.md))
- **An `object` property holding a collection is refused when it is written**: a list, an array, a set or a map. It was written and read back null. Declare the property as the collection's type. So is a collection inside a `List<object>` or as a map's value: it failed with an `XmlException`, or read back null. A `List<object>` holds objects of a class only: a string, a number or a struct in one is refused too (it read back as a bare `object` or as zero). ([`PLAN-094`](plans/PLAN-094-three-small-fixes-values-in-a-list-of-object-sorted-map-keys-the-crash-layer-s-claim.md)) ([`PLAN-093`](plans/PLAN-093-five-small-fixes-collections-in-object-slots-database-to-open-page-names-entry-keys-page-arrays.md)) ([`PLAN-092`](plans/PLAN-092-five-small-fixes-object-collections-fixed-maps-self-cascade-delete-undefined-format-reverse-map.md))
- **A `[ForeignKey]` reference to the row's own type, or between two types that reference each other, follows `Cascade = Delete`.** Deleting the row deletes the row it references, and an update that sets the reference to nothing deletes it, as for any other reference. Its key is written from the object it holds, as for any other reference. ([`PLAN-092`](plans/PLAN-092-five-small-fixes-object-collections-fixed-maps-self-cascade-delete-undefined-format-reverse-map.md))
- **An undefined `StorageFormat` is refused** with `ArgumentOutOfRangeException`, by a context, the migrator and `xod convert`. It was taken for XML and recorded as the database's format. ([`PLAN-092`](plans/PLAN-092-five-small-fixes-object-collections-fixed-maps-self-cascade-delete-undefined-format-reverse-map.md))
- **An open of a database that isn't there, with `InitialCreate = false`, leaves no lock files** in the folder, and is refused at once instead of after waiting for the lock. ([`PLAN-092`](plans/PLAN-092-five-small-fixes-object-collections-fixed-maps-self-cascade-delete-undefined-format-reverse-map.md))

- **A page file a table names that isn't there, or an index entry whose row isn't on its page, is an error.** A read throws `DatabaseFileException` naming the page, or the index file to delete (it is built again from the pages). Before, the rows were left out with no error, so a query could return fewer rows than `Count` said. ([`PLAN-087`](plans/PLAN-087-a-page-is-on-disk-while-a-table-names-it.md))

- **A `SortedDictionary<string, V>`, `SortedList<string, V>`, `SortedList` or `ImmutableSortedDictionary<string, V>` reads back in ordinal order**, the same on every machine, not in the reading machine's culture order. ([`PLAN-094`](plans/PLAN-094-three-small-fixes-values-in-a-list-of-object-sorted-map-keys-the-crash-layer-s-claim.md))

- **An `object` property refuses a string or a value it can't read back** (a number, a date, a Guid, a struct): one was written, and every read of its row threw or gave null. Declare the property as the value's type, or name the type with `[GenericTypeProperty]`, which must then name the value's full type name (`System.Int32`). A query by example holding such a value is refused too. ([`PLAN-095`](plans/PLAN-095-what-an-object-holds-a-keyed-row-in-a-list-of-object-the-cli-password.md))
- **A map's keys and values must be types XOD stores as text**: a number, bool, char, string, enum, Guid, date or time. A class with a `Dictionary<string, object>`, or a map of a class, an interface or a `Uri`, is refused when it is first used; each such value read back null, and an `object` key made every read throw. A database written with such a map can't read that table until the property is changed: declared `Dictionary<string, string>`, it reads the entries back as their text. ([`PLAN-095`](plans/PLAN-095-what-an-object-holds-a-keyed-row-in-a-list-of-object-the-cli-password.md))
- **`[Inherited]`, `LazyLoadFilter` and `ReservedPropertyType` are obsolete.** They did nothing; a build that uses them warns. ([`PLAN-095`](plans/PLAN-095-what-an-object-holds-a-keyed-row-in-a-list-of-object-the-cli-password.md))

- **A parent inserted with a child another parent lists is refused** with `ReservedChildException`, as a child whose own parent key names another parent is. The child was linked and stayed in its old parent's list too, so deleting either parent deleted it. To move a child, update the new parent, or the child's parent key. ([`PLAN-096`](plans/PLAN-096-the-parent-that-lists-a-child.md))

- **The first open of an existing database reads every page once**, to find rows that share a code (see Fixed), then records in the database file that it is done. A database that had such rows has its index files rebuilt. ([`PLAN-097`](plans/PLAN-097-a-row-code-unique-in-its-page.md))

- **A trigger can't flush, clear the cache or read the statistics in buffered mode or a transaction, nor commit or roll back a transaction.** `Flush`, `ClearCache` and `GetStatistics` called from inside a write throw `InvalidOperationException` in those modes, and `Commit` and `Rollback` throw `TransactionException` in every mode: they would write, or end, part of the write that runs the trigger. Call them once the write has returned. ([`PLAN-098`](plans/PLAN-098-a-statement-all-or-nothing-in-buffered-mode-and-a-transaction.md))

- **In buffered mode, an `InsertRange`, a `Delete` and a `DeleteWhere` wait for the flush**, as every other buffered write does. Their rows were written as each ended. ([`PLAN-098`](plans/PLAN-098-a-statement-all-or-nothing-in-buffered-mode-and-a-transaction.md))

## Fixed

- **A string-keyed map reads back under its own comparer.** A `Dictionary`, `SortedDictionary`, `SortedList`, `ImmutableDictionary`, `ImmutableSortedDictionary`, `FrozenDictionary`, `ConcurrentDictionary`, or (.NET 9) `OrderedDictionary` written with `StringComparer.Ordinal`, `OrdinalIgnoreCase`, `InvariantCulture`, `InvariantCultureIgnoreCase`, or a predefined culture comparer keeps that comparer across writes, reopens, and SQL `SELECT` queries. Default comparers write no extra attribute. Custom comparer classes and map types without a public comparer property (`Hashtable`, non-generic `SortedList`, `ReadOnlyDictionary<K, V>`) are not stored. Reading a map whose culture is unavailable on the reading machine (including globalization-invariant mode) fails with `DatabaseFileException` naming the culture. ([`PLAN-099`](plans/PLAN-099-a-map-reads-back-under-its-own-comparer.md))

- **A write that fails in buffered mode or in a transaction leaves nothing of itself.** An update a trigger refused after it ran kept its change, a delete kept its row deleted, a child an update dropped stayed dropped, and the next flush or the commit wrote them: only the rows the write created were taken back. A failed write now puts back what it changed, and keeps what earlier writes left to be written. ([`PLAN-098`](plans/PLAN-098-a-statement-all-or-nothing-in-buffered-mode-and-a-transaction.md))

- **Two rows of a page no longer share a code.** A new row's code was drawn at random and could be one its page already held, as XOD 1.x codes could; a lookup by the earlier row's key then returned the later row. A new row's code is checked against its page, and the first open recodes the rows a page already shares a code between. ([`PLAN-097`](plans/PLAN-097-a-row-code-unique-in-its-page.md))

- **A child with no parent property leaves its parent's list when it is deleted, or moved by its parent key.** Its entry stayed. A parent's delete keeps a child whose row names another parent, which a database written by an earlier version can list twice. ([`PLAN-096`](plans/PLAN-096-the-parent-that-lists-a-child.md))

- **A `List<object>` holding a stored row can be inserted and updated.** The row was created again, and the insert or the parent's update threw `ReservedPrimaryKeyException`; it is linked now, as in a list of its own type. ([`PLAN-095`](plans/PLAN-095-what-an-object-holds-a-keyed-row-in-a-list-of-object-the-cli-password.md))

- **A sorted map with string keys keeps every key.** Two keys the culture treats as equal (`"ab"` and `"a"` with a soft hyphen and `"b"`), written under an ordinal comparer, were one key on reading: one was lost, or an `ImmutableSortedDictionary` couldn't be read. ([`PLAN-094`](plans/PLAN-094-three-small-fixes-values-in-a-list-of-object-sorted-map-keys-the-crash-layer-s-claim.md))

- **`XodMigrator` and `xod convert` convert a database a crash set aside**, as a context opens it; they said the folder held no database. An open with `InitialCreate = false` of a folder holding only what a crash left of no database leaves no lock files. ([`PLAN-093`](plans/PLAN-093-five-small-fixes-collections-in-object-slots-database-to-open-page-names-entry-keys-page-arrays.md))
- **A page read from disk takes memory of its own size.** Every page read took at least 528 KB, however small the page. ([`PLAN-093`](plans/PLAN-093-five-small-fixes-collections-in-object-slots-database-to-open-page-names-entry-keys-page-arrays.md))

- **A map property can be a `ReadOnlyDictionary<K, V>`, `ImmutableDictionary<K, V>`, `ImmutableSortedDictionary<K, V>`, `IImmutableDictionary<K, V>` or `FrozenDictionary<K, V>`.** It is read back as written. ([`PLAN-092`](plans/PLAN-092-five-small-fixes-object-collections-fixed-maps-self-cascade-delete-undefined-format-reverse-map.md))

- **A row XOD 2.0.x wrote for an `IDictionary<K, V>` property fails with a clear error.** 2.0.x stored such a value as a list it couldn't read back. Reading the row now throws `DatabaseFileException` naming the row and the property, instead of an `ArgumentException`; delete the row and insert it again. SQL reads the value as NULL with warning `XQ014`. ([`PLAN-091`](plans/PLAN-091-six-small-fixes-inherited-attributes-no-value-rule-password-owner-map-as-list-self-cascade-char-key.md))
- **A file beside the database that names another database file is left alone.** The open deleted a stray `other.xod.tmp`, or turned other leftovers into a second database file that every later open refused, and a password change was refused over them. Only what this database's own crash left is recovered now. ([`PLAN-090`](plans/PLAN-090-four-small-fixes-stray-files-interface-maps-snapshot-failures-guid-ids.md))
- **A property declared as `IDictionary<K, V>` or `IReadOnlyDictionary<K, V>` is stored as a map.** It was refused, and in 2.0.x stored as text it couldn't read back. ([`PLAN-090`](plans/PLAN-090-four-small-fixes-stray-files-interface-maps-snapshot-failures-guid-ids.md))
- **A failure while saving an index is thrown as itself**, whatever the number of indexed properties, not wrapped in an `AggregateException`. ([`PLAN-090`](plans/PLAN-090-four-small-fixes-stray-files-interface-maps-snapshot-failures-guid-ids.md))

- **A page a crash left behind is removed.** A crash between writing a page and writing the table that names it could leave a page file nothing used. The next open now deletes it. Only pages the crashed process was writing are touched, so a table file that is missing for another reason never costs its pages. ([`PLAN-088`](plans/PLAN-088-a-page-no-table-names-is-deleted-at-the-open.md))
- **A reference of type `object` to a row that was deleted reads as null.** It threw, saying the type isn't registered, and the row holding it couldn't be read. ([`PLAN-088`](plans/PLAN-088-a-page-no-table-names-is-deleted-at-the-open.md))
- **A crash no longer leaves a table naming a page that isn't there.** A new page is written before its table, and a page a delete empties, or a dropped table's pages, are deleted after the table stops naming them, in every mode. ([`PLAN-087`](plans/PLAN-087-a-page-is-on-disk-while-a-table-names-it.md))
- **An update filter takes a relation and its key together.** Targeting `BoxId` alone moves the child to the new box, and skipping `Box` or `BoxId` leaves both; the same for a `[ForeignKey]` reference. ([`PLAN-086`](plans/PLAN-086-an-update-filter-takes-a-relation-and-its-keys-together.md))

## Performance

- **Buffered bulk inserts are faster in Binary and JSON.** Full pages stay in memory until `Flush()` and are written in parallel rather than one at a time (`flat` 250 MB: Binary 46% faster, JSON 14% faster; 1 GB: Binary 85% faster, JSON 12% faster; relational `40k` graph inserts: Binary 34% faster, JSON 28% faster, XML 12% faster), with slightly higher peak memory while pages wait for `Flush()`. ([`PLAN-100`](plans/PLAN-100-benchmark-against-2.1.0.md), [`PLAN-098`](plans/PLAN-098-a-statement-all-or-nothing-in-buffered-mode-and-a-transaction.md))
- **Buffered updates and deletes carry the savepoint's cost.** Keeping every buffered write all or nothing notes each statement in memory (`flat` 250 MB update/delete batch: XML +21%, Binary +15%, JSON +10%; XML bulk insert +5.5%; XML `10k` relational cascade deletes ~187 ms vs 140 ms in 2.1.0). ([`PLAN-100`](plans/PLAN-100-benchmark-against-2.1.0.md), [`PLAN-098`](plans/PLAN-098-a-statement-all-or-nothing-in-buffered-mode-and-a-transaction.md), [`PLAN-102`](plans/PLAN-102-a-check-that-only-reads-a-row-reads-it-as-a-read-does.md))
