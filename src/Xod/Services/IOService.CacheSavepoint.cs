using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace Xod.Services
{
    internal partial class IOService
    {
        /// <summary>
        /// ISS-089, ISS-090 (PLAN-098): the savepoint of a write statement in buffered mode or in a transaction, held in
        /// memory. There the cache holds what earlier statements left waiting to be written (the buffer, the
        /// transaction's batch), so a failed statement can't forget the cache as one in direct mode does
        /// (<see cref="StatementSavepoint"/>, on disk): it puts back, file by file, what it changed of the cache, and
        /// leaves the rest waiting. Noted before the statement's first change to each file, by the places every change
        /// to what the context holds passes: a cached page's bytes (<see cref="RawPagePendingUnlocked"/>), a document's
        /// nodes (its Changing and Changed events, <see cref="Watch"/>), a file made (<see cref="OpenFileOrCreate"/> and
        /// the raw writer's new pages) and a file deleted (<see cref="DeleteUnlocked"/>).
        /// <para>
        /// It holds because no data file reaches the disk while it is open (<see cref="RefuseEarlyWrite"/>): a batch
        /// that ends inside the statement joins the buffer (<see cref="EndBatch"/>), a full page stays in its batch
        /// (<see cref="FlushFullPageInBatch"/>), and a flush, a cache clear or the statistics from a trigger are refused
        /// (XmlEngine), as are a commit and a rollback. The disk is then as the statement found it, and the cache alone
        /// is put back. Data files alone are noted (tables and pages, <see cref="IsTableOrPage"/>), the files that rule
        /// covers: an index has its own undo (IndexService.ForgetStatement), and the database file is outside every undo,
        /// as it is outside a transaction's (a data key made in the middle of a statement is written at once, and kept:
        /// PropertyKeyService). Used under syncLock.
        /// </para>
        /// </summary>
        private sealed class CacheSavepoint
        {
            internal sealed class Before
            {
                internal string Name;
                internal bool Made;            // the statement made it: dropped
                internal bool WaitedInBatch;   // waiting to be written before the statement, in the batch
                internal bool WaitedInBuffer;  // ..., in the buffer
                internal bool Deleted;         // the statement deleted it
                internal bool DeleteWaitedInBatch, DeleteWaitedInBuffer; // its delete waited before the statement

                // A page held as bytes.
                internal RawPageBuffer Raw;
                internal int From = int.MaxValue; // Bytes hold its bytes from here to Length
                internal byte[] Bytes;
                internal int Count;
                internal int Length, DiskSyncedLength, DirtyStartOffset, RowCount;
                internal bool IsNewFile;

                // A document.
                internal XFile File;
                internal List<Action> Undo; // the inverse of each change, in order
                internal byte[] DiskBytes;
                internal long LastSavedSize;
            }

            internal readonly Dictionary<string, Before> Files = new Dictionary<string, Before>(StringComparer.OrdinalIgnoreCase);
            // The document changed last, and its record: a statement changes one document many times in a row, and its
            // name is then neither taken from its path nor looked up again.
            internal XFile LastFile;
            internal Before LastBefore;

            internal void Release()
            {
                foreach (var before in Files.Values)
                    if (before.Bytes != null && before.Bytes.Length > 0)
                        ArrayPool<byte>.Shared.Return(before.Bytes);
                Files.Clear();
                LastFile = null;
                LastBefore = null;
            }
        }

        private CacheSavepoint cacheSavepoint;

        // The savepoint under way, if the file is one it notes (a table or a page); null otherwise.
        private CacheSavepoint NotingInMemory(string name)
        {
            var sp = cacheSavepoint;
            return sp != null && IsTableOrPage(name) ? sp : null;
        }

        private CacheSavepoint.Before NoteUnlocked(string name, Func<bool> inBatch, Func<bool> inBuffer)
        {
            if (cacheSavepoint.Files.TryGetValue(name, out var before))
                return before;
            before = new CacheSavepoint.Before { Name = name, WaitedInBatch = inBatch(), WaitedInBuffer = inBuffer() };
            cacheSavepoint.Files[name] = before;
            return before;
        }

        // Before a cached page changes from `from` on (RawPagePendingUnlocked): its bytes from there to its end, the first
        // time, and the bytes below the first noted when a later change starts lower (unchanged by the statement there).
        private void NoteRawPageUnlocked(string name, RawPageBuffer page, int from)
        {
            var sp = NotingInMemory(name);
            if (sp == null || page?.Bytes == null)
                return;
            bool known = sp.Files.TryGetValue(name, out var before);
            if (known && before.File != null && before.Raw == null)
                return; // held as a document first: that is what is put back
            if (known && before.Raw != null && !ReferenceEquals(before.Raw, page))
                return; // another buffer of the page since: the first is what is put back
            before ??= NoteUnlocked(name, () => dirtyBatchRawPages.Contains(name), () => dirtyBufferedRawPages.Contains(name));
            if (before.Raw == null)
            {
                before.Raw = page;
                before.Made |= page.IsNewFile && !before.WaitedInBatch && !before.WaitedInBuffer;
                before.Length = page.Length;
                before.DiskSyncedLength = page.DiskSyncedLength;
                before.DirtyStartOffset = page.DirtyStartOffset;
                before.RowCount = page.RowCount;
                before.IsNewFile = page.IsNewFile;
            }
            if (before.Made)
                return;
            int start = Math.Clamp(from, 0, before.Length);
            if (start >= before.From)
                return;
            // The bytes from start to the end noted (the first time), or from start to what was noted (below it the
            // statement has changed nothing, so the page's bytes there are as it found them).
            int end = before.Bytes == null ? before.Length : before.From;
            int count = end - start + before.Count;
            byte[] copy = count > 0 ? ArrayPool<byte>.Shared.Rent(count) : Array.Empty<byte>();
            page.Bytes.AsSpan(start, end - start).CopyTo(copy);
            if (before.Bytes != null)
            {
                before.Bytes.AsSpan(0, before.Count).CopyTo(copy.AsSpan(end - start));
                if (before.Bytes.Length > 0)
                    ArrayPool<byte>.Shared.Return(before.Bytes);
            }
            before.Bytes = copy;
            before.Count = count;
            before.From = start;
        }

        // A document's change, as it happens (Watch): the inverse of each, so the document can be put back node by node.
        // Its whole content isn't copied: a page held as a document can be large, and a statement changes a few nodes.
        private void NoteDocumentChangeUnlocked(XFile file, object sender, XObjectChangeEventArgs e, bool changing)
        {
            var sp = cacheSavepoint;
            if (sp == null || file?.Path == null)
                return;
            var before = ReferenceEquals(sp.LastFile, file) ? sp.LastBefore : null;
            if (before == null)
            {
                string name = Path.GetFileName(file.Path);
                if (!IsTableOrPage(name))
                    return;
                bool known = sp.Files.TryGetValue(name, out before);
                if (known && (before.Raw != null || (before.File != null && !ReferenceEquals(before.File, file))))
                    return; // held as bytes first, or as another document: that is what is put back
                if (!known)
                    before = NoteUnlocked(name, () => dirtyBatchFiles.Contains(file), () => dirtyBufferedFiles.Contains(file));
                if (before.File == null)
                {
                    before.File = file;
                    before.Undo = new List<Action>();
                    before.DiskBytes = file.DiskBytes;
                    before.LastSavedSize = file.LastSavedSize;
                }
                sp.LastFile = file;
                sp.LastBefore = before;
            }
            if (before.Made)
                return;
            Action undo = Inverse(sender, e.ObjectChange, changing);
            if (undo != null)
                before.Undo.Add(undo);
        }

        // The inverse of one change of an XML tree, taken before it (Remove, Value, Name) or after it (Add).
        private static Action Inverse(object sender, XObjectChange change, bool changing)
        {
            switch (change)
            {
                case XObjectChange.Add when !changing:
                    if (sender is XAttribute added)
                        return () => added.Remove();
                    if (sender is XNode node)
                        return () => node.Remove();
                    return null;
                case XObjectChange.Remove when changing:
                    if (sender is XAttribute removed && removed.Parent is XElement owner)
                    {
                        // Put back in its place: a row's code is its first attribute, which the page reader expects.
                        var attributes = owner.Attributes().ToList();
                        return () => owner.ReplaceAttributes(attributes);
                    }
                    if (sender is XNode gone)
                    {
                        XNode previous = gone.PreviousNode;
                        XContainer parent = (XContainer)gone.Parent ?? gone.Document;
                        if (parent == null)
                            return null;
                        return previous != null ? () => previous.AddAfterSelf(gone) : () => parent.AddFirst(gone);
                    }
                    return null;
                case XObjectChange.Value when changing:
                    switch (sender)
                    {
                        case XAttribute attribute:
                            string attributeValue = attribute.Value;
                            return () => attribute.Value = attributeValue;
                        case XText text:
                            string textValue = text.Value;
                            return () => text.Value = textValue;
                        case XComment comment:
                            string commentValue = comment.Value;
                            return () => comment.Value = commentValue;
                        case XProcessingInstruction instruction:
                            string data = instruction.Data;
                            return () => instruction.Data = data;
                        case XElement element:
                            var nodes = element.Nodes().ToList();
                            bool empty = element.IsEmpty;
                            return () =>
                            {
                                element.ReplaceNodes(nodes);
                                if (empty && !element.Nodes().Any())
                                    element.RemoveNodes();
                            };
                    }
                    return null;
                case XObjectChange.Name when changing:
                    if (sender is XElement renamed)
                    {
                        XName oldName = renamed.Name;
                        return () => renamed.Name = oldName;
                    }
                    return null;
            }
            return null;
        }

        // A file the statement made (a page or a table file not on disk): dropped if it fails.
        private void NoteMadeUnlocked(string name)
        {
            var sp = NotingInMemory(name);
            if (sp == null || sp.Files.ContainsKey(name))
                return;
            sp.Files[name] = new CacheSavepoint.Before { Name = name, Made = true };
        }

        // Before the statement deletes a file (DeleteUnlocked): what the context holds of it, whether it waited, and whether
        // its delete waited already. A file the context doesn't hold is noted too: its delete waits, and is forgotten.
        private void NoteDeletedUnlocked(string name)
        {
            var sp = NotingInMemory(name);
            if (sp == null)
                return;
            if (cachedRawPages.TryGetValue(name, out var page) && page?.Bytes != null)
                NoteRawPageUnlocked(name, page, page.Length);
            else if (cachedFiles.TryGetValue(name, out var held))
            {
                var file = held.File;
                var before = NoteUnlocked(name, () => dirtyBatchFiles.Contains(file), () => dirtyBufferedFiles.Contains(file));
                if (before.File == null && before.Raw == null)
                {
                    before.File = file;
                    before.Undo = new List<Action>();
                    before.DiskBytes = file.DiskBytes;
                    before.LastSavedSize = file.LastSavedSize;
                }
            }
            if (!sp.Files.TryGetValue(name, out var noted))
                sp.Files[name] = noted = new CacheSavepoint.Before { Name = name };
            if (!noted.Deleted)
            {
                noted.Deleted = true;
                lock (pendingDeletesLock)
                {
                    noted.DeleteWaitedInBatch = batchDeletes.Contains(name);
                    noted.DeleteWaitedInBuffer = bufferedDeletes.Contains(name);
                }
            }
        }

        // One savepoint, used again by each statement: a statement of one row would otherwise allocate one, and its
        // dictionary, each time.
        private CacheSavepoint spareCacheSavepoint;

        private void BeginCacheSavepointUnlocked()
        {
            cacheSavepoint = spareCacheSavepoint ?? new CacheSavepoint();
            spareCacheSavepoint = null;
        }

        // The statement is over: what its savepoint noted is let go, and the savepoint kept for the next statement.
        private void ReleaseCacheSavepointUnlocked(CacheSavepoint sp)
        {
            sp.Release();
            spareCacheSavepoint = sp;
        }

        // The statement failed: every file it changed is put back in the cache as it found it, in the form it was noted in
        // (a document or a page's bytes, the other form dropped), waiting to be written as it did, and the deletes it
        // queued are forgotten. Called once the savepoint is no longer the context's: what the restore changes isn't noted.
        private void RestoreCacheUnlocked(CacheSavepoint sp)
        {
            // Documents first: a page the statement turned from bytes into a document is put back as its bytes.
            foreach (var before in sp.Files.Values.Where(b => b.File != null && b.Raw == null))
            {
                var file = before.File;
                if (before.Made)
                {
                    if (cachedFiles.TryGetValue(before.Name, out var made) && ReferenceEquals(made.File, file))
                        ForgetCachedFileUnlocked(before.Name);
                    dirtyBatchFiles.Remove(file);
                    dirtyBufferedFiles.Remove(file);
                    continue;
                }
                // Put back as a hint is changed: the file's writes are decided below, not by its watcher.
                bool hint = file.HintChanging;
                file.HintChanging = true;
                try
                {
                    for (int i = before.Undo.Count - 1; i >= 0; i--)
                        before.Undo[i]();
                }
                finally
                {
                    file.HintChanging = hint;
                }
                file.ForgetRowMap();
                file.DiskBytes = before.DiskBytes;
                file.LastSavedSize = before.LastSavedSize;
                if (cachedFiles.TryGetValue(before.Name, out var held) && !ReferenceEquals(held.File, file))
                    ForgetCachedFileUnlocked(before.Name);
                if (!cachedFiles.ContainsKey(before.Name))
                    CacheFile(before.Name, file, file.Path, FileCacheStatus.Locked);
                // Its bytes, if the statement read them since (the document left the cache, and the page was read
                // again): they hold the statement's changes, not noted, as the document is what is put back.
                if (cachedRawPages.ContainsKey(before.Name))
                    cachedRawPages.Remove(before.Name);
                dirtyBatchRawPages.Remove(before.Name);
                dirtyBufferedRawPages.Remove(before.Name);
                Waiting(before, inBatch => (inBatch ? dirtyBatchFiles : dirtyBufferedFiles).Add(file),
                    () => { dirtyBatchFiles.Remove(file); dirtyBufferedFiles.Remove(file); });
            }

            foreach (var before in sp.Files.Values.Where(b => b.Raw != null))
            {
                var page = before.Raw;
                if (!before.Made)
                {
                    if (before.Count > 0)
                    {
                        int needed = before.From + before.Count;
                        if (page.Bytes.Length < needed)
                        {
                            byte[] grown = new byte[needed];
                            Buffer.BlockCopy(page.Bytes, 0, grown, 0, Math.Min(page.Bytes.Length, before.From));
                            page.Bytes = grown;
                        }
                        Buffer.BlockCopy(before.Bytes, 0, page.Bytes, before.From, before.Count);
                    }
                    page.Length = before.Length;
                    page.RowCount = before.RowCount;
                    page.IsNewFile = before.IsNewFile;
                    // No page reaches the disk in the middle of the statement (RefuseEarlyWrite): the disk is as
                    // the page's state says it was.
                    page.DiskSyncedLength = before.DiskSyncedLength;
                    page.DirtyStartOffset = before.DirtyStartOffset;
                    page.InvalidateRowIndex();
                }
                if (cachedFiles.ContainsKey(before.Name))
                {
                    var made = cachedFiles[before.Name].File;
                    dirtyBatchFiles.Remove(made);
                    dirtyBufferedFiles.Remove(made);
                    ForgetCachedFileUnlocked(before.Name);
                }
                if (before.Made)
                {
                    if (cachedRawPages.TryGetValue(before.Name, out var held) && ReferenceEquals(held, page))
                        cachedRawPages.Remove(before.Name);
                    dirtyBatchRawPages.Remove(before.Name);
                    dirtyBufferedRawPages.Remove(before.Name);
                    continue;
                }
                cachedRawPages.Put(before.Name, page);
                Waiting(before, inBatch => (inBatch ? dirtyBatchRawPages : dirtyBufferedRawPages).Add(before.Name),
                    () => { dirtyBatchRawPages.Remove(before.Name); dirtyBufferedRawPages.Remove(before.Name); });
            }

            // A file made by the statement and held as neither (no change noted after it was made).
            foreach (var before in sp.Files.Values.Where(b => b.Made && b.Raw == null && b.File == null))
            {
                if (cachedFiles.TryGetValue(before.Name, out var held))
                {
                    dirtyBatchFiles.Remove(held.File);
                    dirtyBufferedFiles.Remove(held.File);
                    ForgetCachedFileUnlocked(before.Name);
                }
                if (cachedRawPages.ContainsKey(before.Name))
                    cachedRawPages.Remove(before.Name);
                dirtyBatchRawPages.Remove(before.Name);
                dirtyBufferedRawPages.Remove(before.Name);
            }

            // The deletes it queued are forgotten, each set as the statement found it for that file (a batch ended
            // inside the statement, written or not, has moved its deletes to the buffer's set, BatchJoinsBufferUnlocked).
            lock (pendingDeletesLock)
            {
                foreach (var before in sp.Files.Values.Where(b => b.Deleted))
                {
                    if (!before.DeleteWaitedInBatch)
                        batchDeletes.Remove(before.Name);
                    if (!before.DeleteWaitedInBuffer)
                        bufferedDeletes.Remove(before.Name);
                }
            }
        }

        // Where a file put back waits: where it waited before the statement.
        private static void Waiting(CacheSavepoint.Before before, Action<bool> wait, Action none)
        {
            none();
            if (before.Made)
                return;
            if (before.WaitedInBatch)
                wait(true);
            else if (before.WaitedInBuffer)
                wait(false);
        }
    }
}
