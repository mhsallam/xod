# PLAN-099: a map reads back under its own comparer

- **Task ID**: `TASK-115`
- **Status**: Done (2026-11-27)
- **Issues**: `ISS-216` resolved; `ISS-230` filed (found while writing SQL tests); `ISS-232` and `ISS-233` filed by the review of this change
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

Confirmed against the official .NET documentation for net8.0 and net9.0 (and verified on both runtimes):

- `StringComparer.IsWellKnownOrdinalComparer(IEqualityComparer<string?>?, out bool ignoreCase)` and
  `StringComparer.IsWellKnownCultureAwareComparer(IEqualityComparer<string?>?, out CompareInfo?, out CompareOptions)`
  (`https://learn.microsoft.com/en-us/dotnet/api/system.stringcomparer.iswellknownordinalcomparer?view=net-8.0` and
  `?view=net-9.0`; `https://learn.microsoft.com/en-us/dotnet/api/system.stringcomparer.iswellknowncultureawarecomparer?view=net-8.0`
  and `?view=net-9.0`): both take `IEqualityComparer<string?>?` only, not `IComparer<string>`. Because every
  `StringComparer` implements both `IEqualityComparer<string>` and `IComparer<string>`, sorted-map comparers created
  from `StringComparer` still match through `comparer is IEqualityComparer<string>`. `Comparer<string>.Default`
  implements only `IComparer<string>` and is caught as the default. `IsWellKnownOrdinalComparer` also returns `true`
  (`ignoreCase = false`) for `EqualityComparer<string>.Default`, so the default check (`Equals(comparer, EqualityComparer<string>.Default)`
  and `Equals(comparer, Comparer<string>.Default)`) must run before `IsWellKnownOrdinalComparer`, keeping default maps
  unattributed.
- `Dictionary<TKey, TValue>.Comparer` (`https://learn.microsoft.com/en-us/dotnet/api/system.collections.generic.dictionary-2.comparer?view=net-8.0`
  and `?view=net-9.0`): although `Dictionary<string, V>` internally uses a non-randomized string equality comparer (and
  switches on collision threshold), its public `Comparer` property unwraps that internal comparer and returns
  `EqualityComparer<string>.Default` when constructed with none, and `StringComparer.Ordinal` when explicitly passed
  `StringComparer.Ordinal` (which is distinct from `EqualityComparer<string>.Default`).
- Each map type's comparer property, in one table by open generic type (walked up the base chain so subclasses and
  concrete `FrozenDictionary` implementations match):
  - `Dictionary<K, V>.Comparer` (`system.collections.generic.dictionary-2.comparer?view=net-8.0`, `net-9.0`);
  - `SortedDictionary<K, V>.Comparer` (`system.collections.generic.sorteddictionary-2.comparer?view=net-8.0`, `net-9.0`);
  - `SortedList<K, V>.Comparer` (`system.collections.generic.sortedlist-2.comparer?view=net-8.0`, `net-9.0`);
  - `ImmutableDictionary<K, V>.KeyComparer` (`system.collections.immutable.immutabledictionary-2.keycomparer?view=net-8.0`, `net-9.0`);
  - `ImmutableSortedDictionary<K, V>.KeyComparer` (`system.collections.immutable.immutablesorteddictionary-2.keycomparer?view=net-8.0`, `net-9.0`);
  - `FrozenDictionary<K, V>.Comparer` (`system.collections.frozen.frozendictionary-2.comparer?view=net-8.0`, `net-9.0`);
  - `ConcurrentDictionary<K, V>.Comparer` (`system.collections.concurrent.concurrentdictionary-2.comparer?view=net-8.0`, `net-9.0`);
  - `OrderedDictionary<K, V>.Comparer` on net9.0 (`system.collections.generic.ordereddictionary-2.comparer?view=net-9.0`).
  - **Correction to original draft**: non-generic `System.Collections.SortedList` exposes **no** public comparer property
    (`system.collections.sortedlist?view=net-8.0`, `net-9.0`: its `IComparer` is private), `Hashtable.EqualityComparer`
    is `protected` (`system.collections.hashtable.equalitycomparer?view=net-8.0`, `net-9.0`), and
    `ReadOnlyDictionary<K, V>.Dictionary` is `protected` (`system.collections.objectmodel.readonlydictionary-2?view=net-8.0`, `net-9.0`).
    Writing those three therefore records no comparer; when a stored file does carry a comparer attribute, reading into
    any of them still honours it (`new SortedList(IComparer)`, `new Hashtable(IEqualityComparer)`, and
    `ReadOnlyDictionary` wrapping a `Dictionary<string, V>` built with the comparer).
