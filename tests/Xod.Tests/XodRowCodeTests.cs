using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Xod;
using Xod.Helpers;
using Xod.Services;
using Xunit;

namespace Xod.Tests
{
    /// <summary>
    /// A row code unique in its page (PLAN-097). A row is found by its code within its page, and codes are drawn at random
    /// per process: ISS-211, a new row was given a code its page already held; ISS-197, a page that holds two rows with
    /// one code (XOD 1.x drew codes at random too) is recoded once, at an open holding the database alone, which then
    /// records it in the database file. With two rows on one code, a lookup by the earlier row's key returned the later.
    /// </summary>
    [Collection(InProcessHookCollection.Name)]
    public class XodRowCodeTests : IDisposable
    {
        private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "xod-rowcode-" + Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        private string NewPath(string name, string extension = ".xod")
        {
            string dir = Path.Combine(tempRoot, name);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "rc" + extension);
        }

        // A class of scalars alone: the raw writer's.
        public class RcNote
        {
            [PrimaryKey] public string Name { get; set; }
            public string Text { get; set; }
        }

        // A class with a relation: the document writer's.
        public class RcBin
        {
            [PrimaryKey] public string Name { get; set; }
            [Children] public List<RcBolt> Bolts { get; set; }
        }

        public class RcBolt
        {
            [PrimaryKey] public string Code { get; set; }
            public string RcBinName { get; set; }
        }

        private static readonly Regex RowCode = new Regex("<Row code=\"([^\"]+)\"");

        // The codes of the rows of the table's pages, in page order.
        private static List<string> Codes(string path, string table)
        {
            string dir = Path.GetDirectoryName(path)!;
            var tableFile = System.Xml.Linq.XDocument.Load(Path.Combine(dir, table + ".xtab"));
            return tableFile.Descendants("Page").Select(p => p.Attribute("file")!.Value)
                .SelectMany(f => RowCode.Matches(File.ReadAllText(Path.Combine(dir, f))).Select(m => m.Groups[1].Value))
                .ToList();
        }

        private static string PageOf(string path, string table)
        {
            string dir = Path.GetDirectoryName(path)!;
            var tableFile = System.Xml.Linq.XDocument.Load(Path.Combine(dir, table + ".xtab"));
            return Path.Combine(dir, tableFile.Descendants("Page").Single().Attribute("file")!.Value);
        }

        // The writes on this thread draw `code` first, then codes of their own.
        private static void DrawingFirst(string code, Action writes)
        {
            bool drawn = false;
            ValueHelper.CodesForTests = () =>
            {
                if (drawn)
                    return null;
                drawn = true;
                return code;
            };
            try { writes(); }
            finally { ValueHelper.CodesForTests = null; }
            Assert.True(drawn, "no code was drawn");
        }

        private const string Record = "Codes=\"Unique\"";

        private static bool Recorded(string path) => File.ReadAllText(path).Contains("Unique");

        // The database as an older version left it: no record in its file, no index (one would be rebuilt from pages).
        private static void AsAnOlderVersionLeftIt(string path)
        {
            File.WriteAllText(path, File.ReadAllText(path).Replace(" " + Record, ""));
            Assert.False(Recorded(path));
            foreach (string index in Directory.GetFiles(Path.GetDirectoryName(path)!, "*.xidx"))
                File.Delete(index);
        }

        // Every row of the table's one page given the code of its first row, as XOD 1.x could leave two.
        private static void OneCodeForAll(string path, string table)
        {
            string page = PageOf(path, table);
            string text = File.ReadAllText(page);
            var codes = RowCode.Matches(text).Select(m => m.Groups[1].Value).ToList();
            foreach (string code in codes.Skip(1))
                text = text.Replace("\"" + code + "\"", "\"" + codes[0] + "\"");
            File.WriteAllText(page, text);
            Assert.Single(Codes(path, table).Distinct());
        }

