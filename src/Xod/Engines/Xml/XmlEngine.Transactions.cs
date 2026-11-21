using System;
using System.Threading;
using Xod.Infra;
using Xod.Services;

namespace Xod.Engines.Xml
{
    public partial class XmlEngine
    {
        public IXodTransaction BeginTransaction()
        {
            // ISS-132: a transaction is its flow's (flowTransaction). This flow's own is open: a second can't begin.
            if (InThisFlowsTransaction)
            {
                throw new TransactionException("A transaction is already active on this database context.");
            }
            // Inside a read or a write on this thread (a query's predicate, a trigger), it would wait for that one to end.
            // Refused at once rather than after TransactionTimeoutMs.
            if (engineReadDepth.Value > 0)
            {
                throw new XodException(InsideReadMessage);
            }
            if (turnDepth.Value > 0)
            {
                throw new TransactionException("A transaction can't begin inside a write on the same thread (a trigger, for example): it would wait for that write to end. Begin it after the write has returned.");
            }

            ThrowIfWritesRefused();
            int timeoutMs = TransactionTimeoutMs;
            if (!turns.TryBeginTransaction(timeoutMs))
            {
                throw new TransactionException($"Timed out after {timeoutMs}ms waiting to acquire transaction lock.");
            }

            EnterSecond(EnterExclusiveLock, turns.EndTransaction);
            try
            {
                // Everything this context holds goes to disk first (with buffered durability, writes may wait in
                // memory): the transaction's before-images then hold it, and a rollback or a failed commit, which
                // forget every write still pending, forget only the transaction's.
                FlushToDisk();
                var countersAtBegin = autonumberService.Highs();
                ioService.BeginBatch();
                transactionBatchOpen = true;

                activeTransaction = new XodTransaction(
                    root,
                    exclusive: action =>
                    {
                        // The transaction's own commit or rollback, from whichever thread ends it: no turn.
                        EnterExclusiveLock();
                        // Not from inside one of the context's own writes (a trigger): the write is part of the
                        // transaction, and its savepoint, held in memory, would put back after the commit or the
                        // rollback what that had written or forgotten. Under the engine-wide write lock, a write under
                        // way is this thread's own. Refused before anything is done, as a transaction begun there is.
                        if (globalWriteDepth > 0)
                        {
                            ExitExclusiveLock();
                            throw new TransactionException("A transaction can't be committed or rolled back inside a write on the same thread " +
                                "(a trigger, for example): the write is part of it. End it after the write has returned.");
                        }
                        try
                        {
                            action();
                        }
                        finally
                        {
                            ExitExclusiveLock();
                        }
                    },
                    onCommit: () =>
                    {
                        transactionBatchOpen = false;
                        ioService.EndBatch();
                        FaultInjection.Step("commit-written");
                        indexService.FlushDirtyIndexes();
                        FaultInjection.Step("commit-indexed");
                    },
                    onRollback: restoreFiles =>
                    {
                        // The batch is ended unwritten if the commit didn't get to it (its writes and deletes never
                        // reached the disk: ISS-164, ISS-166), the files of a commit undone go back, and the context
                        // forgets what it holds even if that failed: it must not show, or later write, a commit the
                        // disk doesn't hold.
                        try
                        {
                            if (transactionBatchOpen)
                            {
                                transactionBatchOpen = false;
                                ioService.DiscardBatch();
                            }
                            restoreFiles();
                        }
                        finally
                        {
                            // Whatever became of the files: a counter only rising keeps numbers unique.
                            autonumberService.RaiseTo(countersAtBegin);
                            ForgetEverythingHeld();
                        }
                        autonumberMarksPending = true;
                    },
                    onFaulted: message => transactionFault = message,
                    dropIndexFiles: indexService.DropIndexFiles,
                    onDispose: () =>
                    {
                        activeTransaction = null;
                        turns.EndTransaction();
                    });

                // Set here, in a method that isn't async, so it reaches the caller's flow and what it awaits or runs.
                flowTransaction.Value = activeTransaction;
                return activeTransaction;
            }
            catch
            {
                activeTransaction = null;
                turns.EndTransaction();
                throw;
            }
            finally
            {
                ExitExclusiveLock();
            }
        }
    }
}
