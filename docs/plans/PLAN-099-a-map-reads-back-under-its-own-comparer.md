# PLAN-099: a map reads back under its own comparer

- **Task ID**: `TASK-115`
- **Status**: Proposed (2026-11-27)
- **Issues**: `ISS-216` (the open part)
- **Related**: `PLAN-092`, `PLAN-094` (`TASK-110`: string-keyed sorted maps made with the ordinal comparer)

## 1. The cause

A map property is written by one writer (`XmlEngine.Mutations`, the `PropertyTypeCategory.Dictionary` branch: a
`collType="dictionary"` element with one `Entry` per pair) and read by one maker (`ValueHelper.MakeMap`, through
`XmlEngine.ReadStoredMap` and `SqlType`). The writer stores the pairs and nothing about how the map compared its keys,
so the maker can only use a fixed comparer: the type's default, or the ordinal one for .NET's string-keyed sorted maps
(`TASK-110`). So:

- a `Dictionary<string, V>` written under `StringComparer.OrdinalIgnoreCase` reads back case-sensitive: a lookup by
  `"ABC"` that worked before the write misses after the read;
- a `SortedDictionary<string, V>` written under a culture comparer reads back in ordinal order;
- a user's own sorted map class keeps its default comparer, which follows the reading machine's culture.

**A map reads back under a comparer other than its own because the comparer is not stored. The change makes that
impossible for every comparer that can be named, by recording it on the map's element when the map is written and
having the one maker build the map with it. A comparer that can't be named is not stored, and the map reads back as
it does today.**

## 2. Which comparers can be named

Only comparers XOD can recreate exactly, from data, without loading a type by name. A type name in a data file is
never used to make an object: a database file is data, and making objects from names in it is how deserialization
attacks work.