        [Fact]
        public void A_new_row_is_not_given_a_code_its_page_holds_by_the_raw_writer()
        {
            string path = NewPath("raw");
            using (var db = new XodContext(path))
                db.Insert(new RcNote { Name = "a" });
            string held = Codes(path, typeof(RcNote).FullName!).Single();

            using (var db = new XodContext(path))
            {
                DrawingFirst(held, () => db.Insert(new RcNote { Name = "b" }));
                Assert.Equal("a", db.Find<RcNote>(n => n.Name == "a")?.Name);
                Assert.Equal("b", db.Find<RcNote>(n => n.Name == "b")?.Name);
            }
            var codes = Codes(path, typeof(RcNote).FullName!);
            Assert.Equal(2, codes.Count);
            Assert.Equal(2, codes.Distinct().Count());
        }

        [Fact]
        public void A_new_row_is_not_given_a_code_its_page_holds_by_the_document_writer()
        {
            string path = NewPath("document");
            using (var db = new XodContext(path))
                db.Insert(new RcBin { Name = "a" });
            string held = Codes(path, typeof(RcBin).FullName!).Single();

            using (var db = new XodContext(path))
            {
                DrawingFirst(held, () => db.Insert(new RcBin { Name = "b" }));
                Assert.Equal("a", db.Find<RcBin>(n => n.Name == "a")?.Name);
                Assert.Equal("b", db.Find<RcBin>(n => n.Name == "b")?.Name);
            }
            var codes = Codes(path, typeof(RcBin).FullName!);
            Assert.Equal(2, codes.Count);
            Assert.Equal(2, codes.Distinct().Count());
        }

        // A page this process made isn't asked: no other process's code is on it, and this one never draws a code twice.
        [Fact]
        public void A_page_made_here_is_written_to_without_asking_it()
        {
            string path = NewPath("made-here");
            using (var db = new XodContext(path))
            {
                for (int i = 0; i < 50; i++)
                    db.Insert(new RcNote { Name = "n" + i });
                Assert.Equal(50, db.Count<RcNote>());
            }
            Assert.Equal(50, Codes(path, typeof(RcNote).FullName!).Distinct().Count());
        }

        [Fact]
        public void A_new_database_records_that_its_codes_are_unique()
        {
            string path = NewPath("new");
            using (var db = new XodContext(path))
                db.Insert(new RcNote { Name = "a" });
            Assert.Contains(Record, File.ReadAllText(path));
        }

        [Fact]
        public void A_page_that_repeats_a_code_is_recoded_at_the_open_and_the_database_records_it()
        {
            string path = NewPath("recode");
            string table = typeof(RcNote).FullName!;
            using (var db = new XodContext(path))
                foreach (string name in new[] { "a", "b", "c" })
                    db.Insert(new RcNote { Name = name, Text = name + "!" });
            OneCodeForAll(path, table);
            string shared = Codes(path, table)[0];
            AsAnOlderVersionLeftIt(path);

            using (var db = new XodContext(path))
            {
                foreach (string name in new[] { "a", "b", "c" })
                    Assert.Equal(name + "!", db.Find<RcNote>(n => n.Name == name)?.Text);
                Assert.Equal(3, db.Count<RcNote>());
            }
            var codes = Codes(path, table);
            Assert.Equal(3, codes.Distinct().Count());
            Assert.Equal(shared, codes[2]); // the later row keeps the code every lookup gave it
            Assert.Contains(Record, File.ReadAllText(path));
        }

        // An index written while the page repeated a code names one code for both rows: the pass drops it before it
        // writes a page, and the next read rebuilds it from the recoded pages.
        [Fact]
        public void The_index_written_before_the_recode_is_dropped()
        {
            string path = NewPath("index");
            string table = typeof(RcNote).FullName!;
            using (var db = new XodContext(path))
                foreach (string name in new[] { "a", "b" })
                    db.Insert(new RcNote { Name = name, Text = name + "!" });
            OneCodeForAll(path, table);
            foreach (string index in Directory.GetFiles(Path.GetDirectoryName(path)!, "*.xidx"))
                File.Delete(index);
            // Opened with the record (as an older version that wrote it would leave it): its index names one code twice.
            using (var db = new XodContext(path))
                db.Find<RcNote>(n => n.Name == "a");
            Assert.NotEmpty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.xidx"));
            File.WriteAllText(path, File.ReadAllText(path).Replace(" " + Record, ""));

            using (var db = new XodContext(path))
            {
                Assert.Equal("a!", db.Find<RcNote>(n => n.Name == "a")?.Text);
                Assert.Equal("b!", db.Find<RcNote>(n => n.Name == "b")?.Text);
            }
        }

