using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xod;
using Xunit;

namespace Xod.Tests
{
    /// <summary>
    /// ISS-201: an <c>object</c> property holding a collection is refused when it is written. No collection reads back
    /// from an <c>object</c> property (a read takes a collection's item type from the declared type, which names none),
    /// yet one was written, and read back null: a list, an array, a map, and a <c>HashSet&lt;T&gt;</c> or a subclass of a
    /// list, which a declared property can't be either (ISS-184).
    /// </summary>
    public class XodObjectCollectionTests : IDisposable
    {
        private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "xod-objcoll-" + Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        public class OcRow
        {
            public int Id { get; set; }
            public string Name { get; set; }
            public object Payload { get; set; }
        }

        public class OcWords : List<string> { }

        private XodContext Open(string name)
        {
            string dir = Path.Combine(tempRoot, name);
            Directory.CreateDirectory(dir);
            return new XodContext(Path.Combine(dir, "oc.xod"));
        }

        [Fact]
        public void A_set_held_by_an_object_property_is_refused_and_nothing_is_written()
        {
            using var db = Open("set");
            var e = Assert.ThrowsAny<XodException>(() => db.Insert(new OcRow { Name = "a", Payload = new HashSet<int> { 1, 2 } }));
            Assert.Contains("Payload", e.Message);
            Assert.Contains("can't read a collection back from an object", e.Message);
            Assert.Empty(db.Select<OcRow>());
        }

