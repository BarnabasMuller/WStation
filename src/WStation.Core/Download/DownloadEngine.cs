#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Collections;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using WStation.Core.Common;

namespace WStation.Core.Download
{
    /// <summary>Egy letöltés gazdától kapott részei.</summary>
    sealed class DownloadOptions
    {
        /// <summary>Hiányzó kulcsnál / állomásnál ezzel kérdez (konzol); null: nem kérdez, 1-es kód.</summary>
        public Func<string, string> Ask;
        /// <summary>A riasztás kézbesítése (cím, szöveg – már a beállított nyelven).</summary>
        public Action<string, string> Notify;
        /// <summary>Haladás: szint, üzenet, teljes naplósor.</summary>
        public Action<DlLevel, string, string> Progress;
        /// <summary>Csak a felhőzet-ellenőrzés (METAR) letöltése.</summary>
        public bool MetarOnly;
        /// <summary>Teszthez: a hálózati réteg cseréje.</summary>
        public HttpMessageHandler Handler;
        /// <summary>Meddig várjon egy másik letöltésre.</summary>
        public TimeSpan LockTimeout = TimeSpan.FromMinutes(15);
    }

    /// <summary>A letöltés eredménye. A kódok a 2.x kilépési kódjai: 0 kész, 1 hiányzó beállítás, 2 hibás kulcs, 3 mentési hiba, 4 más letöltés fut, 5 nincs írási jog, 6 hálózati hiba, 9 váratlan hiba.</summary>
    sealed class DownloadResult
    {
        public int Code;
        /// <summary>A felhasználó (vagy az időkorlát) szakította meg; a kód ilyenkor 0, a letöltött napok mentve vannak.</summary>
        public bool Cancelled;
        public bool NetworkError;
        public int NewRows, ApiCalls;
        /// <summary>Hibánál az oka.</summary>
        public string Message = "";
        public string Lang = "hu";
    }

    /// <summary>
    /// A letöltő mint könyvtár (3.2, PLAN-3.0 8.1): a 2.x <c>Letolto.cs</c> logikája változatlan döntésekkel, statikus állapot nélkül. Példányonként
    /// egy futás. A <c>Letöltő.exe</c> és (3.5-től) a Megjelenítő Frissítés gombja is ezt hívja.
    /// </summary>
    sealed class DownloadEngine
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        /// <summary>Az állapotfájl jelölése egy sérülés miatt kiesett napra: „töredékes nap, 0. próba, régen” – a 2.x is újrakéri.</summary>
        const string SerultNap = "hianyos:0:20000101:0";

        readonly string baseDir, home, appDir, dataDir;
        readonly DownloadOptions opt;
        readonly CancellationToken ct;
        DlLog Log; DlConfig Cfg; WorkspaceLock wsLock;
        int newRows, apiCalls, netErrors;
        bool cancelled;

        /// <param name="ws">A munkaterület mappái.</param>
        /// <param name="home">Az otthonmappa (a nyilvántartás helye), vagy null: a közös napi keret ekkor csak ezt a munkaterületet látja.</param>
        public DownloadEngine(Layout ws, string home, DownloadOptions options, CancellationToken ct = default)
        {
            baseDir = ws.Base; this.home = home; appDir = ws.DlApp; dataDir = ws.Data;
            opt = options ?? new DownloadOptions(); this.ct = ct;
        }

        /// <summary>A beállított nyelv (a képernyőre), amint a beállításfájl beolvasódott.</summary>
        public string Lang { get { return Log == null ? "hu" : Log.Lang; } }
        public bool WaitAtEnd { get { return Cfg == null || Cfg.WaitAtEnd; } }