        [Fact]
        public void A_json_page_that_repeats_a_code_is_recoded()
        {
            string path = NewPath("json", ".xodj");
            string table = typeof(RcNote).FullName!;
            using (var db = new XodContext(path))
                foreach (string name in new[] { "a", "b" })
                    db.Insert(new RcNote { Name = name, Text = name + "!" });
            string dir = Path.GetDirectoryName(path)!;
            string page = Directory.GetFiles(dir, "*.xpag").Single();
            string text = File.ReadAllText(page);
            var codes = Regex.Matches(text, "\"([0-9a-f]{9})\"").Select(m => m.Groups[1].Value).Distinct().ToList();
            Assert.Equal(2, codes.Count);
            File.WriteAllText(page, text.Replace("\"" + codes[1] + "\"", "\"" + codes[0] + "\""));
            File.WriteAllText(path, File.ReadAllText(path).Replace("Unique", ""));
            foreach (string index in Directory.GetFiles(dir, "*.xidx"))
                File.Delete(index);

            using (var db = new XodContext(path))
            {
                Assert.Equal("a!", db.Find<RcNote>(n => n.Name == "a")?.Text);
                Assert.Equal("b!", db.Find<RcNote>(n => n.Name == "b")?.Text);
            }
            Assert.Contains("Unique", File.ReadAllText(path));
        }

        // A page document's map of codes follows the document when a watcher of its changes throws after the change (a
        // transaction's capture of the page failing): a map that missed an added row hid it from the failed statement's
        // undo, which left it in the page; one that kept a removed row named a row no longer there.
        [Fact]
        public void A_page_s_code_map_follows_its_document_when_a_watcher_throws()
        {
            var doc = System.Xml.Linq.XDocument.Parse("<TablePage><Rows><Row code=\"a\"><X /></Row></Rows></TablePage>");
            var page = new XFile(doc, typeof(TablePage), "p.xpag");
            Assert.NotNull(page.GetRowByCode("a")); // the map is built
            doc.Changed += (_, _) => throw new IOException("injected: the capture failed");

            var row = new System.Xml.Linq.XElement("Row", new System.Xml.Linq.XAttribute("code", "b"), new System.Xml.Linq.XElement("X"));
            Assert.Throws<IOException>(() => page.AddRow("b", row));
            Assert.Same(row, page.GetRowByCode("b"));

            Assert.Throws<IOException>(() => page.RemoveRow(row));
            Assert.Null(page.GetRowByCode("b"));
            Assert.NotNull(page.GetRowByCode("a"));
        }

        // A page a table names that isn't there wasn't checked: the database isn't recorded, and the open goes on (the
        // reads of that table report it). Once it is back, the next open checks it and records the database.
        [Fact]
        public void A_page_that_isn_t_there_leaves_the_database_unrecorded()
        {
            string path = NewPath("missing");
            using (var db = new XodContext(path))
            {
                db.Insert(new RcNote { Name = "a" });
                db.Insert(new RcBin { Name = "b" });
            }
            AsAnOlderVersionLeftIt(path);
            string page = PageOf(path, typeof(RcBin).FullName!);
            File.Move(page, page + ".away");

            using (var db = new XodContext(path))
                Assert.Equal(1, db.Count<RcNote>());
            Assert.False(Recorded(path));

            File.Move(page + ".away", page);
            using (var db = new XodContext(path))
                Assert.Equal(1, db.Count<RcBin>());
            Assert.True(Recorded(path));
        }

