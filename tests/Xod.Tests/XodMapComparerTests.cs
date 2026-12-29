using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xod;
using Xunit;

namespace Xod.Tests
{
    /// <summary>
    /// ISS-216 (PLAN-099): a map reads back under its own comparer. Well-known string comparers (ordinal, invariant,
    /// and culture comparers with their CompareOptions) are recorded on the map element when written and passed to
    /// <c>ValueHelper.MakeMap</c> on reading (by the row readers and by SQL). Default comparers and user-defined
    /// comparer classes write no attribute, and an unknown or unavailable culture fails with a clear
    /// <see cref="DatabaseFileException"/> naming the culture.
    /// </summary>
    public class XodMapComparerTests : IDisposable
    {
        private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "xod-mapcmp-" + Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        private string NewPath(string name, string ext = ".xod")
        {
            string dir = Path.Combine(tempRoot, name);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "mc" + ext);
        }

        private static XElement FindMapElement(string dbPath, string propertyName)
        {
            string dir = Path.GetDirectoryName(dbPath);
            foreach (string page in Directory.GetFiles(dir, "*.xpag"))
            {
                var doc = XDocument.Load(page);
                var elem = doc.Descendants(propertyName).FirstOrDefault();
                if (elem != null) return elem;
            }
            return null;
        }

        private static void PatchMapElement(string dbPath, string propertyName, Action<XElement> mutate)
        {
            string dir = Path.GetDirectoryName(dbPath);
            foreach (string page in Directory.GetFiles(dir, "*.xpag"))
            {
                var doc = XDocument.Load(page);
                var elem = doc.Descendants(propertyName).FirstOrDefault();
                if (elem != null)
                {
                    mutate(elem);
                    doc.Save(page);
                    return;
                }
            }
            throw new InvalidOperationException($"Element '{propertyName}' not found under {dir}.");
        }

        public class DictRow
        {
            public int Id { get; set; }
            public Dictionary<string, int> Map { get; set; }
        }

        public class AllBuiltInRow
        {
            public int Id { get; set; }
            public Dictionary<string, int> Dict { get; set; }
            public SortedDictionary<string, int> Sorted { get; set; }
            public SortedList<string, int> SortedList { get; set; }
            public ImmutableDictionary<string, int> Immutable { get; set; }
            public ImmutableSortedDictionary<string, int> ImmutableSorted { get; set; }
            public IImmutableDictionary<string, int> ImmutableInterface { get; set; }
            public FrozenDictionary<string, int> Frozen { get; set; }
            public ConcurrentDictionary<string, int> Concurrent { get; set; }
#if NET9_0_OR_GREATER
            public OrderedDictionary<string, int> Ordered { get; set; }
#endif
            public IDictionary<string, int> DictInterface { get; set; }
            public IReadOnlyDictionary<string, int> ReadOnlyInterface { get; set; }
        }

        public class NonStringKeyRow
        {
            public int Id { get; set; }
            public Dictionary<int, string> Map { get; set; }
        }

        public class TargetFormatsRow
        {
            public int Id { get; set; }
            public SortedDictionary<string, int> Sorted { get; set; }
            public SortedList NonGenericSorted { get; set; }
            public Hashtable Table { get; set; }
            public ReadOnlyDictionary<string, int> ReadOnly { get; set; }
        }

        public sealed class CustomComparer : IEqualityComparer<string>
        {
            public bool Equals(string x, string y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
            public int GetHashCode(string obj) => StringComparer.OrdinalIgnoreCase.GetHashCode(obj ?? "");
        }

        // Subclass with a comparer constructor: keeps whatever well-known comparer it was written with.
        public sealed class CustomMutableMap : Dictionary<string, int>
        {
            public CustomMutableMap() { }
            public CustomMutableMap(IEqualityComparer<string> comparer) : base(comparer) { }
        }

        // Subclass with only a parameterless constructor setting its own comparer: keeps what its constructor sets.
        public sealed class FixedCaseInsensitiveMap : Dictionary<string, int>
        {
            public FixedCaseInsensitiveMap() : base(StringComparer.OrdinalIgnoreCase) { }
        }

        // Custom wrapper with (entries) and (entries, comparer) constructors.
        public sealed class CustomWrapperMap : IReadOnlyDictionary<string, int>
        {
            private readonly Dictionary<string, int> inner;
            public CustomWrapperMap(IEnumerable<KeyValuePair<string, int>> entries)
            {
                inner = new Dictionary<string, int>(entries);
            }
            public CustomWrapperMap(IEnumerable<KeyValuePair<string, int>> entries, IEqualityComparer<string> comparer)
            {
                inner = new Dictionary<string, int>(entries, comparer);
            }
            public IEqualityComparer<string> Comparer => inner.Comparer;
            public int this[string key] => inner[key];
            public IEnumerable<string> Keys => inner.Keys;
            public IEnumerable<int> Values => inner.Values;
            public int Count => inner.Count;
            public bool ContainsKey(string key) => inner.ContainsKey(key);
            public bool TryGetValue(string key, out int value) => inner.TryGetValue(key, out value);
            public IEnumerator<KeyValuePair<string, int>> GetEnumerator() => inner.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => inner.GetEnumerator();
        }

        // Subclass whose parameterless ctor is case-insensitive, plus a comparer ctor: if instantiated with
        // EqualityComparer<string>.Default, it must still record Ordinal so reading back does not collapse keys.
        public sealed class CaseInsensitiveByDefault : Dictionary<string, int>
        {
            public CaseInsensitiveByDefault() : base(StringComparer.OrdinalIgnoreCase) { }
            public CaseInsensitiveByDefault(IEqualityComparer<string> comparer) : base(comparer) { }
        }

