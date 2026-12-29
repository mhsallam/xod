using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Xod.Engines.Xml
{
    /// <summary>
    /// ISS-132, ISS-175: whose turn it is, between a context's transaction and the reads and writes (operations) of
    /// other flows. A transaction belongs to the flow that began it (XmlEngine's flowTransaction); while it is open, an
    /// operation from any other flow waits for its end, and a transaction waits for the operations of other flows under
    /// way to end before it begins. Waiting operations and transactions go in the order they came (a ticket each): an
    /// operation that came before a waiting transaction goes before it, and one that came after waits for it, so neither
    /// a stream of operations nor a stream of transactions keeps the other out. Operations don't wait for each other
    /// here (the engine's locks order them).
    /// <para>
    /// A monitor and striped counts, not a ReaderWriterLockSlim: a transaction may end on another thread than the one it
    /// began on (after an await), which a thread-affine lock refuses, and concurrent reads count into cache-line-padded
    /// per-thread slots without taking the monitor when no transaction is open or waiting (ISS-044, PLAN-056). Every
    /// wait has a deadline (TransactionTimeoutMs), and the context's close ends every wait.
    /// </para>
    /// </summary>
    internal sealed class TransactionTurns
    {
        [StructLayout(LayoutKind.Explicit, Size = 128)]
        private struct PaddedCounter
        {
            [FieldOffset(0)]
            public int Count;
        }

        private readonly object gate = new object();
        private readonly PaddedCounter[] operationSlots;
        private readonly int slotMask;
        private bool transactionOpen;
        private bool closed;
        // True whenever a transaction is open or waiting (and the context is not closed).
        // Operations bypass gate completely when false, using Dekker ordering against operationSlots.
        private int slowPath;
        private long nextTicket;
        // The tickets of the transactions and the operations waiting, the earliest first.
        private readonly SortedSet<long> transactionsWaiting = new SortedSet<long>();
        private readonly SortedSet<long> operationsWaiting = new SortedSet<long>();

        internal TransactionTurns()
        {
            int size = Math.Clamp((int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(Environment.ProcessorCount * 2, 16)), 16, 64);
            operationSlots = new PaddedCounter[size];
            slotMask = size - 1;
        }

        /// <summary>Waits until no transaction is open, no operation of another flow is under way, and nothing that came
        /// before it waits, then opens one. False if <paramref name="timeoutMs"/> passed first.</summary>
        internal bool TryBeginTransaction(int timeoutMs)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            lock (gate)
            {
                long ticket = nextTicket++;
                transactionsWaiting.Add(ticket);
                if (!closed)
                    Interlocked.Exchange(ref slowPath, 1); // full fence before scanning operationSlots
                try
                {
                    while (!closed && (transactionOpen || SumOperations() > 0 || Before(operationsWaiting, ticket) || Before(transactionsWaiting, ticket)))
                    {
                        // Under the gate: a test's hook may only take note here, never wait.
                        Xod.Services.FaultInjection.Step("transaction-waits");
                        if (!WaitUntil(deadline))
                            return false;
                    }
                    transactionOpen = true;
                    return true;
                }
                finally
                {
                    transactionsWaiting.Remove(ticket);
                    UpdateSlowPathUnlocked();
                    // What waited behind this transaction goes on if it stopped waiting.
                    Monitor.PulseAll(gate);
                }
            }
        }

        internal void EndTransaction()
        {
            lock (gate)
            {
                transactionOpen = false;
                UpdateSlowPathUnlocked();
                Monitor.PulseAll(gate);
            }
        }

        /// <summary>Waits until no transaction is open and none that came before it waits, then counts an operation under
        /// way. False if <paramref name="timeoutMs"/> passed first (0: don't wait).</summary>
        internal bool TryBeginOperation(int timeoutMs)
        {
            int idx = Environment.CurrentManagedThreadId & slotMask;
            bool undidFastPath = false;
            if (Volatile.Read(ref slowPath) == 0)
            {
                // Full memory fence: slot increment is globally visible before re-checking slowPath.
                Interlocked.Increment(ref operationSlots[idx].Count);
                if (Volatile.Read(ref slowPath) == 0)
                    return true;

                // A transaction arrived concurrently: back off and fall through to gate.
                Interlocked.Decrement(ref operationSlots[idx].Count);
                undidFastPath = true;
            }

            long deadline = Environment.TickCount64 + timeoutMs;
            lock (gate)
            {
                if (undidFastPath && SumOperations() == 0)
                    Monitor.PulseAll(gate);

                // Nothing open or waiting to order it against (operations don't wait for each other): it goes on, with no
                // ticket to keep.
                if (closed || (!transactionOpen && transactionsWaiting.Count == 0))
                {
                    Interlocked.Increment(ref operationSlots[idx].Count);
                    return true;
                }

                long ticket = nextTicket++;
                operationsWaiting.Add(ticket);
                try
                {
                    while (!closed && (transactionOpen || Before(transactionsWaiting, ticket)))
                    {
                        // Under the gate: a test's hook may only take note here, never wait.
                        Xod.Services.FaultInjection.Step("operation-waits");
                        if (!WaitUntil(deadline))
                            return false;
                    }
                    Interlocked.Increment(ref operationSlots[idx].Count);
                    return true;
                }
                finally
                {
                    operationsWaiting.Remove(ticket);
                    Monitor.PulseAll(gate);
                }
            }
        }

        internal void EndOperation()
        {
            int idx = Environment.CurrentManagedThreadId & slotMask;
            // Full memory fence: slot decrement is globally visible before checking slowPath.
            Interlocked.Decrement(ref operationSlots[idx].Count);
            if (Volatile.Read(ref slowPath) != 0)
            {
                lock (gate)
                {
                    if (SumOperations() == 0)
                        Monitor.PulseAll(gate);
                }
            }
        }

        /// <summary>The context closed: every wait ends at once, and the caller finds the context closed. Without it a
        /// transaction the close couldn't roll back (a close from inside a read) left every operation waiting to its
        /// deadline.</summary>
        internal void Close()
        {
            lock (gate)
            {
                closed = true;
                Volatile.Write(ref slowPath, 0);
                Monitor.PulseAll(gate);
            }
        }

        /// <summary>How many transactions are waiting for their turn now.</summary>
        internal int TransactionsWaiting
        {
            get { lock (gate) return transactionsWaiting.Count; }
        }

        /// <summary>How many operations are waiting for their turn now.</summary>
        internal int OperationsWaiting
        {
            get { lock (gate) return operationsWaiting.Count; }
        }

        private void UpdateSlowPathUnlocked()
        {
            int want = !closed && (transactionOpen || transactionsWaiting.Count > 0) ? 1 : 0;
            Volatile.Write(ref slowPath, want);
        }

        private int SumOperations()
        {
            int sum = 0;
            var slots = operationSlots;
            for (int i = 0; i < slots.Length; i++)
                sum += Volatile.Read(ref slots[i].Count);
            return sum;
        }

        // Something in the queue came before this ticket.
        private static bool Before(SortedSet<long> waiting, long ticket) => waiting.Count > 0 && waiting.Min < ticket;

        // Under the gate: waits for a pulse until the deadline; false once it has passed.
        private bool WaitUntil(long deadline)
        {
            long left = deadline - Environment.TickCount64;
            if (left <= 0)
                return false;
            Monitor.Wait(gate, (int)Math.Min(left, int.MaxValue));
            return true;
        }
    }
}