        [Fact]
        public void A_subclass_of_a_list_held_by_an_object_property_is_refused()
        {
            using var db = Open("subclass");
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcRow { Name = "a", Payload = new OcWords { "x" } }));
            Assert.Empty(db.Select<OcRow>());
        }

        [Fact]
        public void An_update_to_such_a_value_is_refused_and_the_row_kept()
        {
            using var db = Open("update");
            db.Insert(new OcRow { Name = "a" });
            var row = db.Find<OcRow>(r => r.Id == 1);
            row.Name = "b";
            row.Payload = new HashSet<string> { "x" };
            Assert.ThrowsAny<XodException>(() => db.Update(row));
            Assert.Equal("a", db.Find<OcRow>(r => r.Id == 1)?.Name);
        }

        // A list, an array and a map, which a declared property can be, read back null from an object property too.
        [Fact]
        public void A_list_an_array_or_a_map_held_by_an_object_property_is_refused()
        {
            using var db = Open("list");
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcRow { Name = "a", Payload = new List<string> { "x", "y" } }));
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcRow { Name = "b", Payload = new[] { 1, 2 } }));
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcRow { Name = "c", Payload = new Dictionary<string, int> { ["k"] = 1 } }));
            Assert.Empty(db.Select<OcRow>());
        }

        public class OcGood
        {
            public int Id { get; set; }
            public string Name { get; set; }
        }

        public struct OcPoint
        {
            public int X { get; set; }
        }

        public class OcBag
        {
            public int Id { get; set; }
            public List<object> Items { get; set; }
        }

        // ISS-217: an item of a List<object> is an object too. A collection there was written as a row of its own type,
        // which failed with a raw XmlException (a generic type's name holds a backtick) naming nothing.
        [Fact]
        public void A_collection_in_a_list_of_object_is_refused_naming_the_property()
        {
            using var db = Open("bag");
            var e = Assert.ThrowsAny<XodException>(() => db.Insert(new OcBag
            {
                Items = new List<object> { new OcGood { Name = "kept out" }, new HashSet<int> { 1 } }
            }));
            Assert.Contains("Items", e.Message);
            Assert.Contains("can't read a collection back from an object", e.Message);
            Assert.Empty(db.Select<OcBag>());
            Assert.Empty(db.Select<OcGood>());
        }

        public class OcMap
        {
            public int Id { get; set; }
            public System.Collections.Hashtable Values { get; set; }
        }

        // A map's value is stored as text: a collection there read back null. A map that names its types holds values
        // read back from text alone (ISS-220, below); one that names none, a Hashtable, is checked as it is written.
        [Fact]
        public void A_collection_as_a_map_value_is_refused_naming_the_property()
        {
            using var db = Open("map");
            var e = Assert.ThrowsAny<XodException>(() => db.Insert(new OcMap
            {
                Values = new System.Collections.Hashtable { ["set"] = new HashSet<int> { 1 } }
            }));
            Assert.Contains("Values", e.Message);
            Assert.Empty(db.Select<OcMap>());
        }

        // ISS-218: a list of object holds rows of a class. A string or a number there was written as a row of its own
        // type and read back as a bare object, with no error.
        [Fact]
        public void A_string_or_a_number_in_a_list_of_object_is_refused_naming_the_property()
        {
            using var db = Open("bag-scalar");
            var e = Assert.ThrowsAny<XodException>(() => db.Insert(new OcBag { Items = new List<object> { "s" } }));
            Assert.Contains("Items", e.Message);
            Assert.Contains("String", e.Message);
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcBag { Items = new List<object> { new OcGood { Name = "g" }, 5 } }));
            // Any value: a number outside the scalars, a struct, a pair (each read back as its default, or failed raw).
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcBag { Items = new List<object> { (Half)1.5 } }));
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcBag { Items = new List<object> { new System.Numerics.BigInteger(9) } }));
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcBag { Items = new List<object> { new OcPoint { X = 3 } } }));
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcBag { Items = new List<object> { new KeyValuePair<string, int>("k", 1) } }));
            Assert.Empty(db.Select<OcBag>());
            Assert.Empty(db.Select<OcGood>());
        }

        // A list of object still holds rows of a class.
        [Fact]
        public void A_class_in_a_list_of_object_is_written()
        {
            using var db = Open("bag-class");
            db.Insert(new OcBag { Items = new List<object> { new OcGood { Name = "g" } } });
            Assert.Single(db.Select<OcBag>());
            Assert.Equal("g", db.Select<OcGood>().Single().Name);
        }

        // ISS-190: an item of a list of object is linked by its own type. Decided by the declared type, object, which has
        // no key, a stored row in the list was created again: the insert, and any update of the parent, threw
        // ReservedPrimaryKeyException.
        [Fact]
        public void A_stored_row_in_a_list_of_object_is_linked_and_the_parent_can_be_updated()
        {
            string dir = Path.Combine(tempRoot, "bag-linked");
            using (var db = Open("bag-linked"))
            {
                db.Insert(new OcGood { Name = "stored" });
                db.Insert(new OcBag { Items = new List<object> { db.Find<OcGood>(g => g.Id == 1) } });
                Assert.Single(db.Select<OcGood>());

                var bag = db.Find<OcBag>(b => b.Id == 1);
                bag.Items.Add(new OcGood { Name = "new" });
                Assert.True(db.Update(bag));
                Assert.Equal(new[] { "new", "stored" }, db.Select<OcGood>().Select(g => g.Name).OrderBy(n => n).ToArray());
            }
            using (var db = new XodContext(Path.Combine(dir, "oc.xod")))
            {
                var bag = db.Find<OcBag>(b => b.Id == 1);
                Assert.Equal(new[] { "stored", "new" }, bag.Items.Cast<OcGood>().Select(g => g.Name).ToArray());
                Assert.True(db.Update(bag));
                Assert.Equal(2, db.Count<OcGood>());

                // A row of a keyed type is linked, not owned: the parent's delete keeps it (ISS-187).
                db.Delete(bag);
                Assert.Equal(2, db.Count<OcGood>());
            }
        }

        // ISS-219: an object property reads back a row of a class. A string or a number was written, and every read of
        // the row threw (AnynomousTypeException); a double, a date or a Guid read back null.
        [Fact]
        public void A_string_or_a_value_in_an_object_property_is_refused_naming_the_property()
        {
            using var db = Open("scalar");
            var e = Assert.ThrowsAny<XodException>(() => db.Insert(new OcRow { Name = "a", Payload = "text" }));
            Assert.Contains("Payload", e.Message);
            Assert.Contains("[GenericTypeProperty]", e.Message);
            foreach (object value in new object[] { 5, 2.5, DateTime.UnixEpoch, Guid.NewGuid(), new OcPoint { X = 1 } })
                Assert.ThrowsAny<XodException>(() => db.Insert(new OcRow { Name = "b", Payload = value }));
            Assert.Empty(db.Select<OcRow>());

            // An update to one is refused too, and the row kept.
            db.Insert(new OcRow { Name = "kept" });
            var row = db.Find<OcRow>(r => r.Name == "kept");
            row.Name = "changed";
            row.Payload = 7;
            Assert.ThrowsAny<XodException>(() => db.Update(row));
            Assert.Equal("kept", db.Find<OcRow>(r => r.Id == row.Id)?.Name);
        }

        // An object property still holds a row of a class, and reads it back.
        [Fact]
        public void A_class_in_an_object_property_is_written_and_read_back()
        {
            string dir = Path.Combine(tempRoot, "class");
            using (var db = Open("class"))
                db.Insert(new OcRow { Name = "a", Payload = new OcGood { Name = "g" } });
            using (var db = new XodContext(Path.Combine(dir, "oc.xod")))
                Assert.Equal("g", Assert.IsType<OcGood>(db.Find<OcRow>(r => r.Id == 1).Payload).Name);
        }

        public class OcTyped
        {
            public int Id { get; set; }
            public string Kind { get; set; }
            [GenericTypeProperty(nameof(Kind))]
            public object Payload { get; set; }
        }

        public class OcTypedNowhere
        {
            public int Id { get; set; }
            [GenericTypeProperty("NoSuchProperty")]
            public object Payload { get; set; }
        }

        // A value [GenericTypeProperty] doesn't type is refused: a null or unknown name, another type's name, or a property
        // the attribute names that isn't there. Each was written, and every read of the row threw (AnynomousTypeException,
        // FormatException) (review of ISS-219).
        [Fact]
        public void A_value_its_generic_type_property_does_not_name_is_refused()
        {
            using var db = Open("typed-wrong");
            var e = Assert.ThrowsAny<XodException>(() => db.Insert(new OcTyped { Kind = null, Payload = "text" }));
            Assert.Contains("'Kind'", e.Message);
            Assert.Contains("System.String", e.Message);
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcTyped { Kind = typeof(int).FullName, Payload = "abc" }));
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcTyped { Kind = typeof(int).FullName, Payload = 2.5 }));
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcTyped { Kind = "Nope.Nope", Payload = 5 }));
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcTyped { Kind = typeof(object).FullName, Payload = new OcGood { Name = "g" } }));
            Assert.ThrowsAny<XodException>(() => db.Insert(new OcTypedNowhere { Payload = "text" }));
            Assert.Empty(db.Select<OcTyped>());

            // A class named by its full name is written, and read back.
            db.Insert(new OcTyped { Kind = typeof(OcGood).FullName, Payload = new OcGood { Name = "g" } });
            Assert.Equal("g", Assert.IsType<OcGood>(db.Select<OcTyped>().Single().Payload).Name);
        }

        // An object property whose [GenericTypeProperty] names the value's type reads a value back by it, so it is written.
        [Fact]
        public void A_value_typed_by_its_generic_type_property_is_written_and_read_back()
        {
            string dir = Path.Combine(tempRoot, "typed");
            using (var db = Open("typed"))
            {
                db.Insert(new OcTyped { Kind = typeof(string).FullName, Payload = "text" });
                db.Insert(new OcTyped { Kind = typeof(int).FullName, Payload = 5 });
            }
            using (var db = new XodContext(Path.Combine(dir, "oc.xod")))
            {
                Assert.Equal("text", db.Find<OcTyped>(r => r.Id == 1).Payload);
                Assert.Equal(5, db.Find<OcTyped>(r => r.Id == 2).Payload);
            }
        }

        public class OcObjectValues
        {
            public int Id { get; set; }
            public Dictionary<string, object> Values { get; set; }
        }

        public class OcObjectKeys
        {
            public int Id { get; set; }
            public Dictionary<object, int> Counts { get; set; }
        }

        public class OcSortedObjectKeys
        {
            public int Id { get; set; }
            public SortedDictionary<object, int> Counts { get; set; }
        }

        public class OcListOfObjectMaps
        {
            public int Id { get; set; }
            public List<IReadOnlyDictionary<string, object>> Maps { get; set; }
        }

        public class OcClassValues
        {
            public int Id { get; set; }
            public Dictionary<string, OcGood> Goods { get; set; }
        }

        public class OcUriValues
        {
            public int Id { get; set; }
            public Dictionary<string, Uri> Links { get; set; }
        }

        public class OcInterfaceValues
        {
            public int Id { get; set; }
            public Dictionary<string, IComparable> Values { get; set; }
        }

        // A map's values are each a value read back from its text: a class, a Uri or an interface read back null too
        // (review of ISS-220).
        [Fact]
        public void A_map_whose_values_text_does_not_give_back_is_refused_when_its_class_loads()
        {
            using var db = Open("class-maps");
            Assert.Contains("'Goods'", Assert.ThrowsAny<XodException>(() => db.Insert(new OcClassValues { Goods = new() { ["a"] = new OcGood { Name = "g" } } })).Message);
            Assert.Contains("'Links'", Assert.ThrowsAny<XodException>(() => db.Insert(new OcUriValues { Links = new() { ["a"] = new Uri("https://example.com/") } })).Message);
            Assert.Contains("'Values'", Assert.ThrowsAny<XodException>(() => db.Insert(new OcInterfaceValues { Values = new() { ["a"] = 1 } })).Message);
        }

        // ISS-220: a map whose keys or values are declared object is refused when its class loads. Every value read back
        // null (a number, a string, a class), and every key as null, which threw at each read of the row.
        [Fact]
        public void A_map_of_object_keys_or_values_is_refused_when_its_class_loads()
        {
            using var db = Open("object-maps");
            var e = Assert.ThrowsAny<XodException>(() => db.Insert(new OcObjectValues { Values = new Dictionary<string, object> { ["n"] = 1 } }));
            Assert.Contains("'Values'", e.Message);
            Assert.Contains("'Counts'", Assert.ThrowsAny<XodException>(() => db.Insert(new OcObjectKeys { Counts = new Dictionary<object, int> { ["k"] = 1 } })).Message);
            Assert.Contains("'Counts'", Assert.ThrowsAny<XodException>(() => db.Insert(new OcSortedObjectKeys { Counts = new SortedDictionary<object, int> { ["k"] = 1 } })).Message);
            Assert.Contains("'Maps'", Assert.ThrowsAny<XodException>(() => db.Insert(new OcListOfObjectMaps { Maps = new() })).Message);
            Assert.Empty(Directory.GetFiles(Path.Combine(tempRoot, "object-maps"), "*.xtab"));
        }
    }
}