- Missing or unknown cultures: `CultureInfo.GetCultureInfo(string, bool predefinedOnly)`
  (`https://learn.microsoft.com/en-us/dotnet/api/system.globalization.cultureinfo.getcultureinfo?view=net-8.0`, `net-9.0`)
  with `predefinedOnly: true` ensures an unknown or unavailable culture (including a synthetic BCP-47 tag like `zz-ZZ`
  or any non-invariant culture in globalization-invariant mode) throws `CultureNotFoundException` rather than silently
  synthesizing a fallback culture. The read wraps that in `DatabaseFileException` naming the culture. Invalid
  `CompareOptions` rejected by `StringComparer.Create(CultureInfo, CompareOptions)`
  (`https://learn.microsoft.com/en-us/dotnet/api/system.stringcomparer.create?view=net-8.0`, `net-9.0`) likewise throw
  `DatabaseFileException`.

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
5. **SQL** (`SqlType`, `XmlEngine.Sql`): `SqlMap` carries the `StoredComparer`, `SqlTypes.TryMap` passes it to `MakeMap`
   like the row reader does, `FromClass` uses the constructed map's actual comparer when its type exposes one (falling
   back to the stored attribute for types without a public comparer property), and `FromManifest` resolves the stored
   comparer through `StoredComparer` directly when reading without a class. The `comparer`, `culture` and `options`
   attributes are not columns. The schema manifest is unchanged.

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
- Map types that expose no public comparer property (`Hashtable`, non-generic `SortedList`, `ReadOnlyDictionary<K, V>`,
  `System.Collections.Specialized` maps, and user composition wrappers not inheriting from a table type): writing them
  records no attribute; reading a stored file that already carries one into them still honours it.
- A user's own sorted map subclass constructed with `Comparer<string>.Default` (no explicit `StringComparer`): default
  comparers write nothing, so the class keeps what its own parameterless constructor sets.

## 8. As built (2026-11-27)

- **Verdict**: **clean with named debt**. Removes the structural cause (comparer omitted on write, guessed on read) in
  the one writer (`XmlEngine.Mutations.cs`), one comparer codec (`StoredComparer.cs`), one comparer table
  (`ValueHelper.MapComparer`), and one map maker (`ValueHelper.MakeMap`), plus SQL (`XmlEngine.Sql.cs`, `SqlType.cs`),
  with zero type-name deserialization and zero public API changes. Named limits below are documented honestly.
- **Tests written first, seen red** (`tests/Xod.Tests/XodMapComparerTests.cs`): 26 of the initial 28 cases failed against
  the unfixed code (`7c2ccd4`); the 2 passing cases were the regression guards for default comparers and custom comparer
  classes writing no attribute. After fixing the review findings, the file holds 38 cases, all green on net8.0 and net9.0.
- **Guards proven by breaking each (all caught, then restored)**:
  1. Writer not calling `MapComparer(value).WriteTo(...)` (`XmlEngine.Mutations.cs`): 15 tests red.
  2. Maker ignoring `StoredComparer` (`ValueHelper.BuildMapMaker`): 20 tests red.
  3. `FrozenDictionary<,>` left out of `MapComparerTable` (`ValueHelper.cs`): 3 tests red (`All_built_in_map_types_preserve_OrdinalIgnoreCase` and both SQL cases).
  4. Default check removed before `IsWellKnownOrdinalComparer` (`StoredComparer.From`): 2 tests red (default dictionaries leaked `comparer="Ordinal"`).
  5. `predefinedOnly: false` instead of `true` (`StoredComparer.Resolve`): 2 tests red (`xx-not-a-culture` and `zz-ZZ` silently synthesized a fallback culture on Windows).
  6. SQL `TryMap` ignoring `map.Comparer` (`SqlType.cs`): 2 tests red (`SqlSchemaSource.Classes` and `Recorded`).
  7. Non-string key guard removed (`StoredComparer.Resolve`): 1 test red (`String_comparer_recorded_for_non_string_key_throws_DatabaseFileException`).
