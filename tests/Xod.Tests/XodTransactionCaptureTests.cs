using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Xod;
using Xod.Engines.Xml;
using Xunit;

namespace Xod.Tests
{
    /// <summary>
    /// ISS-225: a transaction's before-image capture (<c>BeforeFileMutate</c> / <c>CaptureBeforeMutate</c>) must run in
    /// <c>XDocument.Changing</c>, before the document mutates, so a failed capture leaves the in-memory document, its
    /// row map, and the savepoint untouched and allows a later retry in the same transaction once the file is available.
    /// </summary>
    public class XodTransactionCaptureTests : IDisposable
    {
        private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "xod-txcap-" + Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        private string NewPath(string name)
        {
            string dir = Path.Combine(tempRoot, name);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "txcap.xod");
        }

        // Non-standalone entity so writes go through cached XDocument pages (IOService.Watch).
        public class TcBin
        {
            [PrimaryKey] public string Name { get; set; }
            public string Label { get; set; }
            [Children] public List<TcBolt> Bolts { get; set; }
        }

        public class TcBolt
        {
            [PrimaryKey] public string Code { get; set; }
            public string TcBinName { get; set; }
        }

        private static object GetIo(XodContext db) =>
            typeof(XmlEngine).GetField("ioService", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(db.Engine)!;

        private static string PageContaining(string dbPath, string elementName) =>
            Path.GetFileName(Directory.GetFiles(Path.GetDirectoryName(dbPath)!, "*.xpag")
                .Single(f => File.ReadAllText(f).Contains("<" + elementName + ">")));

        private static XDocument OpenCachedPageDocument(XodContext db, string pageFileName)
        {
            object io = GetIo(db);
            MethodInfo open = io.GetType().GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
                .Single(m => m.Name == "OpenFileOrCreate" && !m.IsGenericMethod);
            object xfile = open.Invoke(io, new object[] { pageFileName, typeof(TablePage), true, false })!;
            return (XDocument)xfile.GetType().GetProperty("Document")!.GetValue(xfile)!;
        }

        private static int DirtyBatchFileCount(XodContext db)
        {
            object io = GetIo(db);
            object pending = io.GetType().GetField("dirtyBatchFiles", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(io)!;
            return (int)pending.GetType().GetProperty("Count", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pending)!;
        }

        [Fact]
        public void Failed_before_image_capture_on_insert_leaves_document_unmutated_and_allows_retry()
        {
            string path = NewPath("insert-fail");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new TcBin { Name = "a", Label = "v1" });
            }

            string binPage = PageContaining(path, nameof(TcBin));

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                using var tx = db.BeginTransaction();
                XDocument pageDoc = OpenCachedPageDocument(db, binPage);
                string snapshotBefore = pageDoc.ToString(SaveOptions.DisableFormatting);

                int changedEvents = 0;
                pageDoc.Changed += (_, _) => changedEvents++;

                object io = GetIo(db);
                PropertyInfo hookProp = io.GetType().GetProperty("BeforeFileMutate", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var originalHook = (Action<string>)hookProp.GetValue(io)!;
                bool failNext = true;
                int hookCallsForPage = 0;
                hookProp.SetValue(io, (Action<string>)(filePath =>
                {
                    if (string.Equals(Path.GetFileName(filePath), binPage, StringComparison.OrdinalIgnoreCase))
                    {
                        hookCallsForPage++;
                        if (failNext)
                        {
                            failNext = false;
                            throw new IOException("injected: page file is held by another program");
                        }
                    }
                    originalHook(filePath);
                }));

                Assert.Throws<IOException>(() => db.Insert(new TcBin { Name = "b", Label = "v2" }));

                // Before-image capture ran in Changing before LINQ to XML mutated the document: Changed never fired,
                // the document is identical, and the page did not enter dirtyBatchFiles.
                Assert.Equal(1, hookCallsForPage);
                Assert.Equal(0, changedEvents);
                Assert.Equal(snapshotBefore, pageDoc.ToString(SaveOptions.DisableFormatting));
                Assert.Single(pageDoc.Descendants("Row"));
                Assert.Equal(0, DirtyBatchFileCount(db));

                // Retrying once the file is available captures once and succeeds cleanly.
                db.Insert(new TcBin { Name = "b", Label = "v2" });
                Assert.Equal(2, hookCallsForPage);
                Assert.True(changedEvents > 0);
                Assert.Equal(2, pageDoc.Descendants("Row").Count());

                tx.Commit();
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Equal(new[] { "a", "b" }, db.Select<TcBin>().Select(b => b.Name).OrderBy(n => n));
            }
        }