        /// <summary>Kivételt nem dob: minden hiba az eredményben (és a naplóban) van.</summary>
        public DownloadResult Run()
        {
            var r = new DownloadResult();
            try
            {
                Guard.CreateDirectory(appDir);
                Guard.CreateDirectory(dataDir);
                Log = new DlLog(Path.Combine(appDir, "lekerdezes_naplo.log"), opt.Progress);
                Cfg = new DlConfig(Log);
                // pl. a Frissítés gomb épp akkor indít, amikor az ütemezett letöltés fut: megvárjuk
                wsLock = WorkspaceLock.Acquire(appDir, opt.LockTimeout, ct,
                    () => Log.Info("Épp fut egy másik letöltés (pl. ütemezett feladat), megvárom (legfeljebb 15 percig)..."));
                if (wsLock == null)
                {
                    Log.Warn(r.Message = "A másik letöltés 15 perc alatt sem fejeződött be. Ez a példány kilép.");
                    r.Code = 4;
                }
                else
                {
                    MigrateOld(baseDir, appDir, dataDir);
                    if (opt.MetarOnly) r.Code = MetarFetch.Run(Log, opt.Handler, appDir, dataDir, true, ct) ? 0 : 6;   // csak a METAR (kézi próba)
                    else
                    {
                        r.Code = RunCore(appDir, dataDir);
                        // a felhőzet-ellenőrzés soha nem befolyásolja a kilépési kódot és a fő letöltést
                        if (!cancelled) try { MetarFetch.Run(Log, opt.Handler, appDir, dataDir, false, ct); }
                        catch (OperationCanceledException) { cancelled = true; }
                        catch (Exception ex) { Log.Warn("METAR: " + ex.Message); }
                    }
                }
            }
            catch (OperationCanceledException) { cancelled = true; }
            catch (FatalException fe) { Fail(r, fe.Code, fe.Message); }
            catch (SaveException se) { Fail(r, 3, se.Message); }
            catch (StoreException se) { Fail(r, 3, se.Message); }
            catch (UnauthorizedAccessException ue)
            {
                Fail(r, 5, "Nincs írási jogom ebben a mappában: " + baseDir + " (" + ue.Message + "). Tedd a programot egy saját mappába (pl. Dokumentumok\\Időjárás).");
            }
            catch (Exception ex) { Fail(r, 9, "Váratlan hiba: " + ex); }
            finally { if (wsLock != null) wsLock.Dispose(); }
            r.Cancelled = cancelled; r.NewRows = newRows; r.ApiCalls = apiCalls;
            r.NetworkError = r.Code == 6 || netErrors > 0;
            if (Log != null) r.Lang = Log.Lang;
            return r;
        }

        void Fail(DownloadResult r, int code, string message)
        {
            r.Code = code;
            if (Log == null) Log = new DlLog(Path.Combine(appDir, "lekerdezes_naplo.log"), opt.Progress);   // a mappa sem jött létre: legalább a képernyőre
            r.Message = Log.Mask(message);
            Log.Error(message);
        }

        /// <summary>Csak biztonsági mentés (a Megjelenítő indítja: induláskor, ha esedékes, ill. „Mentés most”).</summary>
        public DownloadResult BackupOnly(bool force)
        {
            var r = new DownloadResult();
            try
            {
                Guard.CreateDirectory(appDir);
                Guard.CreateDirectory(dataDir);
                Log = new DlLog(Path.Combine(appDir, "lekerdezes_naplo.log"), opt.Progress);
                using (var held = WorkspaceLock.Acquire(appDir, opt.LockTimeout, ct))
                {
                    if (held == null) { r.Code = 4; Log.Warn(r.Message = "Épp fut egy letöltés, a mentés most kimarad."); return r; }
                    int days, keep;
                    BackupService.Config(Path.Combine(appDir, "beallitasok.ini"), out days, out keep);
                    BackupService.Create(held, Log, appDir, dataDir, days, keep, force);
                }
            }
            catch (UnauthorizedAccessException ue)
            {
                Fail(r, 5, "Nincs írási jogom ebben a mappában: " + baseDir + " (" + ue.Message + "). Tedd a programot egy saját mappába (pl. Dokumentumok\\Időjárás).");
            }
            catch (Exception ex) { Fail(r, 9, "Váratlan hiba: " + ex); }
            return r;
        }

        // A WU szerint a nap "állomás helyi ideje" szerinti, ezért a mai napot az állomás időzónájában számoljuk
        static DateTime StationToday(StationState stn)
        {
            if (stn.TzOffsetMin.HasValue) return Clock.UtcNow.AddMinutes(stn.TzOffsetMin.Value).Date;
            return Clock.Now.Date;
        }

        // Régi (egy mappás) elrendezés: a programmappa gyökerében lévő fájlokat a helyükre teszi
        void MigrateOld(string dir, string appDir, string dataDir)
        {
            var moved = new List<string>();
            foreach (var n in new[] { "idojaras_adatok.csv", "napi_osszesito.csv", "pillanatnyi_allapot.csv" })
                MoveIfAbsent(Path.Combine(dir, n), Path.Combine(dataDir, n), moved);
            foreach (var n in new[] { "beallitasok.ini", "lekerdezes_allapot.json", "lekerdezes_naplo.log", "lekerdezes_naplo.log.regi" })
                MoveIfAbsent(Path.Combine(dir, n), Path.Combine(appDir, n), moved);
            if (moved.Count > 0) Log.Info("Régi elrendezés átalakítva, áthelyezett fájlok: " + string.Join(", ", moved));
        }

