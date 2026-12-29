using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using Xod.Helpers;

namespace Xod.Services
{
    internal partial class IndexService
    {
        private static readonly byte[] Xidx2HeaderBytes = Encoding.UTF8.GetBytes("XIDX2:<TableIndex>\n");

        // The int after the XIDX2 header. -2: framed property blocks, then a log of delta records.
        // -3: the same, and every flush appended to the log ends with DeltaLog.OpFlushEnd (PLAN-041).
        // -4: the -3 layout holding keys v2 (IndexKeys), written by builds before TASK-067 (never released).
        // -5: the -4 layout with a generation (int64) after the marker, new at each snapshot (ISS-042). The only
        // layout loaded: the others hold v1 keys, which are rounded and misordered (ISS-053, ISS-054, ISS-056,
        // ISS-057), or no generation, so their tables are rebuilt from the pages. A 2.0 library reads -5 as a
        // negative property count and rebuilds too.
        private const int SnapshotWithGeneration = -5;

        /// <summary>
        /// What an index's keys assume about the machine, written after the marker (a <c>zone</c>
        /// attribute in the document form) and compared on load: an index whose stamp differs is rebuilt
        /// from the pages. A local <c>DateTime</c> is stored with its offset and read back in the reading
        /// machine's zone, so its key (ticks, as C# compares) depends on that zone (ISS-057). For a type
        /// with an indexed <c>DateTime</c> the stamp is a hash of the local zone's rules (not its name, so
        /// the files say nothing about where they were written); otherwise it is empty.
        /// </summary>
        internal static string ZoneStampFor(IEnumerable<PropertyInfoItem> indexedProps)
        {
            foreach (var prop in indexedProps)
            {
                if (IndexKeys.Underlying(prop.PropertyType) == typeof(DateTime))
                    return LocalZoneStamp();
            }
            return string.Empty;
        }

        // The zone last stamped and its hash, swapped as one reference so readers never see them torn.
        private static Tuple<TimeZoneInfo, string> stampedZone;

        private static string LocalZoneStamp()
        {
            TimeZoneInfo zone = TimeZoneInfo.Local;
            var stamped = stampedZone;
            if (stamped == null || !ReferenceEquals(stamped.Item1, zone))
            {
                byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(zone.ToSerializedString()));
                stamped = Tuple.Create(zone, Convert.ToHexString(hash, 0, 8));
                stampedZone = stamped;
            }
            return stamped.Item2;
        }

        private string ZoneStampFor(Type type) => ZoneStampFor(IndexedProperties(type));

        internal bool HasIndexedProperties(Type type) => IndexedProperties(type).Length > 0;

        // A transaction is open (its commit has not begun).
        private bool InTransaction => ioService?.HasActiveTransaction != null && ioService.HasActiveTransaction();

        // The properties the type's index holds keys for: its primary key, its unique keys and its indexed properties.
        private PropertyInfoItem[] IndexedProperties(Type type)
        {
            var meta = propertyService.GetMetadata(type);
            return meta != null
                ? meta.IndexedProperties
                : propertyService.Properties(type.FullName)
                    .Where(s => s.IsIndexed || s.IsPrimaryKey || s.IsUnique)
                    .ToArray();
        }

        /// <summary>The root of the document form of an index (written when the database has a password),
        /// holding keys v2. A <c>TableIndex</c> root holds v1 keys and is rebuilt; 2.0 rebuilds this one.</summary>
        private const string IndexDocumentRoot = "TableIndex2";

        /// <summary>
        /// The layout of one type's .xidx file - a snapshot followed by a log of delta records - and the
        /// one rule for when that log is folded into a new snapshot (PLAN-041).
        ///
        /// Appending costs the size of the deltas; a snapshot costs the size of the whole index. The log
        /// may grow until it would outgrow the snapshot it extends, so snapshots are written at
        /// geometrically spaced sizes and the work of writing the index stays proportional to the rows
        /// written, however large the table is. The size of a single flush does not matter.
        /// </summary>
        private sealed class DeltaLog
        {
            /// <summary>A log under this size is never worth a snapshot: replaying it at open is cheap.</summary>
            internal const long FloorBytes = 256 * 1024;

            internal const byte OpAdd = 1;
            internal const byte OpRemove = 2;

            /// <summary>Closes every flush appended to the log. A log that does not end with one was cut
            /// short (a crash during the append) and is not trusted.</summary>
            internal const byte OpFlushEnd = 3;

            // Pending lists up to this many records keep their memory between flushes.
            private const int RetainedCapacity = 65536;

            internal readonly List<(byte Op, string PropName, string NormVal, string ItemCode)> Pending = new();
            private long pendingBytes;
            private bool snapshotDue;

            /// <summary>End of the snapshot in the file, or -1 while this context does not know the file's
            /// layout (no file yet, an index rebuilt from pages, an encrypted file).</summary>
            internal long SnapshotBytes { get; private set; } = -1;

            /// <summary>Bytes of delta records the file holds after its snapshot.</summary>
            internal long LogBytes { get; private set; }

            /// <summary>This context appended to the log since its last snapshot.</summary>
            internal bool AppendedHere { get; private set; }

            /// <summary>This context holds no index for the type and has deleted its file, so nothing is
            /// recorded until a load or a rebuild from the pages.</summary>
            internal bool Abandoned { get; private set; }

