#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core.Jobs
{
    enum JobResult
    {
        Ok, Failed,
        /// <summary>Most nem futhatott (pl. épp kézi letöltés fut): nem hiba, pár perc múlva újra.</summary>
        Busy
    }

    sealed class JobOutcome
    {
        public JobResult Result;
        public string Message = "";
        public static JobOutcome Ok(string m = "") { return new JobOutcome { Result = JobResult.Ok, Message = m }; }
        public static JobOutcome Fail(string m) { return new JobOutcome { Result = JobResult.Failed, Message = m }; }
        public static JobOutcome Busy(string m) { return new JobOutcome { Result = JobResult.Busy, Message = m }; }
    }

    /// <summary>Egy feladat leírása. Az azonosítója munkaterületenként és típusonként egyedi.</summary>
    sealed class JobSpec
    {
        /// <summary>Munkaterület-azonosító; <c>""</c>: a rendszeré.</summary>
        public string Workspace = "";
        public string Type;
        public JobTiming Timing;
        /// <summary>Ennyi idő után megszakítjuk (a feladatnak figyelnie kell a jelzést).</summary>
        public TimeSpan Limit = TimeSpan.FromMinutes(30);
        /// <summary>Hamis: az állapota nem kerül lemezre (sűrű feladat; ne koptassa a tárolót).</summary>
        public bool Persist = true;
        public Func<CancellationToken, JobOutcome> Run;
        public string Id { get { return Workspace + "/" + Type; } }
    }

    /// <summary>Egy feladat állapota (csak olvasható pillanatkép).</summary>
    sealed class JobStatus
    {
        public string Id, Workspace, Type, Message;
        public bool Running;
        public DateTime? LastUtc, NextUtc;
        public JobResult? LastResult;
        public int Failures;
    }

    /// <summary>
    /// Ütemező (5.4, PLAN-3.0 8.4) a szervernek, a Windows Feladatütemezője helyett. Egy munkaterület feladatai sorban, a különbözőkéi párhuzamosan
    /// futnak. Az időközt monoton óra méri (az óra átállítása nem hat rá), az időpontok a munkaterület helyi idejében értendők. Az állapot a
    /// <c>rendszer\utemezo.json</c>-ban van: újraindítás után a kimaradt futás egyszer pótlódik.
    /// </summary>
    sealed class JobScheduler : IDisposable
    {
        public const string FileName = "utemezo.json";
        public const int NotifyAt = 3;
        static readonly TimeSpan[] Backoff = { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(60) };
        static readonly TimeSpan BusyWait = TimeSpan.FromMinutes(5), SyncEvery = TimeSpan.FromMinutes(1), MaxSleep = TimeSpan.FromSeconds(15);

        sealed class Item
        {
            public JobSpec Spec;
            public string Signature;
            public bool Pending;              // sorban áll vagy fut
            public bool Running, Removed, Again;
            public DateTime? LastUtc;
            public JobResult? LastResult;
            public string Message = "";
            public int Failures;
            public TimeSpan? Due;             // monoton idő: időköz, ismétlés hiba után
            public DateTime NextUtc;          // időpontokhoz kötött feladatnál a következő időpont
        }

        readonly string file;
        readonly Func<IEnumerable<JobSpec>> source;
        readonly Func<TimeSpan> mono;
        readonly Action<JobSpec, string> log;
        readonly Action<JobSpec, string> alert;
        readonly object gate = new object();
        readonly Dictionary<string, Item> items = new Dictionary<string, Item>(StringComparer.Ordinal);
        readonly Dictionary<string, Queue<Item>> queues = new Dictionary<string, Queue<Item>>(StringComparer.Ordinal);   // a benne lévő munkaterületen fut valami
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Dictionary<string, Dictionary<string, object>> saved;   // a mentett, még fel nem használt állapotok
        TimeSpan? synced;
        Thread loop;

        /// <param name="file">Az állapotfájl.</param>
        /// <param name="source">A kívánt feladatok; percenként és <see cref="Refresh"/> után újra lekérdezve.</param>
        /// <param name="log">Hiba a naplóba (feladat – rendszerhibánál null –, szöveg).</param>
        /// <param name="alert">Egymás utáni 3. hiba: értesítés (feladat, az utolsó hiba szövege).</param>
        /// <param name="mono">Teszthez: a monoton óra.</param>
        public JobScheduler(string file, Func<IEnumerable<JobSpec>> source, Action<JobSpec, string> log, Action<JobSpec, string> alert, Func<TimeSpan> mono = null)
        {
            this.file = file; this.source = source; this.log = log; this.alert = alert;
            if (mono == null) { var sw = System.Diagnostics.Stopwatch.StartNew(); mono = () => sw.Elapsed; }
            this.mono = mono;
            saved = Load();
        }

        // ------------------------------------------------------------------ futás

        public void Start()
        {
            lock (gate)
            {
                if (loop != null || stop.IsCancellationRequested) return;
                loop = new Thread(Loop) { IsBackground = true, Name = "utemezo" };
                loop.Start();
            }
        }

        void Loop()
        {
            while (!stop.IsCancellationRequested)
            {
                TimeSpan wait = MaxSleep;
                try { wait = Tick(); }
                catch (Exception ex) { Log(null, "Ütemező: " + ex); }
                wake.WaitOne(wait);
            }
        }

        /// <summary>Az esedékes feladatok elindítása. Visszaadja, mennyi idő múlva érdemes újra hívni.</summary>
        public TimeSpan Tick()
        {
            lock (gate)
            {
                if (stop.IsCancellationRequested) return MaxSleep;
                var m = mono(); var now = Clock.UtcNow;
                if (synced == null || m - synced.Value >= SyncEvery)
                {
                    synced = m;
                    try { Sync(source().ToList(), m, now); }
                    catch (Exception ex) { Log(null, "Ütemező: a feladatok listája nem olvasható: " + ex.Message); }   // a meglévő feladatok mennek tovább
                }
                var wait = MaxSleep;
                foreach (var it in items.Values.ToList())
                {
                    if (it.Pending) continue;
                    if (!it.Spec.Timing.IsInterval)
                    {
                        // az órát visszaállították (pl. hibás dátumról): a távoli jövőbe számolt időpont nem érvényes
                        var next = it.Spec.Timing.Next(now);
                        if (it.NextUtc > it.Spec.Timing.Next(next)) it.NextUtc = next;
                    }
                    var left = Left(it, m, now);
                    if (left <= TimeSpan.Zero) Enqueue(it); else if (left < wait) wait = left;
                }
                return wait < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : wait;
            }
        }

        static TimeSpan Left(Item it, TimeSpan m, DateTime now)
        {
            var a = it.Due.HasValue ? it.Due.Value - m : TimeSpan.MaxValue;
            if (it.Spec.Timing.IsInterval) return a;
            var b = it.NextUtc - now;
            return a < b ? a : b;
        }

        void Sync(List<JobSpec> want, TimeSpan m, DateTime now)
        {
            var ids = new HashSet<string>(want.Select(w => w.Id), StringComparer.Ordinal);
            foreach (var id in items.Keys.Where(k => !ids.Contains(k)).ToList()) { items[id].Removed = true; items.Remove(id); }
            bool changed = false;
            foreach (var w in want)
            {
                Item it; string sig = w.Timing.Signature;
                if (items.TryGetValue(w.Id, out it))
                {
                    it.Spec = w;
                    if (it.Signature != sig) { it.Signature = sig; it.Failures = 0; Plan(it, null, m, now); changed |= w.Persist; }
                    continue;
                }
                it = new Item { Spec = w, Signature = sig };
                Dictionary<string, object> s; DateTime? next = null;
                if (saved.TryGetValue(w.Id, out s))
                {
                    saved.Remove(w.Id);
                    it.LastUtc = Date(s, "utolso"); it.Message = Str(s, "uzenet");
                    JobResult r; if (Enum.TryParse(Str(s, "eredmeny"), out r) && Enum.IsDefined(r)) it.LastResult = r;
                    if (Str(s, "idozites") == sig) { next = Date(s, "kovetkezo"); it.Failures = Int(s, "hibak"); }
                }
                Plan(it, next, m, now);
                items[w.Id] = it;
                changed |= w.Persist;
            }
            if (changed) Save();   // az első futás előtti leállás se nyelje el a kimaradt időpontot
        }

        // új, újraindítás utáni vagy átállított feladat: a mentett időpont, ha van; egyébként az időközös azonnal, az időponthoz kötött a következő időpontban
        static void Plan(Item it, DateTime? next, TimeSpan m, DateTime now)
        {
            var t = it.Spec.Timing;
            it.Due = null;
            if (!t.IsInterval) { it.NextUtc = next ?? t.Next(now); return; }
            var left = next.HasValue ? next.Value - now : TimeSpan.Zero;
            var max = it.Failures > 0 ? Wait(it.Failures) : t.Every;   // elállított óra miatt se várjon tovább
            it.Due = m + (left < TimeSpan.Zero ? TimeSpan.Zero : left > max ? max : left);
        }
        static TimeSpan Wait(int failures) { return Backoff[Math.Min(failures, Backoff.Length) - 1]; }

        void Enqueue(Item it)
        {
            it.Pending = true;
            Queue<Item> q;
            if (queues.TryGetValue(it.Spec.Workspace, out q)) { q.Enqueue(it); return; }
            q = queues[it.Spec.Workspace] = new Queue<Item>();
            q.Enqueue(it);
            // saját szál: egy letöltés percekig fut, ne a kiszolgáló közös szálaiból vegye el, és azok teltsége se késleltesse
            new Thread(() => Drain(it.Spec.Workspace, q)) { IsBackground = true, Name = "feladat" }.Start();
        }

        void Drain(string ws, Queue<Item> q)
        {
            while (true)
            {
                Item it; JobSpec spec; TimeSpan started;
                lock (gate)
                {
                    if (q.Count == 0 || stop.IsCancellationRequested) { queues.Remove(ws); Monitor.PulseAll(gate); return; }
                    it = q.Dequeue();
                    if (it.Removed) continue;
                    it.Running = true; spec = it.Spec; started = mono();
                }
                JobOutcome r = null;
                using (var ct = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                {
                    ct.CancelAfter(spec.Limit);
                    try { r = spec.Run(ct.Token) ?? JobOutcome.Ok(); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                    catch (Exception ex) { r = JobOutcome.Fail(ex.Message); Log(spec, "Ütemezett feladat (" + spec.Id + "): " + ex); }
                    // a leállás nem hiba: a félbemaradt futás a következő induláskor pótlódik
                    if (r == null && !stop.IsCancellationRequested) r = JobOutcome.Fail("A feladat " + (int)Math.Ceiling(spec.Limit.TotalMinutes) + " perc alatt sem fejeződött be, ezért megszakítottam.");
                }
                bool third;
                lock (gate)
                {
                    it.Running = it.Pending = false;
                    if (it.Removed || (stop.IsCancellationRequested && (r == null || r.Result != JobResult.Ok))) continue;
                    third = Finish(it, r, started);
                    if (it.Spec.Persist) Save();
                }
                if (third && alert != null)
                    try { alert(spec, r.Message); } catch (Exception ex) { Log(spec, "Ütemező: az értesítés nem sikerült: " + ex.Message); }
                wake.Set();
            }
        }

        bool Finish(Item it, JobOutcome r, TimeSpan started)
        {
            var m = mono(); var now = Clock.UtcNow; var t = it.Spec.Timing;
            it.LastUtc = now; it.LastResult = r.Result; it.Message = r.Message ?? "";
            if (!t.IsInterval) it.NextUtc = t.Next(now);   // akárhány időpont maradt ki, egy futás pótolja
            if (r.Result == JobResult.Failed) it.Due = m + Wait(++it.Failures);
            else
            {
                if (r.Result == JobResult.Ok) it.Failures = 0;
                it.Due = r.Result == JobResult.Busy ? m + BusyWait : t.IsInterval ? started + t.Every : (TimeSpan?)null;
            }
            if (it.Again) { it.Again = false; it.Due = m; }
            return r.Result == JobResult.Failed && it.Failures == NotifyAt;
        }

        // ------------------------------------------------------------------ kezelés

        /// <summary>A feladatok listája megváltozott (új munkaterület, más ütemezés): a következő körben újra lekérdezi.</summary>
        public void Refresh() { lock (gate) synced = null; wake.Set(); }

        /// <summary>Futtatás most (ha épp fut, utána még egyszer). Hamis: nincs ilyen feladat.</summary>
        public bool RunNow(string id)
        {
            lock (gate)
            {
                Item it;
                if (!items.TryGetValue(id, out it)) return false;
                if (it.Running) it.Again = true; else if (!it.Pending) it.Due = mono();
            }
            wake.Set();
            return true;
        }

        /// <summary>Nem fut és nem áll sorban semmi (az értesítések is elmentek).</summary>
        public bool Idle { get { lock (gate) return queues.Count == 0; } }

        public List<JobStatus> List()
        {
            lock (gate)
            {
                var m = mono(); var now = Clock.UtcNow;
                return items.Values.OrderBy(i => i.Spec.Id, StringComparer.Ordinal).Select(i => new JobStatus
                {
                    Id = i.Spec.Id, Workspace = i.Spec.Workspace, Type = i.Spec.Type, Message = i.Message, Running = i.Running,
                    LastUtc = i.LastUtc, LastResult = i.LastResult, Failures = i.Failures, NextUtc = i.Running ? (DateTime?)null : now + Left(i, m, now)
                }).ToList();
            }
        }

        /// <summary>Leállás: új feladat nem indul, a futók megszakítást kapnak. Igaz, ha mind végzett az adott idő alatt.</summary>
        public bool Stop(TimeSpan timeout)
        {
            stop.Cancel(); wake.Set();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            lock (gate)
            {
                while (queues.Count > 0)
                {
                    var left = timeout - sw.Elapsed;
                    if (left <= TimeSpan.Zero) return false;
                    Monitor.Wait(gate, left);
                }
                return true;
            }
        }
        public void Dispose() { Stop(TimeSpan.Zero); }

        void Log(JobSpec s, string text) { try { if (log != null) log(s, text); } catch (Exception) { } }   // a naplózás hibája nem állíthatja meg az ütemezőt

        // ------------------------------------------------------------------ állapotfájl

        Dictionary<string, Dictionary<string, object>> Load()
        {
            var res = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            string text;
            try { text = File.ReadAllText(file, Encoding.UTF8); }
            catch (FileNotFoundException) { return res; }
            catch (DirectoryNotFoundException) { return res; }
            object[] arr = null;
            try { var d = Json.DeserializeObject(text) as Dictionary<string, object>; object v; if (d != null && d.TryGetValue("feladatok", out v)) arr = v as object[]; }
            catch (Exception) { }
            if (arr == null)
            {
                using (WorkspaceGuard.SystemScope()) Guard.Copy(file, file + ".serult", true);
                Log(null, "Ütemező: az állapotfájl sérült, félretettem (" + FileName + ".serult); a feladatok újrakezdik az időzítést.");
                return res;
            }
            foreach (var f in arr.OfType<Dictionary<string, object>>()) res[Str(f, "id")] = f;
            return res;
        }

        void Save()
        {
            var m = mono(); var now = Clock.UtcNow;
            var list = items.Values.Where(i => i.Spec.Persist).OrderBy(i => i.Spec.Id, StringComparer.Ordinal).Select(i => new Dictionary<string, object>
            {
                { "id", i.Spec.Id }, { "munkaterulet", i.Spec.Workspace }, { "tipus", i.Spec.Type }, { "idozites", i.Signature },
                { "utolso", Iso(i.LastUtc) }, { "eredmeny", i.LastResult.HasValue ? i.LastResult.Value.ToString() : "" }, { "uzenet", i.Message },
                { "hibak", i.Failures }, { "kovetkezo", Iso(i.Pending ? now : now + Left(i, m, now)) }
            }).ToArray();
            try
            {
                using (WorkspaceGuard.SystemScope())
                {
                    Guard.CreateDirectory(Path.GetDirectoryName(file));
                    Guard.WriteAllTextAtomic(file, Json.Serialize(new Dictionary<string, object> { { "sema", 1 }, { "feladatok", list } }), new UTF8Encoding(false));
                }
            }
            catch (Exception ex) { Log(null, "Ütemező: az állapot nem menthető: " + ex.Message); }   // a futás megy tovább; legfeljebb egy pótlás esik ki
        }

        static string Iso(DateTime? d) { return d.HasValue ? d.Value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) : ""; }
        static string Str(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) ? Convert.ToString(v, CultureInfo.InvariantCulture) : ""; }
        static int Int(Dictionary<string, object> d, string k) { int n; return int.TryParse(Str(d, k), NumberStyles.None, CultureInfo.InvariantCulture, out n) ? n : 0; }
        static DateTime? Date(Dictionary<string, object> d, string k)
        {
            DateTime t;
            return DateTime.TryParseExact(Str(d, k), "yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out t) ? t : (DateTime?)null;
        }
    }
}