        void MoveIfAbsent(string from, string to, List<string> moved)
        {
            if (!File.Exists(from) || File.Exists(to)) return;
            try { Guard.Move(from, to); moved.Add(Path.GetFileName(from)); }
            catch (Exception ex) { Log.Warn("Nem tudtam áthelyezni: " + Path.GetFileName(from) + " (" + ex.Message + ")"); }
        }

        int RunCore(string appDir, string dir)
        {
            Log.Info("===== Indítás (Letöltő " + typeof(DownloadEngine).Assembly.GetName().Version.ToString(3) + ") =====");
            Cfg.Load(Path.Combine(appDir, "beallitasok.ini"), opt.Ask);

            string sid = Cfg.StationId;
            Log.Info("Állomás: " + sid + ", mértékegység: " + Cfg.Units);
            DateTime startedUtc = Clock.UtcNow;

            var state = State.Load(Log, Path.Combine(appDir, "lekerdezes_allapot.json"));
            bool stationIsNew;
            var stn = state.Station(sid, out stationIsNew);

            var obs = new ObservationStore(wsLock, Path.Combine(dir, "idojaras_adatok.csv"), appDir, Cfg.Delim,
                m => Log.Info("Részletes mérések: " + m), m => Log.Warn("Részletes mérések: " + m), ct);
            try { obs.Open(); }
            catch (StoreException se) { ct.ThrowIfCancellationRequested(); throw new FatalException("Részletes mérések: " + se.Message, 3); }
            // félbeszakadt írás után kiesett napok: jelölés az állapotban, hogy a terv biztosan újrakérje őket (egy rövidebb futás után is)
            if (obs.DamagedDays.Count > 0)
            {
                foreach (var d in obs.DamagedDays) stn.Days[d] = SerultNap;
                try { state.Save(); } catch (SaveException se) { Log.Warn(se.Message); }
            }

            Table cur = null, daily = null;
            if (Cfg.SaveCurrent)
            {
                cur = new Table(Log, Cfg, ct, Path.Combine(dir, "pillanatnyi_allapot.csv"), "Pillanatnyi állapot",
                    new[] { "letoltve", "stationID", "obsTimeLocal", "obsTimeUtc", "epoch" },
                    new[] { "stationID", "obsTimeLocal", "epoch" },
                    r => Key(r, "stationID", "epoch"), CompareByEpoch);
                cur.Load();
            }
            if (Cfg.SaveDailySummary)
            {
                daily = new Table(Log, Cfg, ct, Path.Combine(dir, "napi_osszesito.csv"), "Napi összesítő",
                    new[] { "datum", "stationID", "obsTimeLocal", "obsTimeUtc", "epoch", "tz" },
                    new[] { "datum", "stationID" },
                    r => Key(r, "stationID", "datum"),
                    (a, b) =>
                    {
                        int c = string.CompareOrdinal(V(a, "stationID"), V(b, "stationID"));
                        return c != 0 ? c : string.CompareOrdinal(V(a, "datum"), V(b, "datum"));
                    });
                daily.Load();
            }

            int others = SharedQuota.CallsToday(Log, home, baseDir, Cfg.ApiKey);
            using var api = new WuApi(state, Cfg, Log, opt.Handler, others, ct);
            var pending = new Dictionary<string, string>(); // a CSV sikeres mentése után kerül az állapotba
            int historyDone = 0, historyTodo = 0;
            string result = "ok";
            Exception error = null;

            Action saveAll = () =>
            {
                bool obsOk = true;
                try { obs.Save(); }
                catch (StoreException se) { Log.Error("Részletes mérések: " + se.Message); obsOk = false; result = "mentesi_hiba"; }
                foreach (var t in new[] { cur, daily })
                {
                    if (t == null) continue;
                    try { t.Save(); }
                    catch (SaveException se)
                    {
                        Log.Error(se.Message);
                        result = "mentesi_hiba";
                    }
                }
                if (obsOk)
                {
                    foreach (var kv in pending) stn.Days[kv.Key] = kv.Value;
                    pending.Clear();
                }
                // az állapotfájl sikertelen mentése nem állítja le a letöltést: a mérések már a CSV-ben vannak,
                // az állapotot a következő mentés (legkésőbb a futás vége) pótolja (2.2.8)
                try { state.Save(); }
                catch (SaveException se) { Log.Warn(se.Message); }
            };

            try
            {
                DateTime now = Clock.UtcNow;
                // ha valamelyik CSV új / törölték, a friss adatokat azonnal újra kell kérni
                bool recentDue = !stn.LastRecentUtc.HasValue || !obs.Existed || (cur != null && !cur.Existed)
                                 || (now - stn.LastRecentUtc.Value).TotalMinutes >= Cfg.MinMinutesBetweenRecent;

                // 1) Pillanatnyi állapot - ebből tudjuk meg az állomás helyi idejét is
                if (recentDue)
                {
                    string body;
                    int s = api.Get("/v2/pws/observations/current", "stationId=" + sid, "Pillanatnyi állapot", out body);
                    var list = s == 200 ? JsonList(body, "observations") : new List<Dictionary<string, object>>();
                    if (list.Count > 0)
                    {
                        var o = list[0];
                        UpdateTz(stn, o);
                        stn.LastObsLocal = Convert.ToString(GetVal(o, "obsTimeLocal"));
                        if (cur != null)
                        {
                            var rec = Flatten(o);
                            rec.Insert(0, new KeyValuePair<string, string>("letoltve", Clock.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv)));
                            rec.Add(new KeyValuePair<string, string>("units", Cfg.Units));
                            cur.Merge(rec);
                            cur.KeepLatest(500);
                        }
                        Log.Ok("Pillanatnyi állapot: utolsó mérés " + stn.LastObsLocal + " (helyi idő).");
                    }
                    else LogNoData("Pillanatnyi állapot", s, body, "az állomás jelenleg nem küld adatot (offline?), vagy hibás az állomásazonosító");
                }
                else
                {
                    Log.Info("Döntés: az utolsó friss lekérdezés " + (int)(now - stn.LastRecentUtc.Value).TotalMinutes
                             + " perce volt (< " + Cfg.MinMinutesBetweenRecent + " perc), a pillanatnyi és 24 órás lekérdezést kihagyom - még nincs új adat.");
                }

                DateTime today = StationToday(stn);
                Reconcile(stn, stationIsNew, obs, dir, today, sid);

                // 2) Utolsó 24 óra, kb. 5 perces felbontás (egy hívás)
                if (recentDue)
                {
                    string body;
                    int s = api.Get("/v2/pws/observations/all/1day", "stationId=" + sid, "Utolsó 24 óra", out body);
                    var list = s == 200 ? JsonList(body, "observations") : new List<Dictionary<string, object>>();
                    int a0 = obs.Added;
                    foreach (var o in list) obs.Merge(ObsRecord(o));
                    if (list.Count > 0)
                    {
                        UpdateTz(stn, list[list.Count - 1]);
                        Log.Ok("Utolsó 24 óra: " + list.Count + " mérés, ebből új: " + (obs.Added - a0) + ".");
                    }
                    else LogNoData("Utolsó 24 óra", s, body, "nincs mérés az utolsó 24 órából");
                    stn.LastRecentUtc = now;
                    today = StationToday(stn);
                }

                // 3) Napi összesítők (utolsó 7 nap) - óránként egyszer elég
                if (daily != null)
                {
                    if (!stn.LastDailyUtc.HasValue || !daily.Existed || (now - stn.LastDailyUtc.Value).TotalMinutes >= 60)
                    {
                        string body;
                        int s = api.Get("/v2/pws/dailysummary/7day", "stationId=" + sid, "Napi összesítő (7 nap)", out body);
                        var list = s == 200 ? JsonList(body, "summaries") : new List<Dictionary<string, object>>();
                        int a0 = daily.Added, u0 = daily.Updated;
                        foreach (var o in list)
                        {
                            var rec = Flatten(o);
                            string local = Convert.ToString(GetVal(o, "obsTimeLocal")) ?? "";
                            if (local.Length < 10) continue;
                            rec.Insert(0, new KeyValuePair<string, string>("datum", local.Substring(0, 10)));
                            rec.Add(new KeyValuePair<string, string>("units", Cfg.Units));
                            daily.Merge(rec);
                        }
                        if (list.Count > 0) Log.Ok("Napi összesítő: " + list.Count + " nap, új: " + (daily.Added - a0) + ", frissített: " + (daily.Updated - u0) + ".");
                        else LogNoData("Napi összesítő", s, body, "nincs napi összesítő");
                        stn.LastDailyUtc = now;
                    }
                    else Log.Info("Döntés: a napi összesítőt egy órán belül már lekértem, most kihagyom.");
                }

                saveAll();

                // 4) Hiányzó napok pótlása a legrészletesebb (history/all) lekérdezéssel
                var todo = PlanHistory(stn, today);
                historyTodo = todo.Count;
                if (todo.Count == 0)
                    Log.Info("Döntés: nincs hiányzó nap a beállított időszakban, előzmény-lekérdezés nem kell.");
                else
                {
                    Log.Info("Döntés: " + todo.Count + " napot kell letölteni részletes előzményként (" +
                             todo[todo.Count - 1].ToString("yyyy-MM-dd", Inv) + " ... " + todo[0].ToString("yyyy-MM-dd", Inv) + "), a legfrissebbel kezdem.");
                    if (todo.Count > Cfg.MaxCallsPerRun - api.Calls)
                        Log.Info("Ez több, mint amennyi hívás ebbe a futásba belefér - a maradékot a következő futások töltik le.");
                }

                int sinceSave = 0;
                foreach (var day in todo)
                {
                    string dk = day.ToString("yyyyMMdd", Inv);
                    string label = "Előzmény " + day.ToString("yyyy-MM-dd", Inv);
                    string body;
                    int s = api.Get("/v2/pws/history/all", "stationId=" + sid + "&date=" + dk, label, out body);
                    bool final = day <= today.AddDays(-2);

                    if (s == 200 || s == 204)
                    {
                        var list = s == 200 ? JsonList(body, "observations") : new List<Dictionary<string, object>>();
                        // a tegnapi nap, ha már most teljes (megvan a szokásos mérésszám), rögtön végleges:
                        // másnap nem kell még egyszer lekérni (2.2.8 – napi egy fölösleges API-hívás)
                        if (!final && list.Count >= TypicalCount(stn)) final = true;
                        int a0 = obs.Added;
                        foreach (var o in list) obs.Merge(ObsRecord(o));
                        if (list.Count > 0)
                            Log.Ok(label + ": " + list.Count + " mérés, új: " + (obs.Added - a0) + ".");
                        else
                            Log.Info(label + ": nincs adat ezen a napon (az állomás nem küldött).");
                        if (!final) pending[dk] = "reszleges:" + today.ToString("yyyyMMdd", Inv);
                        else if (list.Count == 0) pending[dk] = "nincs_adat";
                        else
                        {
                            // töredékes nap (pl. az állomás vagy a WU kiesése): legfeljebb kétszer, néhány nap múlva újra lekérjük,
                            // hátha a WU utólag pótolta; utána végleges
                            string prevState; stn.Days.TryGetValue(dk, out prevState);
                            int tries = HianyosProba(prevState);
                            pending[dk] = list.Count < 0.8 * TypicalCount(stn) && tries < 2
                                ? "hianyos:" + (tries + 1) + ":" + today.ToString("yyyyMMdd", Inv) + ":" + list.Count
                                : "ok:" + list.Count;
                            if (pending[dk].StartsWith("hianyos")) Log.Info(label + ": töredékes nap (" + list.Count + " mérés), legalább 2 nap múlva újra megpróbálom (" + (tries + 1) + "/2).");
                        }
                        historyDone++;
                    }
                    else if (s == 400)
                    {
                        Log.Warn(label + ": a szerver elutasította a kérést (400) - " + Short(body) + ". Ezt a napot többet nem kérdezem le.");
                        pending[dk] = "hiba400";
                        historyDone++;
                    }
                    else if (s == 404)
                    {
                        Log.Warn(label + ": nem található (404) - " + Short(body) + ". Következő futáskor újra próbálom.");
                    }
                    else
                    {
                        Log.Warn(label + ": sikertelen (" + (s < 0 ? "hálózati hiba" : "HTTP " + s) + "). Következő futáskor újra próbálom.");
                    }

                    if (++sinceSave >= 10) { saveAll(); sinceSave = 0; }
                }
            }
            catch (BudgetException be)
            {
                Log.Warn(be.Message + " A hiányzó adatokat a következő futás pótolja.");
                result = "limit";
            }
            catch (OperationCanceledException)
            {
                Log.Warn("A letöltés megszakítva. A már letöltött napok megmaradnak; a többit a következő futás pótolja.");
                result = "megszakitva";
                cancelled = true;
            }
            catch (Exception ex)
            {
                error = ex;
                result = "hiba: " + Log.Mask(ex.Message);
            }