        [Fact]
        public void Failed_before_image_capture_on_update_and_delete_leaves_document_unmutated()
        {
            string path = NewPath("update-delete-fail");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new TcBin { Name = "a", Label = "orig" });
                db.Insert(new TcBin { Name = "keep", Label = "stay" });
            }

            string binPage = PageContaining(path, nameof(TcBin));

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                using var tx = db.BeginTransaction();
                XDocument pageDoc = OpenCachedPageDocument(db, binPage);
                string snapshotBefore = pageDoc.ToString(SaveOptions.DisableFormatting);

                int changedEvents = 0;
                pageDoc.Changed += (_, _) => changedEvents++;

                object io = GetIo(db);
                PropertyInfo hookProp = io.GetType().GetProperty("BeforeFileMutate", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var originalHook = (Action<string>)hookProp.GetValue(io)!;
                bool blockPage = true;
                hookProp.SetValue(io, (Action<string>)(filePath =>
                {
                    if (blockPage && string.Equals(Path.GetFileName(filePath), binPage, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("injected: page file held");
                    originalHook(filePath);
                }));

                // Update fails before any node replacement or value change touches pageDoc.
                Assert.Throws<IOException>(() => db.Update(new TcBin { Name = "a", Label = "changed" }));
                Assert.Equal(0, changedEvents);
                Assert.Equal(snapshotBefore, pageDoc.ToString(SaveOptions.DisableFormatting));

                // Delete fails before RemoveRow detaches the <Row> element from pageDoc.
                Assert.Throws<IOException>(() => db.Delete(new TcBin { Name = "a" }));
                Assert.Equal(0, changedEvents);
                Assert.Equal(snapshotBefore, pageDoc.ToString(SaveOptions.DisableFormatting));

                // Unblock: update and delete work cleanly and commit.
                blockPage = false;
                Assert.True(db.Update(new TcBin { Name = "a", Label = "changed" }));
                Assert.True(db.Delete(new TcBin { Name = "keep" }));
                tx.Commit();
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                var remaining = db.Select<TcBin>().ToList();
                Assert.Single(remaining);
                Assert.Equal("a", remaining[0].Name);
                Assert.Equal("changed", remaining[0].Label);
            }
        }

        [Fact]
        public void CacheSavepoint_still_undoes_document_changes_after_capture_succeeds_and_later_step_fails()
        {
            string path = NewPath("savepoint-after-capture");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new TcBin { Name = "a", Label = "v1" });
            }

            string binPage = PageContaining(path, nameof(TcBin));

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                using var tx = db.BeginTransaction();
                XDocument pageDoc = OpenCachedPageDocument(db, binPage);
                string snapshotBefore = pageDoc.ToString(SaveOptions.DisableFormatting);

                // InsertRange succeeds on "b" (capturing binPage in Changing and mutating pageDoc) then fails on
                // duplicate key "a": CacheSavepoint must undo "b" and take binPage back out of dirtyBatchFiles.
                Assert.Throws<ReservedPrimaryKeyException>(() =>
                    db.InsertRange(new[]
                    {
                        new TcBin { Name = "b", Label = "v2" },
                        new TcBin { Name = "a", Label = "dup" }
                    }));

                Assert.Equal(snapshotBefore, pageDoc.ToString(SaveOptions.DisableFormatting));
                Assert.Single(pageDoc.Descendants("Row"));
                Assert.Equal(0, DirtyBatchFileCount(db));
                Assert.Null(db.Find<TcBin>(b => b.Name == "b"));

                // A later valid statement in the same transaction succeeds and commits.
                db.Insert(new TcBin { Name = "c", Label = "v3" });
                tx.Commit();
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Equal(new[] { "a", "c" }, db.Select<TcBin>().Select(b => b.Name).OrderBy(n => n));
            }
        }

        [Fact]
        public void Held_page_file_on_windows_fails_capture_before_document_mutates()
        {
            if (!OperatingSystem.IsWindows())
                return;

            string path = NewPath("windows-held-page");
            using (var db = new XodContext(path, null, new DatabaseOptions { InitialCreate = true, EnableIndexing = true }))
            {
                db.Insert(new TcBin { Name = "a", Label = "v1" });
            }

            string binPage = PageContaining(path, nameof(TcBin));
            string binPagePath = Path.Combine(Path.GetDirectoryName(path)!, binPage);

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                using var tx = db.BeginTransaction();
                XDocument pageDoc = OpenCachedPageDocument(db, binPage);
                string snapshotBefore = pageDoc.ToString(SaveOptions.DisableFormatting);
                int changedEvents = 0;
                pageDoc.Changed += (_, _) => changedEvents++;

                using (new FileStream(binPagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.Throws<IOException>(() => db.Insert(new TcBin { Name = "b", Label = "v2" }));
                    Assert.Equal(0, changedEvents);
                    Assert.Equal(snapshotBefore, pageDoc.ToString(SaveOptions.DisableFormatting));
                }

                // Once the external lock is released, retrying in the same transaction succeeds and commits.
                db.Insert(new TcBin { Name = "b", Label = "v2" });
                tx.Commit();
            }

            using (var db = new XodContext(path, null, new DatabaseOptions { EnableIndexing = true }))
            {
                Assert.Equal(new[] { "a", "b" }, db.Select<TcBin>().Select(b => b.Name).OrderBy(n => n));
            }
        }
    }
}