        // A folder that holds tables but no database file (lost, or not copied) opens as a new database: it is checked
        // like one without the record, not recorded unchecked (review of TASK-113).
        [Fact]
        public void A_database_made_beside_tables_is_checked()
        {
            string path = NewPath("beside");
            string table = typeof(RcNote).FullName!;
            using (var db = new XodContext(path))
                foreach (string name in new[] { "a", "b" })
                    db.Insert(new RcNote { Name = name, Text = name + "!" });
            OneCodeForAll(path, table);
            AsAnOlderVersionLeftIt(path);
            File.Delete(path);

            using (var db = new XodContext(path))
            {
                Assert.Equal("a!", db.Find<RcNote>(n => n.Name == "a")?.Text);
                Assert.Equal("b!", db.Find<RcNote>(n => n.Name == "b")?.Text);
            }
            Assert.True(Recorded(path));
        }

        // A Binary database, through the migrator: the pass reads and writes its pages as documents.
        [Fact]
        public void A_binary_page_that_repeats_a_code_is_recoded()
        {
            string path = NewPath("binary-source");
            string table = typeof(RcNote).FullName!;
            using (var db = new XodContext(path))
                foreach (string name in new[] { "a", "b" })
                    db.Insert(new RcNote { Name = name, Text = name + "!" });
            OneCodeForAll(path, table);
            AsAnOlderVersionLeftIt(path);
            string target = Path.Combine(tempRoot, "binary-target");
            XodMigrator.ConvertDatabase(Path.GetDirectoryName(path)!, target, StorageFormat.Binary);
            string converted = Directory.GetFiles(target).Single(f => DatabaseFiles.IsDatabaseFile(f));

            using (var db = new XodContext(converted))
            {
                Assert.Equal("a!", db.Find<RcNote>(n => n.Name == "a")?.Text);
                Assert.Equal("b!", db.Find<RcNote>(n => n.Name == "b")?.Text);
            }
        }

        // An encrypted database: made so while the pass was cut short (the page write failing), so its page still
        // repeats a code; the next open, with its password, recodes it.
        [Fact]
        public void An_encrypted_page_that_repeats_a_code_is_recoded()
        {
            string path = NewPath("encrypted");
            string table = typeof(RcNote).FullName!;
            using (var db = new XodContext(path))
                foreach (string name in new[] { "a", "b" })
                    db.Insert(new RcNote { Name = name, Text = name + "!" });
            OneCodeForAll(path, table);
            AsAnOlderVersionLeftIt(path);
            string page = Path.GetFileName(PageOf(path, table));
            int failed = 0;
            Action<string> hook = step =>
            {
                if (Watched.Value == path && step == "file-write:" + page && Interlocked.Exchange(ref failed, 1) == 0)
                    throw new IOException("injected: the page is in use");
            };
            Watched.Value = path;
            FaultInjection.InProcess += hook;
            try
            {
                using (var db = new XodContext(path))
                    db.Secure("rc-password");
            }
            finally
            {
                FaultInjection.InProcess -= hook;
                Watched.Value = null;
            }
            Assert.Equal(1, failed);

            using (var db = new XodContext(path, "rc-password"))
            {
                Assert.Equal("a!", db.Find<RcNote>(n => n.Name == "a")?.Text);
                Assert.Equal("b!", db.Find<RcNote>(n => n.Name == "b")?.Text);
            }
        }