            if (obs.Added > 0 || obs.Updated > 0) stn.LastSuccessUtc = Clock.UtcNow;
            if (!cancelled) try { new DlAlerts(Log, Cfg, opt.Notify).Check(obs, sid, appDir, error == null && netErrors == 0 && result != "limit"); }
            catch (Exception ex) { Log.Warn("A riasztások ellenőrzése nem sikerült: " + ex.Message); }
            if (!cancelled) try { BackupService.Create(wsLock, Log, appDir, dir, Cfg.BackupDays, Cfg.BackupKeep, false); }
            catch (Exception ex) { Log.Warn("A biztonsági mentés nem sikerült: " + ex.Message); }
            state.Runs.Add(new Dictionary<string, object>
            {
                { "start", startedUtc.ToString("o", Inv) },
                { "end", Clock.UtcNow.ToString("o", Inv) },
                { "station", sid },
                { "apiCalls", api.Calls },
                { "newRows", obs.Added },
                { "updatedRows", obs.Updated },
                { "historyDaysFetched", historyDone },
                { "historyDaysRemaining", Math.Max(0, historyTodo - historyDone) },
                { "result", result }
            });
            saveAll();

            newRows = obs.Added; apiCalls = api.Calls; netErrors = api.NetErrors;
            if (error is StoreException) throw new FatalException("Részletes mérések: " + error.Message, 3);
            if (error != null) ExceptionDispatchInfo.Capture(error).Throw();

