using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xod;
using Xod.Infra;
using Xunit;

namespace Xod.Tests
{
    public class ScaleRow
    {
        [PrimaryKey] public int Id { get; set; }
        [UniqueKey] public string Sku { get; set; }
        [Property(Indexed = true)] public int Bucket { get; set; }
        public int Version { get; set; }
        public string Payload { get; set; }
    }

    public class ScaleOtherRow
    {
        [PrimaryKey] public int Id { get; set; }
        [UniqueKey] public string Code { get; set; }
        [Property(Indexed = true)] public int Group { get; set; }
        public string Note { get; set; }
    }

    /// <summary>
    /// ISS-044 (PLAN-056 section 5.3): steady-state reads on loaded indexes and cached pages take no exclusive
    /// monitor on <c>IndexService</c>, <c>IOService</c>, <c>XFile</c>, <c>TransactionTurns</c>, or the engine lock.
    /// </summary>
    public class XodReadScalingTests : IDisposable
    {
        private readonly string tempRoot;

        public XodReadScalingTests()
        {
            tempRoot = Path.Combine(Path.GetTempPath(), "XodReadScaling_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        private string DbPath(string name)
        {
            string dir = Path.Combine(tempRoot, name);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "data.xod");
        }

        // Dedicated OS thread so blocking/busy test workers never starve the shared xUnit ThreadPool.
        private static Task RunDedicated(Action action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private static Task<T> RunDedicated<T>(Func<T> func) =>
            Task.Factory.StartNew(func, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private static object GetPrivateField(object target, string fieldName)
        {
            for (Type t = target.GetType(); t != null; t = t.BaseType)
            {
                var field = t.GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (field != null)
                    return field.GetValue(target)!;
            }
            throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().FullName}.");
        }

        private static ScaleRow MakeRow(int id, int version = 0, int? bucket = null)
        {
            int b = bucket ?? (id % 10);
            return new ScaleRow
            {
                Id = id,
                Sku = $"SKU-{id:D6}-V{version}",
                Bucket = b,
                Version = version,
                Payload = $"id={id};v={version};b={b}"
            };
        }

        private static void AssertRowConsistent(ScaleRow row)
        {
            Assert.NotNull(row);
            Assert.Equal($"SKU-{row.Id:D6}-V{row.Version}", row.Sku);
            Assert.Equal($"id={row.Id};v={row.Version};b={row.Bucket}", row.Payload);
        }

        // Deterministic guard from PLAN-056 section 5.3: holding IndexService's fill lock on another thread
        // must not block Find, range Query, or example lookup on an already-hydrated index.
        [Theory]
        [InlineData(StorageFormat.Xml)]
        [InlineData(StorageFormat.Json)]
        [InlineData(StorageFormat.Binary)]
        public async Task Find_and_query_on_loaded_index_do_not_block_on_IndexService_syncLock(StorageFormat format)
        {
            string path = DbPath("idx-lock-guard-" + format);
            var options = new DatabaseOptions { StorageFormat = format, EnableIndexing = true };

            using (var seed = new XodContext(path, options: options))
            {
                seed.InsertRange(Enumerable.Range(1, 200).Select(i => MakeRow(i)).ToList());
                seed.Flush();
            }

            using var db = new XodContext(path, options: options);
            // Warm the index (hydrates Id, Sku, Bucket blocks) and pages.
            Assert.NotNull(db.Find<ScaleRow>(r => r.Id == 42));
            Assert.NotNull(db.Find<ScaleRow>(r => r.Sku == "SKU-000042-V0"));
            Assert.Equal(20, db.Query<ScaleRow>(r => r.Bucket >= 9).Count());

            object indexService = GetPrivateField(db.Engine, "indexService");
            object indexSyncLock = GetPrivateField(indexService, "syncLock");

            using var lockHeld = new ManualResetEventSlim();
            using var releaseLock = new ManualResetEventSlim();

            var holder = RunDedicated(() =>
            {
                lock (indexSyncLock)
                {
                    lockHeld.Set();
                    releaseLock.Wait(TimeSpan.FromSeconds(15));
                }
            });

            Assert.True(lockHeld.Wait(TimeSpan.FromSeconds(5)), "holder failed to acquire IndexService.syncLock");
            try
            {
                var readTask = RunDedicated(() =>
                {
                    var byId = db.Find<ScaleRow>(r => r.Id == 42);
                    var bySku = db.Find<ScaleRow>(r => r.Sku == "SKU-000042-V0");
                    var byRange = db.Query<ScaleRow>(r => r.Bucket >= 9).ToList();
                    var byExample = db.Query(new ScaleRow { Sku = "SKU-000042-V0" }).ToList();
                    return (byId, bySku, byRange, byExample);
                });

                var (byId, bySku, byRange, byExample) = await readTask.WaitAsync(TimeSpan.FromSeconds(5));
                AssertRowConsistent(byId);
                Assert.Equal(42, byId.Id);
                Assert.Equal(42, bySku.Id);
                Assert.Equal(20, byRange.Count);
                Assert.Single(byExample);
                Assert.Equal(42, byExample[0].Id);
            }
            finally
            {
                releaseLock.Set();
                await holder.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        // Deterministic guard for IOService page cache: holding IOService's syncLock on another thread must not
        // block Find on an already-cached page (both XML raw-page cache and JSON/Binary parsed-page cache).
        [Theory]
        [InlineData(StorageFormat.Xml)]
        [InlineData(StorageFormat.Json)]
        [InlineData(StorageFormat.Binary)]
        public async Task Find_on_cached_page_does_not_block_on_IOService_syncLock(StorageFormat format)
        {
            string path = DbPath("io-lock-guard-" + format);
            var options = new DatabaseOptions { StorageFormat = format, EnableIndexing = true };

            using (var seed = new XodContext(path, options: options))
            {
                seed.InsertRange(Enumerable.Range(1, 200).Select(i => MakeRow(i)).ToList());
                seed.Flush();
            }

            using var db = new XodContext(path, options: options);
            // Warm the index and the page holding row 42.
            var warm = db.Find<ScaleRow>(r => r.Id == 42);
            AssertRowConsistent(warm);

            object ioService = GetPrivateField(db.Engine, "ioService");
            object ioSyncLock = GetPrivateField(ioService, "syncLock");

            using var lockHeld = new ManualResetEventSlim();
            using var releaseLock = new ManualResetEventSlim();

            var holder = RunDedicated(() =>
            {
                lock (ioSyncLock)
                {
                    lockHeld.Set();
                    releaseLock.Wait(TimeSpan.FromSeconds(15));
                }
            });

            Assert.True(lockHeld.Wait(TimeSpan.FromSeconds(5)), "holder failed to acquire IOService.syncLock");
            try
            {
                var readTask = RunDedicated(() => db.Find<ScaleRow>(r => r.Id == 42));
                var row = await readTask.WaitAsync(TimeSpan.FromSeconds(5));

                AssertRowConsistent(row);
                Assert.Equal(42, row.Id);
            }
            finally
            {
                releaseLock.Set();
                await holder.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        // Hydrating one property block (Id) lets reads on that property run without IndexService.syncLock even
        // while other property blocks (Sku, Bucket) remain unhydrated on disk.
        [Fact]
        public async Task Hydrated_property_reads_lock_free_while_other_property_blocks_stay_unhydrated()
        {
            string path = DbPath("partial-hydration-guard");
            using (var seed = new XodContext(path))
            {
                seed.InsertRange(Enumerable.Range(1, 200).Select(i => MakeRow(i)).ToList());
                seed.Flush();
            }

            using var db = new XodContext(path);
            // Only hydrate Id; Sku and Bucket remain unhydrated blocks in unhydratedBlocks.
            Assert.Equal(10, db.Find<ScaleRow>(r => r.Id == 10).Id);

            object indexService = GetPrivateField(db.Engine, "indexService");
            object indexSyncLock = GetPrivateField(indexService, "syncLock");

            using var lockHeld = new ManualResetEventSlim();
            using var releaseLock = new ManualResetEventSlim();

            var holder = RunDedicated(() =>
            {
                lock (indexSyncLock)
                {
                    lockHeld.Set();
                    releaseLock.Wait(TimeSpan.FromSeconds(15));
                }
            });

            Assert.True(lockHeld.Wait(TimeSpan.FromSeconds(5)));
            try
            {
                var readTask = RunDedicated(() => db.Find<ScaleRow>(r => r.Id == 150));
                var row = await readTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(150, row.Id);
            }
            finally
            {
                releaseLock.Set();
                await holder.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        // Concurrent readers on warm Type A + concurrent cold loads and lazy block hydrations on Type B.
        [Fact]
        public async Task Concurrent_cold_hydration_and_block_loads_do_not_race_with_lock_free_reads()
        {
            string path = DbPath("multi-type-cold-warm");
            using (var seed = new XodContext(path))
            {
                seed.InsertRange(Enumerable.Range(1, 500).Select(i => MakeRow(i)).ToList());
                seed.InsertRange(Enumerable.Range(1, 500).Select(i => new ScaleOtherRow
                {
                    Id = i,
                    Code = $"OTH-{i:D6}",
                    Group = i % 10,
                    Note = $"other-{i}"
                }).ToList());
                seed.Flush();
            }

            using var db = new XodContext(path);
            // Warm ScaleRow completely; leave ScaleOtherRow completely cold.
            Assert.NotNull(db.Find<ScaleRow>(r => r.Id == 1));
            Assert.NotNull(db.Find<ScaleRow>(r => r.Sku == "SKU-000001-V0"));
            Assert.Equal(50, db.Query<ScaleRow>(r => r.Bucket == 1).Count());

            var errors = new ConcurrentQueue<Exception>();
            using var start = new ManualResetEventSlim();

            var tasks = new List<Task>();
            // 4 threads hammering warm ScaleRow
            for (int t = 0; t < 4; t++)
            {
                int seedVal = t * 97 + 1;
                tasks.Add(RunDedicated(() =>
                {
                    start.Wait();
                    var rng = new Random(seedVal);
                    try
                    {
                        for (int i = 0; i < 400; i++)
                        {
                            int id = rng.Next(1, 501);
                            var row = db.Find<ScaleRow>(r => r.Id == id);
                            AssertRowConsistent(row);
                            Assert.Equal(id, row.Id);
                        }
                    }
                    catch (Exception ex) { errors.Enqueue(ex); }
                }));
            }

            // 4 threads cold-loading ScaleOtherRow across Id, Code, and Group simultaneously
            for (int t = 0; t < 4; t++)
            {
                int worker = t;
                tasks.Add(RunDedicated(() =>
                {
                    start.Wait();
                    var rng = new Random(1000 + worker);
                    try
                    {
                        for (int i = 0; i < 300; i++)
                        {
                            int id = rng.Next(1, 501);
                            if ((worker + i) % 3 == 0)
                            {
                                var o = db.Find<ScaleOtherRow>(x => x.Id == id);
                                Assert.NotNull(o);
                                Assert.Equal($"other-{id}", o.Note);
                            }
                            else if ((worker + i) % 3 == 1)
                            {
                                var o = db.Find<ScaleOtherRow>(x => x.Code == $"OTH-{id:D6}");
                                Assert.NotNull(o);
                                Assert.Equal(id, o.Id);
                            }
                            else
                            {
                                int g = id % 10;
                                var list = db.Query<ScaleOtherRow>(x => x.Group == g).ToList();
                                Assert.Equal(50, list.Count);
                            }
                        }
                    }
                    catch (Exception ex) { errors.Enqueue(ex); }
                }));
            }

            start.Set();
            await Task.WhenAll(tasks);
            Assert.Empty(errors);
        }

        // Multi-threaded stress: 8 concurrent readers + 1 writer performing inserts, updates (non-indexed and
        // indexed key changes), deletes, flushes, committed and rolled-back transactions, and ClearCache across
        // XML, JSON, and Binary. Verifies zero exceptions, zero torn/stale reads, and exact persistence on reopen.
        [Theory]
        [InlineData(StorageFormat.Xml)]
        [InlineData(StorageFormat.Json)]
        [InlineData(StorageFormat.Binary)]
        public async Task Eight_readers_and_one_writer_stress_with_flushes_transactions_and_cache_clears(StorageFormat format)
        {
            string path = DbPath("stress-" + format);
            var options = new DatabaseOptions
            {
                StorageFormat = format,
                EnableIndexing = true,
                Durability = DurabilityMode.Buffered
            };

            const int initialRows = 300;
            var truth = new Dictionary<int, (int Version, int Bucket)>();
            for (int i = 1; i <= initialRows; i++)
                truth[i] = (0, i % 10);

            using (var db = new XodContext(path, options: options))
            {
                db.InsertRange(Enumerable.Range(1, initialRows).Select(i => MakeRow(i)).ToList());
                db.Flush();

                // Warm up reads before starting concurrent storm.
                Assert.NotNull(db.Find<ScaleRow>(r => r.Id == 1));
                Assert.NotNull(db.Find<ScaleRow>(r => r.Sku == "SKU-000001-V0"));

                var errors = new ConcurrentQueue<Exception>();
                int stop = 0;
                long totalReads = 0;

                var readers = new Task[8];
                for (int r = 0; r < readers.Length; r++)
                {
                    int readerId = r;
                    readers[r] = RunDedicated(() =>
                    {
                        var rng = new Random(5000 + readerId);
                        try
                        {
                            while (Volatile.Read(ref stop) == 0)
                            {
                                int id = rng.Next(1, initialRows + 120);
                                int op = rng.Next(4);
                                if (op == 0 || op == 1)
                                {
                                    var row = db.Find<ScaleRow>(x => x.Id == id);
                                    if (row != null)
                                    {
                                        Assert.Equal(id, row.Id);
                                        AssertRowConsistent(row);
                                    }
                                }
                                else if (op == 2)
                                {
                                    int b = id % 10;
                                    var bucketRows = db.Query<ScaleRow>(x => x.Bucket == b).ToList();
                                    foreach (var row in bucketRows)
                                    {
                                        Assert.Equal(b, row.Bucket);
                                        AssertRowConsistent(row);
                                    }
                                }
                                else
                                {
                                    var row = db.Find<ScaleRow>(x => x.Id == id);
                                    if (row != null)
                                    {
                                        AssertRowConsistent(row);
                                        var bySku = db.Find<ScaleRow>(x => x.Sku == row.Sku);
                                        if (bySku != null)
                                            AssertRowConsistent(bySku);
                                    }
                                }
                                Interlocked.Increment(ref totalReads);
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Enqueue(ex);
                        }
                    });
                }

                // Writer performs mixed mutations, flushes, committed + rolled-back transactions, and cache clears.
                var writerRng = new Random(42);
                int nextNewId = initialRows + 1;
                try
                {
                    for (int step = 1; step <= 120; step++)
                    {
                        int action = step % 12;
                        if (action == 0)
                        {
                            // ClearCache while 8 readers are active
                            db.ClearCache();
                        }
                        else if (action == 4)
                        {
                            // Explicit flush
                            db.Flush();
                        }
                        else if (action == 6)
                        {
                            // Committed transaction: insert + update
                            using var tx = db.BeginTransaction();
                            int newId = nextNewId++;
                            var inserted = MakeRow(newId, version: 1, bucket: newId % 10);
                            db.Insert(inserted);

                            int targetId = truth.Keys.ElementAt(writerRng.Next(truth.Count));
                            var (v, b) = truth[targetId];
                            int newV = v + 1;
                            int newB = (b + 1) % 10;
                            var updated = MakeRow(targetId, version: newV, bucket: newB);
                            Assert.True(db.Update(updated));

                            tx.Commit();
                            truth[newId] = (1, newId % 10);
                            truth[targetId] = (newV, newB);
                        }
                        else if (action == 9)
                        {
                            // Rolled-back transaction: mutations must not be visible after rollback
                            using var tx = db.BeginTransaction();
                            int ghostId = nextNewId + 10000 + step;
                            db.Insert(MakeRow(ghostId, version: 99, bucket: 9));
                            int targetId = truth.Keys.ElementAt(writerRng.Next(truth.Count));
                            db.Update(MakeRow(targetId, version: 999, bucket: 8));
                            tx.Rollback();
                        }
                        else if (action == 11 && truth.Count > 100)
                        {
                            // Delete an existing row
                            int delId = truth.Keys.ElementAt(writerRng.Next(truth.Count));
                            Assert.True(db.Delete(new ScaleRow { Id = delId }));
                            truth.Remove(delId);
                        }
                        else if (action == 3)
                        {
                            // Insert a new row
                            int newId = nextNewId++;
                            db.Insert(MakeRow(newId, version: 0, bucket: newId % 10));
                            truth[newId] = (0, newId % 10);
                        }
                        else
                        {
                            // Update an existing row (alternating indexed key changes vs payload-only)
                            int targetId = truth.Keys.ElementAt(writerRng.Next(truth.Count));
                            var (v, b) = truth[targetId];
                            int newV = v + 1;
                            int newB = (step % 2 == 0) ? (b + 3) % 10 : b;
                            Assert.True(db.Update(MakeRow(targetId, version: newV, bucket: newB)));
                            truth[targetId] = (newV, newB);
                        }
                    }
                }
                finally
                {
                    Volatile.Write(ref stop, 1);
                    await Task.WhenAll(readers);
                }

                Assert.Empty(errors);
                Assert.True(Volatile.Read(ref totalReads) > 0, "readers did not execute any reads");

                // Verify final in-memory state matches ground truth.
                Assert.Equal(truth.Count, db.Count<ScaleRow>());
                foreach (var (id, (v, b)) in truth)
                {
                    var row = db.Find<ScaleRow>(r => r.Id == id);
                    AssertRowConsistent(row);
                    Assert.Equal(v, row.Version);
                    Assert.Equal(b, row.Bucket);
                }
                db.Flush();
            }

            // Reopen and verify full durability and index consistency.
            using (var reopened = new XodContext(path, options: options))
            {
                Assert.Equal(truth.Count, reopened.Count<ScaleRow>());
                foreach (var (id, (v, b)) in truth)
                {
                    var byId = reopened.Find<ScaleRow>(r => r.Id == id);
                    AssertRowConsistent(byId);
                    Assert.Equal(v, byId.Version);
                    Assert.Equal(b, byId.Bucket);

                    var bySku = reopened.Find<ScaleRow>(r => r.Sku == $"SKU-{id:D6}-V{v}");
                    Assert.NotNull(bySku);
                    Assert.Equal(id, bySku.Id);
                }

                for (int b = 0; b < 10; b++)
                {
                    int expectedInBucket = truth.Values.Count(t => t.Bucket == b);
                    Assert.Equal(expectedInBucket, reopened.Query<ScaleRow>(r => r.Bucket == b).Count());
                }
            }
        }

        // Unit tests for ScalableReadWriteLock semantics (concurrency, writer exclusion, recursion, upgrade refusal).
        [Fact]
        public async Task ScalableReadWriteLock_supports_concurrent_reads_recursion_and_writer_exclusion()
        {
            var rw = new ScalableReadWriteLock();

            // 1. Multiple readers enter concurrently without blocking.
            const int readerCount = 4;
            using var allEntered = new CountdownEvent(readerCount);
            using var releaseReaders = new ManualResetEventSlim();
            var readerTasks = Enumerable.Range(0, readerCount).Select(_ => RunDedicated(() =>
            {
                rw.EnterReadLock();
                try
                {
                    allEntered.Signal();
                    Assert.True(releaseReaders.Wait(TimeSpan.FromSeconds(5)));
                }
                finally
                {
                    rw.ExitReadLock();
                }
            })).ToArray();

            Assert.True(allEntered.Wait(TimeSpan.FromSeconds(5)), "concurrent readers blocked each other");

            // 2. Writer waits for active readers and reports WaitingWriteCount == 1.
            int writerEntered = 0;
            var writerTask = RunDedicated(() =>
            {
                rw.EnterWriteLock();
                try
                {
                    Volatile.Write(ref writerEntered, 1);
                    // Nested write and nested read inside write lock both succeed.
                    rw.EnterWriteLock();
                    rw.EnterReadLock();
                    rw.ExitReadLock();
                    rw.ExitWriteLock();
                }
                finally
                {
                    rw.ExitWriteLock();
                }
            });

            Assert.True(SpinWait.SpinUntil(() => rw.WaitingWriteCount == 1, 5000), "writer did not wait");
            Assert.Equal(0, Volatile.Read(ref writerEntered));

            releaseReaders.Set();
            await Task.WhenAll(readerTasks);
            await writerTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref writerEntered));
            Assert.Equal(0, rw.WaitingWriteCount);

            // 3. Recursive read inside read succeeds even while a writer is waiting; read -> write throws.
            rw.EnterReadLock();
            bool readExited = false;
            try
            {
                Assert.Throws<LockRecursionException>(() => rw.EnterWriteLock());

                var waitingWriter = RunDedicated(() =>
                {
                    rw.EnterWriteLock();
                    rw.ExitWriteLock();
                });
                Assert.True(SpinWait.SpinUntil(() => rw.WaitingWriteCount == 1, 5000));

                // Recursive read must bypass the waiting writer instead of deadlocking.
                rw.EnterReadLock();
                rw.ExitReadLock();

                rw.ExitReadLock();
                readExited = true;
                await waitingWriter.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                if (!readExited)
                    rw.ExitReadLock();
            }
        }
    }
}