        // An index file another program holds can't be deleted: it is left behind a marker, which no context trusts an
        // index past, and the pass goes on (review of TASK-113: it stopped, and each open read every page again).
        // Windows only: elsewhere a file held open can be deleted.
        [Fact]
        public void An_index_another_program_holds_doesn_t_stop_the_recode()
        {
            if (!OperatingSystem.IsWindows())
                return;
            string path = NewPath("held-index");
            string table = typeof(RcNote).FullName!;
            using (var db = new XodContext(path))
                foreach (string name in new[] { "a", "b" })
                    db.Insert(new RcNote { Name = name, Text = name + "!" });
            OneCodeForAll(path, table);
            foreach (string index in Directory.GetFiles(Path.GetDirectoryName(path)!, "*.xidx"))
                File.Delete(index);
            using (var db = new XodContext(path))
                db.Find<RcNote>(n => n.Name == "a"); // an index naming one code for both rows, written with the record
            string held = Directory.GetFiles(Path.GetDirectoryName(path)!, "*.xidx").Single();
            File.WriteAllText(path, File.ReadAllText(path).Replace(" " + Record, ""));

            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var db = new XodContext(path))
            {
                Assert.Equal("a!", db.Find<RcNote>(n => n.Name == "a")?.Text);
                Assert.Equal("b!", db.Find<RcNote>(n => n.Name == "b")?.Text);
            }
            Assert.True(Recorded(path));
            Assert.Equal(2, Codes(path, table).Distinct().Count());
            using (var db = new XodContext(path))
                Assert.Equal("a!", db.Find<RcNote>(n => n.Name == "a")?.Text);
        }

        private static readonly AsyncLocal<string> Watched = new AsyncLocal<string>();

        // A page write that fails cuts the pass short: the open goes on, the database isn't recorded, and the next open
        // finishes the pass.
        [Fact]
        public void A_recode_cut_short_is_finished_by_the_next_open()
        {
            string path = NewPath("cut-short");
            string table = typeof(RcNote).FullName!;
            using (var db = new XodContext(path))
                foreach (string name in new[] { "a", "b" })
                    db.Insert(new RcNote { Name = name, Text = name + "!" });
            OneCodeForAll(path, table);
            AsAnOlderVersionLeftIt(path);
            string page = Path.GetFileName(PageOf(path, table));

            int failed = 0;
            Action<string> hook = step =>
            {
                if (Watched.Value == path && step == "file-write:" + page && Interlocked.Exchange(ref failed, 1) == 0)
                    throw new IOException("injected: the page is in use");
            };
            Watched.Value = path;
            FaultInjection.InProcess += hook;
            try
            {
                using (var db = new XodContext(path))
                    Assert.Equal(2, db.Count<RcNote>());
            }
            finally
            {
                FaultInjection.InProcess -= hook;
                Watched.Value = null;
            }
            Assert.Equal(1, failed);
            Assert.False(Recorded(path));
            Assert.Single(Codes(path, table).Distinct());

            using (var db = new XodContext(path))
            {
                Assert.Equal("a!", db.Find<RcNote>(n => n.Name == "a")?.Text);
                Assert.Equal("b!", db.Find<RcNote>(n => n.Name == "b")?.Text);
            }
            Assert.Equal(2, Codes(path, table).Distinct().Count());
            Assert.True(Recorded(path));
        }

        // XOD_RO_RW (writable) and XOD_RO_RO (the same folder, read-only), as in the Linux container run; does nothing
        // without them. A context with no hold writes nothing: the pass waits for an open that can.
        [Fact]
        public void An_open_with_no_hold_leaves_a_page_that_repeats_a_code_as_it_is()
        {
            string rw = Environment.GetEnvironmentVariable("XOD_RO_RW");
            string ro = Environment.GetEnvironmentVariable("XOD_RO_RO");
            if (rw == null || ro == null)
                return;
            Directory.CreateDirectory(Path.Combine(rw, "codes"));
            string path = Path.Combine(rw, "codes", "rc.xod");
            string table = typeof(RcNote).FullName!;
            using (var db = new XodContext(path))
                foreach (string name in new[] { "a", "b" })
                    db.Insert(new RcNote { Name = name });
            OneCodeForAll(path, table);
            AsAnOlderVersionLeftIt(path);
            File.Delete(path + ".lock");

            using (var db = new XodContext(Path.Combine(ro, "codes", "rc.xod")))
                Assert.Equal(2, db.Count<RcNote>());
            Assert.False(Recorded(path));
            Assert.Single(Codes(path, table).Distinct());
        }
    }
}
