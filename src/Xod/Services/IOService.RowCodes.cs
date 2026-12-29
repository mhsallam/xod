using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xod.Helpers;

namespace Xod.Services
{
    internal partial class IOService
    {
        // PLAN-097. A row is found by its code within its page, and a code is drawn at random per process
        // (ValueHelper.PickCode): unique within a process, not across processes. XOD 1.x drew codes at random too.

        /// <summary>The database file's record that no page holds two rows with one code (<c>Codes</c>, ISS-197).</summary>
        internal const string CodesAttribute = "Codes";
        internal const string CodesUnique = "Unique";

        /// <summary>
        /// A new row's code, drawn again while the page holds a row with it (ISS-211), so a lookup by code finds the one
        /// row: the document writer's, which knows its page before it draws.
        /// </summary>
        internal string NewRowCode(string pageFileName) => NewRowCode(code => PageHoldsRow(pageFileName, code, forNewCode: true));

        /// <summary>
        /// The rule for every new code: drawn again while <paramref name="taken"/> holds it. The raw writer draws once
        /// before it knows its page, to format its row outside the lock, and comes here with the page's bytes in hand
        /// (<see cref="RawPageBuffer.HoldsCode"/>) when they hold that code; the open's recode, with the codes of the page
        /// it rewrites.
        /// </summary>
        internal static string NewRowCode(Func<string, bool> taken)
        {
            string code = ValueHelper.PickCode();
            while (taken(code))
                code = ValueHelper.PickCode();
            return code;
        }

        /// <summary>
        /// Whether the page, as this context holds it, has a row with the code: its cached document, its cached or
        /// loaded raw bytes' row map (without parsing the row or turning the page into a document), or the file. When
        /// <paramref name="forNewCode"/> is true (<see cref="NewRowCode(string)"/>), a raw page this process made isn't
        /// asked (<see cref="RawPageBuffer.CodedHere"/>); for an existence check it is asked through its row map.
        /// </summary>
        internal bool PageHoldsRow(string pageFileName, string rowCode, bool forNewCode = false)
        {
            if (string.IsNullOrEmpty(pageFileName) || string.IsNullOrEmpty(rowCode))
                return false;

            string normalizedName = NormalizeName(pageFileName);
            if (cachedFiles.TryGetValue(normalizedName, out var cachedHit))
            {
                cachedHit.Touch();
                return cachedHit.File.GetRowByCode(rowCode) != null;
            }

            if (string.IsNullOrEmpty(Password) && storageSerializer.Format == StorageFormat.Xml &&
                cachedRawPages.TryGetValue(normalizedName, out var rawHit) && rawHit?.Bytes != null)
            {
                return forNewCode ? rawHit.HoldsCode(rowCode) : rawHit.TryFindRow(rowCode, out _, out _);
            }

            PageLookupKind kind;
            RawPageBuffer rawPage;
            lock (syncLock)
            {
                kind = LocatePageUnlocked(pageFileName, out normalizedName, out XFile file, out rawPage);
                if (kind == PageLookupKind.Document)
                    return file.GetRowByCode(rowCode) != null;
            }

            if (kind == PageLookupKind.Raw)
                return forNewCode ? rawPage.HoldsCode(rowCode) : rawPage.TryFindRow(rowCode, out _, out _);

            return OpenFileOrCreate(normalizedName, typeof(TablePage), openOnly: true)?.GetRowByCode(rowCode) != null;
        }

