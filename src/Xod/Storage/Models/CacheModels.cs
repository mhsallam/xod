using System;
using System.Collections.Generic;
using System.Threading;

namespace Xod
{
    internal interface ICachedList<T> : IDisposable
    {
        List<T> GetItems();
    }

    internal class ItemCache
    {
        public string Code { get; set; }
        public Type Type { get; set; }
        public object Item { get; set; }
        public bool LazyLoaded { get; set; }
        public string[] IncludedReferenceProperties { get; set; }
    }

    internal class FileCache
    {
        private long lastTouchTick = Environment.TickCount64;

        public string FileName { get; set; }
        public XFile File { get; set; }
        public DateTime LastCheckout { get; set; }
        public FileCacheStatus Status { get; set; }
        public long CostBytes { get; set; }

        /// <summary>
        /// Throttled LRU access update (1 s granularity) so concurrent readers hitting the same hot page
        /// do not bounce this cache line across cores on every read (ISS-044).
        /// </summary>
        internal void Touch()
        {
            long now = Environment.TickCount64;
            if (now - Volatile.Read(ref lastTouchTick) >= 1000)
            {
                Volatile.Write(ref lastTouchTick, now);
                LastCheckout = DateTime.UtcNow;
            }
        }
    }

    internal enum FileCacheStatus
    {
        Shared,
        Locked
    }
}