- **Independent review** (fresh read-only agent briefed with the diff and ISS-216):
  - *Fixed*:
    - Synthetic/non-predefined cultures (e.g. `new CultureInfo("zz-ZZ")`) or alternate sorts (`de-DE_phoneb`) previously
      wrote an attribute that `predefinedOnly: true` refused to read back on the same machine. `StoredComparer.From` now
      checks `CanRecreateCultureComparer` (`predefinedOnly: true` + `CompareInfo.Name` match + `StringComparer.Create`),
      recording nothing when a culture cannot be recreated cleanly.
    - `XmlEngine.Sql` `FromClass` passed the XML attribute rather than the constructed map's comparer, disagreeing with
      `db.Find` on pre-change rows of user subclasses with fixed comparers (`FixedCaseInsensitiveMap`, `Caseless`). Now
      uses `ValueHelper.MapComparer(map)` when `HasPublicMapComparer(map.GetType())` is true and falls back to the stored
      attribute only for types without a public comparer (`ReadOnlyDictionary`, `Hashtable`, non-generic `SortedList`,
      wrappers).
    - A user subclass with a case-insensitive parameterless constructor explicitly instantiated with
      `EqualityComparer<string>.Default` wrote nothing and silently collapsed keys on read. `BuildMapComparerReader` now
      inspects a subclass's parameterless default comparer once per type and records `Ordinal` when the subclass's default
      is not `EqualityComparer<string>.Default`.
    - `FromManifest` mapped `"enum"` keys to `typeof(object)`, producing `non-string keys (Object)` in the error; now
      passes `(isStringKey, keyTypeName)` to `StoredComparer.Resolve` so it reports `enum`.
    - Optional 2-arg constructor check switched from `IsOptional` to `HasDefaultValue` (avoids passing `Missing.Value`
      for `[Optional]` without a default expression).
    - Stray `culture` or `options` attributes without `comparer="culture"` are now rejected with `DatabaseFileException`.
    - Added tests for all of the above plus empty `FrozenDictionary`/`ImmutableDictionary`/`ImmutableSortedDictionary`/`SortedDictionary`,
      `OrderedDictionary<string, int>` defaults (net9.0), SQL unknown culture/non-string key/`XQ005` projection, and SQL
      map parameters.
  - *Noted / left out of scope*:
    - `FillMap` keeps its existing last-wins behaviour if a hand-edited file or cross-ICU move introduces duplicate keys
      under the resolved comparer.
    - Query-by-example (`XmlEngine.Examples.cs` / `ElementMatch`) matches maps by their serialized XML ordinally, so a
      default-comparer example matches a row with a `comparer` attribute while the reverse does not, and entry keys compare
      ordinally. Filed as `ISS-232`.
    - SQL `DISTINCT` / `GROUP BY` on MAP values (`SqlValues.ListKey`) keys by text form (entries), not comparer.
    - `conformance/format/read.mjs` ignores extra attributes on `collType="dictionary"` and still passes all fixtures.
    - Found while writing SQL parameter tests and filed separately: `ISS-230` (`SqlLexer.EndsOperand` omits
      `TokenKind.Parameter`, so `?['key']` lexes `['key']` as a quoted alias while `(?)['key']` works).
- **Doc citations**: recorded in section 2 (all official Microsoft Learn `net-8.0` and `net-9.0` pages).
- **Departures from the original draft plan, and why**:
  - Non-generic `System.Collections.SortedList` has no public comparer property in .NET 8/9 (private field only), and
    `ReadOnlyDictionary<K, V>.Dictionary` is `protected`; neither is reflected privately, so both record nothing on write
    while still honouring a stored comparer on read.
  - Added `ConcurrentDictionary<K, V>.Comparer` (net8.0/net9.0) and `OrderedDictionary<K, V>.Comparer` (net9.0) to the
    comparer table because both are standard .NET generic map types exposing public `Comparer` and a comparer constructor.
  - Used `CultureInfo.GetCultureInfo(name, predefinedOnly: true)` rather than the 1-arg overload because the 1-arg
    overload silently synthesizes fallback cultures for unknown BCP-47 tags such as `zz-ZZ` on Windows and ICU.
  - `FromManifest` resolves the stored comparer directly via `StoredComparer` rather than calling `MakeMap`, because it
    reads without a CLR class into `SqlMap`.
  - Site collections page is not modified here; publishing docs waits for the release.
- **Verification**:
  - Full Windows gate (`node tools/gate.mjs`): passed (`tests net8.0` 1031/1031, `conformance net8.0` 24/24,
    `tests net9.0` 1049/1049, `conformance net9.0` 24/24, format reader + fresh reader ok, `XodBench.Tests` 26/26,
    no machine details).
  - Linux container (`mcr.microsoft.com/dotnet/sdk:9.0` on a copy of the tree): full suite passed (1049/1049); invariant
    globalization mode (`DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`) confirmed `OrdinalIgnoreCase` and `InvariantCulture`
    maps read with their comparers intact while a `tr-TR` map fails with `DatabaseFileException` naming `tr-TR`.
  - Forward compatibility with `v2.1.0` (`24751e6`, built in a scratch worktree): read databases written by this change
    holding `OrdinalIgnoreCase`, `InvariantCulture`, `culture="tr-TR"`, `Ordinal`, and default maps across XML, JSON,
    and Binary; all 3 rows and every key read back with zero errors under `v2.1.0`'s default comparer.
- **Follow-up (2026-11-28, `ISS-232`, `ISS-233`):**
  - `ISS-232`: `StoredComparer.RemoveFrom` (one owner of `comparer`, `culture`, `options`) strips comparer attributes
    from `PropertyTypeCategory.Dictionary` elements in `XmlEngine.Examples.ExampleTestFor`, so find-by-example queries
    match rows with the same entries regardless of comparer (including pre-`TASK-115` rows), while entry text still
    compares ordinally and `Update` (`ElementEquals`) still persists comparer-only changes. Five new test cases in
    `XodMapComparerTests` (XML indexed/unindexed, JSON, Binary, empty maps, and built-in sorted/immutable/frozen maps)
    were seen red first (`38 passed, 5 failed`) and all four guard breaks caught (skipping `RemoveFrom` and leaving each
    of `comparer`, `culture`, `options` unstripped: each failed all 5 cases).
  - `ISS-233`: `PLAN-046` section 7.2 updated to specify a map element's optional `comparer`, `culture`, and `options`
    attributes, omission rules, reader validation rules, and 2.1.0 fallback behaviour.