        /// <summary>
        /// ISS-197: a database without the record (<see cref="CodesAttribute"/>) may have pages that hold two rows with one
        /// code, made by XOD 1.x or by a 2.x that didn't check (ISS-211). At an open that holds the database alone, before
        /// anything reads it, each such page is recoded: the later row keeps the code, as every 2.x lookup by it resolved
        /// it, and each earlier one gets a code no row of its page has. XOD 1.x resolved such a code to the earlier row,
        /// so a relation 1.x wrote to it may have meant that one; which it meant isn't recorded, and the rows read as 2.x
        /// has read them since. Every index file is deleted first (their entries name one code for both rows; rebuilt
        /// from the pages when next needed): one another program holds is left behind a marker, so no context trusts it
        /// (LeaveIndexesBehind, as IndexService.DropIndexFiles does). Each page is then written now, whole. Once every
        /// page every table names was read, and each that needed it written, the record is written. A crash before
        /// leaves no record, and the next open runs this again: a page already written repeats nothing. A page or table
        /// that can't be read, or a database file that can't be written, leaves no record either, and each open reads
        /// the pages again until it can be.
        /// </summary>
        internal void MakeRowCodesUnique(XFile databaseFile)
        {
            XElement databaseRoot = databaseFile?.Root();
            // A context with no hold writes nothing; the next open that has one does this.
            if (NoHoldReason != null || databaseRoot == null || databaseRoot.Attribute(CodesAttribute)?.Value == CodesUnique)
                return;

            bool everyPageRead = true;
            var repeating = new List<string>();
            foreach (string table in TableFileNames())
            {
                XFile tableFile = Unreadable(() => OpenFileOrCreate(table, typeof(Table), openOnly: true));
                if (tableFile?.Root() == null)
                {
                    everyPageRead = false;
                    continue;
                }
                foreach (string page in tableFile.Pages().Select(p => p.Attribute("file")?.Value).Where(f => !string.IsNullOrEmpty(f)))
                {
                    bool? repeats = Unreadable(() => RepeatsACode(page));
                    if (repeats == null)
                        everyPageRead = false;
                    else if (repeats == true)
                        repeating.Add(page);
                }
            }

            try
            {
                // Nothing is written while an index that names a repeated code may be trusted.
                if (repeating.Count > 0 && !DeleteIndexFiles(root))
                    LeaveIndexesBehind();
                foreach (string page in repeating)
                {
                    XFile held = PageForReading(page);
                    var recoded = new XFile(new XDocument(held.Document), typeof(TablePage), held.Path);
                    var rows = recoded.Rows().ToList();
                    var codes = new HashSet<string>(rows.Select(r => r.Attribute("code")?.Value).Where(c => c != null), StringComparer.Ordinal);
                    var kept = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = rows.Count - 1; i >= 0; i--)
                    {
                        string code = rows[i].Attribute("code")?.Value;
                        if (code == null || kept.Add(code))
                            continue;
                        string fresh = NewRowCode(codes.Contains);
                        codes.Add(fresh);
                        rows[i].SetAttributeValue("code", fresh);
                    }
                    SaveNow(recoded);
                }
                if (everyPageRead)
                {
                    var record = new XFile(new XDocument(databaseFile.Document), typeof(Database), databaseFile.Path);
                    record.Root().SetAttributeValue(CodesAttribute, CodesUnique);
                    SaveNow(record);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // A file briefly in use: the pass stops with no record, and the next open runs it again. Each write
                // replaced its file whole, and the indexes it dropped are rebuilt from the pages.
            }
        }

        // A table or page read, or null when it can't be: the database isn't recorded, and the next open tries again. The
        // open goes on as before, and the reads report the damage where they meet it (RequirePage, PageRows).
        private static T Unreadable<T>(Func<T> read)
        {
            try
            {
                return read();
            }
            catch (Exception e) when (e is XodException || e is IOException || e is UnauthorizedAccessException || e is System.Xml.XmlException)
            {
                return default;
            }
        }

        // Whether two rows of the page have one code, or null when the page isn't there. An XML page without a password is
        // read as bytes, by the raw page reader (PageRows); any other as a document.
        private bool? RepeatsACode(string pageFileName)
        {
            string fullPath = Path.Combine(root, Path.GetFileName(pageFileName));
            if (!OnDiskHere(fullPath))
                return null;
            if (string.IsNullOrEmpty(Password) && storageSerializer.Format == StorageFormat.Xml && ReadRawPageBufferFromDisk(fullPath) is RawPageBuffer raw)
                return raw.RepeatsACode();

            XFile page = PageForReading(pageFileName);
            if (page == null)
                return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in page.Rows())
                if (row.Attribute("code")?.Value is string code && !seen.Add(code))
                    return true;
            return false;
        }

        // Deletes every index file of the folder: a derived cache, rebuilt from the pages when next needed. False when one
        // can't be deleted (held by another program); the rest are gone.
        private static bool DeleteIndexFiles(string root)
        {
            bool deleted = true;
            foreach (string index in Directory.GetFiles(root, "*.xidx"))
            {
                try
                {
                    File.Delete(index);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    deleted = false;
                }
            }
            return deleted;
        }
    }
}
