#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>A nyilvántartás egy munkaterülete (kifelé: csak olvasható pillanatkép).</summary>
    sealed class WorkspaceInfo
    {
        public string Id { get; internal set; }
        public string Name { get; internal set; }
        /// <summary>A munkaterület mappája (abszolút útvonal) – a nyilvántartásból feloldva, soha nem az azonosítóból képezve.</summary>
        public string Folder { get; internal set; }
        /// <summary>Az alap munkaterület: maga az otthonmappa.</summary>
        public bool IsBase { get; internal set; }
        /// <summary>Csatolt, az otthonmappán kívüli munkaterület.</summary>
        public bool Attached { get; internal set; }
    }

    /// <summary>Egy belépett (használatban lévő) munkaterület: amíg el nem dobják, a munkaterület nem üríthető ki.</summary>
    sealed class WorkspaceLease : IDisposable
    {
        readonly Action release;
        readonly IDisposable scope;
        bool done;
        internal WorkspaceLease(WorkspaceContext ws, IDisposable scope, Action release)
        {
            Workspace = ws; this.scope = scope; this.release = release;
        }
        public WorkspaceContext Workspace { get; private set; }
        public void Dispose()
        {
            if (done) return;
            done = true;
            scope.Dispose();   // előbb a környezet áll vissza, aztán szabadul fel a munkaterület
            release();
        }
    }

    /// <summary>
    /// A munkaterületek nyilvántartása (PLAN-3.0 6.3–6.4): <c>rendszer\munkateruletek.json</c> (<c>[{id, nev, mappa, alap}]</c>), létrehozás,
    /// átnevezés, „törlés” (átnevezéssel), lusta betöltés és kiürítés tétlenség után. Példányonként egy otthonmappa; a folyamatszintű
    /// állapot nincs statikusan tárolva (a gazda tartja a példányt).
    /// A <c>mappa</c> mező: az alapnál <c>.</c>; a többinél az otthonmappához viszonyított <c>munkateruletek/&lt;id&gt;</c> (a mappa áthelyezhető);
    /// csatolt munkaterületnél abszolút útvonal. Az azonosítóból útvonal sehol nem képződik: a mappát mindig a nyilvántartás adja.
    /// </summary>
    sealed class WorkspaceRegistry
    {
        public const string BaseId = "alap";
        public const string SystemDirName = "rendszer";
        public const string WorkspacesDirName = "munkateruletek";
        public const string FileName = "munkateruletek.json";
        public const string DeletedPrefix = "törölt_";

        /// <summary>A felület hibáinak naplója és óránkénti korlátja (4.3) – folyamatonként egy, mint a nyilvántartás.</summary>
        public readonly ClientErrorLog ClientErrors = new ClientErrorLog();
        /// <summary>A kimenő értesítések (5.5) – a szerver állítja be; null: nincs (asztali program).</summary>
        public NotifyTargets Notify;
        /// <summary>Ennyi tétlenség után ürül ki egy munkaterület a memóriából (PLAN-3.0 6.4).</summary>
        public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(30);

        internal const int MaxNameLength = 60;
        const string IdChars = "abcdefghijklmnopqrstuvwxyz0123456789";

        sealed class Entry
        {
            public string Id, Name, Mappa, Folder;
            public bool IsBase, Attached;
            public Dictionary<string, object> Raw;   // ismeretlen mezők megőrzése (a későbbi csomagok bővíthetik a sort)
        }

        sealed class Slot
        {
            public WorkspaceContext Ws;
            public int Leases;
            public DateTime LastUsedUtc;
        }

        readonly object gate = new object();
        readonly string home, systemDir, filePath, workspacesDir;
        readonly bool allowAttach;
        readonly Action<WorkspaceContext> loader;
        List<Entry> entries = new List<Entry>();
        readonly Dictionary<string, Slot> slots = new Dictionary<string, Slot>(StringComparer.Ordinal);
        readonly HashSet<string> keep = new HashSet<string>(StringComparer.Ordinal);
        string viewed;   // a felületen épp látott munkaterület (SetViewed); nem jelölés: a törlést nem akadályozza

        /// <param name="home">Az otthonmappa (az alap munkaterület). Írhatónak kell lennie a <see cref="Guard"/> szerint.</param>
        /// <param name="allowAttach">Csatolt (otthonmappán kívüli) munkaterület engedélyezett-e (asztali mód igen, szerver nem).</param>
        /// <param name="loader">A munkaterület első betöltése; alapból: mappák létrehozása és háttérbetöltés. Tesztben cserélhető.</param>
        public WorkspaceRegistry(string home, bool allowAttach = true, Action<WorkspaceContext> loader = null)
        {
            if (string.IsNullOrWhiteSpace(home)) throw new ArgumentException("Az otthonmappa üres.", nameof(home));
            this.home = WorkspaceGuard.Norm(Path.GetFullPath(home));
            if (!Directory.Exists(this.home)) throw new DirectoryNotFoundException("Az otthonmappa nem létezik: " + this.home);
            this.allowAttach = allowAttach;
            this.loader = loader ?? DefaultLoad;
            systemDir = Path.Combine(this.home, SystemDirName);
            workspacesDir = Path.Combine(this.home, WorkspacesDirName);
            filePath = Path.Combine(systemDir, FileName);
            WorkspaceGuard.Install();
            lock (gate) LoadFile();
        }

        public string Home { get { return home; } }
        public string FilePath { get { return filePath; } }

        /// <summary>Ha a nyilvántartás induláskor sérültnek bizonyult: a teendőt is mondó üzenet (egyébként <c>null</c>).</summary>
        public string Notice { get; private set; }
        /// <summary>A sérült nyilvántartás félretett példánya (egyébként <c>null</c>).</summary>
        public string CorruptCopy { get; private set; }

        /// <summary>Az azonosító elfogadott alakja: <c>[a-z0-9]{1,16}</c> (PLAN-3.0 6.5).</summary>
        public static bool IsValidId(string id)
        {
            if (id == null || id.Length < 1 || id.Length > 16) return false;
            foreach (char c in id) if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))) return false;
            return true;
        }

        static void DefaultLoad(WorkspaceContext ws)
        {
            using (Ctx.Enter(ws))
            {
                ws.L.Ensure();
                AppState.RefreshAsync(false);
            }
        }

        // ================================================================== lista, keresés

        public IReadOnlyList<WorkspaceInfo> List()
        {
            lock (gate) return entries.Select(Info).ToList();
        }

        /// <summary>A munkaterület az azonosítója alapján; érvénytelen vagy ismeretlen azonosítóra <c>null</c>.</summary>
        public WorkspaceInfo Find(string id)
        {
            if (!IsValidId(id)) return null;
            lock (gate) { var e = entries.FirstOrDefault(x => x.Id == id); return e == null ? null : Info(e); }
        }

        static WorkspaceInfo Info(Entry e)
        {
            return new WorkspaceInfo { Id = e.Id, Name = e.Name, Folder = e.Folder, IsBase = e.IsBase, Attached = e.Attached };
        }

        // ================================================================== létrehozás, átnevezés, törlés

        /// <summary>Új munkaterület: <c>munkateruletek\&lt;id&gt;\</c>, 8 karakteres véletlen azonosítóval.</summary>
        /// <param name="name">A neve (egyedi, legfeljebb 60 karakter).</param>
        /// <param name="prepare">A kezdő fájlok megírása (2.3: kulcs, állomás, felületi beállítások) – az új munkaterületbe belépve fut, MIELŐTT a
        /// munkaterület a nyilvántartásba kerül; ha kivételt dob, nem jön létre félkész munkaterület.</param>
        public WorkspaceInfo Create(string name, Action<WorkspaceContext> prepare = null)
        {
            name = CleanName(name);
            lock (gate)
            {
                CheckNameFree(name, null);
                string id = null, folder = null;
                for (int i = 0; i < 100 && id == null; i++)
                {
                    string cand = RandomId();
                    string f = Path.Combine(workspacesDir, cand);
                    if (cand == BaseId || entries.Any(x => x.Id == cand) || Directory.Exists(f) || File.Exists(f)) continue;
                    id = cand; folder = f;
                }
                if (id == null) throw new InvalidOperationException("Nem sikerült szabad azonosítót képezni, próbáld újra.");
                using (WorkspaceGuard.SystemScope())
                {
                    var l = Layout.For(folder);
                    l.Ensure();
                    Guard.CreateDirectory(l.DlApp);
                }
                var e = new Entry { Id = id, Name = name, Mappa = WorkspacesDirName + "/" + id, Folder = folder, Raw = new Dictionary<string, object>() };
                if (prepare != null)
                {
                    var fresh = NewContext(e);
                    using (Ctx.Enter(fresh)) prepare(fresh);
                }
                try { Mutate(() => entries.Add(e)); }
                catch { entries.Remove(e); throw; }   // a kiírás nem sikerült: a memória is a lemezt mutassa (a létrehozott üres mappa megmarad, a rajta lévő azonosító többé nem kerül elő)
                return Info(e);
            }
        }

        /// <summary>Munkaterület csatolása másik mappából (csak asztali módban): a mappát nem módosítja, csak a nyilvántartásba veszi.</summary>
        public WorkspaceInfo Attach(string name, string folder)
        {
            if (!allowAttach) throw new InvalidOperationException("Ebben az üzemmódban csak az otthonmappán belüli munkaterület engedélyezett.");
            name = CleanName(name);
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathRooted(folder)) throw new ArgumentException("A csatolandó mappa abszolút útvonal legyen.", nameof(folder));
            string full = WorkspaceGuard.Norm(Path.GetFullPath(folder));
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException("A csatolandó mappa nem létezik: " + full);
            lock (gate)
            {
                CheckNameFree(name, null);
                var e = new Entry { Id = null, Name = name, Mappa = full, Folder = full, Attached = true, Raw = new Dictionary<string, object>() };
                string err = OverlapError(entries.Concat(new[] { e }).ToList());
                if (err != null) throw new InvalidOperationException(err);
                string id = null;
                for (int i = 0; i < 100 && id == null; i++)
                {
                    string cand = RandomId();
                    if (cand != BaseId && !entries.Any(x => x.Id == cand)) id = cand;
                }
                if (id == null) throw new InvalidOperationException("Nem sikerült szabad azonosítót képezni, próbáld újra.");
                e.Id = id;
                Guard.AddRoot(full);
                try { Mutate(() => entries.Add(e)); }
                catch { entries.Remove(e); throw; }   // a kiírás nem sikerült: a memória is a lemezt mutassa
                return Info(e);
            }
        }

        public void Rename(string id, string name)
        {
            name = CleanName(name);
            lock (gate)
            {
                var e = Get(id);
                CheckNameFree(name, e);
                string old = e.Name;
                try { Mutate(() => e.Name = name); }
                catch { e.Name = old; throw; }
            }
        }

        /// <summary>
        /// „Törlés”: a munkaterület kikerül a nyilvántartásból, a mappa pedig <c>törölt_&lt;dátum&gt;_&lt;id&gt;</c> névre kerül (nem törlődik semmi,
        /// kézzel visszahozható). Az alap munkaterület nem törölhető. Csatolt (idegen) mappát NEM nevez át: csak a nyilvántartásból veszi ki.
        /// Visszaadja az új mappanevet (útvonalat), csatolt munkaterületnél <c>null</c>-t.
        /// </summary>
        public string Remove(string id)
        {
            lock (gate)
            {
                var e = Get(id);
                if (e.IsBase) throw new InvalidOperationException("Az alap munkaterület nem törölhető.");
                if (keep.Contains(e.Id)) throw new InvalidOperationException("A munkaterülethez ütemezett feladat tartozik; előbb azt kell megszüntetni.");
                Slot s;
                if (jobs.ContainsKey(e.Id) || (slots.TryGetValue(e.Id, out s) && !CanEvict(e.Id, s, false)))
                    throw new InvalidOperationException("A munkaterület használatban van (betöltés, letöltés vagy kérés fut); próbáld újra, ha végzett.");

                string moved = null;
                if (!e.Attached && Directory.Exists(e.Folder))
                {
                    moved = DeletedFolder(e.Id);
                    using (WorkspaceGuard.SystemScope())
                        Directory.Move(Guard.P(e.Folder), Guard.P(moved));   // ha nem sikerül (pl. zárolt fájl), a nyilvántartás még változatlan
                }
                var before = entries;
                try { Mutate(() => entries = entries.Where(x => x != e).ToList()); }
                catch
                {
                    entries = before;
                    if (moved != null)
                        using (WorkspaceGuard.SystemScope())
                            try { Directory.Move(Guard.P(moved), Guard.P(e.Folder)); } catch (IOException) { /* a visszaállítás sem sikerült: a mappa a törölt_ néven megvan, a nyilvántartás változatlan */ }
                    throw;
                }
                slots.Remove(e.Id);
                if (viewed == e.Id) viewed = null;
                return moved;
            }
        }

        string DeletedFolder(string id)
        {
            string date = Clock.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string baseName = DeletedPrefix + date + "_" + id;
            string p = Path.Combine(workspacesDir, baseName);
            for (int i = 2; Directory.Exists(p) || File.Exists(p); i++) p = Path.Combine(workspacesDir, baseName + "_" + i.ToString(CultureInfo.InvariantCulture));
            return p;
        }

        // ================================================================== lusta betöltés, kiürítés

        /// <summary>
        /// A munkaterület környezete; az első hívásra létrejön és (ha <paramref name="load"/>) elindul a betöltése (lusta betöltés).
        /// A használati időt is frissíti, és közben kiüríti a régóta használaton kívüli többit.
        /// </summary>
        public WorkspaceContext Open(string id, bool load = true)
        {
            lock (gate)
            {
                var s = OpenSlot(id, out bool created);
                if (created && load)
                {
                    try { loader(s.Ws); }
                    catch { DropSlot(s.Ws.Id, s); throw; }   // sikertelen betöltés után a következő hívás újra próbálja
                }
                return s.Ws;
            }
        }

        /// <summary>Belépés a munkaterületbe: <c>using (var l = reg.Enter(id)) { … }</c>. Amíg a visszaadott érték él, a munkaterület nem ürül ki.</summary>
        public WorkspaceLease Enter(string id)
        {
            Slot s;
            lock (gate)
            {
                bool created;
                s = OpenSlot(id, out created);
                s.Leases++;
                if (created)
                {
                    try { loader(s.Ws); }
                    catch { s.Leases--; DropSlot(s.Ws.Id, s); throw; }
                }
            }
            return new WorkspaceLease(s.Ws, Ctx.Enter(s.Ws), () => { lock (gate) { s.Leases--; s.LastUsedUtc = Clock.UtcNow; } });
        }

        /// <summary>
        /// 5.4: belépés háttérfeladathoz, az adatok betöltése nélkül (külön, eldobható környezet: a felület által látottat nem érinti). Amíg a
        /// visszaadott érték él, a munkaterület nem törölhető.
        /// </summary>
        public WorkspaceLease EnterJob(string id)
        {
            WorkspaceContext ws;
            lock (gate)
            {
                var e = Get(id); int n;
                ws = NewContext(e);
                jobs[e.Id] = jobs.TryGetValue(e.Id, out n) ? n + 1 : 1;
            }
            return new WorkspaceLease(ws, Ctx.Enter(ws), () => { lock (gate) { if (--jobs[ws.Id] == 0) jobs.Remove(ws.Id); } });
        }
        readonly Dictionary<string, int> jobs = new Dictionary<string, int>(StringComparer.Ordinal);   // futó háttérfeladatok

        // (a zár alatt hívandó) csak akkor veszi ki a slotot, ha még az a példány van benne
        void DropSlot(string id, Slot s)
        {
            Slot cur;
            if (slots.TryGetValue(id, out cur) && ReferenceEquals(cur, s)) slots.Remove(id);
        }

        Slot OpenSlot(string id, out bool created)
        {
            var e = Get(id);
            EvictIdleLocked(e.Id);
            created = false;
            Slot s;
            if (!slots.TryGetValue(e.Id, out s))
            {
                s = new Slot { Ws = NewContext(e) };
                slots[e.Id] = s;
                created = true;
            }
            s.LastUsedUtc = Clock.UtcNow;
            return s;
        }

        WorkspaceContext NewContext(Entry e)
        {
            return new WorkspaceContext(Layout.For(e.Folder), GuardFor(e), e.Id, e.IsBase ? null : Layout.For(home));
        }

        WorkspaceGuard GuardFor(Entry e)
        {
            // az alap munkaterület mappája az otthonmappa: a többi munkaterület és a rendszermappa benne van, ezekbe nem írhat
            if (e.IsBase) return new WorkspaceGuard(home, new[] { workspacesDir, systemDir });
            return new WorkspaceGuard(e.Folder);
        }

        public bool IsLoaded(string id) { lock (gate) return id != null && slots.ContainsKey(id); }

        /// <summary>Jelölés: a munkaterület maradjon betöltve (ütemezett feladat – letöltés, később öntözés – tartozik hozzá).</summary>
        public void SetKeepLoaded(string id, bool keepLoaded)
        {
            lock (gate)
            {
                var e = Get(id);
                if (keepLoaded) keep.Add(e.Id); else keep.Remove(e.Id);
            }
        }

        /// <summary>
        /// A felület ezt a munkaterületet mutatja: amíg másikra nem vált, tétlenül (alvó gép ébredése után) sem ürül ki. Külön áll a
        /// <see cref="SetKeepLoaded"/> jelöléstől, és a <see cref="Remove"/>-ot nem akadályozza. Váltáskor a régi tétlensége innen számít.
        /// </summary>
        public void SetViewed(string id)
        {
            lock (gate)
            {
                var e = Get(id);
                if (viewed == e.Id) return;
                Slot old;
                if (viewed != null && slots.TryGetValue(viewed, out old)) old.LastUsedUtc = Clock.UtcNow;
                viewed = e.Id;
            }
        }

        public bool IsKeepLoaded(string id) { lock (gate) return id != null && (keep.Contains(id) || id == BaseId); }

        /// <summary>Kiüríti azokat a munkaterületeket, amelyeket 30 perce (a <see cref="Clock"/> szerint) senki nem használt. Visszaadja a kiürítettek azonosítóit.</summary>
        public IReadOnlyList<string> EvictIdle()
        {
            lock (gate) return EvictIdleLocked(null);
        }

        List<string> EvictIdleLocked(string except)
        {
            var gone = new List<string>();
            DateTime now = Clock.UtcNow;
            foreach (var kv in slots.ToList())
            {
                if (kv.Key == except) continue;
                if (now - kv.Value.LastUsedUtc < IdleLimit) continue;
                if (!CanEvict(kv.Key, kv.Value, true)) continue;
                slots.Remove(kv.Key);
                gone.Add(kv.Key);
            }
            return gone;
        }

        /// <summary>Kiüríthető-e most: nem alap, nem ezt látja a felület, nincs „maradjon betöltve” jelölés (ez a kettő csak ürítésnél számít, törlésnél nem), nincs belépett kérés, és nem fut betöltés / letöltés.</summary>
        bool CanEvict(string id, Slot s, bool checkKeep)
        {
            if (id == BaseId) return false;
            if (checkKeep && (keep.Contains(id) || id == viewed)) return false;
            if (s.Leases > 0) return false;
            string st = s.Ws.Status;
            if (st == "loading" || st == "downloading") return false;
            if (Volatile.Read(ref s.Ws.busy) != 0) return false;
            return true;
        }

        // ================================================================== a fájl

        Entry Get(string id)
        {
            if (!IsValidId(id)) throw new ArgumentException("Érvénytelen munkaterület-azonosító.", nameof(id));
            var e = entries.FirstOrDefault(x => x.Id == id);
            if (e == null) throw new KeyNotFoundException("Nincs ilyen munkaterület: " + id);
            return e;
        }

        static string RandomId()
        {
            var sb = new StringBuilder(8);
            for (int i = 0; i < 8; i++) sb.Append(IdChars[RandomNumberGenerator.GetInt32(IdChars.Length)]);
            return sb.ToString();
        }

        static string CleanName(string name)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0) throw new ArgumentException("A munkaterület neve nem lehet üres.");
            if (name.Length > MaxNameLength) throw new ArgumentException("A munkaterület neve legfeljebb " + MaxNameLength + " karakter lehet.");
            foreach (char c in name) if (char.IsControl(c)) throw new ArgumentException("A munkaterület neve nem tartalmazhat vezérlőkaraktert.");
            return name;
        }

        void CheckNameFree(string name, Entry self)
        {
            if (entries.Any(x => x != self && string.Equals(x.Name, name, StringComparison.CurrentCultureIgnoreCase)))
                throw new ArgumentException("Már van ilyen nevű munkaterület: " + name);
        }

        /// <summary>A módosítás alkalmazása és a nyilvántartás atomi kiírása; ha a kiírás nem sikerül, a hívó állítja vissza a memóriát.</summary>
        void Mutate(Action change)
        {
            change();
            WriteFile(entries);
        }

        void WriteFile(List<Entry> list)
        {
            var sb = new StringBuilder();
            sb.Append("[\n");
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                var d = new Dictionary<string, object>();
                foreach (var kv in e.Raw) d[kv.Key] = kv.Value;
                d["id"] = e.Id; d["nev"] = e.Name; d["mappa"] = e.Mappa; d["alap"] = e.IsBase;
                sb.Append("  ").Append(Json.Serialize(d)).Append(i + 1 < list.Count ? ",\n" : "\n");
            }
            sb.Append("]\n");
            using (WorkspaceGuard.SystemScope())
            {
                Guard.CreateDirectory(systemDir);
                string tmp = filePath + ".tmp";
                Guard.Locked(filePath, () =>
                {
                    Guard.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                    Guard.ReplaceRetry(tmp, filePath);
                });
            }
        }

        void LoadFile()
        {
            if (!File.Exists(filePath))
            {
                // első indulás (vagy 2.x-ről frissített mappa): csak a rendszer\ és az alap munkaterület jön létre
                entries = new List<Entry> { BaseEntry() };
                WriteFile(entries);
                return;
            }
            string err;
            var parsed = ReadFile(out err);
            if (parsed != null) { entries = parsed; foreach (var e in entries) if (e.Attached) Guard.AddRoot(e.Folder); return; }

            // sérült: nem írjuk felül csendben – félretesszük, újat kezdünk, és jelezzük
            string aside = AsideName();
            using (WorkspaceGuard.SystemScope())
                Guard.Move(filePath, aside);   // ha ez nem sikerül, a kivétel megy tovább, a sérült fájl a helyén marad
            CorruptCopy = aside;
            Notice = "A munkaterület-nyilvántartás sérült volt (" + err + "). A régi fájlt félretettem ide: " + aside +
                     ". Új nyilvántartás készült, benne csak az alap munkaterület; a munkateruletek mappa tartalmához nem nyúltam. " +
                     "A korábbi munkaterületek visszacsatolásához a félretett fájl segít.";
            entries = new List<Entry> { BaseEntry() };
            WriteFile(entries);
        }

        readonly struct ReadOnlyTag { }
        WorkspaceRegistry(string home, ReadOnlyTag _)
        {
            this.home = WorkspaceGuard.Norm(Path.GetFullPath(home));
            allowAttach = true;
            workspacesDir = Path.Combine(this.home, WorkspacesDirName);
            filePath = Path.Combine(this.home, SystemDirName, FileName);
        }

        /// <summary>
        /// 3.5: a munkaterületek listája csak olvasással (a Letöltőnek): nem hoz létre és nem javít semmit. <c>null</c>, ha nincs nyilvántartás
        /// (<paramref name="err"/> is <c>null</c>), vagy ha nem olvasható / hibás.
        /// </summary>
        public static List<WorkspaceInfo> Peek(string home, out string err)
        {
            var r = new WorkspaceRegistry(home, default(ReadOnlyTag));
            err = null;
            if (!File.Exists(r.filePath)) return null;
            try
            {
                var l = r.ReadFile(out err);
                return l == null ? null : l.Select(Info).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { err = ex.Message; return null; }
        }

        /// <summary>3.5: kilépéskor a futó letöltések megszakítása; legfeljebb <paramref name="timeout"/> ideig vár, hogy a letöltött napok mentődjenek.</summary>
        public void StopDownloads(TimeSpan timeout)
        {
            List<Download.UpdateJob> jobs;
            lock (gate) jobs = slots.Values.Select(s => s.Ws.Update).Where(u => u != null).ToList();
            foreach (var j in jobs) j.Cancel();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var j in jobs) { var left = timeout - sw.Elapsed; if (left > TimeSpan.Zero) j.Wait(left); }
        }

        string AsideName()
        {
            string stamp = Clock.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string p = filePath + ".serult_" + stamp;
            for (int i = 2; File.Exists(p); i++) p = filePath + ".serult_" + stamp + "_" + i.ToString(CultureInfo.InvariantCulture);
            return p;
        }

        Entry BaseEntry()
        {
            return new Entry { Id = BaseId, Name = "Alap", Mappa = ".", Folder = home, IsBase = true, Raw = new Dictionary<string, object>() };
        }

        List<Entry> ReadFile(out string err)
        {
            err = null;
            try
            {
                string text = File.ReadAllText(filePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(text)) { err = "üres fájl"; return null; }
                var arr = Json.DeserializeObject(text, 1 << 20, 20) as object[];
                if (arr == null) { err = "nem lista"; return null; }
                var list = new List<Entry>();
                foreach (var o in arr)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) { err = "a lista egy eleme nem objektum"; return null; }
                    var e = new Entry { Raw = new Dictionary<string, object>() };
                    foreach (var kv in d) if (kv.Key != "id" && kv.Key != "nev" && kv.Key != "mappa" && kv.Key != "alap") e.Raw[kv.Key] = kv.Value;
                    object v;
                    e.Id = d.TryGetValue("id", out v) ? v as string : null;
                    e.Name = d.TryGetValue("nev", out v) ? v as string : null;
                    e.Mappa = d.TryGetValue("mappa", out v) ? v as string : null;
                    e.IsBase = d.TryGetValue("alap", out v) && v is bool && (bool)v;
                    if (d.TryGetValue("alap", out v) && !(v is bool)) { err = "az „alap” mező nem igaz/hamis"; return null; }
                    if (!IsValidId(e.Id)) { err = "érvénytelen azonosító"; return null; }
                    if (string.IsNullOrWhiteSpace(e.Name) || e.Name.Length > MaxNameLength || e.Name.Any(char.IsControl)) { err = "érvénytelen név (" + e.Id + ")"; return null; }
                    if (string.IsNullOrWhiteSpace(e.Mappa)) { err = "hiányzó mappa (" + e.Id + ")"; return null; }
                    string rerr = Resolve(e);
                    if (rerr != null) { err = rerr; return null; }
                    list.Add(e);
                }
                if (list.Count(x => x.IsBase) != 1) { err = "pontosan egy alap munkaterületnek kell lennie"; return null; }
                if (list.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != list.Count) { err = "ismétlődő azonosító"; return null; }
                string oerr = OverlapError(list);
                if (oerr != null) { err = oerr; return null; }
                return list;
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidOperationException || ex is ArgumentException || ex is InvalidCastException || ex is IndexOutOfRangeException)
            {
                err = "nem értelmezhető JSON";   // a Json réteg többféle kivételt dobhat hibás bemenetre
                return null;
            }
        }

        /// <summary>A bejegyzés <c>mappa</c> mezőjének feloldása és ellenőrzése; hibaszöveg vagy <c>null</c>. Beállítja a <c>Folder</c>-t és az <c>Attached</c>-et.</summary>
        string Resolve(Entry e)
        {
            string full;
            if (e.IsBase)
            {
                if (e.Id != BaseId) return "az alap munkaterület azonosítója „" + BaseId + "” kell legyen";
                bool dot = e.Mappa == ".";
                bool same = Path.IsPathRooted(e.Mappa) && WorkspaceGuard.Norm(Path.GetFullPath(e.Mappa)).Equals(home, StringComparison.OrdinalIgnoreCase);
                if (!dot && !same) return "az alap munkaterület mappája nem az otthonmappa";
                e.Folder = home; e.Attached = false;
                return null;
            }
            if (e.Id == BaseId) return "az „" + BaseId + "” azonosító az alap munkaterületé";
            if (Path.IsPathRooted(e.Mappa))
            {
                try { full = WorkspaceGuard.Norm(Path.GetFullPath(e.Mappa)); }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { return "érvénytelen mappa (" + e.Id + ")"; }
            }
            else
            {
                string[] segs = e.Mappa.Replace('\\', '/').Split('/');
                foreach (var sg in segs)
                    if (sg.Length == 0 || sg == "." || sg == ".." || sg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "érvénytelen mappa (" + e.Id + ")";
                full = WorkspaceGuard.Norm(Path.GetFullPath(Path.Combine(new[] { home }.Concat(segs).ToArray())));
            }
            if (full.Equals(home, StringComparison.OrdinalIgnoreCase)) return "csak az alap munkaterület mappája lehet az otthonmappa (" + e.Id + ")";
            if (WorkspaceGuard.Inside(full, home))
            {
                // otthonmappán belül csak a munkateruletek\<azonosító> alak elfogadott
                string parent = WorkspaceGuard.Norm(Path.GetDirectoryName(full) ?? "");
                if (!parent.Equals(workspacesDir, StringComparison.OrdinalIgnoreCase) || !IsValidId(Path.GetFileName(full)))
                    return "az otthonmappán belüli munkaterület mappája csak a " + WorkspacesDirName + " alatt lehet (" + e.Id + ")";
                e.Folder = full; e.Attached = false;
                return null;
            }
            if (WorkspaceGuard.Inside(home, full)) return "a munkaterület mappája nem tartalmazhatja az otthonmappát (" + e.Id + ")";
            if (!allowAttach) return "ebben az üzemmódban csak az otthonmappán belüli munkaterület engedélyezett (" + e.Id + ")";
            e.Folder = full; e.Attached = true;
            return null;
        }

        /// <summary>Két munkaterület mappája nem lehet egymásban (az alap és a <c>munkateruletek\</c> alatti gyerekei kivétel); a valódi helyeket is összeveti.</summary>
        string OverlapError(List<Entry> list)
        {
            for (int i = 0; i < list.Count; i++)
                for (int j = i + 1; j < list.Count; j++)
                {
                    var a = list[i]; var b = list[j];
                    if (a.IsBase && !b.Attached) continue;
                    if (b.IsBase && !a.Attached) continue;
                    string ra, rb;
                    try { ra = WorkspaceGuard.Real(a.Folder); rb = WorkspaceGuard.Real(b.Folder); }
                    catch (IOException) { return "a munkaterület mappája nem oldható fel (" + a.Id + ", " + b.Id + ")"; }
                    if (WorkspaceGuard.Inside(a.Folder, b.Folder) || WorkspaceGuard.Inside(b.Folder, a.Folder) ||
                        WorkspaceGuard.Inside(ra, rb) || WorkspaceGuard.Inside(rb, ra))
                        return "két munkaterület mappája fedi egymást (" + (a.Id ?? a.Name) + ", " + (b.Id ?? b.Name) + ")";
                }
            // csatolt mappa az otthonmappa valódi helyén belül (linkkel) sem lehet
            foreach (var a in list.Where(x => x.Attached))
            {
                string ra, rh;
                try { ra = WorkspaceGuard.Real(a.Folder); rh = WorkspaceGuard.Real(home); }
                catch (IOException) { return "a munkaterület mappája nem oldható fel (" + a.Id + ")"; }
                if (WorkspaceGuard.Inside(ra, rh) || WorkspaceGuard.Inside(rh, ra))
                    return "a csatolt mappa az otthonmappával fedi egymást (" + (a.Id ?? a.Name) + ")";
            }
            return null;
        }
    }
}