            /// <summary>True when the next save must write a snapshot rather than append.</summary>
            internal bool SnapshotDue => snapshotDue || SnapshotBytes < 0 || Outgrows(pendingBytes);

            internal bool HasPending => Pending.Count > 0;

            // The pending records plus the record that closes their flush.
            private bool Outgrows(long extraBytes) =>
                LogBytes + extraBytes + FlushEndBytes > Math.Max(FloorBytes, SnapshotBytes);

            private static readonly long FlushEndBytes = RecordBytes(null, null, null);

            internal void Record(byte op, string propName, string normVal, string itemCode)
            {
                if (snapshotDue)
                    return;

                pendingBytes += RecordBytes(propName, normVal, itemCode);
                if (Outgrows(pendingBytes))
                {
                    // A snapshot will replace these deltas; stop holding them in memory.
                    MarkSnapshotDue();
                    return;
                }
                Pending.Add((op, propName, normVal, itemCode));
            }

            /// <summary>The in-memory index changed in a way the pending deltas do not describe.</summary>
            internal void MarkSnapshotDue()
            {
                snapshotDue = true;
                ClearPending();
            }

            internal void Abandon()
            {
                Abandoned = true;
                ClearPending();
            }

            /// <summary>A file was loaded: each flush in its log ends with <see cref="OpFlushEnd"/>, so it
            /// can be appended to.</summary>
            internal void Loaded(long snapshotBytes, long logBytes)
            {
                SnapshotBytes = snapshotBytes;
                LogBytes = logBytes;
            }

            internal void Appended(long fileLength)
            {
                LogBytes = fileLength - SnapshotBytes;
                AppendedHere = true;
                ClearPending();
            }

            internal void SnapshotWritten(long snapshotBytes)
            {
                SnapshotBytes = snapshotBytes;
                LogBytes = 0;
                AppendedHere = false;
                snapshotDue = false;
                ClearPending();
            }

            private void ClearPending()
            {
                Pending.Clear();
                pendingBytes = 0;
                if (Pending.Capacity > RetainedCapacity)
                    Pending.TrimExcess(); // one huge batch must not pin its peak for the context's life
            }

            /// <summary>Writes one log record; <see cref="RecordBytes"/> is its exact size.</summary>
            internal static void WriteRecord(BinaryWriter writer, byte op, string propName, string normVal, string itemCode)
            {
                writer.Write(op);
                writer.Write(propName ?? string.Empty);
                writer.Write(normVal ?? string.Empty);
                writer.Write(itemCode ?? string.Empty);
            }

            internal static long RecordBytes(string propName, string normVal, string itemCode) =>
                1 + StringBytes(propName) + StringBytes(normVal) + StringBytes(itemCode);

            // BinaryWriter.Write(string): the UTF-8 byte count as a 7-bit encoded integer, then the bytes.
            private static int StringBytes(string s)
            {
                int bytes = string.IsNullOrEmpty(s) ? 0 : Encoding.UTF8.GetByteCount(s);
                int prefix = 1;
                for (uint rest = (uint)bytes >> 7; rest != 0; rest >>= 7)
                    prefix++;
                return prefix + bytes;
            }
        }

        private static void AddCodeToBucket(Dictionary<string, object> tree, string normKey, string itemCodePath)
        {
            if (!tree.TryGetValue(normKey, out var existing))
            {
                tree[normKey] = itemCodePath;
            }
            else if (existing is string singleCode)
            {
                if (!string.Equals(singleCode, itemCodePath, StringComparison.Ordinal))
                {
                    tree[normKey] = new HashSet<string>(2, StringComparer.Ordinal) { singleCode, itemCodePath };
                }
            }
            else if (existing is HashSet<string> set)
            {
                set.Add(itemCodePath);
            }
        }

        private static void RemoveCodeFromBucket(Dictionary<string, object> tree, string normKey, string itemCodePath)
        {
            if (!tree.TryGetValue(normKey, out var existing))
                return;

            if (existing is string singleCode)
            {
                if (string.Equals(singleCode, itemCodePath, StringComparison.Ordinal))
                    tree.Remove(normKey);
            }
            else if (existing is HashSet<string> set)
            {
                set.Remove(itemCodePath);
                if (set.Count == 0)
                    tree.Remove(normKey);
                else if (set.Count == 1)
                {
                    foreach (var remaining in set)
                    {
                        tree[normKey] = remaining;
                        break;
                    }
                }
            }
        }

        private readonly PropertyService propertyService;
        private readonly IOService ioService;
        private readonly object syncLock = new object();

        // Key: "TypeFullName::PropertyName" -> NormalizedValueString -> either string (single code) or HashSet<string> (multiple codes).
        // ConcurrentDictionary lets steady-state readers look up published per-property trees without acquiring syncLock,
        // while cold loads, block hydrations and writes still serialize mutations under syncLock / engine write exclusion (ISS-044).
        private readonly ConcurrentDictionary<string, Dictionary<string, object>> propertyIndexes =
            new(StringComparer.Ordinal);

        // Key: "TypeFullName::PropertyName" -> unhydrated binary block from .xidx.
        // A property's hydrated tree is always published to propertyIndexes before its entry is removed here (with a
        // full memory barrier in between), so a reader observing absence here is guaranteed to see the complete tree.
        private readonly ConcurrentDictionary<string, UnhydratedIndexBlock> unhydratedBlocks =
            new(StringComparer.Ordinal);
        private int unhydratedBlockCount;

