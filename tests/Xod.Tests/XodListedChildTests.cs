using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xod;
using Xunit;

namespace Xod.Tests
{
    /// <summary>
    /// The parent that lists a child (PLAN-096): a child row belongs to the parent its row names, by its parent property
    /// or its parent keys, and leaves that parent's list when it is deleted or moved. ISS-095: a child with no parent
    /// property, deleted on its own, stayed in its parent's list. ISS-194: a parent inserted with a stored child linked it
    /// and left it in its old parent's list too, so either parent's delete took it; such an insert is refused now.
    /// ISS-208: a child two parents list (written before TASK-100) went with either parent's delete.
    /// </summary>
    public class XodListedChildTests : IDisposable
    {
        private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "xod-listed-" + Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        private string NewPath(string name)
        {
            string dir = Path.Combine(tempRoot, name);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "lc.xod");
        }

        // A child with no parent property: its parent is named by the convention key alone.
        public class LcBox
        {
            public int Id { get; set; }
            public string Name { get; set; }
            [Children] public List<LcItem> Items { get; set; }
        }

        public class LcItem
        {
            [PrimaryKey] public string Code { get; set; }
            public int LcBoxId { get; set; }
            public string Label { get; set; }
        }

        // A child with a parent property.
        public class LcShelf
        {
            public int Id { get; set; }
            public string Name { get; set; }
            [Children] public List<LcBook> Books { get; set; }
        }

        public class LcBook
        {
            [PrimaryKey] public string Code { get; set; }
            public int LcShelfId { get; set; }
            [ParentKey(nameof(LcShelfId))] public LcShelf Shelf { get; set; }
        }

        // The entries of each parent's list, by the parent's name, as the pages hold them.
        private static Dictionary<string, int> Entries(string path, string parentElement, string list)
        {
            var counts = new Dictionary<string, int>();
            foreach (string page in Directory.GetFiles(Path.GetDirectoryName(path)!, "*.xpag"))
                foreach (var parent in XDocument.Load(page).Descendants(parentElement))
                    counts[parent.Element("Name")?.Value ?? "?"] = parent.Element(list)?.Elements().Count() ?? 0;
            return counts;
        }

        [Fact]
        public void A_child_with_no_parent_property_deleted_on_its_own_leaves_its_parent_s_list()
        {
            string path = NewPath("no-parent-property");
            using (var db = new XodContext(path))
            {
                db.Insert(new LcBox { Name = "box", Items = new() { new LcItem { Code = "a" }, new LcItem { Code = "b" } } });
                Assert.True(db.Delete(db.Find<LcItem>(i => i.Code == "b")));
            }
            Assert.Equal(1, Entries(path, nameof(LcBox), nameof(LcBox.Items))["box"]);
            using (var db = new XodContext(path))
                Assert.Equal(new[] { "a" }, db.Select<LcBox>().Single().Items.Select(i => i.Code));
        }

        // A parent inserted with a stored child another parent lists is refused, as a child whose own parent key names
        // another parent is, and nothing is written: the child keeps its parent, its values and its place (ISS-194). It
        // was linked and left in its old parent's list too, so either parent's delete took it.
        [Fact]
        public void A_parent_inserted_with_another_parent_s_child_is_refused()
        {
            string path = NewPath("insert-refused");
            using (var db = new XodContext(path))
            {
                db.Insert(new LcBox { Name = "first", Items = new() { new LcItem { Code = "k", Label = "kept" } } });
                Assert.Throws<ReservedChildException>(() => db.Insert(new LcBox { Name = "second", Items = new() { new LcItem { Code = "k" } } }));
                Assert.Null(db.Find<LcBox>(b => b.Name == "second"));
                Assert.Equal(1, Entries(path, nameof(LcBox), nameof(LcBox.Items))["first"]);
                var item = db.Find<LcItem>(i => i.Code == "k");
                Assert.Equal("kept", item.Label);
                Assert.Equal(db.Find<LcBox>(b => b.Name == "first").Id, item.LcBoxId);
            }
        }

