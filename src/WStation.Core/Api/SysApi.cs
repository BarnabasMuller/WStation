#nullable disable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>
    /// A rendszerszintű végpontok (<c>/api/sys/…</c>, PLAN-3.0 6.5, 12.). Az alap munkaterület környezetében futnak: a nyelvi fájlok, az ütemezés
    /// és a program frissítése az otthonmappához tartozik. A végpontok EGY táblában vannak (<see cref="Routes"/>); a módosítókat a
    /// <c>Modifies</c> jelöli – az S4 szerepellenőrzése ide (és az <see cref="ApiRouter.Modifies"/>-ba) köthető be.
    /// </summary>
    static class SysApi
    {
        sealed class Route
        {
            public string Name, Method;
            public bool Modifies;
            public Func<Request, string> Run;
        }

        sealed class Request
        {
            public WorkspaceRegistry Registry;
            public NameValueCollection Query;
            public string Body;
            public int Status = 200;
        }

        /// <summary>Hibás vagy nem teljesíthető kérés; az üzenet a felhasználónak szól (kész mondat, a felület fordítja).</summary>
        sealed class SysError : Exception
        {
            public readonly int Status;
            public SysError(int status, string message) : base(message) { Status = status; }
        }

        static Route Read(string name, Func<Request, string> run) { return new Route { Name = name, Method = "GET", Modifies = false, Run = run }; }
        static Route Write(string name, Func<Request, string> run) { return new Route { Name = name, Method = "POST", Modifies = true, Run = run }; }

        static readonly Route[] Routes =
        {
            Read ("info",               r => InfoJson()),
            Read ("langs",              r => Langs.ListJson()),
            Read ("schedule",           r => Api.ScheduleJson(null, null)),
            Write("schedule",           r => Api.ScheduleJson(r.Body ?? "", r.Query["minutes"])),
            Read ("update",             r => UpdateCheck.Json(false, out r.Status)),
            Write("update",             r => UpdateCheck.Json(true, out r.Status)),
            Read ("workspaces",         r => ListJson(r.Registry, null)),
            Write("workspaces",         Create),
            Read ("workspaces/known",   r => KnownJson(r.Registry)),
            Write("workspaces/rename",  Rename),
            Write("workspaces/delete",  Delete),
            Write("workspaces/select",  Select),
        };

        public static bool Modifies(string name, string method)
        {
            var r = Routes.FirstOrDefault(x => x.Name == name && x.Method == method);
            return r == null || r.Modifies;
        }

        public static ApiResponse Handle(WorkspaceRegistry registry, string name, NameValueCollection q, string method, string body)
        {
            if (!Routes.Any(x => x.Name == name)) return ApiRouter.NotFound();
            var route = Routes.FirstOrDefault(x => x.Name == name && x.Method == method);
            if (route == null) return ApiResponse.Json("{}", 405);
            var req = new Request { Registry = registry, Query = q, Body = body };
            using (registry.Enter(WorkspaceRegistry.BaseId))
            {
                try { return ApiResponse.Json(route.Run(req), req.Status); }
                catch (SysError e) { return ApiResponse.Json(new JW().Obj().P("error", e.Message).End().ToString(), e.Status); }
                // a nyilvántartás saját ellenőrzése (pl. két egyidejű, azonos nevű létrehozás); az üzenete nem kész mondat, ezért nem adjuk tovább
                catch (ArgumentException) { return ApiResponse.Json(new JW().Obj().P("error", "Érvénytelen kérés.").End().ToString(), 400); }
            }
        }

        // ================================================================== info

        // csak ami ma értelmes: a szerep (S4) és a szervermód képességei később jönnek
        static string InfoJson()
        {
            var win = Host.Desktop;
            var w = new JW().Obj().P("verzio", Api.Version).P("gazda", win != null ? "asztali" : "szerver");
            w.Key("kepessegek").Arr();
            if (win != null && win.HasWindow) w.Str("fajlablak");
            if (win != null) w.Str("mappanyitas").Str("frissites.helyi");
            if (Host.Scheduler != null) w.Str("feladatutemezo");
            if (OperatingSystem.IsWindows()) w.Str("ertesites.windows");
            w.Str("munkateruletek");
            return w.EndArr().End().ToString();
        }

        // ================================================================== munkaterületek

        /// <summary>A lista. Mappaútvonal nincs benne (azt a munkaterület saját <c>status</c> / <c>meta</c> válasza adja, mint eddig).</summary>
        static string ListJson(WorkspaceRegistry reg, string createdId)
        {
            var list = reg.List();
            string sel = UiSettings.SavedWorkspace();
            if (sel == null || !list.Any(x => x.Id == sel)) sel = WorkspaceRegistry.BaseId;   // a mentett munkaterület már nincs meg: az alap nyílik
            var w = new JW().Obj().P("selected", sel);
            if (createdId != null) w.P("created", createdId);
            // a sérült nyilvántartás jelzése: csak a félretett fájl neve, az útvonala nem
            if (reg.CorruptCopy != null) w.P("corruptCopy", Path.GetFileName(reg.CorruptCopy));
            w.Key("workspaces").Arr();
            foreach (var x in list) w.Obj().P("id", x.Id).P("name", x.Name).P("base", x.IsBase).P("attached", x.Attached).End();
            return w.EndArr().End().ToString();
        }

        /// <summary>
        /// 2.4: a már használt API-kulcsok és állomások, az új munkaterület ablakának. A teljes kulcs soha nem kerül a válaszba, csak a vége; a felület a
        /// forrás munkaterület azonosítóját küldi vissza (<c>apiKeyFrom</c>). A munkaterületeket nem tölti be: csak a beállításfájljukat olvassa.
        /// </summary>
        static string KnownJson(WorkspaceRegistry reg)
        {
            var all = reg.List().OrderByDescending(x => x.IsBase).Select(x => new { x.Id, L = Layout.For(x.Folder) })
                .Select(x => new { x.Id, x.L, Key = StationSetup.KeyOf(x.L), Station = StationSetup.StationOf(x.L) }).ToList();
            var w = new JW().Obj().Key("keys").Arr();
            foreach (var g in all.Where(x => x.Key != null).GroupBy(x => x.Key, StringComparer.Ordinal))
            {
                w.Obj().P("from", g.First().Id).P("tail", StationSetup.Tail(g.Key)).Key("ids").Arr();
                foreach (var x in g) w.Str(x.Id);
                w.EndArr().End();
            }
            w.EndArr().Key("stations").Arr();
            foreach (var g in all.Where(x => x.Station != null).GroupBy(x => x.Station, StringComparer.Ordinal))
            {
                w.Obj().P("id", g.Key).P("place", g.Select(x => StationSetup.PlaceOf(x.L, g.Key)).FirstOrDefault(p => p.Length > 0) ?? "").Key("ids").Arr();
                foreach (var x in g) w.Str(x.Id);
                w.EndArr().End();
            }
            return w.EndArr().End().ToString();
        }

        /// <summary>Az új munkaterület kulcsa: beírva (<c>apiKey</c>), vagy egy meglévő munkaterületé (<c>apiKeyFrom</c>) – pontosan az egyik.</summary>
        static string NewKey(Request r, Dictionary<string, object> d)
        {
            string key = Str(d, "apiKey"), from = Str(d, "apiKeyFrom");
            if (from.Length == 0) return key;
            if (key.Length > 0) throw new SysError(400, "Érvénytelen kérés.");
            var src = r.Registry.Find(from);
            key = src == null ? null : StationSetup.KeyOf(Layout.For(src.Folder));
            if (key == null) throw new SysError(400, "A kiválasztott munkaterületnek nincs használható API-kulcsa. Adj meg másik kulcsot.");
            return key;
        }

        static Dictionary<string, object> Fields(Request r)
        {
            Dictionary<string, object> d = null;
            try { d = Json.DeserializeObject(r.Body ?? "") as Dictionary<string, object>; }
            catch (Exception) { /* a hibás JSON lent üresnek számít; a részletei (benne a kulcs!) nem kerülhetnek hibaüzenetbe */ }
            if (d == null) throw new SysError(400, "Érvénytelen kérés.");
            return d;
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v is string ? ((string)v).Trim() : "";
        }

        static WorkspaceInfo Target(Request r, Dictionary<string, object> d)
        {
            var info = r.Registry.Find(Str(d, "id"));
            if (info == null) throw new SysError(404, "Nincs ilyen munkaterület.");
            return info;
        }

        // a név szabályai a nyilvántartáséi (WorkspaceRegistry.CleanName); itt csak a felhasználónak szóló, fordítható mondatok
        static string CheckName(WorkspaceRegistry reg, string name, string selfId)
        {
            if (name.Length == 0) throw new SysError(400, "Adj nevet a munkaterületnek.");
            if (name.Length > WorkspaceRegistry.MaxNameLength || name.Any(char.IsControl)) throw new SysError(400, "A munkaterület neve legfeljebb 60 karakter lehet.");
            if (reg.List().Any(x => x.Id != selfId && string.Equals(x.Name, name, StringComparison.CurrentCultureIgnoreCase)))
                throw new SysError(400, "Már van ilyen nevű munkaterület.");
            return name;
        }

        static string Create(Request r)
        {
            var d = Fields(r);
            string name = CheckName(r.Registry, Str(d, "name"), null);
            string key = NewKey(r, d), station = Str(d, "stationId").ToUpperInvariant();
            // az érték maga soha nem kerül az üzenetbe, naplóba vagy a válaszba
            if (!StationSetup.ValidKey(key)) throw new SysError(400, "Az API-kulcs csak betűkből és számokból állhat (általában 32 karakter).");
            if (!StationSetup.ValidStation(station)) throw new SysError(400, "Az állomásazonosító csak betűkből és számokból állhat (pl. IBUDAP123).");
            var seed = UiSettings.SeedForNew();   // az alap nyelve, mértékegységei, témája, betűmérete – a kulcs és az állomás nem
            object l;
            string lang = seed.TryGetValue("lang", out l) && Langs.Exists((string)l) ? (string)l : "hu";
            WorkspaceInfo info;
            try
            {
                info = r.Registry.Create(name, ws =>
                {
                    UiSettings.WriteSeed(seed);
                    StationSetup.Write(ws.L.DlIni, key, station, lang);   // utoljára: ha előtte hiba van, a kulcs le sem íródik
                });
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                AppState.Log("Az új munkaterület nem jött létre: " + ex.GetType().Name + " – " + ex.Message);
                throw new SysError(500, "A munkaterület nem jött létre: a mappa vagy a beállításfájl nem írható.");
            }
            ChangeLog.Add("Munkaterületek", "új munkaterület", null, name, null);
            return ListJson(r.Registry, info.Id);
        }

        static string Rename(Request r)
        {
            var d = Fields(r);
            var info = Target(r, d);
            string name = CheckName(r.Registry, Str(d, "name"), info.Id);
            if (name != info.Name)
            {
                try { r.Registry.Rename(info.Id, name); }
                catch (Exception ex) when (IsFileError(ex))
                {
                    AppState.Log("A munkaterület nem nevezhető át: " + ex.Message);
                    throw new SysError(500, "A munkaterület nem nevezhető át: a nyilvántartás nem írható.");
                }
                ChangeLog.Add("Munkaterületek", "munkaterület neve", info.Name, name, null);
            }
            return ListJson(r.Registry, null);
        }

        static string Delete(Request r)
        {
            var info = Target(r, Fields(r));
            if (info.IsBase) throw new SysError(400, "Az alap munkaterület nem törölhető.");
            try { r.Registry.Remove(info.Id); }
            catch (InvalidOperationException) { throw new SysError(409, "A munkaterület még használatban van (betöltés vagy letöltés fut). Várj egy kicsit, majd próbáld újra."); }
            catch (Exception ex) when (IsFileError(ex))
            {
                AppState.Log("A munkaterület mappája nem nevezhető át: " + ex.Message);
                throw new SysError(500, "A munkaterület nem törölhető: a mappája használatban van (nyitva van egy fájlja vagy ablaka?).");
            }
            if (UiSettings.SavedWorkspace() == info.Id) UiSettings.SaveWorkspace(WorkspaceRegistry.BaseId);
            ChangeLog.Add("Munkaterületek", "munkaterület törölve", info.Name, null, null);
            return ListJson(r.Registry, null);
        }

        /// <summary>A választott munkaterület megjegyzése az alap munkaterület felületi beállításai között (a következő indulás ezt nyitja).</summary>
        static string Select(Request r)
        {
            var info = Target(r, Fields(r));
            r.Registry.SetViewed(info.Id);
            bool ok = false;
            try { ok = UiSettings.SaveWorkspace(info.Id); }
            catch (Exception ex) when (IsFileError(ex)) { AppState.Log("A választott munkaterület nem menthető: " + ex.Message); }
            return new JW().Obj().P("ok", ok).End().ToString();
        }

        static bool IsFileError(Exception ex) { return ex is IOException || ex is UnauthorizedAccessException; }
    }

    /// <summary>
    /// Az új munkaterület Letöltő-beállításai (<c>appdata_letöltő\beallitasok.ini</c>): kulcs, állomás, nyelv. Ugyanaz az út, mint a Letöltőé és a
    /// <see cref="DlSettings"/>-é (<see cref="Guard.Locked(string, Action)"/>, <see cref="Guard.IniLine"/>, <see cref="Guard.WriteAllLinesAtomic"/>, UTF-8 BOM). A többi kulcsot
    /// (megjegyzésekkel) a Letöltő első futása írja be a sablonjából (<see cref="IniMerge"/>).
    /// </summary>
    static class StationSetup
    {
        public static bool ValidKey(string s) { return s != null && s.Length >= 8 && s.Length <= 64 && s.All(c => IsAsciiAlnum(c) || c == '-' || c == '_'); }
        public static bool ValidStation(string s) { return s != null && s.Length >= 3 && s.Length <= 32 && s.All(c => IsAsciiAlnum(c) || c == '-' || c == '_'); }
        static bool IsAsciiAlnum(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'); }

        // 2.4: egy meglévő munkaterület kulcsa, állomása; null, ha hiányzik, hibás, vagy a fájl nem olvasható
        public static string KeyOf(Layout l) { string s = Ini(l.DlIni, "ApiKey"); return ValidKey(s) ? s : null; }
        public static string StationOf(Layout l) { string s = Ini(l.DlIni, "StationId").ToUpperInvariant(); return ValidStation(s) ? s : null; }
        static string Ini(string path, string key) { string v; return Settings.ReadIni(path).TryGetValue(key, out v) ? v : ""; }

        /// <summary>A kulcs vége, amiből a gazdája ráismer: 4 karakter, a szokatlanul rövid kulcsnál csak 2.</summary>
        public static string Tail(string key) { return key.Substring(key.Length - (key.Length < 12 ? 2 : 4)); }

        /// <summary>A hely neve: a beállított, annak híján a WU szerinti; üres, ha egyik sincs.</summary>
        public static string PlaceOf(Layout l, string station)
        {
            string s = Ini(l.Settings, "HelyNev");
            return s.Length > 40 ? s.Substring(0, 40) : s.Length > 0 ? s : Loader.Neighborhood(l, station);
        }

        public static void Write(string ini, string key, string station, string lang)
        {
            if (File.Exists(ini)) throw new IOException("Az új munkaterületnek már van beállításfájlja.");
            Guard.CreateDirectory(Path.GetDirectoryName(ini));
            Guard.Locked(ini, () => Guard.WriteAllLinesAtomic(ini, new[]
            {
                "# WStation – a Letöltő beállításai ehhez a munkaterülethez (a többi beállítást a Letöltő első futása írja be)",
                "",
                Guard.IniLine("ApiKey", key),
                Guard.IniLine("StationId", station),
                Guard.IniLine("Nyelv", lang)
            }, new UTF8Encoding(true)));
        }
    }
}