        // Reverse lookup: "pageCode.rowCode" -> List of (IndexKey, NormalizedValueString) for O(1) removal on Update/Delete
        private readonly Dictionary<string, List<(string IndexKey, string NormVal)>> codeToIndexEntries =
            new(StringComparer.Ordinal);

        // Set of types whose reverse index (codeToIndexEntries) has been populated
        private readonly HashSet<string> reverseHydratedTypes = new(StringComparer.Ordinal);

        // Set of types whose index has been hydrated from disk (published only once whole, read lock-free).
        private readonly ConcurrentDictionary<string, byte> hydratedTypes = new(StringComparer.Ordinal);

        // Set of types whose in-memory index has unpersisted changes
        private readonly HashSet<Type> dirtyTypes = new();

        // ISS-125: the types whose index the write statement under way changed or saved, in every mode (null outside
        // one). A statement that fails drops them (ForgetStatement), to be built again from the pages as the statement's
        // savepoint left them (on disk in direct mode, in the cache otherwise: PLAN-098).
        private HashSet<Type> statementTouched;

        /// <summary>
        /// An index built from the pages, or saved, in the middle of a write statement: the statement's, dropped if it
        /// fails, once the statement has changed what the context holds (it may hold those changes). Before that, it
        /// holds the pages as they are on disk, and stays: a statement refused before any change (a key already used)
        /// used to drop the index it had built, and the next one built it again from every page.
        /// </summary>
        private void BuiltInStatement(Type type)
        {
            if (ioService?.StatementChangedAnything != true)
                return;
            lock (syncLock)
            {
                statementTouched?.Add(type);
            }
        }

        // An index changed (under syncLock): it is to be saved, and it is the statement's.
        private void ChangedUnlocked(Type type)
        {
            dirtyTypes.Add(type);
            statementTouched?.Add(type);
        }

        /// <summary>A write statement starts (XmlEngine.WriteStatement, with its savepoint): its indexes are noted.</summary>
        internal void BeginStatement()
        {
            lock (syncLock)
            {
                statementTouched = new HashSet<Type>();
            }
        }

        /// <summary>The statement succeeded.</summary>
        internal void EndStatement()
        {
            lock (syncLock)
            {
                statementTouched = null;
            }
        }

        /// <summary>
        /// The statement failed, and its data files were put back (IOService.UndoStatement): each index it changed or
        /// saved holds keys of rows the pages no longer have, or lost keys of rows they still have, in memory and maybe
        /// in its file. Each is dropped, in memory and on disk, and rebuilt from the pages when next needed, as an index
        /// whose file is missing is (a derived cache, PLAN-046 section 8). An index the statement didn't touch stays:
        /// it agrees with the pages as they were. The cost of a rebuild is paid only after a statement that failed
        /// part way; one refused before it changed an index (a key already used, say) drops none.
        /// </summary>
        internal void ForgetStatement()
        {
            List<Type> touched;
            lock (syncLock)
            {
                touched = statementTouched?.ToList();
                statementTouched = null;
            }
            if (touched == null)
                return;
            foreach (var type in touched)
                Remove(type);
        }

        // Types whose index file this context couldn't load and then couldn't delete (AbandonIndexFile): the file
        // misses what this context changed since, so it never loads it, and the file goes when a snapshot replaces
        // it or a later deletion succeeds. Not cleared with the caches: it says what is on disk (ISS-042). Inside a
        // transaction every index file it deletes waits here for the commit (DeleteIndexFile, ISS-166).
        private readonly HashSet<Type> undeletedIndexFiles = new();

        // Per type: the .xidx layout and its unsaved deltas (Op: 1=Add, 2=Remove, PropName, NormVal, ItemCode)
        private readonly Dictionary<Type, DeltaLog> deltaLogs = new();

        private DeltaLog LogFor(Type type)
        {
            if (!deltaLogs.TryGetValue(type, out var log))
            {
                log = new DeltaLog();
                deltaLogs[type] = log;
            }
            return log;
        }

        internal IndexService(PropertyService propertyService, IOService ioService = null)
        {
            this.propertyService = propertyService;
            this.ioService = ioService;
        }

        internal static string GetIndexFileName(Type type) => $"{type.FullName}.xidx";

        private static string GetIndexKey(Type type, string propertyName) => $"{type.FullName}::{propertyName}";

        internal void FlushDirtyIndexes()
        {
            List<Type> toSave;
            lock (syncLock)
            {
                if (dirtyTypes.Count == 0 && undeletedIndexFiles.Count == 0)
                    return;
                toSave = dirtyTypes.ToList();
                dirtyTypes.Clear();
            }

            DeleteUndeletedIndexFiles();

            // A type leaves the set only once saved: one whose save fails, and those after it, stay to be saved by
            // the next flush, their changes held in their logs until written (review of TASK-064: a failed save
            // dropped its type, so the next flush called the indexes caught up, ISS-043).
            int saved = 0;
            try
            {
                foreach (var type in toSave)
                {
                    SaveToDisk(type);
                    saved++;
                }
            }
            finally
            {
                if (saved < toSave.Count)
                {
                    lock (syncLock)
                    {
                        dirtyTypes.UnionWith(toSave.Skip(saved));
                    }
                }
            }
        }