            Log.Info("----- Összegzés -----");
            Log.Info("API hívások most: " + api.Calls + " (ma összesen: " + (state.CallsToday() + others) + " / " + Cfg.DailyCallLimit + ")");
            Log.Info("Részletes mérések (idojaras_adatok.csv): +" + obs.Added + " új, " + obs.Updated + " frissített, összesen " + obs.Rows + " sor");
            if (cur != null) Log.Info("Pillanatnyi állapot (pillanatnyi_allapot.csv): összesen " + cur.Rows.Count + " sor");
            if (daily != null) Log.Info("Napi összesítő (napi_osszesito.csv): összesen " + daily.Rows.Count + " nap");
            int remaining = Math.Max(0, historyTodo - historyDone);
            if (remaining > 0) Log.Warn("Még " + remaining + " nap letöltése van hátra - futtasd újra a programot később.");
            if (result == "mentesi_hiba")
            {
                Log.Error("Nem minden adatot sikerült menteni. A következő futás újra letölti a hiányzó részt.");
                return 3;
            }
            if (cancelled) return 0;
            if (api.NetErrors > 0)
            {
                // a Megjelenítő a kilépési kódból ismeri fel (nem a naplószövegből, ami nyelvtől és kódlaptól függ)
                Log.Warn("Kész, de " + api.NetErrors + " lekérdezés hálózati hiba miatt elmaradt (van internet?).");
                return 6;
            }
            Log.Ok("Kész.");
            return 0;
        }

        // a data mappa többi részletes CSV-jének napjai (ÉÉÉÉHHNN) az adott állomásra
        HashSet<string> OtherObsDays(ObservationStore obs, string dir, string mainName, string sid)
        {
            var set = new HashSet<string>();
            try
            {
                foreach (var f in Directory.GetFiles(dir, "idojaras_adatok*.csv"))
                    if (!string.Equals(Path.GetFileName(f), mainName, StringComparison.OrdinalIgnoreCase)) set.UnionWith(obs.OtherFileDays(f, sid));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Warn("Az átvett adatfájlok nem olvashatók: " + ex.Message); }
            return set;
        }

        // A korábbi lekérdezések állapotát összeveti a CSV tényleges tartalmával
        void Reconcile(StationState stn, bool stationIsNew, ObservationStore obs, string dir, DateTime today, string sid)
        {
            var present = obs.DaysPresent(sid);
            // a telepítő által átvett régi adat külön fájlban lehet (idojaras_adatok_atvett_….csv): az ottani napok is megvannak,
            // nem kell újra letölteni őket (16.4 – fölösleges API-hívások)
            foreach (var d in OtherObsDays(obs, dir, "idojaras_adatok.csv", sid)) present.Add(d);
            if (!obs.Existed)
            {
                if (stn.Days.Count > 0)
                {
                    Log.Warn("A CSV adatbázis nem létezik / új, de a napló szerint már töltöttem le adatot - a korábbi állapotot törlöm, mindent újra letöltök.");
                    stn.Days.Clear();
                }
                return;
            }

            var lost = stn.Days.Where(kv => kv.Value.StartsWith("ok") && !present.Contains(kv.Key)).Select(kv => kv.Key).ToList();
            foreach (var k in lost) stn.Days.Remove(k);
            if (lost.Count > 0)
                Log.Warn(lost.Count + " korábban letöltött nap hiányzik a CSV-ből (törölték?), ezeket újra letöltöm.");

            if (stationIsNew && present.Count > 0)
            {
                string limit = today.AddDays(-2).ToString("yyyyMMdd", Inv);
                int n = 0;
                foreach (var dk in present)
                    if (string.CompareOrdinal(dk, limit) <= 0 && !stn.Days.ContainsKey(dk)) { stn.Days[dk] = "ok:csv"; n++; }
                Log.Info("A lekérdezési állapot újraépítve a meglévő CSV alapján: " + n + " nap már megvan.");
            }
        }

        // Mely napokat kell (újra) letölteni, a legfrissebbtől visszafelé
        List<DateTime> PlanHistory(StationState stn, DateTime today)
        {
            var res = new List<DateTime>();
            DateTime start = Cfg.StartDate.HasValue ? Cfg.StartDate.Value : today.AddDays(-Cfg.BackfillDays);
            string todayKey = today.ToString("yyyyMMdd", Inv);
            for (DateTime d = today.AddDays(-1); d >= start; d = d.AddDays(-1))
            {
                string s;
                stn.Days.TryGetValue(d.ToString("yyyyMMdd", Inv), out s);
                bool isFinal = s != null && (s.StartsWith("ok") || s == "nincs_adat" || s == "hiba400");
                if (isFinal) continue;
                // töredékes nap: az utolsó próba után legalább 2 nappal kérjük újra
                if (s != null && s.StartsWith("hianyos:"))
                {
                    var p = s.Split(':'); DateTime last;
                    if (p.Length >= 3 && DateTime.TryParseExact(p[2], "yyyyMMdd", Inv, DateTimeStyles.None, out last) && (today - last).TotalDays < 2) continue;
                }
                // a tegnapi napot naponta egyszer töltjük le (éjfél után), másnap még egyszer véglegesen
                if (d == today.AddDays(-1) && s == "reszleges:" + todayKey) continue;
                res.Add(d);
            }
            // a sérülés miatt kiesett, a letöltési időszaknál régebbi napok
            foreach (var kv in stn.Days.Reverse())
            {
                DateTime d;
                if (kv.Value == SerultNap && DateTime.TryParseExact(kv.Key, "yyyyMMdd", Inv, DateTimeStyles.None, out d) && d < start) res.Add(d);
            }
            return res;
        }

        // a "hianyos:<próba>:<nap>:<db>" állapot próbaszáma
        static int HianyosProba(string s)
        {
            int n;
            if (s == null || !s.StartsWith("hianyos:")) return 0;
            var p = s.Split(':');
            return p.Length > 1 && int.TryParse(p[1], out n) ? n : 0;
        }

        // egy teljes nap szokásos mérésszáma ennél az állomásnál (az eddigi "ok:N" napok mediánja; alapból 288 = 5 percenként)
        static int TypicalCount(StationState stn)
        {
            var ns = new List<int>();
            foreach (var v in stn.Days.Values) { int n; if (v.StartsWith("ok:") && int.TryParse(v.Substring(3), out n) && n > 0) ns.Add(n); }
            if (ns.Count < 5) return 288;
            ns.Sort();
            return ns[ns.Count / 2];
        }

        static void UpdateTz(StationState stn, Dictionary<string, object> o)
        {
            DateTime loc, utc;
            string l = Convert.ToString(GetVal(o, "obsTimeLocal"));
            string u = Convert.ToString(GetVal(o, "obsTimeUtc"));
            if (l == null || u == null) return;
            if (DateTime.TryParseExact(l, "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.None, out loc) &&
                DateTime.TryParse(u, Inv, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc))
            {
                stn.TzOffsetMin = (int)(Math.Round((loc - utc).TotalMinutes / 15.0) * 15);
            }
        }

        void LogNoData(string what, int status, string body, string meaning)
        {
            if (status == 200 || status == 204) Log.Warn(what + ": " + meaning + ".");
            else if (status < 0) Log.Warn(what + ": hálózati hiba, most kihagyom.");
            else Log.Warn(what + ": HTTP " + status + " - " + Short(body));
        }

        static string Short(string s)
        {
            if (string.IsNullOrEmpty(s)) return "(üres válasz)";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length > 200 ? s.Substring(0, 200) + "..." : s;
        }

        // ---------------- JSON segédek

        List<Dictionary<string, object>> JsonList(string body, string prop)
        {
            var res = new List<Dictionary<string, object>>();
            if (string.IsNullOrWhiteSpace(body)) return res;
            object root;
            try { root = Json.DeserializeObject(body); }
            catch (Exception ex) { Log.Warn("Értelmezhetetlen JSON válasz: " + ex.Message); return res; }
            var d = root as Dictionary<string, object>;
            object arr;
            if (d == null || !d.TryGetValue(prop, out arr) || arr == null) return res;
            var en = arr as IEnumerable;
            if (en == null || arr is string) return res;
            foreach (var item in en)
            {
                var di = item as Dictionary<string, object>;
                if (di != null) res.Add(di);
            }
            return res;
        }

        static object GetVal(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) ? v : null;
        }

        List<KeyValuePair<string, string>> ObsRecord(Dictionary<string, object> o)
        {
            var rec = Flatten(o);
            rec.Add(new KeyValuePair<string, string>("units", Cfg.Units));
            return rec;
        }

        // A beágyazott objektumokat (pl. "metric") lapítja: a mezőnevek prefix nélkül kerülnek oszlopba,
        // ütközés esetén "szülő_mező" néven.
        List<KeyValuePair<string, string>> Flatten(Dictionary<string, object> o)
        {
            var res = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>();
            FlattenInto(o, "", res, seen);
            return res;
        }

        void FlattenInto(Dictionary<string, object> o, string parent, List<KeyValuePair<string, string>> res, HashSet<string> seen)
        {
            foreach (var kv in o)
            {
                if (kv.Value is Dictionary<string, object>) continue;
                string name = kv.Key;
                if (seen.Contains(name)) name = (parent.Length > 0 ? parent : "x") + "_" + name;
                seen.Add(name);
                res.Add(new KeyValuePair<string, string>(name, Fmt(kv.Value)));
            }
            foreach (var kv in o)
            {
                var child = kv.Value as Dictionary<string, object>;
                if (child != null) FlattenInto(child, kv.Key, res, seen);
            }
        }

        string Fmt(object v)
        {
            if (v == null) return "";
            if (v is string) return (string)v;
            if (v is bool) return (bool)v ? "true" : "false";
            if (v is decimal || v is double || v is float)
            {
                string s = Convert.ToString(v, Inv);
                return Cfg.Dec == "." ? s : s.Replace(".", Cfg.Dec);
            }
            if (v is int || v is long) return Convert.ToString(v, Inv);
            if (v is Dictionary<string, object>) return Json.Serialize(v);
            var en = v as IEnumerable;
            if (en != null)
            {
                var parts = new List<string>();
                foreach (var x in en) parts.Add(Fmt(x));
                return string.Join("|", parts);
            }
            return Convert.ToString(v, Inv);
        }

        // ---------------- tábla segédek

        static string V(Dictionary<string, string> r, string k)
        {
            string v;
            return r.TryGetValue(k, out v) && v != null ? v : "";
        }

        static string Key(Dictionary<string, string> r, string a, string b)
        {
            string x = V(r, a).Trim(), y = V(r, b).Trim();
            if (x.Length == 0 || y.Length == 0) return null;
            return x.ToUpperInvariant() + "|" + y;
        }

        static int CompareByEpoch(Dictionary<string, string> a, Dictionary<string, string> b)
        {
            int c = string.Compare(V(a, "stationID"), V(b, "stationID"), StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            long ea, eb;
            long.TryParse(V(a, "epoch"), NumberStyles.Integer, Inv, out ea);
            long.TryParse(V(b, "epoch"), NumberStyles.Integer, Inv, out eb);
            return ea.CompareTo(eb);
        }
    }
}
