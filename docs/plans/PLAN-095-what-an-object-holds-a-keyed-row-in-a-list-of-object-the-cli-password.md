# PLAN-095: what an object holds, a keyed row in a list of object, the CLI password

- **Task ID**: `TASK-111`
- **Status**: Done (2026-11-21)
- **Issues**: `ISS-219`, `ISS-220`, `ISS-190` (resolved); `ISS-156` (resolved in part); `ISS-222`, `ISS-223` filed
- **Related**: `ISS-218`, `ISS-217`, `ISS-201` (what a list of object and an object property hold), `ISS-184` (a declared
  collection a read can't give back), `ISS-187` (the rows a row owns)

## 1. ISS-219: what an object property holds

**The cause.** An `object` property's value is read back by the type its stored row's page holds, or by the type its
`[GenericTypeProperty]` names. A string or a number has no row, so with no `[GenericTypeProperty]` there was no type to
read it by: the read threw `AnynomousTypeException`, or (a double, a date, a Guid) read back null. With one, the read
needed the named property to hold the full name of a type the value parses as; a null or wrong name, or a value of
another type, made every read throw the same way. The writer wrote all of them.

**The change.**
- Without `[GenericTypeProperty]`, the writer refuses a string or a value, naming the property. What may be written where
  an object is declared is one rule, `ValueHelper.ReadsBackFromObject` (renamed from `ReadsBackAsListRow`, which `ISS-218`
  made for a list of object): an object of a class; not a string, a value of any value type, or a collection. A list of
  object and an object property both ask it.
- With it, the value's type must be the type the attribute names. The type named is one answer,
  `PropertyService.TypeNamedBy`, which the reader reads the value back by and the writer checks; the reader had its own
  copy of that lookup.

A query by example goes through the same write, so an example holding such a value is refused too. A row it matched
would have thrown when read.

**Not changed.** A database that already holds such a value reads it as before (it throws, or reads null).
`[GenericTypeProperty]` takes the type's full name (`System.Int32`); a short name names nothing, as before.

## 2. ISS-220: what a map holds

**The cause.** A map's entries are stored as text, and read back by the map's declared key and value types
(`ValueHelper.ParseScalar`). A type text doesn't give back (`object`, a class, an interface, a `Uri`) read back null as a
value, and as a null key, which threw at each read of the row.

**The change.** A map whose key or value type isn't a number, bool, char, string, enum, Guid, date or time is refused when
its class loads, as a declared collection a read can't give back is (`ValueHelper.UnreadableCollection`, `ISS-184`), in a
list or an array too. SQL, putting a map column into a class's property, asks the same rule (`SqlType.TryMap`). A map that
names no types (a `Hashtable`) reads its entries as strings, as before; a collection written as one of its values is still
refused as it is written (`ISS-217`).

**Existing databases.** A class with such a map is now refused, so its table can't be read until the property is changed.
The entries are stored as text whatever the declared types (`StoredValue.ItemContent`, with no type recorded), so declaring
the map as `Dictionary<string, string>` reads them back, values as their text. The release notes say so.

The first version refused `object` alone; a class, a `Uri` or an interface still read back null (found by the review).

## 3. ISS-190: a keyed row in a list of object

**The cause.** A plain list decides once, by its declared item type, whether its items are rows it links by key or rows
it creates. For a list of `object`, that type has no key, so every item was created again: an item already stored threw
`ReservedPrimaryKeyException`, at the insert that listed it and at every update of the parent. An `object` property
decides by its value's own type (`ParseReference`).

**The change.** A list of `object` decides per item, by the item's type: an item of a keyed type that is stored is
linked, and its entry carries its key, as in a list of that type; any other item is created. The list is marked
`refType="reference"` when it links any item. The delete decides by each row's type already (`OwnedRows`), so a linked
row is kept when its parent is deleted (`ISS-187`); the update writes a related row by its own type already
(`UpdateRelatedRows`).

## 4. ISS-156: the CLI password, the options that do nothing

**The change.**
- Every CLI command reads a password one way (`Program.TryGetPassword`): `--password-env NAME` (from that environment
  variable), `--password-stdin` (the first line of the standard input), or `--password <pwd>`, which other processes on
  the machine can read, as before. More than one way, a flag with no value, an unset or empty variable, or an empty first
  line is refused. Input piped in is read as UTF-8, a byte order mark dropped (`Program.Utf8Input`). The help names the
  three ways, and so does each usage line.
- `[Inherited]`, `LazyLoadFilter` and `ReservedPropertyType` are marked obsolete: they do nothing. `LogService`, never
  called, is removed. The public API snapshot records the three marks.

The first version read piped input in the console's code page: a password with a character outside ASCII read as another
password, and `xod secure` set that one. Its usage lines showed `<password>` alone, which reads as an argument, and a
password flag given last was taken for no password. All found by the review.

**Still open in ISS-156.** A folder holding only a leftover `data.xod.tmp` still gets the lock files; a `[Crypto]`
plaintext that looks like a hex digest is stored as it is.

## 5. Filed

- `ISS-222`: an object of a class whose state isn't in its public settable properties loses it where an object is
  declared (a `Version` reads back `0.0`, a `Uri` empty), and an anonymous type fails with a raw `XmlException` or
  `IOException`. As before this change; found by the review.
- `ISS-223`: a null item in a list of object throws `ArgumentNullException` at the insert. As before; found by the review.

## 6. Verification

- **Red first.** The tests of the object property, the map of object and the list of object fail against the code before
  the change (the review ran them there). The tests of a typed value read back and of a class in an object property pass
  there too: they pin what stays.
- **Tests.** `XodObjectCollectionTests`: an object property refuses a string, a number, a double, a date, a Guid and a
  struct, at an insert and an update, and keeps its row; a class reads back; a value typed by `[GenericTypeProperty]` is
  written and reads back, and one it doesn't type (a null or unknown name, another type, a missing property) is refused; a
  map of object keys or values, sorted or not, a list of such maps, and a map of classes, `Uri`s or an interface are
  refused when the class loads; a collection in a `Hashtable` is refused as it is written; a stored row in a list of
  object is linked, the parent can be updated, and its delete keeps the row. `XodCliPasswordTests`: a query reads the
  password from a variable and from the standard input; `secure` and `loose` from a variable; a password piped in with a
  byte order mark and characters outside ASCII sets that password; two ways, a bare flag, an unset variable and an empty
  input are refused and change nothing; the help and the usage lines name the three ways. A test that pinned the old
  behaviour (a string and a number written to an object property) is replaced.
- **Breaks, all caught:**

  | Break | Tests red |
  |---|---|
  | A string or a value written to an object property | 1 |
  | A typed object property refused too | 1 |
  | A typed object property taking any value (the first version) | 1 |
  | The reader not reading by the named type | 2 |
  | A map of object let through | 1 |
  | A map of object alone refused (the first version) | 1 |
  | A list of object linked by its declared type (the code before the change) | 1 |
  | The CLI ignoring the environment variable | 2 |
  | The CLI ignoring the standard input | 1 |
  | The CLI taking two ways | 1 |
  | Piped input read in another code page (the first version) | 1 |
  | A bare password flag taken for none (the first version) | 1 |

- **An independent review** found the gate red (the API snapshot and a message a test checks), the typed object
  property, the map rule's one special case, the input encoding, the usage lines and the bare flag, a stale comment in
  `OwnedRows`, and the query by example; all fixed and tested, or recorded here. It reproduced each finding it ranked,
  and confirmed the second copies: every write of an object property goes through `WriteProperty` (the fast row writer
  takes no such type), the JSON and Binary engines share the XML engine's paths, and SQL asks the same map rule.
- **The suites:** the gate; the whole suite on Linux (the .NET 9 SDK container).
