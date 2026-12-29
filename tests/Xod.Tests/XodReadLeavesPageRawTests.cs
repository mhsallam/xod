using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Xod;
using Xod.Engines.Serializers;
using Xod.Engines.Xml;
using Xod.Infra;
using Xunit;

namespace Xod.Tests
{
    /// <summary>
    /// ISS-231 / PLAN-102: a check that only reads a row, or only looks up its item code, must use the cache's reader
    /// and leave raw XML pages raw instead of opening them through the writers' document opener.
    /// </summary>
    public class XodReadLeavesPageRawTests : IDisposable
    {
        private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "xod-raw-read-" + Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        private string NewPath(string name, string ext = ".xod")
        {
            string dir = Path.Combine(tempRoot, name);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "raw" + ext);
        }

        // Cache inspection via the existing reflection pattern (XodFileCacheCostTests, XodPageBufferLifetimeTests).
        private static object GetIo(XodContext db) =>
            typeof(XmlEngine).GetField("ioService", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(db.Engine)!;

        private static string[] DocumentPages(XodContext db)
        {
            object io = GetIo(db);
            var files = (IDictionary)io.GetType().GetField("cachedFiles", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(io)!;
            var pages = new List<string>();
            foreach (var key in files.Keys)
            {
                string name = key.ToString()!;
                if (name.EndsWith(".xpag", StringComparison.OrdinalIgnoreCase))
                    pages.Add(name);
            }
            pages.Sort(StringComparer.OrdinalIgnoreCase);
            return pages.ToArray();
        }

        private static string[] RawPages(XodContext db)
        {
            object io = GetIo(db);
            object rawCache = io.GetType().GetField("cachedRawPages", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(io)!;
            var keys = (IEnumerable<string>)rawCache.GetType().GetProperty("Keys", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(rawCache)!;
            return keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        // Counts page deserializations for a given entity element on IOService.StorageSerializer (zero production hooks, R14).
        private sealed class CountingSerializer : IXodStorageSerializer
        {
            private readonly IXodStorageSerializer inner;
            private readonly string entityName;
            public int MatchingPageDeserializations { get; private set; }
            public CountingSerializer(IXodStorageSerializer inner, string entityName)
            {
                this.inner = inner;
                this.entityName = entityName;
            }
            public StorageFormat Format => inner.Format;
            public byte[] Serialize(XDocument document) => inner.Serialize(document);
            public XDocument Deserialize(byte[] data)
            {
                XDocument doc = inner.Deserialize(data);
                if (doc?.Root?.Name.LocalName == "TablePage" &&
                    doc.Descendants("Row").Any(r => r.Element(entityName) != null))
                    MatchingPageDeserializations++;
                return doc;
            }
        }

        private static CountingSerializer CountPageDeserializations(XodContext db, string entityName)
        {
            object io = GetIo(db);
            PropertyInfo prop = io.GetType().GetProperty("StorageSerializer", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var wrapper = new CountingSerializer((IXodStorageSerializer)prop.GetValue(io)!, entityName);
            prop.SetValue(io, wrapper);
            return wrapper;
        }

        private static string PageContaining(string dbPath, string elementName) =>
            Path.GetFileName(Directory.GetFiles(Path.GetDirectoryName(dbPath)!, "*.xpag")
                .Single(f => File.ReadAllText(f).Contains("<" + elementName + ">")));

        private static void DropIndexes(string dbPath)
        {
            foreach (string index in Directory.GetFiles(Path.GetDirectoryName(dbPath)!, "*.xidx"))
                File.Delete(index);
        }

        // Parent -> Child -> Grandchild with [ParentKey] navigation properties (same shape as XodBench relational).
        public class RpCustomer
        {
            [PrimaryKey] public int Id { get; set; }
            public string Name { get; set; }
            [Children] public List<RpOrder> Orders { get; set; }
        }

        public class RpOrder
        {
            [PrimaryKey] public int Id { get; set; }
            public int RpCustomerId { get; set; }
            [ParentKey(nameof(RpCustomerId))] public RpCustomer Customer { get; set; }
            [Children] public List<RpLine> Lines { get; set; }
        }

        public class RpLine
        {
            [PrimaryKey] public int Id { get; set; }
            public int RpOrderId { get; set; }
            [ParentKey(nameof(RpOrderId))] public RpOrder Order { get; set; }
            public string Sku { get; set; }
        }

        // Parent -> Child with [ParentKey] for ISS-208 and ParseParent stale entry checks.
        public class RpShelf
        {
            [PrimaryKey] public int Id { get; set; }
            public string Name { get; set; }
            [Children] public List<RpBook> Books { get; set; }
        }

        public class RpBook
        {
            [PrimaryKey] public string Code { get; set; }
            public int RpShelfId { get; set; }
            [ParentKey(nameof(RpShelfId))] public RpShelf Shelf { get; set; }
            public string Pad { get; set; }
        }

        // Parent -> Child with NO [Parent] property (convention key only: RpBoxId / RpBinCode).
        public class RpBox
        {
            [PrimaryKey] public int Id { get; set; }
            public string Name { get; set; }
            [Children] public List<RpItem> Items { get; set; }
        }

        public class RpItem
        {
            [PrimaryKey] public string Code { get; set; }
            public int RpBoxId { get; set; }
            public string Label { get; set; }
        }

        public class RpBin
        {
            [PrimaryKey] public string Code { get; set; }
            [Children] public List<RpBolt> Bolts { get; set; }
        }

        public class RpBolt
        {
            [PrimaryKey] public string Code { get; set; }
            public string RpBinCode { get; set; }
        }

        // Parent with indexed [PrimaryKey] Id and non-indexed secondary key Code, so Delete uses indexed Id while
        // ParentCodeByStoredKeys -> ItemCodeByKeys takes the unindexed StoredRows(..., pageOpener: PageForReading) path (R11).
        public class RpTag
        {
            [PrimaryKey] public int Id { get; set; }
            public string TagKey { get; set; }
            [Children] public List<RpTagged> Items { get; set; }
        }

        public class RpTagged
        {
            [PrimaryKey] public string Code { get; set; }
            public string OwnerTagKey { get; set; }
            [ParentKey(nameof(OwnerTagKey), nameof(RpTag.TagKey))] public RpTag Owner { get; set; }
        }

        // Self-referencing cascade cycle (A -> B -> A) to hit TryDeleteRow on an already-deleted row.
        public class RpNode
        {
            [PrimaryKey] public int Id { get; set; }
            public string Name { get; set; }
            [Property(Cascade = CascadeOptions.Delete)] public RpNode Next { get; set; }
        }

        // ISS-234 models: standalone target referenced by single reference (ReferenceMap) and plain list (ParseChildren),
        // composite-key standalone row (ValidateUniqueAndPrimaryConstraints), and keyless indexed row (Delete fallback).
        public class RpRefTarget
        {
            [PrimaryKey] public int Id { get; set; }
            public string Name { get; set; }
        }

        public class RpRefHolder
        {
            [PrimaryKey] public int Id { get; set; }
            public int PrimaryTargetId { get; set; }
            [ForeignKey(nameof(PrimaryTargetId), nameof(RpRefTarget.Id))] public RpRefTarget PrimaryTarget { get; set; }
            public List<RpRefTarget> ExtraTargets { get; set; }
        }

        public class RpCompositeRow
        {
            [PrimaryKey] public string Tenant { get; set; }
            [PrimaryKey] public int Seq { get; set; }
            public string Value { get; set; }
        }

        public class RpIndexedLog
        {
            [Property(Indexed = true)] public string Tag { get; set; }
            public string Message { get; set; }
        }

        private static void SeedCustomers(string path, string password = null, StorageFormat format = StorageFormat.Xml)
        {
            using var db = new XodContext(path, password, new DatabaseOptions
            {
                InitialCreate = true,
                EnableIndexing = true,
                StorageFormat = format,
                Durability = DurabilityMode.Buffered
            });

            int orderId = 1;
            int lineId = 1;
            for (int c = 1; c <= 3; c++)
            {
                var orders = new List<RpOrder>();
                for (int o = 0; o < 2; o++)
                {
                    int oid = orderId++;
                    orders.Add(new RpOrder
                    {
                        Id = oid,
                        Lines = new List<RpLine>
                        {
                            new RpLine { Id = lineId++, Sku = $"S-{c}-{oid}-1" },
                            new RpLine { Id = lineId++, Sku = $"S-{c}-{oid}-2" }
                        }
                    });
                }
                db.Insert(new RpCustomer { Id = c, Name = "C" + c, Orders = orders });
            }
            db.Flush();
        }

        private static void AssertCustomerOneGone(XodContext db)
        {
            Assert.Equal(new[] { 2, 3 }, db.Select<RpCustomer>().Select(c => c.Id).OrderBy(x => x));
            Assert.Equal(new[] { 3, 4, 5, 6 }, db.Select<RpOrder>().Select(o => o.Id).OrderBy(x => x));
            Assert.Equal(8, db.Count<RpLine>());
            Assert.Null(db.Find<RpCustomer>(c => c.Id == 1));
            var c2 = db.Find<RpCustomer>(c => c.Id == 2, include: "*");
            Assert.Equal(2, c2.Orders.Count);
            Assert.All(c2.Orders, o => Assert.Equal(2, o.Lines.Count));
        }

        private static void AssertAllThreeCustomersIntact(XodContext db)
        {
            Assert.Equal(new[] { 1, 2, 3 }, db.Select<RpCustomer>().Select(c => c.Id).OrderBy(x => x));
            Assert.Equal(6, db.Count<RpOrder>());
            Assert.Equal(12, db.Count<RpLine>());
            var c1 = db.Find<RpCustomer>(c => c.Id == 1, include: "*");
            Assert.NotNull(c1);
            Assert.Equal(2, c1.Orders.Count);
            Assert.All(c1.Orders, o => Assert.Equal(2, o.Lines.Count));
        }

        [Theory]
        [InlineData("direct")]
        [InlineData("buffered")]
        [InlineData("transaction")]
        public void Cascade_delete_leaves_parent_and_child_pages_raw(string mode)
        {
            string path = NewPath("cascade-" + mode);
            SeedCustomers(path);
            string customerPage = PageContaining(path, nameof(RpCustomer));
            string orderPage = PageContaining(path, nameof(RpOrder));
            string linePage = PageContaining(path, nameof(RpLine));

            var options = new DatabaseOptions
            {
                EnableIndexing = true,
                Durability = mode == "buffered" ? DurabilityMode.Buffered : DurabilityMode.Immediate
            };

            using (var db = new XodContext(path, null, options))
            {
                Assert.Empty(DocumentPages(db));

                if (mode == "transaction")
                {
                    using var tx = db.BeginTransaction();
                    Assert.True(db.Delete(new RpCustomer { Id = 1 }));
                    Assert.Empty(DocumentPages(db));
                    Assert.Contains(customerPage, RawPages(db));
                    Assert.Contains(orderPage, RawPages(db));
                    Assert.Contains(linePage, RawPages(db));
                    Assert.Equal(2, db.Count<RpCustomer>());
                    Assert.Equal(4, db.Count<RpOrder>());
                    Assert.Equal(8, db.Count<RpLine>());
                    tx.Commit();
                    Assert.Empty(DocumentPages(db));
                }
                else
                {
                    Assert.True(db.Delete(new RpCustomer { Id = 1 }));
                    Assert.Empty(DocumentPages(db));
                    Assert.Contains(customerPage, RawPages(db));
                    Assert.Contains(orderPage, RawPages(db));
                    Assert.Contains(linePage, RawPages(db));
                    Assert.Equal(2, db.Count<RpCustomer>());
                    Assert.Equal(4, db.Count<RpOrder>());
                    Assert.Equal(8, db.Count<RpLine>());
                    if (mode == "buffered")
                    {
                        db.Flush();
                        Assert.Empty(DocumentPages(db));
                    }
                }
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
                AssertCustomerOneGone(db);
        }

        // ISS-208 with [ParentKey] navigation property: both ListedByAnotherParent's child read (:218) and
        // named-parent existence check (:227) must leave all XML pages raw.
        [Theory]
        [InlineData("direct")]
        [InlineData("buffered")]
        [InlineData("transaction")]
        public void Shared_child_with_parent_property_cascade_delete_leaves_pages_raw(string mode)
        {
            string path = NewPath("shared-parent-" + mode);
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new RpShelf { Id = 1, Name = "owner", Books = new() { new RpBook { Code = "shared" } } });
                db.Insert(new RpShelf { Id = 2, Name = "other", Books = new() { new RpBook { Code = "other-own" } } });
                db.Insert(new RpShelf { Id = 3, Name = "keep", Books = new() { new RpBook { Code = "keep-own" } } });
            }

            // Hand-duplicate "shared" into "other"'s <Books> list (pre-TASK-100 state).
            string shelfPage = PageContaining(path, nameof(RpShelf));
            string shelfPagePath = Path.Combine(Path.GetDirectoryName(path)!, shelfPage);
            var doc = XDocument.Load(shelfPagePath);
            var shelves = doc.Descendants(nameof(RpShelf)).ToList();
            var sharedEntry = shelves.Single(s => s.Element("Name")!.Value == "owner")
                .Element(nameof(RpShelf.Books))!.Elements().Single(e => e.Attribute("Code")?.Value == "shared");
            shelves.Single(s => s.Element("Name")!.Value == "other")
                .Element(nameof(RpShelf.Books))!.Add(new XElement(sharedEntry));
            doc.Save(shelfPagePath);
            DropIndexes(path);

            var options = new DatabaseOptions
            {
                EnableIndexing = true,
                Durability = mode == "buffered" ? DurabilityMode.Buffered : DurabilityMode.Immediate
            };

            using (var db = new XodContext(path, null, options))
            {
                void RunDeletes()
                {
                    Assert.True(db.Delete(new RpShelf { Id = 2 }));
                    Assert.Empty(DocumentPages(db));
                    // Use raw-aware Count between guarded deletes (Find/Select use StoredRows, out of scope per R6/R8).
                    Assert.Equal(2, db.Count<RpBook>());

                    Assert.True(db.Delete(new RpShelf { Id = 1 }));
                    Assert.Empty(DocumentPages(db));
                    Assert.Equal(1, db.Count<RpBook>());
                }

                if (mode == "transaction")
                {
                    using var tx = db.BeginTransaction();
                    RunDeletes();
                    tx.Commit();
                    Assert.Empty(DocumentPages(db));
                }
                else
                {
                    RunDeletes();
                    if (mode == "buffered")
                    {
                        db.Flush();
                        Assert.Empty(DocumentPages(db));
                    }
                }

                // After all raw-page guards have been checked, verify exact remaining rows.
                Assert.Null(db.Find<RpBook>(b => b.Code == "shared"));
                Assert.Null(db.Find<RpBook>(b => b.Code == "other-own"));
                Assert.NotNull(db.Find<RpBook>(b => b.Code == "keep-own"));
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Equal(new[] { 3 }, db.Select<RpShelf>().Select(s => s.Id));
                Assert.Equal(new[] { "keep-own" }, db.Select<RpBook>().Select(b => b.Code));
            }
        }

        // R1 + ISS-208 without [Parent] property (convention key only): ListedByAnotherParent falls into
        // StoredParentCode -> ParentCodeByStoredKeys; neither the child page nor the owning parent's page may convert.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Shared_child_by_convention_key_cascade_delete_leaves_pages_raw(bool indexing)
        {
            string path = NewPath("shared-conv-" + (indexing ? "idx" : "noidx"));
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = indexing }))
            {
                db.Insert(new RpBox { Id = 1, Name = "owner", Items = new() { new RpItem { Code = "shared", Label = "s" } } });
                db.Insert(new RpBox { Id = 2, Name = "other", Items = new() { new RpItem { Code = "other-own", Label = "o" } } });
                db.Insert(new RpBox { Id = 3, Name = "keep", Items = new() { new RpItem { Code = "keep-own", Label = "k" } } });
            }

            string boxPage = PageContaining(path, nameof(RpBox));
            string itemPage = PageContaining(path, nameof(RpItem));
            string boxPagePath = Path.Combine(Path.GetDirectoryName(path)!, boxPage);
            var doc = XDocument.Load(boxPagePath);
            var boxes = doc.Descendants(nameof(RpBox)).ToList();
            var sharedEntry = boxes.Single(b => b.Element("Name")!.Value == "owner")
                .Element(nameof(RpBox.Items))!.Elements().Single(e => e.Attribute("Code")?.Value == "shared");
            boxes.Single(b => b.Element("Name")!.Value == "other")
                .Element(nameof(RpBox.Items))!.Add(new XElement(sharedEntry));
            doc.Save(boxPagePath);
            DropIndexes(path);

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = indexing }))
            {
                Assert.True(db.Delete(new RpBox { Id = 2 }));
                if (indexing)
                    Assert.Empty(DocumentPages(db));
                else
                    // Unindexed Delete() uses GetTree() on the deleted type itself (out of scope here),
                    // but ListedByAnotherParent must still keep the child page raw.
                    Assert.DoesNotContain(itemPage, DocumentPages(db));

                // Use raw-aware Count between guarded deletes (Find uses StoredRows, out of scope per R6/R8).
                Assert.Equal(2, db.Count<RpItem>());

                Assert.True(db.Delete(new RpBox { Id = 1 }));
                if (indexing)
                    Assert.Empty(DocumentPages(db));
                else
                    Assert.DoesNotContain(itemPage, DocumentPages(db));

                Assert.Equal(1, db.Count<RpItem>());
                Assert.Null(db.Find<RpItem>(i => i.Code == "shared"));
                Assert.Null(db.Find<RpItem>(i => i.Code == "other-own"));
                Assert.NotNull(db.Find<RpItem>(i => i.Code == "keep-own"));
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = indexing }))
            {
                Assert.Equal(new[] { 3 }, db.Select<RpBox>().Select(b => b.Id));
                Assert.Equal(new[] { "keep-own" }, db.Select<RpItem>().Select(i => i.Code));
            }
        }

        // R1 + ISS-194: inserting a parent linking another parent's convention-key child calls ListedByAnotherParent
        // with parentEntity == null, hitting StoredParentCode before Create opens any page; both pages must stay raw.
        [Fact]
        public void Refused_insert_linking_another_parent_s_convention_key_child_leaves_pages_raw()
        {
            string path = NewPath("iss194-conv-idx");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new RpBox { Id = 1, Name = "first", Items = new() { new RpItem { Code = "k", Label = "kept" } } });
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Throws<ReservedChildException>(() =>
                    db.Insert(new RpBox { Id = 2, Name = "second", Items = new() { new RpItem { Code = "k" } } }));
                Assert.Empty(DocumentPages(db));
            }
        }

        // R14: unindexed key lookups scan through StoredRows' cached opener rather than deserializing a fresh copy per
        // child via PageForReading. Linking 8 existing children on insert hits ListedByAnotherParent -> StoredParentCode
        // -> ItemCodeByKeys on unindexed RpTag.TagKey 8 times before Create opens any parent page; the parent page must
        // be deserialized once (cached and reused), not 8 times, on both XML and JSON. Also checks ISS-208 cascade
        // delete behavior on the same unindexed parent key.
        [Theory]
        [InlineData(StorageFormat.Xml, ".xod")]
        [InlineData(StorageFormat.Json, ".xodj")]
        public void Unindexed_parent_key_lookup_reuses_cached_pages_across_children(StorageFormat format, string ext)
        {
            string path = NewPath("unindexed-parent-key-cached-" + format, ext);
            IXodStorageSerializer ser = StorageSerializerFactory.Get(format);
            string pad = new string('p', 600);
            var seedOpts = new DatabaseOptions { InitialCreate = true, EnableIndexing = true, StorageFormat = format, PageSize = 512 };
            using (var db = new XodContext(path, null, seedOpts))
            {
                // Span RpTag across multiple pages so earlier full pages are cold on both XML and JSON (not just the
                // tail append page that NewRowCode checks before ListedByAnotherParent runs).
                db.Insert(new RpTag { Id = 1, TagKey = "T1-" + pad, Items = new() { new RpTagged { Code = "t1-own" } } });
                db.Insert(new RpTag { Id = 2, TagKey = "T2-" + pad, Items = new() { new RpTagged { Code = "t2-own" } } });
                db.Insert(new RpTag { Id = 10, TagKey = "T10-" + pad, Items = new() });
                db.Insert(new RpTag { Id = 11, TagKey = "T11-" + pad, Items = new() });
                for (int i = 1; i <= 8; i++)
                    db.Insert(new RpTagged { Code = "link-" + i, OwnerTagKey = "NEW" });
            }

            // Duplicate "t1-own" into T2's list (ISS-208) and strip <Owner refType="parent"> so T2's delete also
            // exercises unindexed StoredParentCode -> ItemCodeByKeys.
            string dir = Path.GetDirectoryName(path)!;
            string t1PagePath = null;
            string t2PagePath = null;
            string taggedPagePath = null;
            int tagPageCount = 0;
            foreach (string file in Directory.GetFiles(dir, "*.xpag"))
            {
                var parsed = ser.Deserialize(File.ReadAllBytes(file));
                var rowTags = parsed.Descendants("Row").Select(r => r.Element(nameof(RpTag))).Where(e => e != null).ToList();
                if (rowTags.Count > 0)
                {
                    tagPageCount++;
                    if (rowTags.Any(t => t!.Element("TagKey")!.Value.StartsWith("T1-", StringComparison.Ordinal))) t1PagePath = file;
                    if (rowTags.Any(t => t!.Element("TagKey")!.Value.StartsWith("T2-", StringComparison.Ordinal))) t2PagePath = file;
                }
                if (parsed.Descendants("Row").Any(r => r.Element(nameof(RpTagged))?.Element("Code")?.Value == "t1-own")) taggedPagePath = file;
            }
            Assert.True(tagPageCount >= 3, $"Expected >= 3 RpTag pages, got {tagPageCount}");
            Assert.NotNull(t1PagePath);
            Assert.NotNull(t2PagePath);
            Assert.NotNull(taggedPagePath);

            var t1Doc = ser.Deserialize(File.ReadAllBytes(t1PagePath!));
            var t1Entry = t1Doc.Descendants("Row").Select(r => r.Element(nameof(RpTag)))
                .Single(t => t?.Element("TagKey")?.Value.StartsWith("T1-", StringComparison.Ordinal) == true)!
                .Element(nameof(RpTag.Items))!.Elements().Single();
            var t2Doc = t2PagePath == t1PagePath ? t1Doc : ser.Deserialize(File.ReadAllBytes(t2PagePath!));
            t2Doc.Descendants("Row").Select(r => r.Element(nameof(RpTag)))
                .Single(t => t?.Element("TagKey")?.Value.StartsWith("T2-", StringComparison.Ordinal) == true)!
                .Element(nameof(RpTag.Items))!.Add(new XElement(t1Entry));
            File.WriteAllBytes(t2PagePath!, ser.Serialize(t2Doc));

            var taggedDoc = ser.Deserialize(File.ReadAllBytes(taggedPagePath!));
            taggedDoc.Descendants("Row").Select(r => r.Element(nameof(RpTagged)))
                .Single(i => i?.Element("Code")?.Value == "t1-own")!
                .Element(nameof(RpTagged.Owner))?.Remove();
            File.WriteAllBytes(taggedPagePath!, ser.Serialize(taggedDoc));
            DropIndexes(path);

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true, StorageFormat = format, PageSize = 512 }))
            {
                // Hydrate RpTag's PK index via a non-matching indexed query (leaves all RpTag pages out of cachedFiles).
                Assert.Empty(db.Query<RpTag>(t => t.Id == 999));
                Assert.Empty(DocumentPages(db));

                // Linking 8 existing children runs ListedByAnotherParent -> StoredParentCode -> ItemCodeByKeys
                // (unindexed TagKey) 8 times before Create opens any page. Cached StoredRows deserializes each RpTag
                // page exactly once; a per-call PageForReading copy deserializes every cold RpTag page 8 times.
                var counter = CountPageDeserializations(db, nameof(RpTag));
                var toLink = Enumerable.Range(1, 8).Select(i => new RpTagged { Code = "link-" + i, OwnerTagKey = "NEW" }).ToList();
                db.Insert(new RpTag { Id = 3, TagKey = "NEW", Items = toLink });
                Assert.Equal(tagPageCount, counter.MatchingPageDeserializations);

                // ISS-208 cascade delete with unindexed TagKey: deleting T2 must keep t1-own; deleting T1 takes it.
                Assert.True(db.Delete(new RpTag { Id = 2 }));
                Assert.NotNull(db.Find<RpTagged>(i => i.Code == "t1-own"));
                Assert.Null(db.Find<RpTagged>(i => i.Code == "t2-own"));

                Assert.True(db.Delete(new RpTag { Id = 1 }));
                Assert.Null(db.Find<RpTagged>(i => i.Code == "t1-own"));
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true, StorageFormat = format, PageSize = 512 }))
            {
                Assert.Equal(new[] { 3, 10, 11 }, db.Select<RpTag>().Select(t => t.Id).OrderBy(x => x));
                Assert.Equal(8, db.Count<RpTagged>());
            }
        }

        // R1: OwnedRows -> CodeByEntryKeys resolves a legacy key-only list entry (no "page.row" text) without
        // opening the child page as a document.
        [Fact]
        public void Cascade_delete_of_key_only_legacy_child_entry_leaves_pages_raw()
        {
            string path = NewPath("legacy-key-entry");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new RpBox { Id = 1, Name = "owner", Items = new() { new RpItem { Code = "k1", Label = "a" }, new RpItem { Code = "k2", Label = "b" } } });
                db.Insert(new RpBox { Id = 2, Name = "keep", Items = new() { new RpItem { Code = "k3", Label = "c" } } });
            }

            // Strip the "page.row" value from k1's entry so OwnedRows must resolve it through CodeByEntryKeys.
            string boxPage = PageContaining(path, nameof(RpBox));
            string boxPagePath = Path.Combine(Path.GetDirectoryName(path)!, boxPage);
            var doc = XDocument.Load(boxPagePath);
            var k1Entry = doc.Descendants(nameof(RpBox))
                .Single(b => b.Element("Name")!.Value == "owner")
                .Element(nameof(RpBox.Items))!.Elements()
                .Single(e => e.Attribute("Code")?.Value == "k1");
            k1Entry.Value = string.Empty;
            doc.Save(boxPagePath);

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.True(db.Delete(new RpBox { Id = 1 }));
                Assert.Empty(DocumentPages(db));
                Assert.Null(db.Find<RpItem>(i => i.Code == "k1"));
                Assert.Null(db.Find<RpItem>(i => i.Code == "k2"));
                Assert.NotNull(db.Find<RpItem>(i => i.Code == "k3"));
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Equal(new[] { 2 }, db.Select<RpBox>().Select(b => b.Id));
                Assert.Equal(new[] { "k3" }, db.Select<RpItem>().Select(i => i.Code));
            }
        }

        // R3: IOService.TryDeleteRow on a raw XML page where rowCode is absent (stale child entry pointing to a live
        // raw page) must return false without falling through to OpenFileOrCreate.
        [Fact]
        public void Cascade_delete_with_stale_child_entry_on_live_raw_page_leaves_page_raw()
        {
            string path = NewPath("stale-delete-miss");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new RpBox { Id = 1, Name = "owner", Items = new() { new RpItem { Code = "k1", Label = "a" } } });
                db.Insert(new RpBox { Id = 2, Name = "keep", Items = new() { new RpItem { Code = "k2", Label = "b" } } });
            }

            string boxPage = PageContaining(path, nameof(RpBox));
            string itemPage = PageContaining(path, nameof(RpItem));
            string itemPageCode = Path.GetFileNameWithoutExtension(itemPage);
            string boxPagePath = Path.Combine(Path.GetDirectoryName(path)!, boxPage);
            var doc = XDocument.Load(boxPagePath);
            doc.Descendants(nameof(RpBox))
                .Single(b => b.Element("Name")!.Value == "owner")
                .Element(nameof(RpBox.Items))!
                .Add(new XElement(nameof(RpItem), new XAttribute("Code", "ghost"), $"{itemPageCode}.missing999"));
            doc.Save(boxPagePath);

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.True(db.Delete(new RpBox { Id = 1 }));
                Assert.Empty(DocumentPages(db));
                Assert.Contains(itemPage, RawPages(db));
                Assert.Null(db.Find<RpItem>(i => i.Code == "k1"));
                Assert.NotNull(db.Find<RpItem>(i => i.Code == "k2"));
            }
        }

        // R3: self-referencing cascade cycle (A -> B -> A) hits TryDeleteRow for A a second time on a live raw page;
        // the miss must keep the page raw.
        [Fact]
        public void Self_cascade_cycle_leaves_node_page_raw()
        {
            string path = NewPath("self-cycle-raw");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                var a = new RpNode { Id = 1, Name = "A" };
                var b = new RpNode { Id = 2, Name = "B" };
                db.Insert(a);
                db.Insert(b);
                db.Insert(new RpNode { Id = 3, Name = "Keep" });

                a.Next = b;
                db.Update(a);
                b.Next = a;
                db.Update(b);
            }

            string nodePage = PageContaining(path, nameof(RpNode));
            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.True(db.Delete(new RpNode { Id = 1 }));
                Assert.Empty(DocumentPages(db));
                Assert.Contains(nodePage, RawPages(db));
                Assert.Equal(new[] { 3 }, db.Select<RpNode>().Select(n => n.Id));
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
                Assert.Equal(new[] { 3 }, db.Select<RpNode>().Select(n => n.Id));
        }

        // XmlEngine.Relations.cs:434: ParseParent checks whether a stale entry's code still names a row; that check
        // must use RowExists (PageHoldsRow) and leave the referenced child page raw.
        [Fact]
        public void ParseParent_stale_entry_check_leaves_checked_child_page_raw()
        {
            string path = NewPath("parse-parent-stale");
            string pad = new string('x', 400);
            var options = new DatabaseOptions { InitialCreate = true, EnableIndexing = true, PageSize = 512 };
            using (var db = new XodContext(path, null, options))
            {
                db.Insert(new RpShelf
                {
                    Id = 1,
                    Name = "S1",
                    Books = new()
                    {
                        new RpBook { Code = "b1", Pad = pad },
                        new RpBook { Code = "b2", Pad = pad }
                    }
                });
            }

            // Pick the full first page deterministically from b1's list entry (not alphabetically by random page code, R9).
            string shelfPage = PageContaining(path, nameof(RpShelf));
            string shelfPagePath = Path.Combine(Path.GetDirectoryName(path)!, shelfPage);
            var doc = XDocument.Load(shelfPagePath);
            var booksList = doc.Descendants(nameof(RpShelf)).Single().Element(nameof(RpShelf.Books))!;
            string b1PageCode = booksList.Elements().Single(e => e.Attribute("Code")?.Value == "b1").Value.Split('.')[0];
            string b2PageCode = booksList.Elements().Single(e => e.Attribute("Code")?.Value == "b2").Value.Split('.')[0];
            Assert.NotEqual(b1PageCode, b2PageCode);
            string firstBookPage = b1PageCode + ".xpag";

            // Add a stale entry pointing to a missing row on b1's full page.
            booksList.Add(new XElement(nameof(RpBook), new XAttribute("Code", "reused"), $"{b1PageCode}.missing999"));
            doc.Save(shelfPagePath);

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true, PageSize = 512 }))
            {
                // Inserting a book linked to shelf 1 opens the shelf page (write) and an append book page (write),
                // but checking the stale entry on firstBookPage must leave firstBookPage raw.
                db.Insert(new RpBook { Code = "reused", RpShelfId = 1, Pad = pad });
                Assert.DoesNotContain(firstBookPage, DocumentPages(db));
            }

            // Confirm "reused" landed on a different page than firstBookPage so the guard never passes by luck.
            var afterDoc = XDocument.Load(shelfPagePath);
            string reusedPageCode = afterDoc.Descendants(nameof(RpShelf)).Single()
                .Element(nameof(RpShelf.Books))!.Elements()
                .Single(e => e.Attribute("Code")?.Value == "reused").Value.Split('.')[0];
            Assert.NotEqual(b1PageCode, reusedPageCode);

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true, PageSize = 512 }))
            {
                var shelf = db.Find<RpShelf>(s => s.Id == 1, include: "*");
                Assert.Equal(new[] { "b1", "b2", "reused" }, shelf.Books.Select(b => b.Code).OrderBy(c => c, StringComparer.Ordinal));
            }
        }

        // R2: inside a buffered batch and inside a transaction, updating a parent's key and then cascade-deleting it
        // (and the ISS-208 case where the owning parent's key is updated before deleting the non-owning parent) must
        // see the in-flight key change via the read-only code-lookup helper.
        [Theory]
        [InlineData("buffered", true)]
        [InlineData("buffered", false)]
        [InlineData("transaction", true)]
        [InlineData("transaction", false)]
        public void Key_update_then_cascade_delete_and_shared_child_see_in_flight_changes(string mode, bool indexing)
        {
            string path = NewPath($"r2-{mode}-{(indexing ? "idx" : "noidx")}");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = indexing }))
            {
                db.Insert(new RpBin { Code = "A", Bolts = new() { new RpBolt { Code = "b1" } } });
                db.Insert(new RpBin { Code = "Owner1", Bolts = new() { new RpBolt { Code = "shared" } } });
                db.Insert(new RpBin { Code = "Other", Bolts = new() { new RpBolt { Code = "other-own" } } });
                db.Insert(new RpBin { Code = "Keep", Bolts = new() { new RpBolt { Code = "keep-own" } } });
            }

            // Duplicate "shared" into "Other"'s list (ISS-208).
            string binPage = PageContaining(path, nameof(RpBin));
            string binPagePath = Path.Combine(Path.GetDirectoryName(path)!, binPage);
            var doc = XDocument.Load(binPagePath);
            var bins = doc.Descendants(nameof(RpBin)).ToList();
            var sharedEntry = bins.Single(b => b.Element("Code")!.Value == "Owner1")
                .Element(nameof(RpBin.Bolts))!.Elements().Single(e => e.Attribute("Code")?.Value == "shared");
            bins.Single(b => b.Element("Code")!.Value == "Other")
                .Element(nameof(RpBin.Bolts))!.Add(new XElement(sharedEntry));
            doc.Save(binPagePath);
            DropIndexes(path);

            var options = new DatabaseOptions
            {
                EnableIndexing = indexing,
                Durability = mode == "buffered" ? DurabilityMode.Buffered : DurabilityMode.Immediate
            };

            using (var db = new XodContext(path, null, options))
            {
                void RunWork()
                {
                    // 1. Update parent "A"'s key to "B", then cascade-delete "B".
                    var binA = db.Find<RpBin>(b => b.Code == "A", include: "*");
                    Assert.True(db.Update(binA, new RpBin { Code = "B", Bolts = new() { new RpBolt { Code = "b1" } } }));
                    Assert.Equal("B", db.Find<RpBolt>(b => b.Code == "b1")?.RpBinCode);
                    Assert.True(db.Delete(new RpBin { Code = "B" }));
                    Assert.Null(db.Find<RpBin>(b => b.Code == "B"));
                    Assert.Null(db.Find<RpBolt>(b => b.Code == "b1"));

                    // 2. ISS-208: update "Owner1"'s key to "Owner2", then delete "Other" (must find "Owner2" by its
                    //    new key and keep "shared"), then delete "Owner2" (must take "shared").
                    var owner1 = db.Find<RpBin>(b => b.Code == "Owner1", include: "*");
                    Assert.True(db.Update(owner1, new RpBin { Code = "Owner2", Bolts = new() { new RpBolt { Code = "shared" } } }));
                    Assert.True(db.Delete(new RpBin { Code = "Other" }));
                    Assert.NotNull(db.Find<RpBolt>(b => b.Code == "shared"));
                    Assert.Null(db.Find<RpBolt>(b => b.Code == "other-own"));

                    Assert.True(db.Delete(new RpBin { Code = "Owner2" }));
                    Assert.Null(db.Find<RpBolt>(b => b.Code == "shared"));
                }

                if (mode == "transaction")
                {
                    using var tx = db.BeginTransaction();
                    RunWork();
                    tx.Commit();
                }
                else
                {
                    RunWork();
                    db.Flush();
                }

                Assert.Equal(new[] { "Keep" }, db.Select<RpBin>().Select(b => b.Code));
                Assert.Equal(new[] { "keep-own" }, db.Select<RpBolt>().Select(b => b.Code));
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = indexing }))
            {
                Assert.Equal(new[] { "Keep" }, db.Select<RpBin>().Select(b => b.Code));
                Assert.Equal(new[] { "keep-own" }, db.Select<RpBolt>().Select(b => b.Code));
            }
        }

        // TASK-114 rollback with pages staying raw on XML: a cascade that fails part way is undone whole in direct,
        // buffered, and transaction modes, and no .xpag enters cachedFiles.
        [Theory]
        [InlineData("direct")]
        [InlineData("buffered")]
        [InlineData("transaction")]
        public void Failed_cascade_delete_rolls_back_whole_and_leaves_pages_raw(string mode)
        {
            string path = NewPath("failed-cascade-" + mode);
            SeedCustomers(path);

            var options = new DatabaseOptions
            {
                EnableIndexing = true,
                Durability = mode == "buffered" ? DurabilityMode.Buffered : DurabilityMode.Immediate
            };

            using (var db = new XodContext(path, null, options))
            {
                int orderDeletes = 0;
                string[] docsBeforeThrow = null;
                db.BeforeAction += (_, e) =>
                {
                    if (e.Action == DatabaseActions.Delete && e.Type == typeof(RpOrder) && ++orderDeletes == 2)
                    {
                        docsBeforeThrow = DocumentPages(db);
                        throw new InvalidOperationException("stop cascade part way");
                    }
                };

                if (mode == "transaction")
                {
                    using var tx = db.BeginTransaction();
                    Assert.Throws<InvalidOperationException>(() => db.Delete(new RpCustomer { Id = 1 }));
                    Assert.Empty(docsBeforeThrow);
                    Assert.Empty(DocumentPages(db));
                    Assert.Equal(3, db.Count<RpCustomer>());
                    Assert.Equal(6, db.Count<RpOrder>());
                    Assert.Equal(12, db.Count<RpLine>());
                    tx.Commit();
                }
                else
                {
                    Assert.Throws<InvalidOperationException>(() => db.Delete(new RpCustomer { Id = 1 }));
                    Assert.Empty(docsBeforeThrow);
                    Assert.Empty(DocumentPages(db));
                    Assert.Equal(3, db.Count<RpCustomer>());
                    Assert.Equal(6, db.Count<RpOrder>());
                    Assert.Equal(12, db.Count<RpLine>());
                    if (mode == "buffered")
                        db.Flush();
                }
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
                AssertAllThreeCustomersIntact(db);
        }

        // Encrypted XML, JSON, and Binary (where the raw path is off and ISS-037 needs the cold-page document path):
        // cold cascade delete, self-cascade cycle, and buffered flush/reopen all work cleanly.
        [Theory]
        [InlineData(StorageFormat.Xml, "secret-pass", ".xod")]
        [InlineData(StorageFormat.Json, null, ".xodj")]
        [InlineData(StorageFormat.Binary, null, ".xodb")]
        public void Cold_cascade_delete_works_on_encrypted_xml_json_and_binary(StorageFormat format, string password, string ext)
        {
            string path = NewPath($"nonraw-{format}-{(password != null ? "enc" : "plain")}", ext);
            SeedCustomers(path, password, format);

            // Also seed a self-cascade cycle and convention-key parent/child in the same database.
            using (var db = new XodContext(path, password, new DatabaseOptions { EnableIndexing = true, StorageFormat = format }))
            {
                var a = new RpNode { Id = 1, Name = "A" };
                var b = new RpNode { Id = 2, Name = "B" };
                db.Insert(a);
                db.Insert(b);
                db.Insert(new RpNode { Id = 3, Name = "Keep" });
                a.Next = b;
                db.Update(a);
                b.Next = a;
                db.Update(b);

                db.Insert(new RpBox { Id = 1, Name = "owner", Items = new() { new RpItem { Code = "k1", Label = "a" } } });
                db.Insert(new RpBox { Id = 2, Name = "keep", Items = new() { new RpItem { Code = "k2", Label = "b" } } });
            }

            // Reopen cold (nothing cached yet) and run cascade deletes (ISS-037 cold-page path).
            using (var db = new XodContext(path, password, new DatabaseOptions
            {
                EnableIndexing = true,
                StorageFormat = format,
                Durability = DurabilityMode.Buffered
            }))
            {
                Assert.True(db.Delete(new RpCustomer { Id = 1 }));
                Assert.True(db.Delete(new RpNode { Id = 1 }));
                Assert.True(db.Delete(new RpBox { Id = 1 }));
                db.Flush();

                AssertCustomerOneGone(db);
                Assert.Equal(new[] { 3 }, db.Select<RpNode>().Select(n => n.Id));
                Assert.Equal(new[] { "k2" }, db.Select<RpItem>().Select(i => i.Code));
            }

            using (var db = new XodContext(path, password, new DatabaseOptions { EnableIndexing = true, StorageFormat = format }))
            {
                AssertCustomerOneGone(db);
                Assert.Equal(new[] { 3 }, db.Select<RpNode>().Select(n => n.Id));
                Assert.Equal(new[] { "k2" }, db.Select<RpItem>().Select(i => i.Code));
            }
        }

        // R10: JSON cold-page cascade delete with hand-edited ISS-208 shared child and stale child entry on a live page.
        [Fact]
        public void Cold_json_cascade_delete_handles_shared_child_and_stale_entry()
        {
            string path = NewPath("nonraw-json-shared-stale", ".xodj");
            var ser = new JsonStorageSerializer();
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true, StorageFormat = StorageFormat.Json }))
            {
                db.Insert(new RpBox { Id = 1, Name = "owner", Items = new() { new RpItem { Code = "shared", Label = "s" } } });
                db.Insert(new RpBox { Id = 2, Name = "other", Items = new() { new RpItem { Code = "other-own", Label = "o" } } });
                db.Insert(new RpBox { Id = 3, Name = "keep", Items = new() { new RpItem { Code = "keep-own", Label = "k" } } });
            }

            // Hand-edit JSON pages to duplicate "shared" into "other" (ISS-208) and add a stale entry on "owner".
            string dir = Path.GetDirectoryName(path)!;
            string boxPagePath = null;
            string itemPageCode = null;
            foreach (string file in Directory.GetFiles(dir, "*.xpag"))
            {
                var parsed = ser.Deserialize(File.ReadAllBytes(file));
                if (parsed.Descendants(nameof(RpBox)).Any())
                    boxPagePath = file;
                if (parsed.Descendants(nameof(RpItem)).Any())
                    itemPageCode = Path.GetFileNameWithoutExtension(file);
            }
            Assert.NotNull(boxPagePath);
            Assert.NotNull(itemPageCode);

            var doc = ser.Deserialize(File.ReadAllBytes(boxPagePath!));
            var boxes = doc.Descendants(nameof(RpBox)).ToList();
            var ownerList = boxes.Single(b => b.Element("Name")!.Value == "owner").Element(nameof(RpBox.Items))!;
            var sharedEntry = ownerList.Elements().Single(e => e.Attribute("Code")?.Value == "shared");
            boxes.Single(b => b.Element("Name")!.Value == "other")
                .Element(nameof(RpBox.Items))!.Add(new XElement(sharedEntry));
            ownerList.Add(new XElement(nameof(RpItem), new XAttribute("Code", "ghost"), $"{itemPageCode}.missing999"));
            File.WriteAllBytes(boxPagePath!, ser.Serialize(doc));
            DropIndexes(path);

            using (var db = new XodContext(path, null, new DatabaseOptions
            {
                EnableIndexing = true,
                StorageFormat = StorageFormat.Json,
                Durability = DurabilityMode.Buffered
            }))
            {
                Assert.True(db.Delete(new RpBox { Id = 2 }));
                Assert.NotNull(db.Find<RpItem>(i => i.Code == "shared"));
                Assert.Null(db.Find<RpItem>(i => i.Code == "other-own"));

                Assert.True(db.Delete(new RpBox { Id = 1 }));
                db.Flush();
                Assert.Equal(new[] { 3 }, db.Select<RpBox>().Select(b => b.Id));
                Assert.Equal(new[] { "keep-own" }, db.Select<RpItem>().Select(i => i.Code));
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true, StorageFormat = StorageFormat.Json }))
            {
                Assert.Equal(new[] { 3 }, db.Select<RpBox>().Select(b => b.Id));
                Assert.Equal(new[] { "keep-own" }, db.Select<RpItem>().Select(i => i.Code));
            }
        }

        // CodedHere trap: a raw XML page created by the current process has CodedHere == true (RawPageBuffer.HoldsCode
        // skips it for NewRowCode). PageHoldsRow for an existence check must still report live rows on that page as true
        // without converting the page into a document.
        [Fact]
        public void PageHoldsRow_finds_live_row_on_page_created_by_current_process_without_promoting_page()
        {
            string path = NewPath("coded-here-exists");
            using var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true });
            db.Insert(new RpItem { Code = "live", RpBoxId = 1, Label = "fresh" });
            Assert.Empty(DocumentPages(db));

            string itemPage = PageContaining(path, nameof(RpItem));
            string rowCode = XDocument.Load(Path.Combine(Path.GetDirectoryName(path)!, itemPage))
                .Descendants("Row").Single().Attribute("code")!.Value;

            object io = GetIo(db);
            MethodInfo pageHoldsRow = io.GetType().GetMethod("PageHoldsRow", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Assert.True((bool)pageHoldsRow.Invoke(io, new object[] { itemPage, rowCode, false })!);
            Assert.False((bool)pageHoldsRow.Invoke(io, new object[] { itemPage, "missing999", false })!);
            Assert.Empty(DocumentPages(db));
            Assert.Contains(itemPage, RawPages(db));
        }

        // ISS-234: GetStatistics must count non-full XML pages via TryCountRowsInRawPage just like Count does,
        // leaving raw XML pages out of cachedFiles.
        [Fact]
        public void GetStatistics_leaves_non_full_xml_pages_raw()
        {
            string path = NewPath("iss234-getstats");
            SeedCustomers(path);

            using var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true });
            Assert.Empty(DocumentPages(db));

            var stats = db.GetStatistics();
            Assert.Equal(3, stats.TableCount);
            Assert.Equal(3 + 6 + 12, stats.TotalRowCount);
            Assert.Equal(3, stats.Tables.Single(t => t.TableName == typeof(RpCustomer).FullName).RowCount);
            Assert.Equal(6, stats.Tables.Single(t => t.TableName == typeof(RpOrder).FullName).RowCount);
            Assert.Equal(12, stats.Tables.Single(t => t.TableName == typeof(RpLine).FullName).RowCount);
            Assert.Empty(DocumentPages(db));
            Assert.NotEmpty(RawPages(db));
        }

        // ISS-234: ParseParent on a child update whose parent already lists it must check read-only first and leave
        // the parent's raw XML page raw.
        [Fact]
        public void ParseParent_noop_child_update_leaves_parent_page_raw()
        {
            string path = NewPath("iss234-parseparent-noop");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new RpShelf
                {
                    Id = 1,
                    Name = "S1",
                    Books = new() { new RpBook { Code = "b1", Pad = "v1" } }
                });
            }

            string shelfPage = PageContaining(path, nameof(RpShelf));

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Empty(DocumentPages(db));
                Assert.True(db.Update(new RpBook { Code = "b1", RpShelfId = 1, Pad = "v2" }));
                Assert.DoesNotContain(shelfPage, DocumentPages(db));
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                var book = db.Find<RpBook>(b => b.Code == "b1");
                Assert.Equal("v2", book.Pad);
                Assert.Equal(1, book.RpShelfId);
                var shelf = db.Find<RpShelf>(s => s.Id == 1, include: "*");
                Assert.Equal(new[] { "b1" }, shelf.Books.Select(b => b.Code));
            }
        }

        // ISS-234: RemoveFromParentElements must check read-only whether the parent actually lists the child before
        // opening the parent page via RowToChange, so a miss leaves the parent's raw XML page raw.
        [Fact]
        public void RemoveFromParentElements_miss_leaves_parent_page_raw()
        {
            string path = NewPath("iss234-remove-parent-miss");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new RpShelf
                {
                    Id = 1,
                    Name = "S1",
                    Books = new()
                    {
                        new RpBook { Code = "b1", Pad = "one" },
                        new RpBook { Code = "b2", Pad = "two" }
                    }
                });
            }

            string shelfPage = PageContaining(path, nameof(RpShelf));
            string shelfPagePath = Path.Combine(Path.GetDirectoryName(path)!, shelfPage);

            // Hand-remove b1 from S1's <Books> list so S1 no longer lists b1 while b1 still names S1.
            var doc = XDocument.Load(shelfPagePath);
            doc.Descendants(nameof(RpShelf)).Single()
                .Element(nameof(RpShelf.Books))!.Elements()
                .Single(e => e.Attribute("Code")?.Value == "b1")
                .Remove();
            doc.Save(shelfPagePath);

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Empty(DocumentPages(db));
                Assert.True(db.Delete(new RpBook { Code = "b1" }));
                Assert.DoesNotContain(shelfPage, DocumentPages(db));
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Null(db.Find<RpBook>(b => b.Code == "b1"));
                Assert.NotNull(db.Find<RpBook>(b => b.Code == "b2"));
            }
        }

        // ISS-234: SetChildItem's indexed branch must go through ItemCodeByKeys so a stale child index throws
        // DatabaseFileException (StaleIndex) consistently instead of silently returning pkCodes.First() unchecked.
        [Fact]
        public void SetChildItem_stale_child_index_throws_DatabaseFileException()
        {
            string path = NewPath("iss234-setchild-stale");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new RpShelf { Id = 1, Name = "S1", Books = new() { new RpBook { Code = "b1" }, new RpBook { Code = "keep" } } });
                db.Flush();
            }

            // Remove b1 from the book page on disk while leaving the .xidx index file intact (stale index).
            string bookPage = PageContaining(path, nameof(RpBook));
            string bookPagePath = Path.Combine(Path.GetDirectoryName(path)!, bookPage);
            var doc = XDocument.Load(bookPagePath);
            doc.Descendants("Row").Single(r => r.Element(nameof(RpBook))?.Element("Code")?.Value == "b1").Remove();
            doc.Save(bookPagePath);

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                var ex = Assert.Throws<DatabaseFileException>(() =>
                    db.Insert(new RpShelf { Id = 2, Name = "S2", Books = new() { new RpBook { Code = "b1" } } }));
                Assert.Contains("index", ex.Message, StringComparison.OrdinalIgnoreCase);
            }
        }

        // ISS-234: ReferenceMap (single reference) and ParseChildren (plain list of keyed items) must resolve existing
        // item codes via ItemCodeByKeys without promoting standalone target pages into cachedFiles.
        [Fact]
        public void ReferenceMap_and_ParseChildren_leave_referenced_standalone_page_raw()
        {
            string path = NewPath("iss234-refmap-parsechildren");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new RpRefTarget { Id = 1, Name = "T1" });
                db.Insert(new RpRefTarget { Id = 2, Name = "T2" });
                db.Insert(new RpRefTarget { Id = 3, Name = "T3" });
            }

            string targetPage = PageContaining(path, nameof(RpRefTarget));

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Empty(DocumentPages(db));
                db.Insert(new RpRefHolder
                {
                    Id = 10,
                    PrimaryTarget = new RpRefTarget { Id = 1 },
                    ExtraTargets = new() { new RpRefTarget { Id = 2 }, new RpRefTarget { Id = 3 } }
                });
                Assert.DoesNotContain(targetPage, DocumentPages(db));
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                var holder = db.Find<RpRefHolder>(h => h.Id == 10, include: "*");
                Assert.Equal(1, holder.PrimaryTargetId);
                Assert.Equal("T1", holder.PrimaryTarget.Name);
                Assert.Equal(new[] { 2, 3 }, holder.ExtraTargets.Select(t => t.Id).OrderBy(id => id));
            }
        }

        // ISS-234: ValidateUniqueAndPrimaryConstraints for composite primary keys must check existing codes via
        // ItemCodeByKeys without promoting raw XML pages into cachedFiles.
        [Fact]
        public void Composite_primary_key_validation_leaves_existing_pages_raw()
        {
            string path = NewPath("iss234-composite-pk");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new RpCompositeRow { Tenant = "t1", Seq = 1, Value = "a" });
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Empty(DocumentPages(db));
                db.Insert(new RpCompositeRow { Tenant = "t1", Seq = 2, Value = "b" });
                Assert.Empty(DocumentPages(db));

                Assert.Throws<ReservedPrimaryKeyException>(() =>
                    db.Insert(new RpCompositeRow { Tenant = "t1", Seq = 1, Value = "dup" }));
                Assert.Empty(DocumentPages(db));
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
                Assert.Equal(2, db.Count<RpCompositeRow>());
        }

        // ISS-234: Delete fallback on a keyless type with an indexed property must collect matching item codes via the
        // index and delete them without promoting raw XML pages into cachedFiles.
        [Fact]
        public void Delete_keyless_indexed_row_leaves_pages_raw()
        {
            string path = NewPath("iss234-delete-keyless-idx");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new RpIndexedLog { Tag = "drop", Message = "m1" });
                db.Insert(new RpIndexedLog { Tag = "drop", Message = "m2" });
                db.Insert(new RpIndexedLog { Tag = "keep", Message = "m3" });
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Empty(DocumentPages(db));
                Assert.True(db.Delete(new RpIndexedLog { Tag = "drop" }));
                Assert.Empty(DocumentPages(db));
                Assert.Equal(1, db.Count<RpIndexedLog>());
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                var remaining = Assert.Single(db.Select<RpIndexedLog>());
                Assert.Equal("keep", remaining.Tag);
                Assert.Equal("m3", remaining.Message);
            }
        }
    }
}
