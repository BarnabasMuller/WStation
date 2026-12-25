#nullable disable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;

namespace WStation.Core
{
    /// <summary>A hívó szerepe (PLAN-3.0 10.3). A számérték a rangsor: az <c>Admin</c> mindent hívhat, amit a <c>Nezo</c>.</summary>
    enum Role { Nyilvanos = 0, Nezo = 1, Admin = 2 }

    [Flags]
    enum RouteFlags
    {
        None = 0,
        /// <summary>Betöltött mérési adat kell hozzá; anélkül 503 és az állapot.</summary>
        NeedsData = 1,
        /// <summary>Nem GET, de nem módosít semmit (a törzs csak bemenet).</summary>
        ReadOnly = 2,
        /// <summary>Az ellenőrzési naplóba kerül (a napló: 5.6).</summary>
        Audit = 4,
        /// <summary>Kényes művelet: friss jelszómegadás kell (<see cref="IAuth.Confirmed"/>).</summary>
        Sudo = 8,
        /// <summary>Csak titkosított kapcsolaton vagy a saját gépről.</summary>
        Encrypted = 16,
        /// <summary>Csak az asztali programban van.</summary>
        DesktopOnly = 32,
        /// <summary>Csak a szerveren van.</summary>
        ServerOnly = 64,
        /// <summary>Hosszú művelet (a szerver kérés-időkorlátja nem vonatkozik rá).</summary>
        Slow = 128
    }

    /// <summary>Egy kérés, ahogy a kezelő látja: már ellenőrizve, a saját munkaterületében futva.</summary>
    sealed class ApiCall
    {
        public WorkspaceRegistry Registry;
        public NameValueCollection Query;
        public string Method, Body;
        /// <summary>A munkamenet azonosítója (a sütié); csak összehasonlításra, kiírni tilos.</summary>
        public string Session;
        public Role Role = Role.Admin;
        /// <summary>Az ellenőrzési napló; null, ha nincs (helyi mód).</summary>
        public AuditLog Audit;
        /// <summary>A kérés kezdetekor betöltött adat (egy közben lefutó újratöltés nem cseréli ki a kezelő alatt); null, ha nincs.</summary>
        public Dataset Data;
        public int Status = 200;
        public bool IsPost { get { return Method != "GET"; } }
    }

    /// <summary>Hibás vagy nem teljesíthető kérés; az üzenet a felhasználónak szól (kész mondat, a felület fordítja).</summary>
    sealed class ApiError : Exception
    {
        public readonly int Status;
        public ApiError(int status, string message) : base(message) { Status = status; }
    }

    sealed class Route
    {
        /// <summary>„ws/today” vagy „sys/info”: a cím az <c>/api/</c> és a munkaterület azonosítója nélkül.</summary>
        public string Name, Method;
        public Role Role;
        public RouteFlags Flags;
        public int MaxBody;
        public Func<ApiCall, ApiResponse> Run;

        public bool Has(RouteFlags f) { return (Flags & f) != 0; }
        public bool Modifies { get { return Method != "GET" && !Has(RouteFlags.ReadOnly); } }
    }

    /// <summary>
    /// Az API minden címe (PLAN-3.0 10.4, A. függelék): szerep, jelzők, kezelő. Ami nincs itt, az nincs (404). Új végpont csak ide vehető fel, szereppel.
    /// A GET soha nem módosít.
    /// </summary>
    static class RouteTable
    {
        const int KB = 1024, MB = 1024 * 1024, DefaultBody = 1 * MB;
        // naplók, a szárazság beállítása és a változásnapló (a régi értékeket is viszi): évek alatt nagyra nőhetnek
        const int BigBody = 10 * MB;
        const RouteFlags None = RouteFlags.None, Data = RouteFlags.NeedsData, Audit = RouteFlags.Audit, Sudo = RouteFlags.Sudo,
                         Desktop = RouteFlags.DesktopOnly, Slow = RouteFlags.Slow, ReadOnly = RouteFlags.ReadOnly;

        static Route R(string method, string name, Role role, RouteFlags flags, Func<ApiCall, ApiResponse> run, int maxBody)
        { return new Route { Name = name, Method = method, Role = role, Flags = flags, Run = run, MaxBody = maxBody }; }
        static Route Get(string name, Role role, RouteFlags flags, Func<ApiCall, string> run) { return R("GET", name, role, flags, Json(run), 0); }
        static Route Post(string name, Role role, RouteFlags flags, Func<ApiCall, string> run, int maxBody = DefaultBody) { return R("POST", name, role, flags, Json(run), maxBody); }
        static Route File(string name, Role role, RouteFlags flags, Func<ApiCall, ApiResponse> run) { return R("GET", name, role, flags, run, 0); }
        static Func<ApiCall, ApiResponse> Json(Func<ApiCall, string> run) { return c => { string s = run(c); return ApiResponse.Json(s, c.Status); }; }