        /// <summary>
        /// Saves the indexes at the end of a statement whose rows are already written (InsertRange's batch, a failed
        /// statement's undo): <paramref name="types"/>, or every type to be saved when null. A save that the file
        /// system refuses now is left to the next flush, which reports it if it fails again (XmlEngine.FlushToDisk).
        /// Until it is made, the type stays to be saved, and after a crash the marker keeps every index file
        /// untrusted (ISS-043, ISS-098). While this context lives its marker is held, and the other contexts still
        /// read the file it couldn't save (ISS-126). Failing the statement told the caller its rows weren't written
        /// when they were, and a retry met their keys (ISS-115: on Windows another context reading the index file,
        /// which a load or a block read keeps open, refuses a snapshot's replace, whatever that reader shares).
        /// </summary>
        internal void SaveAfterRowsWritten(IReadOnlyCollection<Type> types)
        {
            try
            {
                if (types == null)
                {
                    FlushDirtyIndexes();
                    return;
                }
                // SaveToDisk leaves the type to be saved (dirtyTypes) until a flush saves it, so one that fails here is
                // made by that flush.
                foreach (var type in types)
                    SaveToDisk(type);
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException)
            {
            }
        }

        /// <summary>
        /// Every change this context recorded to an index is saved, and no index file it couldn't delete is left
        /// missing its changes (ISS-043: XmlEngine.FlushToDisk; ISS-042).
        /// </summary>
        internal bool AllSaved
        {
            get
            {
                lock (syncLock)
                {
                    return dirtyTypes.Count == 0 && undeletedIndexFiles.Count == 0;
                }
            }
        }

        // Another try at deleting the index files AbandonIndexFile couldn't (ISS-042). One that still can't be
        // deleted stays, and keeps the indexes from counting as saved.
        private void DeleteUndeletedIndexFiles()
        {
            List<Type> types;
            lock (syncLock)
            {
                if (undeletedIndexFiles.Count == 0)
                    return;
                types = undeletedIndexFiles.ToList();
            }
            foreach (var type in types)
                DeleteIndexFile(type);
        }

        /// <summary>
        /// On a clean close, folds every log this context appended to that is larger than
        /// <see cref="DeltaLog.FloorBytes"/> into a snapshot, so the next open replays at most that much.
        /// While open, a log may grow to its snapshot's size. A context that only read writes nothing.
        /// </summary>
        internal void FoldLargeLogs()
        {
            List<Type> toFold;
            lock (syncLock)
            {
                toFold = deltaLogs
                    .Where(kv => kv.Value.AppendedHere && kv.Value.LogBytes > DeltaLog.FloorBytes)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var type in toFold)
                    deltaLogs[type].MarkSnapshotDue();
            }