        // Wrapper with ONLY a 2-arg (entries, comparer = null) constructor.
        public sealed class OptionalTwoArgWrapper : IReadOnlyDictionary<string, int>
        {
            private readonly Dictionary<string, int> inner;
            public OptionalTwoArgWrapper(IEnumerable<KeyValuePair<string, int>> entries, IEqualityComparer<string> comparer = null)
            {
                inner = new Dictionary<string, int>(entries, comparer);
            }
            public IEqualityComparer<string> Comparer => inner.Comparer;
            public int this[string key] => inner[key];
            public IEnumerable<string> Keys => inner.Keys;
            public IEnumerable<int> Values => inner.Values;
            public int Count => inner.Count;
            public bool ContainsKey(string key) => inner.ContainsKey(key);
            public bool TryGetValue(string key, out int value) => inner.TryGetValue(key, out value);
            public IEnumerator<KeyValuePair<string, int>> GetEnumerator() => inner.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => inner.GetEnumerator();
        }

        public enum ColorKey { Red = 1, Blue = 2 }

        public class EnumKeyRow
        {
            public int Id { get; set; }
            public Dictionary<ColorKey, int> Map { get; set; }
        }

        public class UserMapsRow
        {
            public int Id { get; set; }
            public CustomMutableMap Mutable { get; set; }
            public FixedCaseInsensitiveMap Fixed { get; set; }
            public CustomWrapperMap Wrapper { get; set; }
            public CaseInsensitiveByDefault DefaultCaseless { get; set; }
            public OptionalTwoArgWrapper OptionalTwoArg { get; set; }
        }

        public class ParentWithMap
        {
            public int Id { get; set; }
            public Dictionary<string, int> Tags { get; set; }
            public List<ChildItem> Children { get; set; }
        }

        public class ChildItem
        {
            public int Id { get; set; }
            public int ParentWithMapId { get; set; }
            public string Label { get; set; }
        }