        [Fact]
        public void A_parent_inserted_with_another_parent_s_child_that_names_its_parent_is_refused()
        {
            string path = NewPath("insert-refused-named");
            using (var db = new XodContext(path))
            {
                db.Insert(new LcShelf { Name = "first", Books = new() { new LcBook { Code = "k" } } });
                Assert.Throws<ReservedChildException>(() => db.Insert(new LcShelf { Name = "second", Books = new() { new LcBook { Code = "k" } } }));
                Assert.Null(db.Find<LcShelf>(s => s.Name == "second"));
                Assert.Equal(1, Entries(path, nameof(LcShelf), nameof(LcShelf.Books))["first"]);
                db.Delete(db.Find<LcShelf>(s => s.Name == "first"));
                Assert.Null(db.Find<LcBook>(b => b.Code == "k"));
            }
        }

        public class LcBin
        {
            [PrimaryKey] public string Code { get; set; }
            [Children] public List<LcBolt> Bolts { get; set; }
        }

        public class LcBolt
        {
            [PrimaryKey] public string Code { get; set; }
            public string LcBinCode { get; set; }
        }

        // An update that changes a parent's key keeps its children: their rows still name it by its old key, which the
        // check of another parent's child took for another parent, and the update deleted them (review of TASK-112).
        [Fact]
        public void An_update_changing_a_parent_s_key_keeps_its_children()
        {
            string path = NewPath("parent-key-change");
            using (var db = new XodContext(path))
            {
                db.Insert(new LcBin { Code = "A", Bolts = new() { new LcBolt { Code = "b1" } } });
                Assert.True(db.Update(db.Find<LcBin>(b => b.Code == "A"), new LcBin { Code = "B", Bolts = new() { new LcBolt { Code = "b1" } } }));
                Assert.Equal("B", db.Find<LcBolt>(b => b.Code == "b1")?.LcBinCode);
            }
        }

        // An update of a child on its own that gives it another parent's key takes it out of the old parent's list.
        [Fact]
        public void A_child_moved_by_its_key_leaves_its_old_parent_s_list()
        {
            string path = NewPath("key-move");
            using (var db = new XodContext(path))
            {
                db.Insert(new LcBox { Name = "first", Items = new() { new LcItem { Code = "k" } } });
                db.Insert(new LcBox { Name = "second", Items = new() });
            }
            // A context that reads the page from disk, as the fast update of a class with no relations of its own does.
            using (var db = new XodContext(path))
            {
                var item = db.Find<LcItem>(i => i.Code == "k");
                item.LcBoxId = db.Find<LcBox>(b => b.Name == "second").Id;
                Assert.True(db.Update(item));
            }
            // It doesn't join the new parent's list: a child with no parent property written on its own joins none (ISS-224).
            Assert.Equal(0, Entries(path, nameof(LcBox), nameof(LcBox.Items))["first"]);
        }

        // Without indexes, the update of a class with no relations of its own takes its other path: the same unlink.
        [Fact]
        public void A_child_moved_by_its_key_without_indexes_leaves_its_old_parent_s_list()
        {
            string path = NewPath("key-move-unindexed");
            var options = new DatabaseOptions { EnableIndexing = false };
            using (var db = new XodContext(path, options: options))
            {
                db.Insert(new LcBox { Name = "first", Items = new() { new LcItem { Code = "k" } } });
                db.Insert(new LcBox { Name = "second", Items = new() });
                var item = db.Find<LcItem>(i => i.Code == "k");
                item.LcBoxId = db.Find<LcBox>(b => b.Name == "second").Id;
                Assert.True(db.Update(item));
            }
            Assert.Equal(0, Entries(path, nameof(LcBox), nameof(LcBox.Items))["first"]);
        }

        [Fact]
        public void A_child_two_parents_list_goes_with_the_parent_its_row_names()
        {
            string path = NewPath("listed-twice");
            using (var db = new XodContext(path))
            {
                db.Insert(new LcBox { Name = "owner", Items = new() { new LcItem { Code = "k" } } });
                db.Insert(new LcBox { Name = "other", Items = new() });
            }

            // What a database written before TASK-100 can hold: the child listed by a parent its row doesn't name.
            foreach (string page in Directory.GetFiles(Path.GetDirectoryName(path)!, "*.xpag"))
            {
                var doc = XDocument.Load(page);
                var boxes = doc.Descendants(nameof(LcBox)).ToList();
                if (boxes.Count == 0)
                    continue;
                var entry = boxes.Single(b => b.Element("Name")!.Value == "owner").Element(nameof(LcBox.Items))!.Elements().Single();
                var other = boxes.Single(b => b.Element("Name")!.Value == "other");
                if (other.Element(nameof(LcBox.Items)) is XElement list)
                    list.Add(new XElement(entry));
                else
                    other.Add(new XElement(nameof(LcBox.Items), new XAttribute("collType", "generic"), new XAttribute("refType", "children"), new XElement(entry)));
                doc.Save(page);
            }
            foreach (string index in Directory.GetFiles(Path.GetDirectoryName(path)!, "*.xidx"))
                File.Delete(index);

            using (var db = new XodContext(path))
            {
                db.Delete(db.Find<LcBox>(b => b.Name == "other"));
                Assert.NotNull(db.Find<LcItem>(i => i.Code == "k"));
                db.Delete(db.Find<LcBox>(b => b.Name == "owner"));
                Assert.Null(db.Find<LcItem>(i => i.Code == "k"));
            }
        }