            foreach (var type in toFold)
            {
                SaveToDisk(type);
            }
        }

        /// <summary>
        /// True when this context holds the type's whole index, so a change can be recorded against it and
        /// a snapshot written from memory drops nothing (PLAN-041). Callers may change rows without having
        /// loaded the index (indexing off; a delete that finds its row by scanning pages): the file is
        /// loaded here first. A file that cannot be loaded (missing, stale, unreadable) cannot be kept
        /// current, so it is deleted and the next load rebuilds the index from the pages; until then
        /// nothing is recorded.
        /// </summary>
        private bool HoldsWholeIndex(Type type)
        {
            if (hydratedTypes.ContainsKey(type.FullName))
                return true;

            lock (syncLock)
            {
                if (hydratedTypes.ContainsKey(type.FullName))
                    return true;
                if (LogFor(type).Abandoned)
                    return false;
            }

            if (TryLoadFromDiskCore(type))
                return true;

            AbandonIndexFile(type);
            return false;
        }

        private void AbandonIndexFile(Type type)
        {
            lock (syncLock)
            {
                var log = LogFor(type);
                if (log.Abandoned)
                    return;
                log.Abandon();
                dirtyTypes.Remove(type);
            }

            DeleteIndexFile(type);
        }

        /// <summary>
        /// Deletes the type's index file, once this context no longer holds its index (AbandonIndexFile, Remove), or
        /// tries again (DeleteUndeletedIndexFiles): the one deletion of an index file. One held open elsewhere stays,
        /// missing what this context changes from now on. This context never loads it (TryLoadFromDiskCore), its
        /// indexes don't count as saved while it is there (AllSaved), so a crash or close leaves its marker for the
        /// next open alone to drop it (ISS-043), and each flush tries the deletion again. It used to fail the write
        /// that got here, after the row was written or deleted (ISS-042).
        /// </summary>
        private void DeleteIndexFile(Type type)
        {
            // Inside a transaction the file stays on disk for other contexts until the commit (ISS-166): this context
            // never loads it meanwhile, and the commit's index flush deletes it (FlushDirtyIndexes, after the pages are
            // written), one another reader holds left as at any other time. A rollback leaves it marked: deleted at the
            // next flush and rebuilt from the pages, a cache's cost.
            if (InTransaction)
            {
                lock (syncLock)
                {
                    undeletedIndexFiles.Add(type);
                }
                return;
            }
            if (!TryDeleteIndexFile(GetIndexFileName(type)))
            {
                lock (syncLock)
                {
                    undeletedIndexFiles.Add(type);
                }
                return;
            }
            lock (syncLock)
            {
                undeletedIndexFiles.Remove(type);
            }
        }

        // The one deletion of an index file in a live context; false when it is held open elsewhere (or can't be
        // deleted for another reason the file system gives).
        private bool TryDeleteIndexFile(string indexFileName)
        {
            try
            {
                if (ioService != null && ioService.FileExists(indexFileName))
                    ioService.Delete(indexFileName);
                return true;
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>
        /// A commit undone after it wrote index files (XodTransaction): every index file of the folder is dropped,
        /// as they may hold its keys; this context's indexes are then forgotten and rebuilt from the pages when next
        /// needed (the rollback's ForgetEverythingHeld). One that can't be deleted (another program holds it) no
        /// longer fails the undo, which faulted the context (ISS-110): a marker no context holds says the indexes
        /// are behind, so no context trusts an index file until an open alone drops them.
        /// </summary>
        internal void DropIndexFiles()
        {
            if (ioService == null)
                return;
            bool dropped = true;
            foreach (string name in ioService.IndexFileNames())
                dropped &= TryDeleteIndexFile(name);
            if (!dropped)
                ioService.LeaveIndexesBehind();
        }

        /// <summary>Drops everything this context holds for the type's index (not the file).</summary>
        private void ForgetTypeUnlocked(Type type)
        {
            // A change being applied would go on writing to the log and the trees dropped here (ISS-112).
            if (applyingChange > 0)
                throw new InvalidOperationException("The index of " + type.FullName + " would be dropped in the middle of a change to it.");
            hydratedTypes.TryRemove(type.FullName, out _);
            string prefix = type.FullName + "::";
            var keys = propertyIndexes.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var k in keys)
                propertyIndexes.TryRemove(k, out _);
            var unhydKeys = unhydratedBlocks.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var k in unhydKeys)
                unhydratedBlocks.TryRemove(k, out _);
            Volatile.Write(ref unhydratedBlockCount, unhydratedBlocks.Count);
            reverseHydratedTypes.Remove(type.FullName);
            // The reverse map's entries of the type go too (ISS-111): kept, a later build added them again beside the
            // stale ones.
            foreach (var code in codeToIndexEntries.Keys.ToList())
            {
                var entries = codeToIndexEntries[code];
                entries.RemoveAll(e => e.IndexKey.StartsWith(prefix, StringComparison.Ordinal));
                if (entries.Count == 0)
                    codeToIndexEntries.Remove(code);
            }
            dirtyTypes.Remove(type);
            deltaLogs.Remove(type);
        }

        internal bool IsTypeHydrated(Type type)
        {
            return type != null && hydratedTypes.ContainsKey(type.FullName);
        }

        internal void MarkTypeHydrated(Type type)
        {
            if (type == null) return;
            lock (syncLock)
            {
                Interlocked.MemoryBarrier();
                hydratedTypes.TryAdd(type.FullName, 0);
            }
        }

        private bool IsBlockUnhydrated(string key) =>
            Volatile.Read(ref unhydratedBlockCount) != 0 && unhydratedBlocks.ContainsKey(key);

        private bool IsBlockUnhydratedInBounds(string key, string normTarget)
        {
            if (Volatile.Read(ref unhydratedBlockCount) == 0)
                return false;
            if (!unhydratedBlocks.TryGetValue(key, out var block))
                return false;
            return block.EntryCount > 0 &&
                string.CompareOrdinal(normTarget, block.MinKey) >= 0 &&
                string.CompareOrdinal(normTarget, block.MaxKey) <= 0;
        }

        private IReadOnlyCollection<string> LookupBucketUnlocked(string key, string normTarget)
        {
            if (propertyIndexes.TryGetValue(key, out var tree) && tree.TryGetValue(normTarget, out var bucket))
            {
                if (bucket is string singleCode)
                    return new[] { singleCode };
                if (bucket is HashSet<string> codeSet)
                    return codeSet;
            }
            return Array.Empty<string>();
        }

        // The keys live in the index only. 2.0 also wrote each page's first and last key into the table file
        // (<Index begins/ends>); nothing read them, and they cost a table write per page (ISS-055).
        internal void IndexItem(Type type, object item, string itemCodePath)
        {
            if (type == null || item == null || string.IsNullOrEmpty(itemCodePath))
                return;

            var indexedProps = IndexedProperties(type);

            if (indexedProps.Length == 0)
                return;

            bool holdsIndex = HoldsWholeIndex(type);
            lock (syncLock)
            {
                bool trackReverse = reverseHydratedTypes.Contains(type.FullName);
                applyingChange++; // adds only: no block to read first
                try
                {
                    var log = LogFor(type);

                    for (int i = 0; i < indexedProps.Length; i++)
                    {
                        var prop = indexedProps[i];
                        string normVal = GetNormalizedPropertyValue(prop, item);
                        if (normVal == null) continue;

                        if (holdsIndex)
                        {
                            string key = GetIndexKey(type, prop.PropertyName);

                            if (!propertyIndexes.TryGetValue(key, out var tree))
                            {
                                tree = new Dictionary<string, object>(StringComparer.Ordinal);
                                propertyIndexes[key] = tree;
                            }

                            AddCodeToBucket(tree, normVal, itemCodePath);

                            if (trackReverse)
                            {
                                RegisterReverseIndexEntry(itemCodePath, key, normVal);
                            }

                            log.Record(DeltaLog.OpAdd, prop.PropertyName, normVal, itemCodePath);
                        }
                    }
                    if (holdsIndex)
                        ChangedUnlocked(type);
                }
                finally
                {
                    applyingChange--;
                }
            }
        }

        internal void IndexRowElement(Type type, XElement rowElement, string pageCode)
        {
            if (type == null || rowElement == null || string.IsNullOrEmpty(pageCode))
                return;

            var indexedProps = IndexedProperties(type);
            lock (syncLock)
            {
                // A rebuild from the pages records no deltas: only a snapshot can persist it.
                LogFor(type).MarkSnapshotDue();
                // The reverse map holds the row only once it is built for the type, as every other writer of it asks
                // (ISS-111): registered before, the row was added again when the map was built from the trees
                // (EnsureReverseIndexBuilt), so every row of a rebuild was in it twice.
                bool trackReverse = reverseHydratedTypes.Contains(type.FullName);

                foreach (var (key, normVal, itemCodePath) in RowKeys(type, rowElement, pageCode, indexedProps))
                {
                    if (!propertyIndexes.TryGetValue(key, out var tree))
                    {
                        tree = new Dictionary<string, object>(StringComparer.Ordinal);
                        propertyIndexes[key] = tree;
                    }

                    AddCodeToBucket(tree, normVal, itemCodePath);
                    if (trackReverse)
                        RegisterReverseIndexEntry(itemCodePath, key, normVal);
                }
            }
        }

        /// <summary>
        /// The keys a row on a page holds for the given properties, each with its index's key and the row's path: the
        /// one reading of a row element for the index (a rebuild, IndexRowElement; blocks read from the pages,
        /// HydrateUnreadFromPagesUnlocked). None for a row without a code or an entity.
        /// </summary>
        private static IEnumerable<(string IndexKey, string NormVal, string ItemCodePath)> RowKeys(
            Type type, XElement rowElement, string pageCode, PropertyInfoItem[] props)
        {
            string rowCode = rowElement.Attribute("code")?.Value;
            if (string.IsNullOrEmpty(rowCode))
                yield break;

            XElement entityElement = rowElement.Element(type.Name) ?? rowElement.Elements().FirstOrDefault();
            if (entityElement == null)
                yield break;

            string itemCodePath = $"{pageCode}.{rowCode}";
            foreach (var prop in props)
            {
                object parsed = ReadBackFromRow(prop, entityElement);
                if (parsed == null)
                    continue;

                string normVal = NormalizeIndexValue(prop.PropertyType, parsed);
                if (normVal == null)
                    continue; // NaN: no key, not indexed
                yield return (GetIndexKey(type, prop.PropertyName), normVal, itemCodePath);
            }
        }

        private void RegisterReverseIndexEntry(string itemCodePath, string indexKey, string normVal)
        {
            if (!codeToIndexEntries.TryGetValue(itemCodePath, out var list))
            {
                list = new List<(string IndexKey, string NormVal)>(4);
                codeToIndexEntries[itemCodePath] = list;
            }
            list.Add((indexKey, normVal));
        }

        internal void RemoveRowElement(Type type, XElement rowElement, string itemCodePath, bool persist = false)
        {
            if (type == null || string.IsNullOrEmpty(itemCodePath))
                return;

            if (rowElement == null)
            {
                RemoveItemCode(type, itemCodePath, persist);
                return;
            }

            XElement entityElement = rowElement.Element(type.Name) ?? rowElement.Elements().FirstOrDefault();
            if (entityElement == null)
            {
                RemoveItemCode(type, itemCodePath, persist);
                return;
            }

            var indexedProps = IndexedProperties(type);

            if (indexedProps.Length == 0 || !HoldsWholeIndex(type))
                return;

            var oldKeys = new string[indexedProps.Length];
            var indexKeys = new string[indexedProps.Length];
            lock (syncLock)
            {
                // First the row's keys and every block they are in, then the change. A key is never taken out of a
                // block not yet read (a block read later merges additions only), and a block that can't be read is
                // built from the pages (HydrateUnreadFromPagesUnlocked) while they still hold the row. Nothing after
                // these reads reads a block, and nothing may drop the type's log or trees while the change is
                // applied (applyingChange): it used to go to a log no flush writes (ISS-112).
                for (int i = 0; i < indexedProps.Length; i++)
                {
                    object parsed = ReadBackFromRow(indexedProps[i], entityElement);
                    oldKeys[i] = parsed == null ? null : NormalizeIndexValue(indexedProps[i].PropertyType, parsed); // NaN: never indexed
                    if (oldKeys[i] == null)
                        continue;
                    indexKeys[i] = GetIndexKey(type, indexedProps[i].PropertyName);
                    EnsurePropertyHydratedUnlocked(indexKeys[i]);
                }

                applyingChange++;
                try
                {
                    var log = LogFor(type);
                    for (int i = 0; i < indexedProps.Length; i++)
                    {
                        if (oldKeys[i] == null)
                            continue;
                        if (propertyIndexes.TryGetValue(indexKeys[i], out var tree))
                            RemoveCodeFromBucket(tree, oldKeys[i], itemCodePath);
                        log.Record(DeltaLog.OpRemove, indexedProps[i].PropertyName, oldKeys[i], itemCodePath);
                    }

                    if (reverseHydratedTypes.Contains(type.FullName))
                    {
                        codeToIndexEntries.Remove(itemCodePath);
                    }

                    ChangedUnlocked(type);
                }
                finally
                {
                    applyingChange--;
                }
            }

            if (persist)
            {
                SaveToDisk(type);
            }
        }

        /// <summary>
        /// The one way an update changes a row's keys: from those of the stored row to those of the item written.
        /// Only a property whose key differs is taken out and put back, in memory, in the reverse index and in the
        /// delta log. An update that changes no indexed value records nothing, so the log doesn't grow and no
        /// snapshot, a rewrite of the whole index under the engine's write lock, falls due (ISS-044, PLAN-056).
        /// The stored row's key is the one RemoveRowElement takes out and the item's the one IndexItem puts in:
        /// the same rule (GetNormalizedPropertyValue), so equal keys mean the index needs no change.
        /// </summary>
        internal void ReplaceRowKeys(Type type, XElement oldRowElement, object newItem, string itemCodePath)
        {
            if (type == null || newItem == null || string.IsNullOrEmpty(itemCodePath))
                return;

            XElement entityElement = oldRowElement?.Element(type.Name) ?? oldRowElement?.Elements().FirstOrDefault();
            if (entityElement == null)
            {
                // No stored keys to compare with: every key is replaced.
                RemoveRowElement(type, oldRowElement, itemCodePath);
                IndexItem(type, newItem, itemCodePath);
                return;
            }

            var meta = propertyService.GetMetadata(type);
            var indexedProps = meta != null
                ? meta.IndexedProperties
                : propertyService.Properties(type.FullName)
                    .Where(s => s.IsIndexed || s.IsPrimaryKey || s.IsUnique)
                    .ToArray();

            if (indexedProps.Length == 0 || !HoldsWholeIndex(type))
                return;

            var oldKeys = new string[indexedProps.Length];
            var newKeys = new string[indexedProps.Length];
            var indexKeys = new string[indexedProps.Length]; // set for the keys that move
            lock (syncLock)
            {
                // First the keys, and the blocks of the old keys that move, then the change (as in RemoveRowElement).
                bool changed = false;
                for (int i = 0; i < indexedProps.Length; i++)
                {
                    var prop = indexedProps[i];
                    object parsed = ReadBackFromRow(prop, entityElement);
                    oldKeys[i] = parsed == null ? null : NormalizeIndexValue(prop.PropertyType, parsed);
                    newKeys[i] = GetNormalizedPropertyValue(prop, newItem);
                    if (string.Equals(oldKeys[i], newKeys[i], StringComparison.Ordinal))
                        continue;

                    changed = true;
                    indexKeys[i] = GetIndexKey(type, prop.PropertyName);
                    // A block read later merges only additions: an old key comes out of the whole tree.
                    if (oldKeys[i] != null)
                        EnsurePropertyHydratedUnlocked(indexKeys[i]);
                }

                if (!changed)
                    return;

                applyingChange++;
                try
                {
                    var log = LogFor(type);
                    for (int i = 0; i < indexedProps.Length; i++)
                    {
                        string key = indexKeys[i];
                        if (key == null)
                            continue; // unchanged

                        string propertyName = indexedProps[i].PropertyName;
                        if (oldKeys[i] != null)
                        {
                            if (propertyIndexes.TryGetValue(key, out var oldTree))
                                RemoveCodeFromBucket(oldTree, oldKeys[i], itemCodePath);
                            log.Record(DeltaLog.OpRemove, propertyName, oldKeys[i], itemCodePath);
                        }

                        if (newKeys[i] != null)
                        {
                            if (!propertyIndexes.TryGetValue(key, out var tree))
                            {
                                tree = new Dictionary<string, object>(StringComparer.Ordinal);
                                propertyIndexes[key] = tree;
                            }
                            AddCodeToBucket(tree, newKeys[i], itemCodePath);
                            log.Record(DeltaLog.OpAdd, propertyName, newKeys[i], itemCodePath);
                        }
                    }

                    if (reverseHydratedTypes.Contains(type.FullName))
                    {
                        // The row's entries, as IndexItem registers them: every key it has now.
                        codeToIndexEntries.Remove(itemCodePath);
                        for (int i = 0; i < indexedProps.Length; i++)
                        {
                            if (newKeys[i] != null)
                                RegisterReverseIndexEntry(itemCodePath, indexKeys[i] ?? GetIndexKey(type, indexedProps[i].PropertyName), newKeys[i]);
                        }
                    }

                    ChangedUnlocked(type);
                }
                finally
                {
                    applyingChange--;
                }
            }
        }

        internal void RemoveItemCode(Type type, string itemCodePath, bool persist = false)
        {
            if (type == null || string.IsNullOrEmpty(itemCodePath) || !HoldsWholeIndex(type)) return;

            lock (syncLock)
            {
                EnsureReverseIndexBuilt(type); // reads every block first: a load, if any, happens here
                applyingChange++;
                try
                {
                    if (codeToIndexEntries.TryGetValue(itemCodePath, out var entries))
                    {
                        foreach (var (indexKey, normVal) in entries)
                        {
                            if (propertyIndexes.TryGetValue(indexKey, out var tree))
                            {
                                RemoveCodeFromBucket(tree, normVal, itemCodePath);
                            }
                        }
                        codeToIndexEntries.Remove(itemCodePath);
                    }

                    LogFor(type).Record(DeltaLog.OpRemove, null, null, itemCodePath);

                    ChangedUnlocked(type);
                }
                finally
                {
                    applyingChange--;
                }
            }

            if (persist)
            {
                SaveToDisk(type);
            }
        }

        internal void Remove(Type type)
        {
            if (type == null) return;
            lock (syncLock)
            {
                ForgetTypeUnlocked(type);
            }

            DeleteIndexFile(type);
        }

        internal void ClearAll()
        {
            lock (syncLock)
            {
                if (applyingChange > 0)
                    throw new InvalidOperationException("The indexes would be dropped in the middle of a change to one of them.");
                hydratedTypes.Clear();
                propertyIndexes.Clear();
                unhydratedBlocks.Clear();
                Volatile.Write(ref unhydratedBlockCount, 0);
                codeToIndexEntries.Clear();
                reverseHydratedTypes.Clear();
                dirtyTypes.Clear();
                deltaLogs.Clear();
            }
        }

        internal bool HasKeyConflict(Type type, PropertyInfoItem prop, object value, string existingCodeToIgnore)
        {
            if (type == null || prop == null || value == null)
                return false;

            string normVal = NormalizeIndexValue(prop.PropertyType, value);
            return HasNormalizedKeyConflict(type, prop, normVal, existingCodeToIgnore);
        }

        internal bool HasNormalizedKeyConflict(Type type, PropertyInfoItem prop, string normVal, string existingCodeToIgnore)
        {
            if (type == null || prop == null || normVal == null)
                return false;

            string key = prop.CachedIndexKey ??= GetIndexKey(type, prop.PropertyName);

            if (!IsBlockUnhydratedInBounds(key, normVal))
                return HasConflictUnlocked(key, normVal, existingCodeToIgnore);

            lock (syncLock)
            {
                EnsurePropertyHydratedIfInBoundsUnlocked(key, normVal);
                return HasConflictUnlocked(key, normVal, existingCodeToIgnore);
            }
        }

        private bool HasConflictUnlocked(string key, string normVal, string existingCodeToIgnore)
        {
            if (!propertyIndexes.TryGetValue(key, out var tree) || !tree.TryGetValue(normVal, out var bucket))
                return false;

            if (bucket is string singleCode)
                return !string.Equals(singleCode, existingCodeToIgnore, StringComparison.Ordinal);

            if (bucket is HashSet<string> codeSet)
            {
                foreach (var c in codeSet)
                {
                    if (!string.Equals(c, existingCodeToIgnore, StringComparison.Ordinal))
                        return true;
                }
            }
            return false;
        }

        internal IReadOnlyCollection<string> LookupExactProperty(Type type, PropertyInfoItem prop, object item)
        {
            if (type == null || prop == null || item == null)
                return Array.Empty<string>();

            string normVal = GetNormalizedPropertyValue(prop, item);
            if (string.IsNullOrEmpty(normVal))
                return Array.Empty<string>();

            string key = prop.CachedIndexKey ??= GetIndexKey(type, prop.PropertyName);
            if (!IsBlockUnhydratedInBounds(key, normVal))
                return LookupBucketUnlocked(key, normVal);

            lock (syncLock)
            {
                EnsurePropertyHydratedIfInBoundsUnlocked(key, normVal);
                return LookupBucketUnlocked(key, normVal);
            }
        }

        /// <summary>
        /// The largest value an integer property's index holds, without reading the whole index: a block
        /// not yet read keeps its largest key in its header, and a key can't leave such a block without
        /// the block being read first. False when this context doesn't hold the type's whole index.
        /// </summary>
        internal bool TryGetHighestInteger(Type type, PropertyInfoItem prop, out decimal? highest)
        {
            highest = null;
            if (type == null || prop == null || IndexKeys.KindOf(prop.PropertyType) != IndexKeys.Kind.Integer)
                return false;

            string key = GetIndexKey(type, prop.PropertyName);
            lock (syncLock)
            {
                if (!hydratedTypes.ContainsKey(type.FullName))
                    return false;

                string max = null;
                if (unhydratedBlocks.TryGetValue(key, out var block) && block.EntryCount > 0)
                    max = block.MaxKey;
                if (propertyIndexes.TryGetValue(key, out var tree))
                {
                    foreach (string k in tree.Keys)
                    {
                        if (max == null || string.CompareOrdinal(k, max) > 0)
                            max = k;
                    }
                }
                if (!string.IsNullOrEmpty(max))
                    highest = IndexKeys.DecodeInteger(max);
                return true;
            }
        }

        internal IReadOnlyCollection<string> LookupExact(Type type, string propertyName, object value)
        {
            if (type == null || string.IsNullOrEmpty(propertyName) || value == null)
                return Array.Empty<string>();

            var meta = propertyService.GetMetadata(type);
            var prop = meta != null && meta.ReadPropertyMap.TryGetValue(propertyName, out var foundProp)
                ? foundProp
                : propertyService.Properties(type.FullName).FirstOrDefault(p => p.PropertyName == propertyName);
            if (prop == null) return Array.Empty<string>();

            string normVal = NormalizeIndexValue(prop.PropertyType, value);
            if (normVal == null) return Array.Empty<string>();
            string key = prop.CachedIndexKey ??= GetIndexKey(type, propertyName);

            if (!IsBlockUnhydratedInBounds(key, normVal))
                return LookupBucketUnlocked(key, normVal);

            lock (syncLock)
            {
                EnsurePropertyHydratedIfInBoundsUnlocked(key, normVal);
                return LookupBucketUnlocked(key, normVal);
            }
        }
    }
}