        const Role Nyilvanos = Role.Nyilvanos, Nezo = Role.Nezo, Admin = Role.Admin;

        public static readonly IReadOnlyList<Route> All = new[]
        {
            // ---- rendszerszintű (az alap munkaterület környezetében futnak)
            Get ("sys/info",                Nyilvanos, None, SysApi.Info),
            Get ("sys/langs",               Nyilvanos, None, c => Common.Langs.ListJson()),
            Get ("sys/schedule",            Admin, None, c => Api.ScheduleJson(null, null)),
            Post("sys/schedule",            Admin, Audit, c => Api.ScheduleJson(c.Body ?? "", c.Query["minutes"])),
            Get ("sys/update",              Admin, None, c => UpdateCheck.Json(false, out c.Status)),
            Post("sys/update",              Admin, Audit | Desktop, c => UpdateCheck.Json(true, out c.Status)),
            Get ("sys/workspaces",          Nezo,  None, SysApi.List),
            Post("sys/workspaces",          Admin, Audit | RouteFlags.Encrypted, SysApi.Create),
            Get ("sys/workspaces/known",    Admin, None, SysApi.Known),
            Post("sys/workspaces/rename",   Admin, Audit, SysApi.Rename),
            Post("sys/workspaces/delete",   Admin, Audit | Sudo, SysApi.Delete),
            Post("sys/workspaces/select",   Nezo,  None, SysApi.Select, 64 * KB),

            Get ("sys/notifications",       Nezo,  None, NotificationCenter.ListJson),
            Post("sys/notifications/read",  Nezo,  None, NotificationCenter.MarkSeen, 1 * KB),
            Get ("sys/notify/targets",      Admin, RouteFlags.ServerOnly, c => Targets(c).ToJson()),
            Post("sys/notify/targets",      Admin, Audit | Sudo | RouteFlags.Encrypted | RouteFlags.ServerOnly, c => Targets(c).Set(c.Body), 16 * KB),
            Post("sys/notify/test",         Admin, Audit | Slow | RouteFlags.ServerOnly, c => Targets(c).Test(c.Body, UiSettings.Lang(c.Role)), 1 * KB),
            Get ("sys/audit",               Admin, RouteFlags.ServerOnly, c => c.Audit == null ? "{\"items\":[]}" : c.Audit.ListJson()),
            Post("sys/clienterror",         Nezo,  None, c => c.Registry.ClientErrors.Handle(c), 16 * KB),

            // ---- munkaterületi, adat nélkül is
            Get ("ws/status",               Nezo,  None, Api.StatusJson),
            Get ("ws/ui",                   Nezo,  None, c => UiSettings.Handle("GET", null, c.Role, out c.Status)),
            Post("ws/ui",                   Nezo,  None, c => UiSettings.Handle("POST", c.Body, c.Role, out c.Status)),
            Get ("ws/store/naplo",          Nezo,  None, c => JsonStore.Handle("naplo", "GET", null, out c.Status)),
            Post("ws/store/naplo",          Admin, None, c => JsonStore.Handle("naplo", "POST", c.Body, out c.Status), BigBody),
            Get ("ws/store/futas",          Nezo,  None, c => JsonStore.Handle("futas", "GET", null, out c.Status)),
            Post("ws/store/futas",          Admin, None, c => JsonStore.Handle("futas", "POST", c.Body, out c.Status), BigBody),
            Get ("ws/alerts",               Nezo,  None, c => AlertSettings.Handle("GET", null, out c.Status)),
            Post("ws/alerts",               Admin, Audit, c => AlertSettings.Handle("POST", c.Body, out c.Status)),
            Post("ws/alerts/test",          Admin, None, c => AlertSettings.Test(out c.Status)),
            Get ("ws/backup",               Admin, None, c => Api.BackupJson("GET", null, out c.Status)),
            Post("ws/backup",               Admin, Slow, c => Api.BackupJson("POST", c.Body, out c.Status)),
            File("ws/backup/latest.zip",    Admin, None, Api.LatestZip),
            Post("ws/backup/copy",          Admin, Desktop, c => BackupService.CopyLatest(c.Query["full"] == "1")),
            Post("ws/backup/restore",       Admin, Audit | Sudo | Slow, c => BackupService.Restore()),
            Get ("ws/changelog",            Admin, None, c => ChangeLog.Handle("GET", null, out c.Status)),
            Post("ws/changelog",            Admin, None, c => ChangeLog.Handle("POST", c.Body, out c.Status), BigBody),
            Get ("ws/dlsettings",           Admin, None, c => DlSettings.Handle("GET", null, out c.Status)),
            Post("ws/dlsettings",           Admin, Audit, c => DlSettings.Handle("POST", c.Body, out c.Status)),
            Post("ws/dlsettings/apikey",    Admin, Audit | RouteFlags.Encrypted, c => DlSettings.SetKey(c.Body, out c.Status), 4 * KB),
            Get ("ws/ini",                  Nezo,  None, c => IniEdit.Handle("GET", null, false, out c.Status)),
            Post("ws/ini",                  Admin, Audit, c => IniEdit.Handle("POST", c.Body, false, out c.Status)),
            Post("ws/ini/preview",          Admin, ReadOnly, c => IniEdit.Handle("POST", c.Body, true, out c.Status)),
            Get ("ws/calib",                Nezo,  None, c => Calib.Handle("GET", null, out c.Status)),
            Post("ws/calib",                Admin, Audit, c => Calib.Handle("POST", c.Body, out c.Status)),
            Post("ws/open",                 Admin, Desktop, c => Api.OpenFolder(c.Query["what"], out c.Status)),
            Post("ws/reload",               Admin, None, c => { AppState.RefreshAsync(false); return Api.StatusJson(c); }),
            Post("ws/refresh",              Admin, None, c => { AppState.RefreshAsync(c.Query["download"] != "0"); return Api.StatusJson(c); }),   // API-kvótát fogyaszt
            Post("ws/refresh/cancel",       Admin, None, c => { AppState.CancelDownload(); return Api.StatusJson(c); }),

            // ---- munkaterületi, betöltött adattal
            Get ("ws/meta",                 Nezo,  Data, Api.Meta),
            Get ("ws/today",                Nezo,  Data, c => Api.Today(c.Data, AppState.S)),
            Get ("ws/series",               Nezo,  Data, c => Api.Series(c.Data, AppState.S, c.Query)),
            Get ("ws/days",                 Nezo,  Data, c => Api.Days(c.Data, c.Query["clean"] != "0")),
            File("ws/export.csv",           Nezo,  None, Api.ExportCsv),
            Post("ws/export",               Admin, Data | Desktop, c => Export.SaveWithDialog(c.Data, c.Query["raw"] == "1")),
            Get ("ws/rainevents",           Nezo,  Data, c => Analysis.RainEventsJson(c.Data, c.Query["clean"] != "0", AppState.S)),
            Get ("ws/events",               Nezo,  Data, c => Analysis.EventsJson(c.Data, AppState.S)),
            Get ("ws/records",              Nezo,  Data, Api.Records),
            Get ("ws/wind",                 Nezo,  Data, Api.Wind),
            Get ("ws/cloud",                Nezo,  Data, Api.CloudSeries),
            Get ("ws/cloud/now",            Nezo,  Data, c => Cloud.NowJson(c.Data, AppState.S)),
            Get ("ws/cloud/days",           Nezo,  Data, c => Cloud.DaysJson(c.Data, AppState.S)),
            Get ("ws/cloud/metar",          Nezo,  Data, c => Cloud.MetarJson(c.Data, AppState.S, AppState.L)),
            Post("ws/cloud/metar",          Admin, Data | Slow, Api.FetchMetar),
            Get ("ws/hourly",               Nezo,  Data, c => Analysis.HourlyJson(c.Data, c.Query["metric"] ?? "temp", c.Query["ranges"])),
            Get ("ws/quality",              Nezo,  Data, c => Analysis.QualityJson(c.Data, c.Query["ranges"])),
            Get ("ws/vars",                 Nezo,  Data, c => Analysis.VarsJson(c.Data, c.Query)),
            Get ("ws/at",                   Nezo,  Data, Api.At),
            Get ("ws/drought",              Nezo,  Data, c => Api.DroughtJson(c.Data)),
            Post("ws/drought/config",       Admin, Data | Audit, Api.DroughtConfig, BigBody),
            Post("ws/drought/reset",        Admin, Data | Audit, c => { DroughtStore.Save(DConfig.Defaults()); return Api.DroughtJson(c.Data); }),
            Post("ws/drought/preset",       Admin, Data | Audit, Api.DroughtPreset),
            Post("ws/drought/preset-delete", Admin, Data | Audit, c => { DroughtStore.DeletePreset(c.Query["kind"] ?? "", c.Query["name"] ?? ""); return Api.DroughtJson(c.Data); }),
            Get ("ws/presets",              Nezo,  Data, c => DroughtStore.Serialize(DroughtStore.Presets())),
        };

        static NotifyTargets Targets(ApiCall c) { if (c.Registry.Notify == null) throw new ApiError(404, "ismeretlen"); return c.Registry.Notify; }

        static readonly Dictionary<string, Route[]> ByName = All.GroupBy(r => r.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);

        /// <summary>A cím sora. <c>null</c>, ha nincs ilyen cím (<paramref name="status"/> = 404), vagy ezt a metódust nem fogadja (405).</summary>
        public static Route Find(string name, string method, out int status)
        {
            Route[] rs;
            if (!ByName.TryGetValue(name, out rs)) { status = 404; return null; }
            foreach (var r in rs) if (r.Method == method) { status = 200; return r; }
            status = 405;
            return null;
        }
    }
}