        // The parent class of a child with no parent property may not be loaded when the child is deleted: it is found
        // by the table files' recorded schemas. The database is written with one class, and its table given to a twin
        // class this process hasn't used, which the delete then has to find.
        public static class LcWriter
        {
            public class LcCrate
            {
                public int Id { get; set; }
                public string Name { get; set; }
                [Children] public List<LcPart> Parts { get; set; }
            }
        }

        public static class LcReader
        {
            public class LcCrate
            {
                public int Id { get; set; }
                public string Name { get; set; }
                [Children] public List<LcPart> Parts { get; set; }
            }
        }

        public class LcPart
        {
            [PrimaryKey] public string Code { get; set; }
            public int LcCrateId { get; set; }
        }

        [Fact]
        public void The_parent_of_a_child_is_found_by_the_tables_recorded_schemas()
        {
            string path = NewPath("recorded");
            string dir = Path.GetDirectoryName(path)!;
            using (var db = new XodContext(path))
                db.Insert(new LcWriter.LcCrate { Name = "crate", Parts = new() { new LcPart { Code = "a" }, new LcPart { Code = "b" } } });

            string written = typeof(LcWriter.LcCrate).FullName!, read = typeof(LcReader.LcCrate).FullName!;
            foreach (string file in Directory.GetFiles(dir).Where(f => f.EndsWith(".xtab") || f.EndsWith(".xpag") || f.EndsWith(".xod")))
                File.WriteAllText(file, File.ReadAllText(file).Replace(written, read));
            File.Move(Path.Combine(dir, written + ".xtab"), Path.Combine(dir, read + ".xtab"));
            foreach (string index in Directory.GetFiles(dir, "*.xidx"))
                File.Delete(index);

            using (var db = new XodContext(path))
                Assert.True(db.Delete(db.Find<LcPart>(p => p.Code == "b")));
            Assert.Equal(1, Entries(path, "LcCrate", "Parts")["crate"]);
        }

        public static class LcRefused
        {
            public class LcCrate
            {
                public int Id { get; set; }
                public string Name { get; set; }
                [Children] public List<LcPart> Parts { get; set; }
                [Crypto(CryptoMethod.SHA256)] public int Secret { get; set; }
            }
        }

        // A recorded parent class XOD refuses holds no row this program reads: a child's update and delete go on, where
        // each threw the class's refusal (review of TASK-112).
        [Fact]
        public void A_refused_recorded_parent_class_does_not_stop_a_child_s_writes()
        {
            string path = NewPath("recorded-refused");
            string dir = Path.GetDirectoryName(path)!;
            using (var db = new XodContext(path))
                db.Insert(new LcWriter.LcCrate { Name = "crate", Parts = new() { new LcPart { Code = "a" }, new LcPart { Code = "b" } } });

            string written = typeof(LcWriter.LcCrate).FullName!, refused = typeof(LcRefused.LcCrate).FullName!;
            foreach (string file in Directory.GetFiles(dir).Where(f => f.EndsWith(".xtab") || f.EndsWith(".xpag") || f.EndsWith(".xod")))
                File.WriteAllText(file, File.ReadAllText(file).Replace(written, refused));
            File.Move(Path.Combine(dir, written + ".xtab"), Path.Combine(dir, refused + ".xtab"));
            foreach (string index in Directory.GetFiles(dir, "*.xidx"))
                File.Delete(index);

            using (var db = new XodContext(path))
            {
                var part = db.Find<LcPart>(p => p.Code == "a");
                Assert.True(db.Update(part));
                Assert.True(db.Delete(db.Find<LcPart>(p => p.Code == "b")));
            }
        }
    }
}