| Comparer the map holds | Recorded as |
|---|---|
| The default one (`EqualityComparer<K>.Default`, `Comparer<K>.Default`, or none) | nothing |
| `StringComparer.Ordinal` | `comparer="Ordinal"` |
| `StringComparer.OrdinalIgnoreCase` | `comparer="OrdinalIgnoreCase"` |
| `StringComparer.InvariantCulture` | `comparer="InvariantCulture"` |
| `StringComparer.InvariantCultureIgnoreCase` | `comparer="InvariantCultureIgnoreCase"` |
| A culture comparer (`StringComparer.Create(culture, options)`, `CurrentCulture`) | `comparer="culture"`, `culture="<name>"`, `options="<CompareOptions>"` |
| Anything else (a class of the user's) | nothing; the read uses the default, as today |

To be confirmed in the .NET documentation for the versions XOD targets (net8.0 and net9.0) before any code is
written:

- `StringComparer.IsWellKnownOrdinalComparer(comparer, out bool ignoreCase)` and
  `StringComparer.IsWellKnownCultureAwareComparer(comparer, out CompareInfo, out CompareOptions)`: whether they cover
  both the `IEqualityComparer<string>` and the `IComparer<string>` forms, and what they say for the comparer
  `Dictionary<string, V>.Comparer` returns when the map was made with none. In .NET a dictionary made with the default
  string comparer can hand back an internal randomized one, so "the default one" has to be tested rather than assumed.
- How each map type exposes its comparer: `Dictionary<K, V>.Comparer`, `SortedDictionary<K, V>.Comparer`,
  `SortedList<K, V>.Comparer`, `ImmutableDictionary<K, V>.KeyComparer`, `ImmutableSortedDictionary<K, V>.KeyComparer`,
  `FrozenDictionary<K, V>.Comparer`, `Hashtable` (no public comparer: recorded as nothing), `SortedList`
  (non-generic, `IComparer`). The reader of the comparer is a table by type, in one place.
- A culture name stored on one machine may be missing on another (invariant globalization mode). The read then fails
  with a clear error that names the culture. It doesn't fall back to another comparer, because a fallback is the
  same silent change this plan removes.

## 3. The change

1. **One reader of a map's comparer**, `ValueHelper.MapComparer(object map)`, beside `MapEntries`, returns a small
   value (`StoredComparer`: a kind, and for a culture comparer its name and options), or none. The map writer calls it
   and writes the attributes. The writer is the only place that puts `comparer` on a map element.
2. **The one maker takes it**: `MakeMap(Type type, IEnumerable<...> entries, StoredComparer comparer)`. Each way
   `BuildMapMaker` makes a map gets the comparer where the type takes one:
   - `Dictionary<K, V>(IEqualityComparer<K>)`, `SortedDictionary` and `SortedList` (`IComparer<K>`), `Hashtable`
     (`IEqualityComparer`), `SortedList` (`IComparer`);
   - `ImmutableDictionary.CreateRange(keyComparer, ...)`, `ImmutableSortedDictionary.CreateRange(keyComparer, ...)`,
     `FrozenDictionary.ToFrozenDictionary(comparer)`;
   - a class of the user's made by a public constructor taking the comparer type alone, or the entries and the
     comparer. Without one, the class keeps what its own constructor sets, as today, and that is said in the docs.
   - The cache by type (`MapMakersByType`) stays keyed by type, and the comparer is an argument of the maker it
     returns, so there is still one maker per type.
3. **No comparer recorded** keeps today's behaviour exactly, including `TASK-110`'s ordinal comparer for .NET's sorted
   string maps. Rows written before this change read back as they do now.
4. **An equality comparer where an ordering one is needed** (a case-insensitive `Dictionary` read into a property
   typed `SortedDictionary`) is turned into the matching ordering comparer: the `StringComparer` instances above are
   both. A comparer recorded for a key type it can't compare (not a string) is a database file error.
5. **SQL** (`SqlType`, `XmlEngine.Sql`): passes the recorded comparer to `MakeMap` like the row reader does. The
   `comparer`, `culture` and `options` attributes are not columns. The schema manifest is unchanged.

## 4. Compatibility

- **An older reader** (2.0.x, 2.1.0) ignores attributes it doesn't know on a map element (`ReadStoredMap` reads only
  `Entry` elements and their `key`), so a file written after this change still reads in those versions, under their
  default comparer. Keys distinct under any comparer are distinct ordinally, so no key is lost there. Checked once,
  not by a test in the suite: the `v2.1.0` tag, built in a separate worktree, reads a folder written by this change,
  and the result is recorded in this plan.
- **A file written before this change** has no `comparer` attribute and reads exactly as today.
- No format version changes, and no migration.

## 5. Tests, written first and seen red

In a new `XodMapComparerTests`, each through write, flush, reopen and read:

- a `Dictionary<string, int>` under `OrdinalIgnoreCase`: `map["ABC"]` finds the key written as `"abc"` (red today);
- a `SortedDictionary<string, int>` under `InvariantCulture`: the order read back is the invariant culture's (red
  today: ordinal);
- an `ImmutableDictionary`, an `ImmutableSortedDictionary` and a `FrozenDictionary` under `OrdinalIgnoreCase`;
- a culture comparer (`StringComparer.Create(new CultureInfo("tr-TR"), true)`): the Turkish dotted and dotless i;
- a map with the default comparer writes no `comparer` attribute (the file is unchanged for it);
- a custom comparer class: no attribute, and the read uses the default, as today;
- an unknown culture name in the file: the read fails with the culture named;
- `SELECT` of the map through SQL gives the same comparer.

Each guard proven by breaking it: the writer not recording, the maker ignoring the comparer, one map kind left out of
the comparer table.

## 6. Done means

- The tests above, red first, and every break caught.
- The gate green, and the suite on Linux (culture data differs there: invariant globalization must be checked).
- `ISS-216` resolved, with what it still doesn't do (a custom comparer).
- `RELEASE-NOTES-NEXT.md` (Fixed), and the site's collections page says which comparers are kept.

## 7. Not in this plan

- A custom comparer class: it can't be stored without loading a type by name, and that is ruled out (section 2).
- Keys other than strings: their default comparer is the only one a type name doesn't require.
