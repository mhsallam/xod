// The cache of documents counts the bytes it holds, to evict before it holds too many. A delete (a drop, a page a
// delete emptied) removed a file from the cache without its cost, so the count went on holding it, and the cache
// evicted sooner than it needed to: every removal now goes through one place, which takes the cost with the file.
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using Xunit;

namespace Xod.Tests
{
    public class XodFileCacheCostTests : IDisposable
    {
        private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "xod-cache-cost-" + Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        // The count the cache keeps, and the sum of the costs of the files it holds.
        private static (long Counted, long Held) Cost(XodContext context)
        {
            object engine = context.Engine;
            object io = engine.GetType().GetField("ioService", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(engine)!;
            long counted = (long)io.GetType().GetField("cachedFileBytes", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(io)!;
            var files = (IDictionary)io.GetType().GetField("cachedFiles", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(io)!;
            long held = 0;
            foreach (var entry in files.Values)
                held += (long)entry.GetType().GetProperty("CostBytes")!.GetValue(entry)!;
            return (counted, held);
        }

        [Fact]
        public void A_drop_takes_its_files_cost_out_of_the_cache_s_count()
        {
            string dir = Path.Combine(tempRoot, "drop");
            Directory.CreateDirectory(dir);
            using var db = new XodContext(Path.Combine(dir, "cost.xod"), options: new DatabaseOptions { InitialCreate = true });
            db.Insert(new AtomicParent { Id = 1, Name = "parent", Children = new System.Collections.Generic.List<AtomicChild> { new AtomicChild { Id = 10, Name = "child" } } });
            db.Insert(new AtomicNote { Id = 1, Text = "kept" });
            var before = Cost(db);
            Assert.Equal(before.Held, before.Counted);

            Assert.True(db.Drop<AtomicParent>());
            Assert.True(db.Drop<AtomicChild>());
            var after = Cost(db);
            Assert.Equal(after.Held, after.Counted);
            Assert.True(after.Counted < before.Counted);
        }
    }
}