        [Fact]
        public void Dictionary_with_OrdinalIgnoreCase_reads_back_case_insensitive()
        {
            string path = NewPath("dict-oic");
            using (var db = new XodContext(path))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["abc"] = 42 } });
                db.Flush();
            }

            var elem = FindMapElement(path, nameof(DictRow.Map));
            Assert.NotNull(elem);
            Assert.Equal("OrdinalIgnoreCase", elem.Attribute("comparer")?.Value);

            using (var db = new XodContext(path))
            {
                var row = db.Find<DictRow>(r => r.Id == 1);
                Assert.Equal(42, row.Map["ABC"]);
                Assert.Same(StringComparer.OrdinalIgnoreCase, row.Map.Comparer);
            }
        }

        [Fact]
        public void Dictionary_with_explicit_Ordinal_records_Ordinal_while_default_writes_nothing()
        {
            string pathDefault = NewPath("dict-default");
            using (var db = new XodContext(pathDefault))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int> { ["abc"] = 1 } });
                db.Flush();
            }
            var defaultElem = FindMapElement(pathDefault, nameof(DictRow.Map));
            Assert.NotNull(defaultElem);
            Assert.Null(defaultElem.Attribute("comparer"));
            Assert.Null(defaultElem.Attribute("culture"));
            Assert.Null(defaultElem.Attribute("options"));

            string pathOrdinal = NewPath("dict-ordinal");
            using (var db = new XodContext(pathOrdinal))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int>(StringComparer.Ordinal) { ["abc"] = 1 } });
                db.Flush();
            }
            var ordinalElem = FindMapElement(pathOrdinal, nameof(DictRow.Map));
            Assert.Equal("Ordinal", ordinalElem.Attribute("comparer")?.Value);
            using (var db = new XodContext(pathOrdinal))
            {
                var row = db.Find<DictRow>(r => r.Id == 1);
                Assert.Same(StringComparer.Ordinal, row.Map.Comparer);
            }
        }

        [Fact]
        public void SortedDictionary_with_InvariantCulture_keeps_invariant_order()
        {
            string path = NewPath("sorted-invariant");
            using (var db = new XodContext(path))
            {
                var map = new SortedDictionary<string, int>(StringComparer.InvariantCulture)
                {
                    ["apple"] = 1,
                    ["Banana"] = 2,
                    ["cherry"] = 3,
                };
                db.Insert(new AllBuiltInRow { Sorted = map });
                db.Flush();
            }

            var elem = FindMapElement(path, nameof(AllBuiltInRow.Sorted));
            Assert.Equal("InvariantCulture", elem.Attribute("comparer")?.Value);

            using (var db = new XodContext(path))
            {
                var row = db.Find<AllBuiltInRow>(r => r.Id == 1);
                // InvariantCulture sorts case-grouped ("apple", "Banana", "cherry"), unlike Ordinal ("Banana", "apple", "cherry").
                Assert.Equal(new[] { "apple", "Banana", "cherry" }, row.Sorted.Keys.ToArray());
                Assert.Same(StringComparer.InvariantCulture, row.Sorted.Comparer);
            }
        }

        [Fact]
        public void All_built_in_map_types_preserve_OrdinalIgnoreCase()
        {
            string path = NewPath("all-builtins");
            var seed = new[] { KeyValuePair.Create("alpha", 1), KeyValuePair.Create("Beta", 2) };
            using (var db = new XodContext(path))
            {
                var sorted = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var sortedList = new SortedList<string, int>(StringComparer.OrdinalIgnoreCase);
                var concurrent = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
#if NET9_0_OR_GREATER
                var ordered = new OrderedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
#endif
                foreach (var kv in seed)
                {
                    sorted[kv.Key] = kv.Value;
                    sortedList[kv.Key] = kv.Value;
                    concurrent[kv.Key] = kv.Value;
#if NET9_0_OR_GREATER
                    ordered[kv.Key] = kv.Value;
#endif
                }
                db.Insert(new AllBuiltInRow
                {
                    Dict = new Dictionary<string, int>(seed, StringComparer.OrdinalIgnoreCase),
                    Sorted = sorted,
                    SortedList = sortedList,
                    Immutable = ImmutableDictionary.CreateRange(StringComparer.OrdinalIgnoreCase, seed),
                    ImmutableSorted = ImmutableSortedDictionary.CreateRange(StringComparer.OrdinalIgnoreCase, seed),
                    ImmutableInterface = ImmutableDictionary.CreateRange(StringComparer.OrdinalIgnoreCase, seed),
                    Frozen = seed.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                    Concurrent = concurrent,
#if NET9_0_OR_GREATER
                    Ordered = ordered,
#endif
                    DictInterface = new Dictionary<string, int>(seed, StringComparer.OrdinalIgnoreCase),
                    ReadOnlyInterface = new Dictionary<string, int>(seed, StringComparer.OrdinalIgnoreCase),
                });
                db.Flush();
            }

            using (var db = new XodContext(path))
            {
                var row = db.Find<AllBuiltInRow>(r => r.Id == 1);
                Assert.Equal(1, row.Dict["ALPHA"]);
                Assert.Equal(1, row.Sorted["ALPHA"]);
                Assert.Equal(new[] { "alpha", "Beta" }, row.Sorted.Keys.ToArray());
                Assert.Equal(1, row.SortedList["ALPHA"]);
                Assert.Equal(1, row.Immutable["ALPHA"]);
                Assert.Equal(1, row.ImmutableSorted["ALPHA"]);
                Assert.Equal(new[] { "alpha", "Beta" }, row.ImmutableSorted.Keys.ToArray());
                Assert.Equal(1, row.ImmutableInterface["ALPHA"]);
                Assert.Equal(1, row.Frozen["ALPHA"]);
                Assert.Equal(1, row.Concurrent["ALPHA"]);
#if NET9_0_OR_GREATER
                Assert.Equal(1, row.Ordered["ALPHA"]);
#endif
                Assert.Equal(1, row.DictInterface["ALPHA"]);
                Assert.Equal(1, row.ReadOnlyInterface["ALPHA"]);
            }
        }

        [Fact]
        public void Culture_comparer_preserves_Turkish_i_rules_and_CompareOptions()
        {
            string path = NewPath("culture-tr");
            var trIgnoreCase = StringComparer.Create(CultureInfo.GetCultureInfo("tr-TR"), ignoreCase: true);
            var invIgnoreNonSpace = StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace);

            using (var db = new XodContext(path))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int>(trIgnoreCase) { ["i"] = 1, ["\u0131"] = 2 } });
                db.Insert(new DictRow { Map = new Dictionary<string, int>(invIgnoreNonSpace) { ["cafe"] = 7 } });
                db.Flush();
            }

            var elem = FindMapElement(path, nameof(DictRow.Map));
            Assert.Equal("culture", elem.Attribute("comparer")?.Value);
            Assert.Equal("tr-TR", elem.Attribute("culture")?.Value);
            Assert.Equal("IgnoreCase", elem.Attribute("options")?.Value);

            var saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            try
            {
                using var db = new XodContext(path);
                var tr = db.Find<DictRow>(r => r.Id == 1);
                // Turkish rules: dotted 'i' pairs with dotted '\u0130' (İ), dotless '\u0131' (ı) pairs with 'I'.
                Assert.Equal(1, tr.Map["\u0130"]);
                Assert.Equal(2, tr.Map["I"]);
                Assert.Equal(2, tr.Map.Count);

                var accent = db.Find<DictRow>(r => r.Id == 2);
                Assert.Equal(7, accent.Map["CAF\u00C9"]);
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        }

        [Fact]
        public void CurrentCulture_comparer_keeps_writing_culture_when_read_under_another_culture()
        {
            string path = NewPath("current-culture");
            var saved = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
                using (var db = new XodContext(path))
                {
                    db.Insert(new DictRow { Map = new Dictionary<string, int>(StringComparer.CurrentCultureIgnoreCase) { ["i"] = 1, ["\u0131"] = 2 } });
                    db.Flush();
                }

                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
                using (var db = new XodContext(path))
                {
                    var row = db.Find<DictRow>(r => r.Id == 1);
                    Assert.Equal(1, row.Map["\u0130"]);
                    Assert.Equal(2, row.Map["I"]);
                }
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        }

        [Fact]
        public void Default_comparers_write_no_comparer_attribute()
        {
            string path = NewPath("defaults-clean");
            var seed = new[] { KeyValuePair.Create("a", 1) };
            using (var db = new XodContext(path))
            {
                db.Insert(new AllBuiltInRow
                {
                    Dict = new Dictionary<string, int> { ["a"] = 1 },
                    Sorted = new SortedDictionary<string, int> { ["a"] = 1 },
                    SortedList = new SortedList<string, int> { ["a"] = 1 },
                    Immutable = ImmutableDictionary.CreateRange(seed),
                    ImmutableSorted = ImmutableSortedDictionary.CreateRange(seed),
                    Frozen = seed.ToFrozenDictionary(),
                    Concurrent = new ConcurrentDictionary<string, int>(seed),
#if NET9_0_OR_GREATER
                    Ordered = new OrderedDictionary<string, int> { ["a"] = 1 },
#endif
                });
                db.Flush();
            }

            foreach (string name in new[]
            {
                nameof(AllBuiltInRow.Dict),
                nameof(AllBuiltInRow.Sorted),
                nameof(AllBuiltInRow.SortedList),
                nameof(AllBuiltInRow.Immutable),
                nameof(AllBuiltInRow.ImmutableSorted),
                nameof(AllBuiltInRow.Frozen),
                nameof(AllBuiltInRow.Concurrent),
#if NET9_0_OR_GREATER
                nameof(AllBuiltInRow.Ordered),
#endif
            })
            {
                var elem = FindMapElement(path, name);
                Assert.NotNull(elem);
                Assert.Null(elem.Attribute("comparer"));
                Assert.Null(elem.Attribute("culture"));
                Assert.Null(elem.Attribute("options"));
            }
        }

        [Fact]
        public void Custom_comparer_class_writes_no_attribute_and_reads_with_default()
        {
            string path = NewPath("custom-comparer");
            using (var db = new XodContext(path))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int>(new CustomComparer()) { ["abc"] = 9 } });
                db.Flush();
            }

            var elem = FindMapElement(path, nameof(DictRow.Map));
            Assert.NotNull(elem);
            Assert.Null(elem.Attribute("comparer"));

            using (var db = new XodContext(path))
            {
                var row = db.Find<DictRow>(r => r.Id == 1);
                Assert.Equal(9, row.Map["abc"]);
                Assert.False(row.Map.ContainsKey("ABC"));
            }
        }

        [Theory]
        [InlineData("xx-not-a-culture")]
        [InlineData("zz-ZZ")]
        public void Unknown_culture_name_in_file_throws_DatabaseFileException_naming_culture(string badCulture)
        {
            string path = NewPath("bad-culture-" + badCulture);
            using (var db = new XodContext(path))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int> { ["abc"] = 1 } });
                db.Flush();
            }

            PatchMapElement(path, nameof(DictRow.Map), e =>
            {
                e.SetAttributeValue("comparer", "culture");
                e.SetAttributeValue("culture", badCulture);
                e.SetAttributeValue("options", "IgnoreCase");
            });

            using var db2 = new XodContext(path);
            var ex = Assert.Throws<DatabaseFileException>(() => db2.Find<DictRow>(r => r.Id == 1));
            Assert.Contains(badCulture, ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("System.StringComparer", null, null)]
        [InlineData("UnknownKind", null, null)]
        [InlineData("culture", null, "IgnoreCase")]
        [InlineData("culture", "en-US", null)]
        [InlineData("culture", "en-US", "BogusOption")]
        [InlineData("culture", "en-US", "Ordinal")]
        [InlineData("culture", "en-US", "99999")]
        [InlineData(null, "en-US", "IgnoreCase")]
        [InlineData("Ordinal", "en-US", null)]
        [InlineData("OrdinalIgnoreCase", null, "IgnoreCase")]
        public void Corrupt_comparer_attributes_throw_DatabaseFileException(string comparer, string culture, string options)
        {
            string path = NewPath("corrupt-" + Guid.NewGuid().ToString("N")[..6]);
            using (var db = new XodContext(path))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int> { ["abc"] = 1 } });
                db.Flush();
            }

            PatchMapElement(path, nameof(DictRow.Map), e =>
            {
                if (comparer != null) e.SetAttributeValue("comparer", comparer);
                if (culture != null) e.SetAttributeValue("culture", culture);
                if (options != null) e.SetAttributeValue("options", options);
            });

            using var db2 = new XodContext(path);
            Assert.Throws<DatabaseFileException>(() => db2.Find<DictRow>(r => r.Id == 1));
        }

        [Fact]
        public void String_comparer_recorded_for_non_string_key_throws_DatabaseFileException()
        {
            string path = NewPath("non-string-key");
            using (var db = new XodContext(path))
            {
                db.Insert(new NonStringKeyRow { Map = new Dictionary<int, string> { [1] = "one" } });
                db.Flush();
            }

            PatchMapElement(path, nameof(NonStringKeyRow.Map), e => e.SetAttributeValue("comparer", "OrdinalIgnoreCase"));

            using var db2 = new XodContext(path);
            Assert.Throws<DatabaseFileException>(() => db2.Find<NonStringKeyRow>(r => r.Id == 1));
        }

        [Fact]
        public void Stored_comparer_honoured_when_read_into_sorted_non_generic_hashtable_or_readonly_map()
        {
            string path = NewPath("target-formats");
            using (var db = new XodContext(path))
            {
                db.Insert(new TargetFormatsRow
                {
                    Sorted = new SortedDictionary<string, int> { ["abc"] = 1 },
                    NonGenericSorted = new SortedList { ["abc"] = "one" },
                    Table = new Hashtable { ["abc"] = "one" },
                    ReadOnly = new ReadOnlyDictionary<string, int>(new Dictionary<string, int> { ["abc"] = 1 }),
                });
                db.Flush();
            }

            // Simulate a file carrying comparer="OrdinalIgnoreCase" (e.g. written from a Dictionary or migrated).
            foreach (string name in new[]
            {
                nameof(TargetFormatsRow.Sorted),
                nameof(TargetFormatsRow.NonGenericSorted),
                nameof(TargetFormatsRow.Table),
                nameof(TargetFormatsRow.ReadOnly),
            })
            {
                PatchMapElement(path, name, e => e.SetAttributeValue("comparer", "OrdinalIgnoreCase"));
            }

            using var db2 = new XodContext(path);
            var row = db2.Find<TargetFormatsRow>(r => r.Id == 1);
            Assert.Equal(1, row.Sorted["ABC"]);
            Assert.Equal("one", row.NonGenericSorted["ABC"]);
            Assert.Equal("one", row.Table["ABC"]);
            Assert.Equal(1, row.ReadOnly["ABC"]);
        }

        [Fact]
        public void User_map_classes_use_comparer_constructors_when_present()
        {
            string path = NewPath("user-maps");
            using (var db = new XodContext(path))
            {
                db.Insert(new UserMapsRow
                {
                    Mutable = new CustomMutableMap(StringComparer.OrdinalIgnoreCase) { ["abc"] = 1 },
                    Fixed = new FixedCaseInsensitiveMap { ["abc"] = 2 },
                    Wrapper = new CustomWrapperMap(new[] { KeyValuePair.Create("abc", 3) }, StringComparer.OrdinalIgnoreCase),
                });
                db.Flush();
            }

            // CustomWrapperMap does not inherit from Dictionary<,>, so writing records no comparer; verify reading
            // honours its (entries, comparer) constructor when a stored file has comparer="OrdinalIgnoreCase".
            PatchMapElement(path, nameof(UserMapsRow.Wrapper), e => e.SetAttributeValue("comparer", "OrdinalIgnoreCase"));

            using var db2 = new XodContext(path);
            var row = db2.Find<UserMapsRow>(r => r.Id == 1);
            Assert.Equal(1, row.Mutable["ABC"]);
            Assert.Equal(2, row.Fixed["ABC"]);
            Assert.Equal(3, row.Wrapper["ABC"]);
            Assert.Same(StringComparer.OrdinalIgnoreCase, row.Wrapper.Comparer);
        }

        [Fact]
        public void Empty_map_preserves_its_comparer()
        {
            string path = NewPath("empty-map");
            using (var db = new XodContext(path))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) });
                db.Flush();
            }

            using var db2 = new XodContext(path);
            var row = db2.Find<DictRow>(r => r.Id == 1);
            Assert.Empty(row.Map);
            row.Map["abc"] = 5;
            Assert.Equal(5, row.Map["ABC"]);
        }

        [Fact]
        public void Update_that_changes_only_the_comparer_is_persisted()
        {
            string path = NewPath("update-comparer");
            using (var db = new XodContext(path))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int> { ["abc"] = 1 } });
                db.Update(new DictRow { Id = 1, Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["abc"] = 1 } });
                db.Flush();
            }

            using var db2 = new XodContext(path);
            var row = db2.Find<DictRow>(r => r.Id == 1);
            Assert.Equal(1, row.Map["ABC"]);
        }

        [Theory]
        [InlineData(StorageFormat.Xml, ".xod")]
        [InlineData(StorageFormat.Json, ".xodj")]
        [InlineData(StorageFormat.Binary, ".xodb")]
        public void Comparer_round_trips_in_all_storage_formats(StorageFormat format, string ext)
        {
            string path = NewPath("fmt-" + format, ext);
            var opts = new DatabaseOptions { StorageFormat = format };
            using (var db = new XodContext(path, null, opts))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["abc"] = 11 } });
                db.Flush();
            }

            using var db2 = new XodContext(path, null, opts);
            var row = db2.Find<DictRow>(r => r.Id == 1);
            Assert.Equal(11, row.Map["ABC"]);
        }

        [Fact]
        public void Non_standalone_entity_with_relations_reads_map_under_its_comparer()
        {
            string path = NewPath("non-standalone");
            using (var db = new XodContext(path))
            {
                db.Insert(new ParentWithMap
                {
                    Tags = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["env"] = 1 },
                    Children = new List<ChildItem> { new ChildItem { Label = "c1" } },
                });
                db.Flush();
            }

            using var db2 = new XodContext(path);
            var row = db2.Find<ParentWithMap>(r => r.Id == 1, include: "*");
            Assert.Equal(1, row.Tags["ENV"]);
            Assert.Single(row.Children);
        }

        [Theory]
        [InlineData(SqlSchemaSource.Classes)]
        [InlineData(SqlSchemaSource.Recorded)]
        public void Sql_select_preserves_map_comparer_and_attributes_are_not_columns(SqlSchemaSource source)
        {
            string path = NewPath("sql-" + source);
            using (var db = new XodContext(path))
            {
                db.Insert(new AllBuiltInRow
                {
                    Dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["abc"] = 42 },
                    Sorted = new SortedDictionary<string, int>(StringComparer.InvariantCulture) { ["apple"] = 1, ["Banana"] = 2, ["cherry"] = 3 },
                    Immutable = ImmutableDictionary.CreateRange(StringComparer.OrdinalIgnoreCase, new[] { KeyValuePair.Create("key", 7) }),
                    Frozen = new[] { KeyValuePair.Create("tag", 9) }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                });
                db.Flush();
            }

            using var db2 = new XodContext(path, null, new DatabaseOptions { SqlSchema = source });

            // Typed SQL projection passes the recorded comparer through SqlTypes -> ValueHelper.MakeMap.
            var typed = db2.Sql<AllBuiltInRow>("SELECT Dict, Sorted, Immutable, Frozen FROM AllBuiltInRow").Single();
            Assert.Equal(42, typed.Dict["ABC"]);
            Assert.Equal(new[] { "apple", "Banana", "cherry" }, typed.Sorted.Keys.ToArray());
            Assert.Equal(7, typed.Immutable["KEY"]);
            Assert.Equal(9, typed.Frozen["TAG"]);

            // Untyped SQL result map and SQL map subscript honour the comparer too.
            var untyped = db2.Sql("SELECT Dict, Dict['ABC'] AS Hit FROM AllBuiltInRow");
            var map = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object>>(untyped.Rows[0][0]);
            Assert.Equal(42L, map["ABC"]);
            Assert.Equal(42L, untyped.Rows[0][1]);

            // comparer, culture and options attributes on the map element are not exposed as columns.
            var allCols = db2.Sql("SELECT * FROM AllBuiltInRow").Columns.Select(c => c.Name).ToArray();
            Assert.DoesNotContain("comparer", allCols, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("culture", allCols, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("options", allCols, StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public void Synthetic_non_predefined_culture_writes_no_comparer_and_stays_readable()
        {
            string path = NewPath("synthetic-culture");
            // On ICU/Windows, new CultureInfo("zz-ZZ") succeeds as a synthetic culture; XOD must not record a
            // culture name that predefinedOnly:true cannot read back on the same machine.
            var synthetic = StringComparer.Create(new CultureInfo("zz-ZZ"), ignoreCase: true);
            using (var db = new XodContext(path))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int>(synthetic) { ["abc"] = 5 } });
                db.Flush();
            }

            var elem = FindMapElement(path, nameof(DictRow.Map));
            Assert.Null(elem.Attribute("comparer"));

            using var db2 = new XodContext(path);
            var row = db2.Find<DictRow>(r => r.Id == 1);
            Assert.Equal(5, row.Map["abc"]);
        }

        [Fact]
        public void Subclass_with_case_insensitive_default_keeps_case_sensitive_keys_when_constructed_with_default_comparer()
        {
            string path = NewPath("subclass-eq-default");
            using (var db = new XodContext(path))
            {
                var map = new CaseInsensitiveByDefault(EqualityComparer<string>.Default)
                {
                    ["abc"] = 1,
                    ["ABC"] = 2,
                };
                db.Insert(new UserMapsRow { DefaultCaseless = map });
                db.Flush();
            }

            var elem = FindMapElement(path, nameof(UserMapsRow.DefaultCaseless));
            Assert.Equal("Ordinal", elem.Attribute("comparer")?.Value);

            using var db2 = new XodContext(path);
            var row = db2.Find<UserMapsRow>(r => r.Id == 1);
            Assert.Equal(2, row.DefaultCaseless.Count);
            Assert.Equal(1, row.DefaultCaseless["abc"]);
            Assert.Equal(2, row.DefaultCaseless["ABC"]);
        }

        [Fact]
        public void Optional_two_arg_wrapper_works_with_and_without_stored_comparer()
        {
            string path = NewPath("optional-two-arg");
            using (var db = new XodContext(path))
            {
                db.Insert(new UserMapsRow
                {
                    OptionalTwoArg = new OptionalTwoArgWrapper(new[] { KeyValuePair.Create("abc", 7) }),
                });
                db.Flush();
            }

            // Without stored comparer: calls 2-arg ctor with default (null -> case-sensitive).
            using (var db2 = new XodContext(path))
            {
                var row = db2.Find<UserMapsRow>(r => r.Id == 1);
                Assert.Equal(7, row.OptionalTwoArg["abc"]);
                Assert.False(row.OptionalTwoArg.ContainsKey("ABC"));
            }

            // With stored comparer: calls 2-arg ctor with OrdinalIgnoreCase.
            PatchMapElement(path, nameof(UserMapsRow.OptionalTwoArg), e => e.SetAttributeValue("comparer", "OrdinalIgnoreCase"));
            using (var db3 = new XodContext(path))
            {
                var row = db3.Find<UserMapsRow>(r => r.Id == 1);
                Assert.Equal(7, row.OptionalTwoArg["ABC"]);
                Assert.Same(StringComparer.OrdinalIgnoreCase, row.OptionalTwoArg.Comparer);
            }
        }

        [Fact]
        public void Empty_immutable_frozen_and_sorted_maps_preserve_OrdinalIgnoreCase()
        {
            string path = NewPath("empty-all");
            using (var db = new XodContext(path))
            {
                db.Insert(new AllBuiltInRow
                {
                    Sorted = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                    Immutable = ImmutableDictionary.Create<string, int>(StringComparer.OrdinalIgnoreCase),
                    ImmutableSorted = ImmutableSortedDictionary.Create<string, int>(StringComparer.OrdinalIgnoreCase),
                    Frozen = Array.Empty<KeyValuePair<string, int>>().ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                });
                db.Flush();
            }

            using var db2 = new XodContext(path);
            var row = db2.Find<AllBuiltInRow>(r => r.Id == 1);
            Assert.Same(StringComparer.OrdinalIgnoreCase, row.Sorted.Comparer);
            Assert.Same(StringComparer.OrdinalIgnoreCase, row.Immutable.KeyComparer);
            Assert.Same(StringComparer.OrdinalIgnoreCase, row.ImmutableSorted.KeyComparer);
            Assert.Same(StringComparer.OrdinalIgnoreCase, row.Frozen.Comparer);
        }

        [Fact]
        public void Sql_FromClass_agrees_with_Find_on_pre_change_fixed_map_and_ReadOnlyDictionary()
        {
            string path = NewPath("sql-fromclass-agree");
            using (var db = new XodContext(path))
            {
                db.Insert(new UserMapsRow { Fixed = new FixedCaseInsensitiveMap { ["abc"] = 3 } });
                db.Insert(new TargetFormatsRow
                {
                    ReadOnly = new ReadOnlyDictionary<string, int>(new Dictionary<string, int> { ["abc"] = 8 }),
                });
                db.Flush();
            }

            // Simulate a pre-change row for FixedCaseInsensitiveMap (no comparer attribute on disk), and a stored
            // comparer on ReadOnlyDictionary.
            PatchMapElement(path, nameof(UserMapsRow.Fixed), e => e.Attribute("comparer")?.Remove());
            PatchMapElement(path, nameof(TargetFormatsRow.ReadOnly), e => e.SetAttributeValue("comparer", "OrdinalIgnoreCase"));

            using var db2 = new XodContext(path, null, new DatabaseOptions { SqlSchema = SqlSchemaSource.Classes });
            Assert.Equal(3, db2.Find<UserMapsRow>(r => r.Id == 1).Fixed["ABC"]);
            Assert.Equal(3L, db2.Sql("SELECT Fixed['ABC'] FROM UserMapsRow").Rows[0][0]);
            Assert.Equal(8L, db2.Sql("SELECT ReadOnly['ABC'] FROM TargetFormatsRow").Rows[0][0]);
        }

        [Theory]
        [InlineData(SqlSchemaSource.Classes)]
        [InlineData(SqlSchemaSource.Recorded)]
        public void Sql_refuses_unknown_culture_and_non_string_comparer_and_mismatched_projection(SqlSchemaSource source)
        {
            string badCulturePath = NewPath("sql-bad-culture-" + source);
            using (var db = new XodContext(badCulturePath))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int> { ["abc"] = 1 } });
                db.Flush();
            }
            PatchMapElement(badCulturePath, nameof(DictRow.Map), e =>
            {
                e.SetAttributeValue("comparer", "culture");
                e.SetAttributeValue("culture", "zz-ZZ");
                e.SetAttributeValue("options", "IgnoreCase");
            });
            using (var db2 = new XodContext(badCulturePath, null, new DatabaseOptions { SqlSchema = source }))
            {
                var ex = Assert.Throws<DatabaseFileException>(() => db2.Sql("SELECT Map FROM DictRow"));
                Assert.Contains("zz-ZZ", ex.Message, StringComparison.Ordinal);
            }

            string enumKeyPath = NewPath("sql-enum-key-" + source);
            using (var db = new XodContext(enumKeyPath))
            {
                db.Insert(new EnumKeyRow { Map = new Dictionary<ColorKey, int> { [ColorKey.Red] = 1 } });
                db.Flush();
            }
            PatchMapElement(enumKeyPath, nameof(EnumKeyRow.Map), e => e.SetAttributeValue("comparer", "OrdinalIgnoreCase"));
            using (var db2 = new XodContext(enumKeyPath, null, new DatabaseOptions { SqlSchema = source }))
            {
                var ex = Assert.Throws<DatabaseFileException>(() => db2.Sql("SELECT Map FROM EnumKeyRow"));
                Assert.DoesNotContain("(Object)", ex.Message, StringComparison.Ordinal);
            }

            // Valid string-keyed map with OrdinalIgnoreCase projected into an int-keyed DTO must fail with XQ005,
            // not blame the database file.
            string projPath = NewPath("sql-mismatch-proj-" + source);
            using (var db = new XodContext(projPath))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["1"] = 10 } });
                db.Flush();
            }
            using (var db2 = new XodContext(projPath, null, new DatabaseOptions { SqlSchema = source }))
            {
                var ex = Assert.Throws<XodSqlException>(() => db2.Sql<NonStringKeyRow>("SELECT Map FROM DictRow"));
                Assert.Equal("XQ005", ex.Code);
            }

            // SQL map parameter preserves its comparer for subscript lookup.
            using (var db2 = new XodContext(projPath, null, new DatabaseOptions { SqlSchema = source }))
            {
                var param = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["abc"] = 99 };
                var res = db2.Sql("SELECT (?)['ABC'] FROM DictRow", param);
                Assert.Equal(99L, res.Rows[0][0]);
            }
        }

        [Theory]
        [InlineData(StorageFormat.Xml, ".xod", true)]
        [InlineData(StorageFormat.Xml, ".xod", false)]
        [InlineData(StorageFormat.Json, ".xodj", true)]
        [InlineData(StorageFormat.Binary, ".xodb", true)]
        public void Query_by_example_ignores_map_comparer_attributes(StorageFormat format, string ext, bool indexing)
        {
            string path = NewPath($"example-{format}-{indexing}", ext);
            var opts = new DatabaseOptions { StorageFormat = format, EnableIndexing = indexing };
            var trIgnoreCase = StringComparer.Create(CultureInfo.GetCultureInfo("tr-TR"), CompareOptions.IgnoreCase);
            var enNone = StringComparer.Create(CultureInfo.GetCultureInfo("en-US"), CompareOptions.None);

            using (var db = new XodContext(path, null, opts))
            {
                // Row 1: default comparer (no comparer attribute, as in pre-TASK-115 rows).
                db.Insert(new DictRow { Map = new Dictionary<string, int> { ["alpha"] = 1 } });
                // Row 2: OrdinalIgnoreCase stored comparer.
                db.Insert(new DictRow { Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["beta"] = 2 } });
                // Row 3: culture comparer (writes comparer="culture", culture="tr-TR", options="IgnoreCase").
                db.Insert(new DictRow { Map = new Dictionary<string, int>(trIgnoreCase) { ["gamma"] = 3 } });
                db.Flush();
            }

            using var db2 = new XodContext(path, null, opts);

            // Example with OrdinalIgnoreCase, InvariantCulture, Ordinal, and culture comparer matches a row with no comparer attribute.
            Assert.Equal(1, Assert.Single(db2.Query(new DictRow { Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["alpha"] = 1 } })).Id);
            Assert.Equal(1, Assert.Single(db2.Query(new DictRow { Map = new Dictionary<string, int>(StringComparer.InvariantCulture) { ["alpha"] = 1 } })).Id);
            Assert.Equal(1, Assert.Single(db2.Query(new DictRow { Map = new Dictionary<string, int>(StringComparer.Ordinal) { ["alpha"] = 1 } })).Id);
            Assert.Equal(1, Assert.Single(db2.Query(new DictRow { Map = new Dictionary<string, int>(trIgnoreCase) { ["alpha"] = 1 } })).Id);

            // Example with another comparer matches a row stored under OrdinalIgnoreCase or culture comparer.
            Assert.Equal(2, Assert.Single(db2.Query(new DictRow { Map = new Dictionary<string, int>(StringComparer.InvariantCulture) { ["beta"] = 2 } })).Id);
            Assert.Equal(2, Assert.Single(db2.Query(new DictRow { Map = new Dictionary<string, int>(enNone) { ["beta"] = 2 } })).Id);
            Assert.Equal(3, Assert.Single(db2.Query(new DictRow { Map = new Dictionary<string, int>(enNone) { ["gamma"] = 3 } })).Id);
            Assert.Equal(3, Assert.Single(db2.Query(new DictRow { Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["gamma"] = 3 } })).Id);

            // Multi-example query goes through the same matcher.
            var multi = db2.Query(new[]
            {
                new DictRow { Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["alpha"] = 1 } },
                new DictRow { Map = new Dictionary<string, int>(enNone) { ["gamma"] = 3 } },
            }).Select(r => r.Id).OrderBy(id => id).ToArray();
            Assert.Equal(new[] { 1, 3 }, multi);

            // Entries still compare ordinally; mismatched value or key case does not match.
            Assert.Empty(db2.Query(new DictRow { Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["alpha"] = 99 } }));
            Assert.Empty(db2.Query(new DictRow { Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["ALPHA"] = 1 } }));
        }

        [Fact]
        public void Empty_and_built_in_maps_in_example_query_ignore_comparer()
        {
            string path = NewPath("example-empty-builtin");
            var trIgnoreCase = StringComparer.Create(CultureInfo.GetCultureInfo("tr-TR"), CompareOptions.IgnoreCase);

            using (var db = new XodContext(path))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int>() });
                db.Insert(new DictRow { Map = new Dictionary<string, int> { ["x"] = 1 } });
                db.Insert(new AllBuiltInRow
                {
                    Sorted = new SortedDictionary<string, int> { ["k"] = 1 },
                    Immutable = ImmutableDictionary.CreateRange(new[] { KeyValuePair.Create("k", 2) }),
                    Frozen = new[] { KeyValuePair.Create("k", 3) }.ToFrozenDictionary(),
                });
                db.Flush();
            }

            using var db2 = new XodContext(path);

            // Empty map with OrdinalIgnoreCase or culture comparer matches only the empty map row, not the non-empty one.
            Assert.Equal(1, Assert.Single(db2.Query(new DictRow { Map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) })).Id);
            Assert.Equal(1, Assert.Single(db2.Query(new DictRow { Map = new Dictionary<string, int>(trIgnoreCase) })).Id);

            // Built-in sorted, immutable and frozen map properties in an example ignore comparer attributes too.
            Assert.Equal(1, Assert.Single(db2.Query(new AllBuiltInRow
            {
                Sorted = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["k"] = 1 },
            })).Id);
            Assert.Equal(1, Assert.Single(db2.Query(new AllBuiltInRow
            {
                Immutable = ImmutableDictionary.CreateRange(StringComparer.InvariantCulture, new[] { KeyValuePair.Create("k", 2) }),
            })).Id);
            Assert.Equal(1, Assert.Single(db2.Query(new AllBuiltInRow
            {
                Frozen = new[] { KeyValuePair.Create("k", 3) }.ToFrozenDictionary(trIgnoreCase),
            })).Id);
        }

        // ISS-230: subscripting a SQL parameter (?['key'] or @m['key']) must lex '[' as a subscript rather than a
        // quoted alias, while explicit AS [Alias] and double-quoted / bare aliases keep working.
        [Theory]
        [InlineData(SqlSchemaSource.Classes)]
        [InlineData(SqlSchemaSource.Recorded)]
        public void Sql_parameter_subscript_works_without_parentheses_and_keeps_alias_syntax(SqlSchemaSource source)
        {
            string path = NewPath("sql-param-subscript-" + source);
            using (var db = new XodContext(path))
            {
                db.Insert(new DictRow { Map = new Dictionary<string, int> { ["seed"] = 1 } });
                db.Flush();
            }

            using var db2 = new XodContext(path, null, new DatabaseOptions { SqlSchema = source });

            var ignoreCase = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["abc"] = 99 };
            var caseSensitive = new Dictionary<string, int> { ["abc"] = 7 };
            var trIgnoreCase = StringComparer.Create(CultureInfo.GetCultureInfo("tr-TR"), CompareOptions.IgnoreCase);
            var turkishMap = new Dictionary<string, int>(trIgnoreCase) { ["i"] = 11, ["\u0131"] = 22 };
            var arr = new[] { 10, 20, 30 };

            // Positional ?['key'] and named @m['key'] honour the parameter map's comparer.
            var posRes = db2.Sql("SELECT ?['ABC'] AS Hit FROM DictRow", ignoreCase);
            Assert.Equal("Hit", posRes.Columns[0].Name);
            Assert.Equal(99L, posRes.Rows[0][0]);

            var namedRes = db2.Sql("SELECT @m['ABC'] AS Hit, @cs['abc'] AS Exact, @cs['ABC'] AS Miss FROM DictRow",
                new Dictionary<string, object> { ["m"] = ignoreCase, ["cs"] = caseSensitive });
            Assert.Equal(99L, namedRes.Rows[0][0]);
            Assert.Equal(7L, namedRes.Rows[0][1]);
            Assert.Null(namedRes.Rows[0][2]);

            // Culture comparer on a SQL parameter.
            var trRes = db2.Sql("SELECT @tr['\u0130'] AS Dotted, @tr['I'] AS Dotless FROM DictRow",
                new Dictionary<string, object> { ["tr"] = turkishMap });
            Assert.Equal(11L, trRes.Rows[0][0]);
            Assert.Equal(22L, trRes.Rows[0][1]);

            // Array/list parameter subscripting (1-based in XOD SQL).
            var arrPos = db2.Sql("SELECT ?[1], ?[3] FROM DictRow", arr, arr);
            Assert.Equal(10L, arrPos.Rows[0][0]);
            Assert.Equal(30L, arrPos.Rows[0][1]);

            var arrNamed = db2.Sql("SELECT @a[2] FROM DictRow",
                new Dictionary<string, object> { ["a"] = arr });
            Assert.Equal(20L, arrNamed.Rows[0][0]);

            // Explicit AS [Alias], double-quoted alias, and bare alias on parameters still return the parameter itself.
            var aliasPos = db2.Sql("SELECT ? AS [BracketAlias], ? \"QuotedAlias\", ? BareAlias FROM DictRow",
                ignoreCase, ignoreCase, ignoreCase);
            Assert.Equal(new[] { "BracketAlias", "QuotedAlias", "BareAlias" }, aliasPos.Columns.Select(c => c.Name).ToArray());
            for (int col = 0; col < 3; col++)
            {
                var mapVal = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object>>(aliasPos.Rows[0][col]);
                Assert.Equal(99L, mapVal["ABC"]);
            }

            var aliasNamed = db2.Sql("SELECT @m AS [NamedBracket], @m \"NamedQuoted\", @m NamedBare FROM DictRow",
                new Dictionary<string, object> { ["m"] = ignoreCase });
            Assert.Equal(new[] { "NamedBracket", "NamedQuoted", "NamedBare" }, aliasNamed.Columns.Select(c => c.Name).ToArray());
            for (int col = 0; col < 3; col++)
            {
                var mapVal = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object>>(aliasNamed.Rows[0][col]);
                Assert.Equal(99L, mapVal["ABC"]);
            }
        }
    }
}
