# PLAN-101: `[DefaultValue]` is not read, and its dead paths go

- **Task ID**: `TASK-117`
- **Status**: Done (2026-11-27). Option A decided 2026-11-27: `[DefaultValue]` is not a feature, since an
  initializer in the class declaration already gives a property its default.
- **Issues**: `ISS-118`; affects `ISS-161`
- **Related**: `PLAN-060` (the schema manifest's `default`)

## 1. What is there

`PropertyInfoItem.DefaultValue` is meant to hold a property's `[DefaultValue]`. Nothing in `src/Xod` assigns it, so
every reader of it is dead code:

- `StoredValue.ReadBackOfMissing` and `StoredValue` line 69 (what a row may leave out);
- `XmlEngine.Queries` line 670 (a read sets it on a property the row leaves out);
- `PropertyService` line 617 (`TypeMetadata.HasDefaultValueProperties`), which `XmlEngine.Queries` lines 209 and 437
  check to keep a type off the fast reader; it is always false.

An `int` stored as 0 under `[DefaultValue(5)]` reads back 0.

**XOD 1.x never honoured it either.** In `xod.core` and `xod`, `PropertyInfoItem.DefaultValue` (`Models.cs:471`) is
likewise never assigned. The read at `XmlEngine.cs:948` is dead, and the only code that reads the attribute is the
public helper `ValueHelper.Default(Type)`, which nothing in the engine calls. Checked 2026-11-27 by searching both
repositories for every assignment. So no version of XOD has stored or read a value by `[DefaultValue]`, and no user's
data depends on it.

`ValueHelper.Default(Type)` and `Default<T>()` in `xod2` (`Helpers/ValueHelper.cs:18`, `:55`) are public and do read
the attribute: they make an instance and set each scalar property that has one. The engine doesn't call them.

## 2. The cause

**`[DefaultValue]` looks supported because code reads a field that nothing fills: a feature was half-ported from 1.x,
where it was already dead. The change makes the half-feature impossible by removing the field and its readers, so
there is one rule for what a missing value reads as, the one the engine already applies: what a new instance of the
class holds (its initializer).**

## 3. The decision

| | A. Not a feature (recommended) | B. A feature |
|---|---|---|
| What a missing value reads as | What a new instance holds (`public int Count { get; set; } = 5;`) | `[DefaultValue]` when present, otherwise what a new instance holds |
| Existing data | Unchanged | **Changes silently.** A row written by any version leaves a value out when a read gives it back. Today a 0 is left out, because a read gives 0. Under B the same row reads 5, and nothing can tell such a 0 apart from a value never set. |
| Work | Remove dead code; docs | Assign the field in `PropertyService` from the attribute, convert its value to the property's type, and decide whether old rows should read 0 or 5 (they can't be told apart) |
| `ISS-161` | Simpler: one rule, the initializer's | Two rules in the manifest |

**Decided: A** (2026-11-27). It changes no behaviour, since the paths it removes never ran. An initializer already does what
`[DefaultValue]` suggests, and the reader already honours it. B would change what existing rows read as, with no way
to tell which rows are affected. That is a data change disguised as a feature.

Under B, this plan would be replaced: `PropertyService` assigns `DefaultValue` from the attribute (converted with
`ValueHelper.ParseScalar` to the property type, refused at registration when it doesn't convert), the writer leaves a
value out only when it equals the default, and the release notes say how rows written before read now.

## 4. The change (option A)

1. Remove `PropertyInfoItem.DefaultValue`, `TypeMetadata.HasDefaultValueProperties`, and their readers in
   `StoredValue`, `XmlEngine.Queries` and `PropertyService`. `StoredValue.ReadBackOfMissing` keeps only the
   new-instance branch. Its doc comment and the class doc at `StoredValue.cs:5-12` drop the `DefaultValue` clause.
2. **`ValueHelper.Default(Type)` / `Default<T>()`**: public, so removing them breaks callers, and the version doesn't
   change. They stay, with a doc comment saying they make an instance with `[DefaultValue]` applied and that storage
   doesn't use the attribute. Removing them is filed for the next major version.
3. **Registration doesn't warn** about `[DefaultValue]`: it is a standard attribute that other libraries (JSON
   serializers, designers) read, and a class may carry it for them.
4. Correct the claims where they are written: the comment at the top of `XodStoredValueTests.cs` (lines 1-4 and 15,
   which say a `[DefaultValue]` keeps a type off the fast writer and is what a read gives), and `ISS-161`'s fix
   direction.

## 5. Tests

The behaviour doesn't change, so no test can be red against the code before. What the tests do instead:

- **Pin the behaviour** in `XodStoredValueTests`: under `[DefaultValue(5)]`, an `int` stored as 0 reads 0 after a
  reopen, in buffered and direct mode. A row written without the property (an older class) reads the initializer's
  value, and 0 without one.
- **Prove the pin**: assigning `DefaultValue` from the attribute in `PropertyService`, as B would, turns it red. That
  is done before the field is removed, and the output kept.
- The fast-reader choice doesn't move: `HasDefaultValueProperties` was always false, so a type with `[DefaultValue]`
  already took the fast reader where its other properties allowed it.

## 6. Docs

- `MIGRATION-GUIDE.md`: `[DefaultValue]` is not read by XOD, in 1.x or 2.x. Use an initializer.
- The site's attributes page: the same sentence, under the attributes XOD doesn't read.
- `RELEASE-NOTES-NEXT.md`: none needed for behaviour. One line under docs if the attributes page changes.

## 7. Done means

- The decision recorded in this plan.
- Option A carried out, the pin proven by breaking it, the gate green.
- `ISS-118` resolved: "Not a feature: never read in any version; dead paths removed". `ISS-161`'s direction updated.

## 8. As built (2026-11-27)

- **The pin**: `XodStoredValueTests.DefaultValue_is_not_read_and_a_missing_value_reads_as_the_initializer`, in
  direct and buffered mode. It writes rows under `[DefaultValue(5)]`, then takes two properties out of a row in the
  page file, as a row written before they existed. A stored 0 reads 0. A missing property reads its initializer (3),
  or 0 without one. **Proven by breaking**: with `DefaultValue` assigned from the attribute in `PropertyService`, as
  option B would, both cases fail (`Expected: 0, Actual: 5`). Then the code was put back.
- **Removed**: `PropertyInfoItem.DefaultValue`, `TypeMetadata.HasDefaultValueProperties` and `PropertyService`'s
  `hasDefaults`, which also fed `isPureScalarStandalone`; that term was always true, so the fast writer and reader
  choices don't move. Also the `StoredValue.IsLeftOut` clause, the `ReadBackOfMissing` branch, and the
  `XmlEngine.Queries` read and two checks.
- **Kept**: `ValueHelper.Default(Type)` / `Default<T>()`, public, now documented as helpers that storage doesn't use.
- **Docs**: `MIGRATION-GUIDE.md` section 2. The site's attributes page gets the same sentence at the release, with
  the other site docs.
- The gate.
