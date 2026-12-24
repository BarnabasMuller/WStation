#nullable disable
using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>A mérések fájlja nem olvasható vagy nem írható (pl. nyitva van Excelben) – a letöltő 3-as kódja.</summary>
    sealed class StoreException : IOException
    {
        public StoreException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// A részletes mérések egyetlen CSV-je kis memóriával (3.1, PLAN-3.0 8.2 és az S3 megjegyzései). A 2.x <c>Table</c>-ét váltja ki, amely
    /// az egész fájlt a memóriában tartotta, és minden mentéskor újraírta.
    /// <list type="bullet">
    /// <item>A fájl idő, azon belül állomás szerint rendezett, soronként egyedi (egy állomásnál ez a 2.x sorrendje, a tartalom bájtra azonos).</item>
    /// <item>Csak későbbi sorok → hozzáfűzés; régebbi vagy módosult sor, új oszlop → folyamszerű újraírás ideiglenes fájlba, egyben cserélve.</item>
    /// <item>Félbeszakadt hozzáfűzés után (csonka sor, nulla bájtok) a fájl vége megnyitáskor az utolsó ép sorig vágódik vissza;
    /// az érintett napok a <see cref="DamagedDays"/>-ben: ezeket újra le kell kérni.</item>
    /// </list>
    /// Csak a munkaterület-zár birtokában használható (ezért kéri a létrehozáskor).
    /// </summary>
    sealed class ObservationStore
    {
        const int ChunkRows = 256;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly string[] Required = { "stationID", "obsTimeLocal", "epoch" };
        static readonly string[] Preferred = { "stationID", "obsTimeLocal", "obsTimeUtc", "epoch", "tz" };
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        static readonly byte[] Bom = { 0xEF, 0xBB, 0xBF };

        readonly string path, dir, dlApp, name;
        readonly char delim;
        readonly Action<string> info, warn;
        readonly CancellationToken ct;
        /// <summary>Szünet két próbálkozás közt, ha a fájl zárolt (olvasás / írás); a tesztek rövidítik.</summary>
        public TimeSpan ReadRetry = TimeSpan.FromSeconds(3), WriteRetry = TimeSpan.FromSeconds(5);

        // ---- a fájl oszlopai és mai állapota
        readonly List<string> cols = new List<string>();
        readonly Dictionary<string, int> colIx = new Dictionary<string, int>(StringComparer.Ordinal);
        int iSt, iLocal, iEpoch;
        int[] headerMap;          // a fájl oszlopa → cols-beli index (-1: névtelen oszlop)
        long bodyStart;           // az első adatsor helye
        char fileDelim;
        DataIndex index;
        DataIndex.Entry entry;    // a fájl leírása; Canonical = hozzá lehet fűzni, a szakaszai kereshetők
        bool empty;               // a fájl megvan, de üres: mentéskor fejlécet kap

        // ---- a még nem mentett változás
        struct Key : IEquatable<Key>, IComparable<Key>
        {
            public long E; public string S;
            public Key(long e, string s) { E = e; S = s; }
            public bool Equals(Key o) { return E == o.E && S == o.S; }
            public override bool Equals(object o) { return o is Key && Equals((Key)o); }
            public override int GetHashCode() { return HashCode.Combine(E, S); }
            public int CompareTo(Key o) { return E != o.E ? E.CompareTo(o.E) : string.CompareOrdinal(S, o.S); }
        }
        readonly Dictionary<Key, string[]> changes = new Dictionary<Key, string[]>();
        readonly Dictionary<int, Dictionary<Key, string[]>> loaded = new Dictionary<int, Dictionary<Key, string[]>>();   // beolvasott szakaszok

        public bool Existed { get; private set; }
        public int Added { get; private set; }
        public int Updated { get; private set; }
        /// <summary>A sorok száma a még nem mentett újakkal együtt.</summary>
        public long Rows { get { return entry.Rows + newKeys; } }
        int newKeys;
        /// <summary>Azok a napok (ÉÉÉÉHHNN), amelyekből megnyitáskor sérült sor esett ki.</summary>
        public readonly SortedSet<string> DamagedDays = new SortedSet<string>(StringComparer.Ordinal);
        /// <summary>Van-e mentenivaló.</summary>
        public bool Dirty { get { return changes.Count > 0 || empty; } }
        /// <summary>Az utolsó mentés módja (teszthez, naplóhoz): „hozzafuzes”, „ujrairas” vagy <c>null</c>.</summary>
        public string LastSave { get; private set; }
        public Guid Generation { get { return entry.Generation; } }

        /// <param name="wsLock">A munkaterület-zár: a tárolónak egyszerre csak egy írója lehet.</param>
        public ObservationStore(WorkspaceLock wsLock, string csvPath, string dlApp, char delim, Action<string> info = null, Action<string> warn = null, CancellationToken ct = default)
        {
            if (wsLock == null) throw new ArgumentNullException(nameof(wsLock));
            path = Path.GetFullPath(csvPath); dir = Path.GetDirectoryName(path); name = Path.GetFileName(path);
            this.dlApp = dlApp; this.delim = delim; this.ct = ct;
            this.info = info ?? (_ => { }); this.warn = warn ?? (_ => { });
        }

        // ------------------------------------------------------------------ megnyitás

        public void Open()
        {
            index = DataIndex.Load(dlApp);
            if (!File.Exists(path))
            {
                StartEmpty();
                info(name + " még nem létezik, létrehozom.");
                return;
            }
            for (int attempt = 1; ; attempt++)
            {
                try { OpenExisting(); return; }
                catch (IOException ex) when (!(ex is StoreException))
                {
                    if (attempt >= 4 || ct.IsCancellationRequested)
                        throw new StoreException("nem tudom beolvasni a(z) " + name + " fájlt (" + ex.Message + "). Ha meg van nyitva más programban, zárd be.", ex);
                    warn(name + " nem olvasható (zárolva?), újrapróbálom...");
                    ct.WaitHandle.WaitOne(ReadRetry);
                }
            }
        }

        void StartEmpty()
        {
            Existed = false; empty = false;
            cols.Clear(); colIx.Clear(); loaded.Clear();
            foreach (var c in Preferred) AddCol(c);
            fileDelim = delim;
            entry = new DataIndex.Entry { Name = name, Canonical = true };
            SetKeyCols();
        }

        void OpenExisting()
        {
            cols.Clear(); colIx.Clear(); loaded.Clear();
            fileDelim = delim;
            Transcode();
            string why;
            using (var fs = OpenRead())
            {
                if (!ReadHeader(fs, out why))
                {
                    if (why == null) { StartEmpty(); empty = true; warn(name + " üres, új fájlként kezelem."); return; }
                }
                else
                {
                    var known = headerClean && fileDelim == delim ? index.Valid(path) : null;
                    if (known != null && known.Canonical) entry = known;
                    else Scan(fs);
                }
            }
            if (why != null) { SetAside(why); return; }
            Existed = true;
            if (!entry.Canonical) Normalize();
            info(name + " megnyitva, " + entry.Rows + " sor.");
        }

        FileStream OpenRead() { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1); }

        // Az Excel „Unicode szöveg” mentése UTF-16: egyszer átírjuk UTF-8-ra (a 2.x is felismerte)
        void Transcode()
        {
            Encoding enc;
            using (var fs = OpenRead())
            {
                int a = fs.ReadByte(), b = fs.ReadByte();
                enc = a == 0xFF && b == 0xFE ? Encoding.Unicode : a == 0xFE && b == 0xFF ? Encoding.BigEndianUnicode : null;
            }
            if (enc == null) return;
            string tmp = path + ".tmp";
            using (var r = new StreamReader(OpenRead(), enc, true))
            using (var w = new StreamWriter(Guard.Create(tmp), new UTF8Encoding(true)))
            {
                var buf = new char[65536]; int n;
                while ((n = r.Read(buf, 0, buf.Length)) > 0) w.Write(buf, 0, n);
            }
            Swap(tmp);
        }

        bool headerClean;   // a fejléc pontosan az, amit mi írnánk
        string[] rawHeader;

        // false + why == null: üres fájl; false + why: nem felismerhető
        bool ReadHeader(FileStream fs, out string why)
        {
            why = null;
            fs.Position = 0;
            var lr = new LineReader(fs, 0);
            byte[] first = null;
            while (lr.Next())
            {
                var l = lr.Line;
                if (lr.Start == 0 && l.StartsWith(Bom)) l = l.Slice(3);
                if (Blank(l)) continue;
                first = l.ToArray();
                bodyStart = lr.End;
                break;
            }
            if (first == null) return false;
            string text = Utf8.GetString(first).TrimStart('\uFEFF');
            fileDelim = DetectDelimiter(text, delim);
            rawHeader = Split(text, fileDelim).Select(h => h.Trim()).ToArray();
            var missing = Required.Where(r => !rawHeader.Contains(r)).ToList();
            if (missing.Count > 0) { why = "hiányzó oszlop(ok): " + string.Join(", ", missing); return false; }
            headerMap = new int[rawHeader.Length];
            for (int i = 0; i < rawHeader.Length; i++) headerMap[i] = rawHeader[i].Length > 0 ? AddCol(rawHeader[i]) : -1;
            SetKeyCols();
            var clean = new MemoryStream(); clean.Write(Bom); clean.Write(HeaderBytes());
            headerClean = false;
            if (clean.Length == bodyStart)
            {
                var b = new byte[bodyStart];
                fs.Position = 0; fs.ReadExactly(b);
                headerClean = b.AsSpan().SequenceEqual(clean.ToArray());
            }
            if (fileDelim != delim)
            {
                warn("a fájl '" + (fileDelim == '\t' ? "tab" : fileDelim.ToString()) + "' elválasztót használ, átírom a beállított '" + delim + "' elválasztóra.");
            }
            return true;
        }

        void SetKeyCols() { iSt = colIx["stationID"]; iLocal = colIx["obsTimeLocal"]; iEpoch = colIx["epoch"]; }

        void SetAside(string why)
        {
            string bak = AsideName();
            try { Guard.Move(path, bak); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new StoreException("a fájl nem felismerhető formátumú (" + why + "), és át sem tudom nevezni (" + ex.Message + "). Zárd be, ha nyitva van.", ex);
            }
            warn("a fájl nem felismerhető formátumú (" + why + "). Félretettem ezen a néven: " + Path.GetFileName(bak) + " és újat kezdek.");
            StartEmpty();
        }
        string AsideName() { return Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + "_hibas_" + Clock.Now.ToString("yyyyMMdd_HHmmss", Inv) + Path.GetExtension(path)); }

        // ------------------------------------------------------------------ végigolvasás

        // Az index nélküli megnyitás: minden sor ellenőrzése, a napok és a szakaszok összegyűjtése. A sorok nem maradnak a memóriában.
        void Scan(FileStream fs)
        {
            var b = new EntryBuilder(name);
            bool ordered = true, regular = headerClean && fileDelim == delim;
            int bad = 0, dup = 0, fixable = 0;
            long goodEnd = bodyStart;     // az utolsó ép sor vége
            bool badOnlyAtEnd = true, sawBad = false;
            bool openEnd = false;         // ép, de sorvég nélküli utolsó sor
            string lastDay = null;
            Key last = default(Key); bool any = false;
            var lr = new LineReader(fs, bodyStart);
            var f = new FieldInfo();
            while (lr.Next())
            {
                var line = lr.Line;
                if (Blank(line)) { regular = false; if (sawBad) badOnlyAtEnd = false; continue; }
                bool ok = ParseKey(line, f);
                if (ok && !lr.Terminated)
                {
                    // sorvég nélküli utolsó sor: ha a mi utolsó írásunk után keletkezett, félbeszakadt hozzáfűzés (az utolsó értéke is
                    // csonka lehet) – különben egy kézzel szerkesztett fájl vége, ami teljes sorként megmarad
                    long ours = index.LastLength(path);
                    ok = f.Count == headerMap.Length && f.LastLength > 0 && !(ours >= 0 && lr.Start >= ours);
                    openEnd = ok;
                }
                if (!ok)
                {
                    bad++; sawBad = true;
                    string d = f.Day > 0 ? f.Day.ToString("00000000", Inv) : lastDay;
                    if (d != null) DamagedDays.Add(d);
                    continue;
                }
                if (sawBad) badOnlyAtEnd = false;
                var k = new Key(f.Epoch, f.Station);
                if (any)
                {
                    int c = last.CompareTo(k);
                    if (c == 0) dup++;
                    if (c >= 0) ordered = false;
                }
                if (f.Count != headerMap.Length) fixable++;
                if (f.Quoted || !lr.CrLf) regular = false;
                b.Add(k.E, k.S, f.Day, lr.Start);
                last = k; any = true;
                goodEnd = lr.End;
                if (f.Day > 0) lastDay = f.Day.ToString("00000000", Inv);
            }
            entry = b.Finish(ordered && regular && fixable == 0 && !openEnd);
            if (bad > 0)
            {
                // a sérült sor(ok) előtti nap is: lehet, hogy a kiesett sorok még ahhoz tartoztak
                if (lastDay != null) DamagedDays.Add(lastDay);
                if (badOnlyAtEnd && !openEnd)
                {
                    using (var w = Guard.OpenWrite(path, FileMode.Open, FileAccess.Write, FileShare.Read)) { w.SetLength(goodEnd); w.Flush(true); }
                    warn(name + ": a fájl vége sérült volt (félbeszakadt írás?), " + bad + " sort levágtam; a hiányzó méréseket újra letöltöm.");
                }
                else
                {
                    entry.Canonical = false;
                    warn(name + ": " + bad + " sor hibás volt a fájlban, kihagyom; az érintett napokat újra letöltöm.");
                    if (bad >= 10 && bad > entry.Rows / 100)
                    {
                        // sok hibás sor (pl. az Excel átírta az oszlopokat): az eredeti fájl másolata megmarad
                        string bak = AsideName() + ".eredeti";   // nem .csv: a Megjelenítő ne töltse be másodszor
                        Guard.Copy(path, bak);
                        warn(name + ": az eredeti fájl másolata: " + Path.GetFileName(bak));
                    }
                }
            }
            if (fixable > 0) warn(name + ": " + fixable + " sor hiányos volt a fájlban (javítva).");
            entry.Stamp(path);
            if (entry.Canonical) { index.Set(entry); index.Save(dir); }
        }

        /// <summary>A mappa egy másik részletes CSV-jének napjai az adott állomásra (a telepítő által átvett régi adat); az indexből, ha a fájl nem változott.</summary>
        public HashSet<string> OtherFileDays(string csvPath, string station)
        {
            var e = index.Valid(csvPath);
            if (e == null)
            {
                e = new DataIndex.Entry { Name = Path.GetFileName(csvPath) };
                e.Stamp(csvPath);
                using (var fs = new FileStream(csvPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                {
                    string head = sr.ReadLine();
                    if (head == null) return new HashSet<string>();
                    char d = DetectDelimiter(head, delim);
                    var h = Split(head.TrimStart('\uFEFF'), d).Select(x => x.Trim()).ToList();
                    int st = h.IndexOf("stationID"), t = h.IndexOf("obsTimeLocal");
                    if (t < 0) return new HashSet<string>();
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        var p = Split(line, d);
                        if (p.Count <= t || p.Count <= st) continue;
                        int day = DayOf(p[t].Trim());
                        if (day > 0) DaySet(e, st < 0 ? "*" : p[st].Trim().ToUpperInvariant()).Add(day);
                    }
                }
                e.Generation = Guid.NewGuid();
                index.Set(e); index.Save(dir);
            }
            return DaysIn(e, station);
        }

        static HashSet<int> DaySet(DataIndex.Entry e, string station)
        {
            HashSet<int> s;
            if (!e.Days.TryGetValue(station, out s)) e.Days[station] = s = new HashSet<int>();
            return s;
        }
        static HashSet<string> DaysIn(DataIndex.Entry e, string station)
        {
            var res = new HashSet<string>();
            HashSet<int> s;
            foreach (var k in new[] { station.ToUpperInvariant(), "*" })
                if (e.Days.TryGetValue(k, out s)) foreach (var d in s) res.Add(d.ToString("00000000", Inv));
            return res;
        }

        /// <summary>A fájlban (és a még nem mentett sorokban) szereplő napok, ÉÉÉÉHHNN.</summary>
        public HashSet<string> DaysPresent(string station)
        {
            var res = DaysIn(entry, station);
            foreach (var c in changes)
                if (c.Key.S == station.ToUpperInvariant()) { int d = DayOf(At(c.Value, iLocal)); if (d > 0) res.Add(d.ToString("00000000", Inv)); }
            return res;
        }

        // ------------------------------------------------------------------ összefésülés

        /// <summary>Egy mérés (oszlopnév → érték). A 2.x szabálya: azonos kulcsnál az új értékek nyernek, a régi sor többi mezője megmarad. Csak memóriában; a <see cref="Save"/> írja ki.</summary>
        public void Merge(List<KeyValuePair<string, string>> rec)
        {
            foreach (var kv in rec) AddCol(kv.Key);
            var row = new string[cols.Count];
            foreach (var kv in rec) row[colIx[kv.Key]] = kv.Value;
            string st = At(row, iSt).Trim().ToUpperInvariant();
            long e;
            if (st.Length == 0 || !long.TryParse(At(row, iEpoch).Trim(), NumberStyles.Integer, Inv, out e)) return;
            var k = new Key(e, st);

            string[] old;
            bool pending = changes.TryGetValue(k, out old);
            if (!pending) old = Find(k);
            if (old == null)
            {
                Added++; newKeys++;
                changes[k] = row;
                return;
            }
            bool same = true;
            foreach (var kv in rec) if (At(old, colIx[kv.Key]) != (kv.Value ?? "")) { same = false; break; }
            if (same) return;
            for (int i = 0; i < old.Length; i++) if (row[i] == null) row[i] = old[i];
            Updated++;
            changes[k] = row;
        }

        static string At(string[] r, int i) { return i < r.Length ? r[i] ?? "" : ""; }

        // a kulcs mentett sora, vagy null
        string[] Find(Key k)
        {
            if (!Existed || entry.Rows == 0) return null;
            int lo = 0, hi = entry.Chunks.Count - 1, at = -1;
            while (lo <= hi) { int m = (lo + hi) / 2; if (entry.Chunks[m].Epoch <= k.E) { at = m; lo = m + 1; } else hi = m - 1; }
            if (at < 0 || k.E > entry.LastEpoch) return null;
            string[] r;
            return Chunk(at).TryGetValue(k, out r) ? r : null;
        }

        Dictionary<Key, string[]> Chunk(int i)
        {
            Dictionary<Key, string[]> d;
            if (loaded.TryGetValue(i, out d)) return d;
            CheckUnchanged();
            if (loaded.TryGetValue(i, out d)) return d;
            d = new Dictionary<Key, string[]>();
            long from = entry.Chunks[i].Offset, to = i + 1 < entry.Chunks.Count ? entry.Chunks[i + 1].Offset : entry.Length;
            using (var fs = OpenRead())
            {
                var lr = new LineReader(fs, from, to);
                var f = new FieldInfo();
                while (lr.Next()) if (ParseKey(lr.Line, f)) d[new Key(f.Epoch, f.Station)] = ParseRow(lr.Line);
            }
            loaded[i] = d;
            return d;
        }

        // A fájlt közben más is módosíthatta (Excel): ilyenkor a szakaszok helye nem igaz.
        void CheckUnchanged()
        {
            if (new FileInfo(path).Length == entry.Length) return;
            throw new StoreException("a(z) " + name + " fájl letöltés közben megváltozott (más program írta?). A következő letöltés pótolja a hiányzó adatot.", null);
        }

        /// <summary>A legutóbbi mérések (a még nem mentettekkel) idő szerint, oszlopnév → érték – a riasztásokhoz.</summary>
        public List<Dictionary<string, string>> RowsSince(string station, long epoch)
        {
            string st = station.ToUpperInvariant();
            var all = new SortedDictionary<Key, string[]>();
            if (Existed && entry.Rows > 0 && entry.LastEpoch >= epoch)
            {
                for (int i = entry.Chunks.Count - 1; i >= 0; i--)
                {
                    foreach (var r in Chunk(i)) if (r.Key.S == st && r.Key.E >= epoch) all[r.Key] = r.Value;
                    if (entry.Chunks[i].Epoch < epoch) break;
                }
            }
            foreach (var c in changes) if (c.Key.S == st && c.Key.E >= epoch) all[c.Key] = c.Value;
            return all.Values.Select(r =>
            {
                var d = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < cols.Count; i++) d[cols[i]] = At(r, i);
                return d;
            }).ToList();
        }

        // ------------------------------------------------------------------ mentés

        /// <summary>A változások kiírása; ha nincs, semmit nem ír. Siker után az adat a lemezen van (az állapotfájl csak ezután mentődhet).</summary>
        public void Save()
        {
            LastSave = null;
            if (!Dirty) { loaded.Clear(); return; }
            bool newCols = Existed && (cols.Count != rawHeader.Length || !headerClean);
            if (Existed && !newCols && changes.Count > 0 && changes.Keys.Min().CompareTo(new Key(entry.LastEpoch, entry.LastStation)) > 0)
                Retry(Append);
            else
                Retry(() => Rewrite(changes));
            changes.Clear(); loaded.Clear(); newKeys = 0;
            index.Set(entry); index.Save(dir);
        }

        // szabálytalan fájl (rendezetlen, ismétlődő vagy hibás sorok, más elválasztó, más sorvég …): megnyitáskor a saját alakjára hozzuk
        void Normalize()
        {
            var none = new Dictionary<Key, string[]>();
            Retry(() => Rewrite(none));
            loaded.Clear();
            index.Set(entry); index.Save(dir);
        }

        void Retry(Action write)
        {
            Exception last = null;
            for (int attempt = 1; attempt <= 6; attempt++)
            {
                try { write(); return; }
                catch (StoreException) { throw; }
                catch (DirectoryNotFoundException) { throw; }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { last = ex; }
                if (ct.IsCancellationRequested) break;
                if (attempt == 1) warn(name + " nem írható (meg van nyitva Excelben?). Zárd be, 30 másodpercig újrapróbálom...");
                ct.WaitHandle.WaitOne(WriteRetry);
            }
            throw new StoreException("nem sikerült menteni: " + name + " (" + last.Message + ")", last);
        }

        void Append()
        {
            CheckUnchanged();
            bool foreign = !entry.Matches(path);   // azonos hosszú, de más idejű fájl: valaki átírhatott benne egy értéket
            var b = EntryBuilder.Continue(entry);
            var ms = new MemoryStream();
            foreach (var k in changes.Keys.OrderBy(x => x))
            {
                b.Add(k.E, k.S, DayOf(At(changes[k], iLocal)), entry.Length + ms.Length);
                WriteRow(ms, changes[k]);
            }
            using (var fs = Guard.OpenWrite(path, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                long start = fs.Length;
                if (start != entry.Length) CheckUnchanged();
                fs.Position = start;
                try { ms.WriteTo(fs); fs.Flush(true); }
                catch (IOException)
                {
                    try { fs.SetLength(start); fs.Flush(true); } catch (IOException) { }   // pl. betelt lemez: vissza az eredeti hosszra; ha ez sem megy, a megnyitás javítja
                    throw;
                }
            }
            entry = b.Finish(true);
            if (foreign) entry.Generation = Guid.NewGuid();   // különben a nemzedék marad
            entry.Stamp(path);
            LastSave = "hozzafuzes";
        }

        void Rewrite(Dictionary<Key, string[]> ch)
        {
            if (Existed) CheckUnchanged();
            string tmp = path + ".tmp";
            var b = new EntryBuilder(name);
            var keys = ch.Keys.OrderBy(x => x).ToList();
            int next = 0;
            using (var src = Existed ? OpenRead() : null)
            using (var dst = new BufferedStream(Guard.Create(tmp), 1 << 20))
            {
                dst.Write(Bom); dst.Write(HeaderBytes());
                Action<Key, string[]> put = (k, r) => { b.Add(k.E, k.S, DayOf(At(r, iLocal)), dst.Position); WriteRow(dst, r); };
                bool sameShape = Existed && headerClean && fileDelim == delim && cols.Count == rawHeader.Length;
                if (Existed && entry.Canonical && sameShape)
                {
                    // rendezett, szabályos fájl: az érintetlen szakaszok bájtra másolódnak, értelmezés nélkül
                    var f = new FieldInfo();
                    for (int i = 0; i < entry.Chunks.Count; i++)
                    {
                        bool lastChunk = i + 1 == entry.Chunks.Count;
                        while (next < keys.Count && keys[next].E < entry.Chunks[i].Epoch) { put(keys[next], ch[keys[next]]); next++; }
                        long from = entry.Chunks[i].Offset, end = lastChunk ? entry.Length : entry.Chunks[i + 1].Offset;
                        bool touched = next < keys.Count && (lastChunk ? keys[next].E <= entry.LastEpoch : keys[next].E < entry.Chunks[i + 1].Epoch);
                        if (!touched)
                        {
                            b.AddChunk(entry.Chunks[i], dst.Position, lastChunk ? entry : null);
                            Copy(src, from, end, dst);
                            continue;
                        }
                        var lr = new LineReader(src, from, end);
                        while (lr.Next())
                        {
                            if (!ParseKey(lr.Line, f)) throw new StoreException("a(z) " + name + " fájl váratlanul megváltozott.", null);
                            var k = new Key(f.Epoch, f.Station);
                            while (next < keys.Count && keys[next].CompareTo(k) < 0) { put(keys[next], ch[keys[next]]); next++; }
                            if (next < keys.Count && keys[next].Equals(k)) { put(k, ch[k]); next++; continue; }
                            b.Add(k.E, k.S, f.Day, dst.Position);
                            dst.Write(lr.Line); dst.Write(CrLfBytes);
                        }
                    }
                    b.AddDays(entry);
                    while (next < keys.Count) { put(keys[next], ch[keys[next]]); next++; }
                }
                else
                {
                    // bármilyen fájl: a memóriában csak a sorok kulcsa és helye van; a sorok a helyükről, sorban íródnak ki
                    var at = Existed ? Locate(src) : new List<Loc>();
                    var stations = locStations;
                    int j = 0;
                    var reader = Existed ? new RowAt(src) : null;
                    while (j < at.Count || next < keys.Count)
                    {
                        if (j < at.Count)
                        {
                            var k = new Key(at[j].E, stations[at[j].S]);
                            int c = next < keys.Count ? keys[next].CompareTo(k) : 1;
                            if (c > 0) { put(k, ParseRow(reader.Read(at[j].Pos, at[j].Len))); j++; continue; }
                            if (c == 0) j++;
                        }
                        put(keys[next], ch[keys[next]]); next++;
                    }
                }
                dst.Flush();
            }
            Swap(tmp);
            Existed = true; empty = false; fileDelim = delim; headerClean = true;
            rawHeader = cols.ToArray();
            headerMap = Enumerable.Range(0, cols.Count).ToArray();
            bodyStart = Bom.Length + HeaderBytes().Length;
            entry = b.Finish(true);
            entry.Generation = Guid.NewGuid();   // a fájl eleje is változhatott
            entry.Stamp(path);
            LastSave = "ujrairas";
        }

        static void Copy(FileStream src, long from, long end, Stream dst)
        {
            var buf = new byte[1 << 16];
            src.Position = from;
            while (from < end)
            {
                int n = src.Read(buf, 0, (int)Math.Min(buf.Length, end - from));
                if (n <= 0) throw new IOException("a fájl rövidebb lett olvasás közben");
                dst.Write(buf, 0, n); from += n;
            }
        }

        void Swap(string tmp) { Guard.ReplaceOnce(tmp, path); }

        struct Loc { public long E, Pos; public int Len; public int S; public int Order; }
        List<string> locStations = new List<string>();

        // a sorok helye kulcs szerint rendezve, ismétlődésnél a későbbi sor marad (mint a 2.x-ben)
        List<Loc> Locate(FileStream src)
        {
            var list = new List<Loc>();
            locStations = new List<string>();
            var ix = new Dictionary<string, int>(StringComparer.Ordinal);
            var lr = new LineReader(src, bodyStart);
            var f = new FieldInfo();
            while (lr.Next())
            {
                if (Blank(lr.Line) || !ParseKey(lr.Line, f)) continue;
                if (!lr.Terminated && (f.Count != headerMap.Length || f.LastLength == 0)) continue;
                int s;
                if (!ix.TryGetValue(f.Station, out s)) { ix[f.Station] = s = locStations.Count; locStations.Add(f.Station); }
                list.Add(new Loc { E = f.Epoch, S = s, Pos = lr.Start, Len = lr.Line.Length, Order = list.Count });
            }
            var st = locStations;
            Comparison<Loc> byKey = (a, c) => a.E != c.E ? a.E.CompareTo(c.E) : string.CompareOrdinal(st[a.S], st[c.S]);
            bool sorted = true;
            for (int i = 1; i < list.Count && sorted; i++) if (byKey(list[i - 1], list[i]) >= 0) sorted = false;
            if (sorted) return list;
            list.Sort((a, c) => { int r = byKey(a, c); return r != 0 ? r : a.Order.CompareTo(c.Order); });
            int n = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (n > 0 && byKey(list[n - 1], list[i]) == 0) list[n - 1] = list[i];
                else list[n++] = list[i];
            }
            list.RemoveRange(n, list.Count - n);
            return list;
        }

        sealed class RowAt
        {
            readonly FileStream fs; byte[] buf = new byte[1 << 16]; long at = -1; int len;
            public RowAt(FileStream f) { fs = f; }
            public ReadOnlySpan<byte> Read(long pos, int n)
            {
                if (at < 0 || pos < at || pos + n > at + len)
                {
                    if (n > buf.Length) buf = new byte[n];
                    fs.Position = pos; at = pos;
                    len = fs.ReadAtLeast(buf, n);
                }
                return new ReadOnlySpan<byte>(buf, (int)(pos - at), n);
            }
        }

        // ------------------------------------------------------------------ sorok

        static readonly byte[] CrLfBytes = { 13, 10 };

        int AddCol(string c)
        {
            int i;
            if (colIx.TryGetValue(c, out i)) return i;
            colIx[c] = cols.Count; cols.Add(c);
            return cols.Count - 1;
        }

        byte[] HeaderBytes() { return Utf8.GetBytes(string.Join(delim.ToString(), cols.Select(c => Esc(c, delim))) + "\r\n"); }

        void WriteRow(Stream s, string[] r)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < cols.Count; i++) { if (i > 0) sb.Append(delim); sb.Append(Esc(At(r, i), delim)); }
            s.Write(Utf8.GetBytes(sb.Append("\r\n").ToString()));
        }

        string[] ParseRow(ReadOnlySpan<byte> line)
        {
            var f = Split(Utf8.GetString(line), fileDelim);
            var r = new string[cols.Count];
            for (int i = 0; i < f.Count && i < headerMap.Length; i++) if (headerMap[i] >= 0) r[headerMap[i]] = f[i];
            return r;
        }

        sealed class FieldInfo { public long Epoch; public string Station; public int Day, Count, LastLength; public bool Quoted; public readonly Dictionary<ulong, string> Names = new Dictionary<ulong, string>(); }

        // A sor kulcsa és napja; false, ha a sor nem értelmezhető (nulla bájt, hibás időbélyeg, hiányzó állomás, páratlan idézőjel).
        bool ParseKey(ReadOnlySpan<byte> l, FieldInfo f)
        {
            f.Day = 0; f.Count = 0; f.LastLength = 0; f.Quoted = false;
            if (l.IndexOf((byte)0) >= 0) return false;
            if (l.IndexOf((byte)'"') >= 0)
            {
                f.Quoted = true;
                int q = 0; foreach (var c in l) if (c == '"') q++;
                if (q % 2 != 0) return false;
                var p = Split(Utf8.GetString(l), fileDelim);
                f.Count = p.Count; f.LastLength = p[p.Count - 1].Length;
                string e = null, s = null, d = null;
                for (int i = 0; i < p.Count && i < headerMap.Length; i++)
                { if (headerMap[i] == iEpoch) e = p[i]; if (headerMap[i] == iSt) s = p[i]; if (headerMap[i] == iLocal) d = p[i]; }
                f.Day = DayOf(d);
                f.Station = (s ?? "").Trim().ToUpperInvariant();
                return f.Station.Length > 0 && long.TryParse((e ?? "").Trim(), NumberStyles.Integer, Inv, out f.Epoch);
            }
            bool okE = false; f.Station = "";
            byte sep = (byte)fileDelim;
            int col = 0;
            while (true)
            {
                int n = l.IndexOf(sep);
                var v = n < 0 ? l : l.Slice(0, n);
                if (col < headerMap.Length)
                {
                    int c = headerMap[col];
                    if (c == iEpoch)
                    {
                        var t = v.Trim((byte)' ');
                        int used;
                        okE = Utf8Parser.TryParse(t, out f.Epoch, out used) && used == t.Length && used > 0;
                    }
                    else if (c == iSt) f.Station = StationName(v, f);
                    else if (c == iLocal) f.Day = DayOf(v);
                }
                col++;
                if (n < 0) { f.LastLength = v.Length; break; }
                l = l.Slice(n + 1);
            }
            f.Count = col;
            return okE && f.Station.Length > 0;
        }

        // ugyanaz a pár állomásnév ismétlődik minden sorban: nem hozunk létre soronként szöveget
        static string StationName(ReadOnlySpan<byte> v, FieldInfo f)
        {
            if (v.Length > 8) return Upper(v, f);
            ulong h = (ulong)v.Length;
            foreach (var b in v) h = h << 7 ^ b;   // legfeljebb 8 bájt: csak gyorstár-kulcs, lent ellenőrizve
            string s;
            if (f.Names.TryGetValue(h, out s) && Same(s, v)) return s;
            return f.Names[h] = Utf8.GetString(v).Trim().ToUpperInvariant();
        }
        static string Upper(ReadOnlySpan<byte> v, FieldInfo f)
        {
            ulong h = 14695981039346656037;
            foreach (var b in v) { h ^= b; h *= 1099511628211; }
            string s;
            if (f.Names.TryGetValue(h, out s) && Same(s, v)) return s;
            return f.Names[h] = Utf8.GetString(v).Trim().ToUpperInvariant();
        }
        static bool Same(string s, ReadOnlySpan<byte> v)
        {
            if (s.Length != v.Length) return false;
            for (int i = 0; i < s.Length; i++) if (s[i] != v[i]) return false;
            return true;
        }

        // „2026-09-01 12:00:00” → 20260901; 0, ha nem ilyen
        static int DayOf(string s) { return s == null || s.Length < 10 ? 0 : DayOf(Utf8.GetBytes(s, 0, 10)); }
        static int DayOf(ReadOnlySpan<byte> v)
        {
            if (v.Length < 10 || v[4] != '-' || v[7] != '-') return 0;
            int r = 0;
            for (int i = 0; i < 10; i++)
            {
                if (i == 4 || i == 7) continue;
                int d = v[i] - '0';
                if (d < 0 || d > 9) return 0;
                r = r * 10 + d;
            }
            return r;
        }

        bool Blank(ReadOnlySpan<byte> l)
        {
            foreach (var c in l) if (c != ' ' && c != '\t' && c != (byte)fileDelim) return false;
            return true;
        }

        static List<string> Split(string line, char d)
        {
            var res = new List<string>();
            if (line.IndexOf('"') < 0) { res.AddRange(line.Split(d)); return res; }
            var f = new StringBuilder(); bool q = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (q) { if (c != '"') f.Append(c); else if (i + 1 < line.Length && line[i + 1] == '"') { f.Append('"'); i++; } else q = false; }
                else if (c == '"') q = true;
                else if (c == d) { res.Add(f.ToString()); f.Clear(); }
                else f.Append(c);
            }
            res.Add(f.ToString());
            return res;
        }

        static string Esc(string s, char d)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOfAny(new[] { d, '"', '\n', '\r' }) < 0) return s;
            return "\"" + s.Replace("\r", " ").Replace("\n", " ").Replace("\"", "\"\"") + "\"";   // sortörés nem lehet: egy mérés egy sor
        }

        static char DetectDelimiter(string header, char preferred)
        {
            char best = preferred; int n = 0;
            foreach (char c in new[] { preferred, ';', ',', '\t' }) { int k = header.Count(x => x == c); if (k > n) { best = c; n = k; } }
            return best;
        }

        /// <summary>Sorok bájtonként, a helyükkel; a memóriában egyszerre csak egy puffer van.</summary>
        internal sealed class LineReader
        {
            const int MaxLine = 1 << 20;   // ennél hosszabb „sor” csak sérült fájlban van
            readonly Stream fs; readonly long end;
            byte[] buf = new byte[1 << 16];
            int pos, len; long bufAt; int s, e;
            public long Start { get { return bufAt + s; } }
            /// <summary>A sorvég utáni hely.</summary>
            public long End { get; private set; }
            public bool Terminated, CrLf;
            public ReadOnlySpan<byte> Line { get { return new ReadOnlySpan<byte>(buf, s, e - s); } }

            public LineReader(Stream f, long from, long to = long.MaxValue) { fs = f; bufAt = from; end = to; f.Position = from; }

            public bool Next()
            {
                int scan = pos;
                while (true)
                {
                    int nl = Array.IndexOf(buf, (byte)10, scan, len - scan);
                    if (nl >= 0)
                    {
                        Terminated = true; Set(nl, nl + 1);
                        return true;
                    }
                    if (len - pos > MaxLine)
                    {
                        // értelmetlenül hosszú darab (pl. nulla bájtok): külön, hibás „sorként” adjuk vissza
                        Terminated = false; Set(len, len);
                        return true;
                    }
                    scan = len;
                    if (pos > 0) { Buffer.BlockCopy(buf, pos, buf, 0, len - pos); bufAt += pos; len -= pos; scan -= pos; pos = 0; }
                    if (len == buf.Length) Array.Resize(ref buf, buf.Length * 2);
                    long left = end - (bufAt + len);
                    int n = left <= 0 ? 0 : fs.Read(buf, len, (int)Math.Min(left, buf.Length - len));
                    if (n > 0) { len += n; continue; }
                    if (pos == len) return false;
                    Terminated = false; Set(len, len);
                    return true;
                }
            }
            void Set(int lineEnd, int next)
            {
                s = pos; e = lineEnd; CrLf = e > s && buf[e - 1] == 13;   // sorvég nélkül is: a CRLF fele már kiíródhatott
                if (CrLf) e--;
                pos = next; End = bufAt + next;
            }
        }

        /// <summary>A fájl leírásának összerakása írás / olvasás közben.</summary>
        sealed class EntryBuilder
        {
            readonly DataIndex.Entry e;
            string lastSt; HashSet<int> days; bool closed;
            public EntryBuilder(string name) { e = new DataIndex.Entry { Name = name, Generation = Guid.NewGuid(), LastEpoch = long.MinValue }; }
            EntryBuilder(DataIndex.Entry x) { e = x; }
            public static EntryBuilder Continue(DataIndex.Entry o)
            {
                var n = new DataIndex.Entry { Name = o.Name, Generation = o.Generation, Rows = o.Rows, LastEpoch = o.LastEpoch, LastStation = o.LastStation, Chunks = new List<DataIndex.Chunk>(o.Chunks) };
                foreach (var d in o.Days) n.Days[d.Key] = new HashSet<int>(d.Value);
                return new EntryBuilder(n);
            }
            public void Add(long epoch, string st, int day, long offset)
            {
                int c = e.Chunks.Count - 1;
                // egy időpont sorai (több állomás) mindig egy szakaszban vannak
                if (c < 0 || closed || e.Chunks[c].Count >= ChunkRows && epoch != e.LastEpoch) e.Chunks.Add(new DataIndex.Chunk { Epoch = epoch, Offset = offset, Count = 1 });
                else { var x = e.Chunks[c]; x.Count++; e.Chunks[c] = x; }
                closed = false;
                if (!ReferenceEquals(st, lastSt)) { days = DaySet(e, st); lastSt = st; }
                if (day > 0) days.Add(day);
                e.Rows++; e.LastEpoch = epoch; e.LastStation = st;
            }
            // egy érintetlen szakasz átvétele az új helyén; last: a régi leírás, ha ez a fájl utolsó szakasza
            public void AddChunk(DataIndex.Chunk c, long offset, DataIndex.Entry last)
            {
                c.Offset = offset; e.Chunks.Add(c); e.Rows += c.Count;
                closed = true;
                if (last != null) { e.LastEpoch = last.LastEpoch; e.LastStation = last.LastStation; }
            }
            public void AddDays(DataIndex.Entry old)
            {
                foreach (var d in old.Days) DaySet(e, d.Key).UnionWith(d.Value);
            }
            public DataIndex.Entry Finish(bool canonical)
            {
                e.Canonical = canonical;
                if (!canonical) e.Chunks.Clear();
                return e;
            }
        }
    }
}
