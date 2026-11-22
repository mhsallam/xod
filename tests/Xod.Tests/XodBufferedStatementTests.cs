// ISS-089, ISS-090 (and ISS-062, ISS-091) in buffered mode and in a transaction: a write statement that fails leaves
// nothing of itself, and keeps what earlier statements left waiting to be written. Before, it took back only the rows it
// had created: a changed row kept its change, a deleted row stayed deleted, a child an update dropped stayed dropped, and
// the next flush, or the commit, wrote them (PLAN-098).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace Xod.Tests
{
    // The in-process fault hook is one for the process: the classes that set it run one at a time.
    [Collection(InProcessHookCollection.Name)]
    public class XodBufferedStatementTests : IDisposable
    {
        private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "xod-buffered-statement-" + Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        public enum Mode { Buffered, Transaction }

        private string NewPath(string name, Mode mode)
        {
            string dir = Path.Combine(tempRoot, name + "-" + mode);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "bs.xod");
        }

        private static DatabaseOptions Options(Mode mode) => new DatabaseOptions
        {
            InitialCreate = true,
            Durability = mode == Mode.Buffered ? DurabilityMode.Buffered : DurabilityMode.Immediate,
        };

        // Stored before (flushed), then in one unit (the buffer before its flush, or a transaction committed after the
        // failure): earlier writes that succeed, then the failing statement; checked in the context, after the unit,
        // and after a reopen.
        private string Run(string name, Mode mode, Action<XodContext> stored, Action<XodContext> earlier, Action<XodContext> failing,
            Action<XodContext> check)
        {
            string path = NewPath(name, mode);
            using (var db = new XodContext(path, options: Options(mode)))
            {
                stored(db);
                db.Flush();
                var tx = mode == Mode.Transaction ? db.BeginTransaction() : null;
                earlier(db);
                failing(db);
                check(db);
                if (tx != null)
                {
                    tx.Commit();
                    tx.Dispose();
                }
                else
                {
                    db.Flush();
                }
                check(db);
            }
            using (var reopened = new XodContext(path, options: Options(mode)))
                check(reopened);
            return path;
        }

        private static string[] Parents(XodContext db) =>
            db.Select<AtomicParent>().OrderBy(p => p.Id)
                .Select(p => p.Id + ":" + p.Name + ":" + string.Join(",", (p.Children ?? new List<AtomicChild>()).OrderBy(c => c.Id).Select(c => c.Id)))
                .ToArray();

        private static AtomicParent Parent(int id, params int[] children) => new AtomicParent
        {
            Id = id,
            Name = "parent " + id,
            Children = children.Select(c => new AtomicChild { Id = c, Name = "child " + c }).ToList(),
        };

        private static void RefuseAfter<T>(XodContext db, DatabaseActions action, Func<T, bool> which = null)
        {
            db.AfterAction += (_, e) =>
            {
                if (e.Item is T item && e.Action == action && (which == null || which(item)))
                    throw new InvalidOperationException("refused by the trigger");
            };
        }

        // ISS-089: an update that drops a child, refused after it ran, keeps the parent and its children; an insert of
        // the same unit before it stays.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_update_leaves_its_rows_and_keeps_the_writes_before_it(Mode mode)
        {
            Run("update", mode,
                db => db.Insert(Parent(1, 10, 11)),
                db => db.Insert(Parent(2, 20)),
                db =>
                {
                    RefuseAfter<AtomicParent>(db, DatabaseActions.Update);
                    var changed = Parent(1, 10);
                    changed.Name = "changed";
                    Assert.Throws<InvalidOperationException>(() => db.Update(changed));
                },
                db =>
                {
                    Assert.Equal(new[] { "1:parent 1:10,11", "2:parent 2:20" }, Parents(db));
                    Assert.Equal(new[] { 10, 11, 20 }, db.Select<AtomicChild>().Select(c => c.Id).OrderBy(i => i).ToArray());
                    Assert.Equal("child 11", db.Find<AtomicChild>(c => c.Id == 11)?.Name);
                });
        }

        // ISS-090: a delete refused after it ran keeps the row, its child and its unique key.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_delete_leaves_its_row_and_its_children(Mode mode)
        {
            Run("delete", mode,
                db => db.Insert(new AtomicKeyed { Id = 1, Code = "k", Kids = new List<AtomicKeyedKid> { new AtomicKeyedKid { Id = 10 } } }),
                db => db.Insert(new AtomicKeyed { Id = 2, Code = "j", Kids = new List<AtomicKeyedKid>() }),
                db =>
                {
                    RefuseAfter<AtomicKeyed>(db, DatabaseActions.Delete);
                    Assert.Throws<InvalidOperationException>(() => db.Delete(new AtomicKeyed { Id = 1 }));
                },
                db =>
                {
                    Assert.Equal(new[] { 1, 2 }, db.Select<AtomicKeyed>().Select(k => k.Id).OrderBy(i => i).ToArray());
                    Assert.Single(db.Query<AtomicKeyed>(k => k.Code == "k"));
                    Assert.Equal(new[] { 10 }, db.Select<AtomicKeyedKid>().Select(k => k.Id).ToArray());
                });
        }

        // ISS-062: an insert whose second child is refused leaves no parent and no first child.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_insert_leaves_no_row(Mode mode)
        {
            Run("insert", mode,
                db => db.Insert(Parent(1, 10)),
                db => db.Insert(Parent(2, 20)),
                db =>
                {
                    RefuseAfter<AtomicChild>(db, DatabaseActions.Insert, c => c.Id == 31);
                    Assert.Throws<InvalidOperationException>(() => db.Insert(Parent(3, 30, 31)));
                },
                db =>
                {
                    Assert.Equal(new[] { "1:parent 1:10", "2:parent 2:20" }, Parents(db));
                    Assert.Equal(new[] { 10, 20 }, db.Select<AtomicChild>().Select(c => c.Id).OrderBy(i => i).ToArray());
                });
        }

        // A table of scalars (the raw writer): a range refused at its third row, and an update refused, leave the page as
        // the earlier writes left it.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_range_and_update_of_scalars_leave_the_page_as_it_was(Mode mode)
        {
            Run("scalars", mode,
                db => db.Insert(new AtomicNote { Id = 1, Text = "one" }),
                db =>
                {
                    db.Insert(new AtomicNote { Id = 2, Text = "two" });
                    db.Update(new AtomicNote { Id = 1, Text = "one again" });
                },
                db =>
                {
                    RefuseAfter<AtomicNote>(db, DatabaseActions.Insert, n => n.Id == 5);
                    Assert.Throws<InvalidOperationException>(() => db.InsertRange(new[] { 3, 4, 5, 6 }.Select(i => new AtomicNote { Id = i, Text = "n" + i }).ToList()));
                    RefuseAfter<AtomicNote>(db, DatabaseActions.Update, n => n.Id == 2);
                    Assert.Throws<InvalidOperationException>(() => db.Update(new AtomicNote { Id = 2, Text = "a much longer text than the row had before" }));
                },
                db =>
                {
                    Assert.Equal(new[] { "1:one again", "2:two" }, db.Select<AtomicNote>().OrderBy(n => n.Id).Select(n => n.Id + ":" + n.Text).ToArray());
                    Assert.Equal("two", db.Find<AtomicNote>(n => n.Id == 2)?.Text);
                    Assert.Null(db.Find<AtomicNote>(n => n.Id == 3));
                });
        }

        // A delete of a table's last row deletes its page; refused after, the page and its row are back, as the earlier
        // statement of the unit changed it.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_delete_of_a_page_s_last_row_keeps_the_page(Mode mode)
        {
            Run("page", mode,
                db => db.Insert(new AtomicNote { Id = 1, Text = "one" }),
                db => db.Update(new AtomicNote { Id = 1, Text = "one again" }),
                db =>
                {
                    RefuseAfter<AtomicNote>(db, DatabaseActions.Delete);
                    Assert.Throws<InvalidOperationException>(() => db.Delete(new AtomicNote { Id = 1 }));
                },
                db => Assert.Equal(new[] { "1:one again" }, db.Select<AtomicNote>().Select(n => n.Id + ":" + n.Text).ToArray()));
        }

        // A delete by a predicate reads the page as a document, which takes it from the bytes an earlier statement left
        // waiting; refused at its second row, the page is put back as those bytes, both rows on it.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_delete_where_puts_back_the_page_an_earlier_statement_left_waiting(Mode mode)
        {
            Run("delete-where", mode,
                db => db.Insert(new AtomicNote { Id = 1, Text = "one" }),
                db => db.Insert(new AtomicNote { Id = 2, Text = "two" }),
                db =>
                {
                    RefuseAfter<AtomicNote>(db, DatabaseActions.Delete, n => n.Id == 2);
                    Assert.Throws<InvalidOperationException>(() => db.DeleteWhere<AtomicNote>(n => true));
                },
                db => Assert.Equal(new[] { "1:one", "2:two" }, db.Select<AtomicNote>().OrderBy(n => n.Id).Select(n => n.Id + ":" + n.Text).ToArray()));
        }

        // One statement changes a page at its end (an insert), then lower down (its trigger updates an earlier row): the
        // bytes between are noted too, and the page is put back whole.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_statement_that_changed_a_page_twice_puts_it_back_whole(Mode mode)
        {
            Run("twice", mode,
                db => db.Insert(new AtomicNote { Id = 1, Text = "one" }),
                db => db.Insert(new AtomicNote { Id = 2, Text = "two" }),
                db =>
                {
                    db.AfterAction += (_, e) =>
                    {
                        if (e.Item is AtomicNote { Id: 3 } && e.Action == DatabaseActions.Insert)
                        {
                            db.Update(new AtomicNote { Id = 1, Text = "changed by the trigger, longer than before" });
                            throw new InvalidOperationException("refused by the trigger");
                        }
                    };
                    Assert.Throws<InvalidOperationException>(() => db.Insert(new AtomicNote { Id = 3, Text = "three" }));
                },
                db => Assert.Equal(new[] { "1:one", "2:two" }, db.Select<AtomicNote>().OrderBy(n => n.Id).Select(n => n.Id + ":" + n.Text).ToArray()));
        }

        private static string[] Notes(XodContext db) =>
            db.Select<AtomicNote>().OrderBy(n => n.Id).Select(n => n.Id + ":" + n.Text).ToArray();

        // By key, from the page's bytes (a select reads a page as a document).
        private static string[] NotesByKey(XodContext db, params int[] ids) =>
            ids.Select(id => id + ":" + db.Find<AtomicNote>(n => n.Id == id)?.Text).ToArray();

        private static string[] Files(string path, string pattern) =>
            Directory.GetFiles(Path.GetDirectoryName(path)!, pattern).Select(Path.GetFileName).OrderBy(f => f).ToArray();

        // A flush from a trigger, and what flushes (the statistics, a cache clear), would write the files of a statement
        // not yet ended, which a failure after it couldn't take back: refused, the statement fails whole, and what earlier
        // statements left waiting stays.
        [Theory]
        [InlineData(Mode.Buffered, "flush")]
        [InlineData(Mode.Buffered, "statistics")]
        [InlineData(Mode.Buffered, "clear")]
        [InlineData(Mode.Transaction, "flush")]
        [InlineData(Mode.Transaction, "statistics")]
        [InlineData(Mode.Transaction, "clear")]
        public void A_flush_from_a_trigger_is_refused_and_the_statement_leaves_nothing(Mode mode, string call)
        {
            Run("trigger-" + call, mode,
                db => db.Insert(Parent(1, 10, 11)),
                db => db.Insert(Parent(2, 20)),
                db =>
                {
                    db.AfterAction += (_, e) =>
                    {
                        if (e.Item is AtomicParent && e.Action == DatabaseActions.Update)
                        {
                            if (call == "flush")
                                db.Flush();
                            else if (call == "statistics")
                                db.GetStatistics();
                            else
                                db.ClearCache();
                        }
                    };
                    var changed = Parent(1, 10);
                    changed.Name = "changed";
                    var refused = Assert.Throws<InvalidOperationException>(() => db.Update(changed));
                    Assert.Contains("from inside one of the context's own writes", refused.Message);
                },
                db => Assert.Equal(new[] { "1:parent 1:10,11", "2:parent 2:20" }, Parents(db)));
        }

        // A commit or a rollback from a trigger would end the transaction the write is part of, and the write's savepoint
        // would then put back what the commit wrote or the rollback forgot: refused, the write fails whole, and the
        // transaction goes on, its earlier writes committed by its own commit.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_commit_or_rollback_from_a_trigger_is_refused(bool commit)
        {
            string path = NewPath("trigger-end-" + commit, Mode.Transaction);
            using (var db = new XodContext(path, options: Options(Mode.Transaction)))
            {
                db.Insert(Parent(1, 10));
                var tx = db.BeginTransaction();
                db.Insert(Parent(2, 20));
                db.AfterAction += (_, e) =>
                {
                    if (e.Item is AtomicParent && e.Action == DatabaseActions.Update)
                    {
                        if (commit)
                            tx.Commit();
                        else
                            tx.Rollback();
                    }
                };
                var changed = Parent(1, 10);
                changed.Name = "changed";
                Assert.Throws<TransactionException>(() => db.Update(changed));
                Assert.Equal(new[] { "1:parent 1:10", "2:parent 2:20" }, Parents(db));
                tx.Commit();
                tx.Dispose();
                Assert.Equal(new[] { "1:parent 1:10", "2:parent 2:20" }, Parents(db));
            }
            using (var reopened = new XodContext(path, options: Options(Mode.Transaction)))
                Assert.Equal(new[] { "1:parent 1:10", "2:parent 2:20" }, Parents(reopened));
        }

        // A statement's first write to a table not made yet makes the table and its pages in the cache: refused, they go,
        // and no file of the table is ever written.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_first_insert_into_a_new_table_leaves_no_table(Mode mode)
        {
            string path = Run("new-table", mode,
                db => db.Insert(new AtomicNote { Id = 1, Text = "one" }),
                db => db.Insert(new AtomicNote { Id = 2, Text = "two" }),
                db =>
                {
                    RefuseAfter<AtomicParent>(db, DatabaseActions.Insert);
                    Assert.Throws<InvalidOperationException>(() => db.Insert(Parent(3, 30, 31)));
                },
                db =>
                {
                    Assert.Empty(Parents(db));
                    Assert.Empty(db.Select<AtomicChild>());
                    Assert.Equal(new[] { "1:one", "2:two" }, Notes(db));
                    // Not held either: a drop finds no table to drop.
                    Assert.False(db.Drop<AtomicParent>());
                    Assert.False(db.Drop<AtomicChild>());
                });
            Assert.Empty(Files(path, "*AtomicParent*"));
            Assert.Empty(Files(path, "*AtomicChild*"));
        }

        // A trigger's range into a table not made yet: its batch joins the buffer when it ends, so when the statement fails
        // after it the table and its pages are only in the cache, and go with the statement. The batch was written when it
        // ended, and the table's rows outlived the failed statement.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_statement_s_range_into_a_new_table_leaves_no_row(Mode mode)
        {
            string path = Run("range-new-table", mode,
                db => db.Insert(Parent(1, 10)),
                db => db.Insert(Parent(2, 20)),
                db =>
                {
                    db.AfterAction += (_, e) =>
                    {
                        if (e.Item is AtomicParent { Id: 3 } && e.Action == DatabaseActions.Insert)
                        {
                            db.InsertRange(new[] { new AtomicNote { Id = 1, Text = "audit 1" }, new AtomicNote { Id = 2, Text = "audit 2" } }.ToList());
                            throw new InvalidOperationException("refused by the trigger");
                        }
                    };
                    Assert.Throws<InvalidOperationException>(() => db.Insert(Parent(3, 30)));
                },
                db =>
                {
                    Assert.Equal(new[] { "1:parent 1:10", "2:parent 2:20" }, Parents(db));
                    Assert.Empty(Notes(db));
                });
            Assert.Empty(Files(path, "*AtomicNote*"));
        }

        // A range in buffered mode: its batch joins the buffer, so a failure after its batch ended (before its indexes
        // are saved) leaves none of its rows, in a new table and in one with rows waiting.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_buffered_range_failing_after_its_batch_leaves_no_row(bool tableBefore)
        {
            var thread = System.Threading.Thread.CurrentThread;
            string path = Run("range-batch-written-" + tableBefore, Mode.Buffered,
                db => db.Insert(Parent(1, 10)),
                db =>
                {
                    if (tableBefore)
                        db.Insert(new AtomicNote { Id = 1, Text = "one" });
                },
                db =>
                {
                    Xod.Services.FaultInjection.InProcess = step =>
                    {
                        if (System.Threading.Thread.CurrentThread == thread && step == "batch-written")
                            throw new IOException("failed after the batch");
                    };
                    try
                    {
                        Assert.Throws<IOException>(() => db.InsertRange(new[] { 5, 6, 7 }.Select(i => new AtomicNote { Id = i, Text = "n" + i }).ToList()));
                    }
                    finally
                    {
                        Xod.Services.FaultInjection.InProcess = null;
                    }
                },
                db => Assert.Equal(tableBefore ? new[] { "1:one" } : new string[0], Notes(db)));
            if (!tableBefore)
                Assert.Empty(Files(path, "*AtomicNote*"));
        }

        // A buffered range's pages wait for the flush, and so does its index, which the flush writes after them: saved at
        // the range's end, the index was older than its pages, and the next open, finding a page newer than the index,
        // built it again from every page (1.8 s at 250 MB, once per such range).
        [Fact]
        public void A_buffered_range_s_index_is_written_after_its_pages()
        {
            string path = NewPath("range-index-order", Mode.Buffered);
            using (var db = new XodContext(path, options: Options(Mode.Buffered)))
            {
                db.InsertRange(Enumerable.Range(1, 200).Select(i => new AtomicNote { Id = i, Text = "note " + i }).ToList());
                db.Flush();
            }
            string dir = Path.GetDirectoryName(path)!;
            DateTime index = File.GetLastWriteTimeUtc(Assert.Single(Directory.GetFiles(dir, "*AtomicNote.xidx")));
            DateTime newestPage = Directory.GetFiles(dir, "*.xpag").Max(File.GetLastWriteTimeUtc);
            Assert.True(index >= newestPage, "index " + index.ToString("O") + ", newest page " + newestPage.ToString("O"));
            using (var reopened = new XodContext(path, options: Options(Mode.Buffered)))
                Assert.Equal(new[] { "1:note 1", "200:note 200" }, NotesByKey(reopened, 1, 200));
        }

        // Small pages: a range fills several, which were written as each was full (FlushFullPageInBatch). Refused at its
        // last item, it leaves its rows out, and no page file no table names.
        [Fact]
        public void A_failed_buffered_range_on_small_pages_leaves_no_page_file()
        {
            string path = NewPath("small-pages", Mode.Buffered);
            var options = Options(Mode.Buffered);
            options.PageSize = 2048;
            string[] pagesBefore;
            using (var db = new XodContext(path, options: options))
            {
                db.Insert(Parent(1, 10));
                db.Flush();
                pagesBefore = Files(path, "*.xpag");
                RefuseAfter<AtomicParent>(db, DatabaseActions.Insert, p => p.Id == 60);
                var refused = Assert.Throws<InvalidOperationException>(() => db.InsertRange(Enumerable.Range(2, 59).Select(i => Parent(i, 1000 + i)).ToList()));
                Assert.Equal("refused by the trigger", refused.Message);
                Assert.Equal(new[] { "1:parent 1:10" }, Parents(db));
                db.Flush();
                Assert.Equal(pagesBefore, Files(path, "*.xpag"));
            }
            using (var reopened = new XodContext(path, options: options))
                Assert.Equal(new[] { "1:parent 1:10" }, Parents(reopened));
            Assert.Equal(pagesBefore, Files(path, "*.xpag"));
        }

        // A drop of a table whose pages this context never read: their deletes wait, and are forgotten when it is refused;
        // the table reads as it did, live, after the flush or the commit, and after a reopen.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_drop_of_a_table_never_read_keeps_it(Mode mode)
        {
            string path = NewPath("drop-cold", mode);
            using (var db = new XodContext(path, options: Options(mode)))
                db.InsertRange(new[] { 1, 2 }.Select(i => new AtomicNote { Id = i, Text = "n" + i }).ToList());
            using (var db = new XodContext(path, options: Options(mode)))
            {
                var tx = mode == Mode.Transaction ? db.BeginTransaction() : null;
                db.AfterAction += (_, e) =>
                {
                    if (e.Action == DatabaseActions.Drop)
                        throw new InvalidOperationException("refused by the trigger");
                };
                Assert.Throws<InvalidOperationException>(() => db.Drop<AtomicNote>());
                Assert.Equal(new[] { "1:n1", "2:n2" }, Notes(db));
                if (tx != null)
                {
                    tx.Commit();
                    tx.Dispose();
                }
                else
                {
                    db.Flush();
                }
                Assert.Equal(new[] { "1:n1", "2:n2" }, Notes(db));
            }
            using (var reopened = new XodContext(path, options: Options(mode)))
                Assert.Equal(new[] { "1:n1", "2:n2" }, Notes(reopened));
        }

        // An update that makes a row longer moves the rows after it in the page's bytes: refused, the page's map of its
        // rows is built again, and the rows after it are found where they are again.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_longer_update_leaves_the_rows_after_it_found(Mode mode)
        {
            Run("row-index", mode,
                db => db.InsertRange(new[] { 1, 2, 3 }.Select(i => new AtomicNote { Id = i, Text = "n" + i }).ToList()),
                db => { },
                db =>
                {
                    RefuseAfter<AtomicNote>(db, DatabaseActions.Update);
                    Assert.Throws<InvalidOperationException>(() => db.Update(new AtomicNote { Id = 1, Text = "a much longer text than the row had before" }));
                },
                db => Assert.Equal(new[] { "1:n1", "2:n2", "3:n3" }, NotesByKey(db, 1, 2, 3)));
        }

        // A database with no AES256 key gets one at its first encrypted value, written to the database file at once and
        // outside every undo: a statement that made it and failed leaves it, held in memory and recorded in the file, and
        // the next value, encrypted with it, is read after a reopen.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_statement_that_made_the_data_key_leaves_later_values_readable(Mode mode)
        {
            string path = NewPath("data-key", mode);
            using (var db = new XodContext(path, options: Options(mode)))
                db.Insert(new AtomicNote { Id = 1, Text = "one" });
            DatabaseOptions Keyed()
            {
                var options = Options(mode);
                options.PropertyEncryptionKey = "the application key of this test";
                return options;
            }
            using (var db = new XodContext(path, options: Keyed()))
            {
                var tx = mode == Mode.Transaction ? db.BeginTransaction() : null;
                RefuseAfter<SecretNote>(db, DatabaseActions.Insert, n => n.Id == 2);
                Assert.Throws<InvalidOperationException>(() => db.Insert(new SecretNote { Id = 2, Title = "refused", Body = "secret 2" }));
                db.Insert(new SecretNote { Id = 3, Title = "kept", Body = "secret 3" });
                if (tx != null)
                {
                    tx.Commit();
                    tx.Dispose();
                }
                else
                {
                    db.Flush();
                }
            }
            using (var reopened = new XodContext(path, options: Keyed()))
                Assert.Equal(new[] { "3:secret 3" }, reopened.Select<SecretNote>().OrderBy(n => n.Id).Select(n => n.Id + ":" + n.Body).ToArray());
        }

        // A drop deletes the table's files without changing them; refused after, they are back, with the insert an
        // earlier statement left waiting on its page.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_drop_keeps_the_table(Mode mode)
        {
            Run("drop", mode,
                db => db.Insert(new AtomicNote { Id = 1, Text = "one" }),
                db => db.Insert(new AtomicNote { Id = 2, Text = "two" }),
                db =>
                {
                    db.AfterAction += (_, e) =>
                    {
                        if (e.Action == DatabaseActions.Drop && e.Type == typeof(AtomicNote))
                            throw new InvalidOperationException("refused by the trigger");
                    };
                    Assert.Throws<InvalidOperationException>(() => db.Drop<AtomicNote>());
                },
                db => Assert.Equal(new[] { "1:one", "2:two" }, Notes(db)));
        }

        // A type of scalars without a key: its insert goes to the page's bytes, and a delete by example (its trigger's)
        // reads each page as a document, made from those bytes. Refused, the page is put back and the document made from
        // it forgotten: kept, it held the refused row, and the next flush wrote it.
        [Theory]
        [InlineData(Mode.Buffered)]
        [InlineData(Mode.Transaction)]
        public void A_failed_statement_forgets_the_document_made_from_a_page_it_put_back(Mode mode)
        {
            Run("page-document", mode,
                db => db.Insert(new AtomicLine { Text = "a" }),
                db => db.Insert(new AtomicLine { Text = "b" }),
                db =>
                {
                    db.AfterAction += (_, e) =>
                    {
                        if (e.Item is AtomicLine { Text: "c" } && e.Action == DatabaseActions.Insert)
                        {
                            db.Delete(new AtomicLine { Text = "matches no row" });
                            throw new InvalidOperationException("refused by the trigger");
                        }
                    };
                    Assert.Throws<InvalidOperationException>(() => db.Insert(new AtomicLine { Text = "c" }));
                },
                db => Assert.Equal(new[] { "a", "b" }, db.Select<AtomicLine>().Select(l => l.Text).OrderBy(t => t).ToArray()));
        }
    }

    public class AtomicLine
    {
        public string Text { get; set; }
    }
}
