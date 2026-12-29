using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Xod.Infra
{
    /// <summary>
    /// A reentrant reader-writer lock whose readers count into cache-line-padded slots indexed by managed thread ID,
    /// so concurrent readers neither acquire a shared spin lock nor bounce a single counter line across cores
    /// (ISS-044, PLAN-056 section 5.3).
    /// <para>
    /// Matches <see cref="ReaderWriterLockSlim"/> with <see cref="LockRecursionPolicy.SupportsRecursion"/> for the
    /// engine's rules: concurrent reads scale without shared writes when no writer is active or waiting; a writer waits
    /// for active readers and holds new top-level readers out so heavy reads cannot starve writes; recursive reads on a
    /// thread that already holds a read or write lock bypass a waiting writer to avoid deadlock; recursive writes on
    /// the owner thread succeed; attempting to take the write lock while holding only a read lock throws
    /// <see cref="LockRecursionException"/>.
    /// </para>
    /// </summary>
    internal sealed class ScalableReadWriteLock
    {
        [StructLayout(LayoutKind.Explicit, Size = 128)]
        private struct PaddedCounter
        {
            [FieldOffset(0)]
            public int Count;
        }

        private readonly object writeGate = new object();
        private readonly PaddedCounter[] readerSlots;
        private readonly int slotMask;

        // Per-thread depth of top-level + nested reads acquired while NOT holding the write lock.
        // Only the thread itself reads/writes its own slot.
        private readonly ThreadLocal<int> threadReadDepth = new ThreadLocal<int>();

        // Number of writers currently waiting or holding the write lock (modified only under writeGate via Interlocked).
        private int writerState;
        // Number of writers currently waiting to acquire the write lock (modified only under writeGate).
        private int waitingWriters;
        // ManagedThreadId of the thread currently holding the write lock, or 0 when unowned.
        private volatile int writerThreadId;
        // Reentrant write lock depth on the current writer thread (accessed only by the writer thread).
        private int writeRecursion;
        // Reentrant read lock depth taken while holding the write lock (accessed only by the writer thread).
        private int writeThreadReadDepth;

        internal ScalableReadWriteLock()
        {
            int size = Math.Clamp((int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(Environment.ProcessorCount * 2, 16)), 16, 64);
            readerSlots = new PaddedCounter[size];
            slotMask = size - 1;
        }

        internal int WaitingWriteCount => Volatile.Read(ref waitingWriters);

        internal void EnterReadLock()
        {
            int tid = Environment.CurrentManagedThreadId;

            // A thread holding the write lock may take a nested read lock (e.g. a trigger reading).
            if (writerThreadId == tid)
            {
                writeThreadReadDepth++;
                return;
            }

            // A recursive read on a thread already holding a read lock bypasses waiting writers to avoid deadlock.
            int depth = threadReadDepth.Value;
            if (depth > 0)
            {
                threadReadDepth.Value = depth + 1;
                return;
            }

            int idx = tid & slotMask;
            if (Volatile.Read(ref writerState) == 0)
            {
                // Full memory fence: slot increment is visible globally before re-checking writerState.
                Interlocked.Increment(ref readerSlots[idx].Count);
                if (Volatile.Read(ref writerState) == 0)
                {
                    threadReadDepth.Value = 1;
                    return;
                }

                // A writer arrived concurrently: back off and wake the writer if we were the last count it observed.
                Interlocked.Decrement(ref readerSlots[idx].Count);
                lock (writeGate)
                {
                    if (SumReaders() == 0)
                        Monitor.PulseAll(writeGate);

                    while (Volatile.Read(ref writerState) > 0)
                        Monitor.Wait(writeGate);

                    // Under writeGate with writerState == 0, no writer can begin until we release writeGate.
                    Interlocked.Increment(ref readerSlots[idx].Count);
                    threadReadDepth.Value = 1;
                    return;
                }
            }

            lock (writeGate)
            {
                while (Volatile.Read(ref writerState) > 0)
                    Monitor.Wait(writeGate);

                Interlocked.Increment(ref readerSlots[idx].Count);
                threadReadDepth.Value = 1;
            }
        }

        internal void ExitReadLock()
        {
            int tid = Environment.CurrentManagedThreadId;
            if (writerThreadId == tid && writeThreadReadDepth > 0)
            {
                writeThreadReadDepth--;
                return;
            }

            int depth = threadReadDepth.Value;
            if (depth <= 0)
                throw new SynchronizationLockException("The read lock is not held by the current thread.");

            depth--;
            threadReadDepth.Value = depth;
            if (depth > 0)
                return;

            int idx = tid & slotMask;
            // Full memory fence: slot decrement is visible globally before checking writerState.
            Interlocked.Decrement(ref readerSlots[idx].Count);
            if (Volatile.Read(ref writerState) > 0)
            {
                lock (writeGate)
                {
                    if (SumReaders() == 0)
                        Monitor.PulseAll(writeGate);
                }
            }
        }

        internal void EnterWriteLock()
        {
            int tid = Environment.CurrentManagedThreadId;
            if (writerThreadId == tid)
            {
                writeRecursion++;
                return;
            }

            if (threadReadDepth.Value > 0)
                throw new LockRecursionException("Write lock may not be acquired with read lock held.");

            lock (writeGate)
            {
                // Full memory fence: writerState > 0 is visible globally before scanning readerSlots.
                Interlocked.Increment(ref writerState);
                Volatile.Write(ref waitingWriters, waitingWriters + 1);
                try
                {
                    while (writerThreadId != 0 || SumReaders() > 0)
                        Monitor.Wait(writeGate);

                    Volatile.Write(ref waitingWriters, waitingWriters - 1);
                    writerThreadId = tid;
                    writeRecursion = 1;
                }
                catch
                {
                    Volatile.Write(ref waitingWriters, waitingWriters - 1);
                    if (Interlocked.Decrement(ref writerState) == 0)
                        Monitor.PulseAll(writeGate);
                    throw;
                }
            }
        }

        internal void ExitWriteLock()
        {
            int tid = Environment.CurrentManagedThreadId;
            if (writerThreadId != tid)
                throw new SynchronizationLockException("The write lock is not held by the current thread.");

            if (--writeRecursion > 0)
                return;

            lock (writeGate)
            {
                writerThreadId = 0;
                Interlocked.Decrement(ref writerState);
                Monitor.PulseAll(writeGate);
            }
        }

        private int SumReaders()
        {
            int sum = 0;
            var slots = readerSlots;
            for (int i = 0; i < slots.Length; i++)
                sum += Volatile.Read(ref slots[i].Count);
            return sum;
        }
    }
}
