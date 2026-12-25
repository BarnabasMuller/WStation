#nullable disable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Text;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>Egy API-válasz: állapotkód, törzs, típus, és letöltésnél a fájlnév.</summary>
    sealed class ApiResponse
    {
        public int Status = 200;
        public byte[] Body;
        public string Type = "application/json; charset=utf-8";
        /// <summary>Ha nem <c>null</c>: letöltésként (Content-Disposition) adandó, ezzel a fájlnévvel.</summary>
        public string FileName;

        public static ApiResponse Json(string json, int status = 200) { return new ApiResponse { Status = status, Body = Encoding.UTF8.GetBytes(json) }; }
        public string Text { get { return Encoding.UTF8.GetString(Body); } }
    }

    /// <summary>
    /// Az API címei (PLAN-3.0 6.5): <c>/api/ws/{id}/…</c> egy munkaterület végpontjai, <c>/api/sys/…</c> a rendszerszintűek. A végpontok a
    /// <see cref="RouteTable"/>-ben vannak; minden más – a 2.x <c>/api/…</c> címei is – 404. A munkaterületi kérés teljes ideje alatt él a
    /// <c>registry.Enter(id)</c> bérlete, így a munkaterület közben nem ürülhet ki, és a kód a saját környezetében fut. A kérés ellenőrzése ELŐBB
    /// történik (<see cref="ApiGate"/>), minden címre egyformán.
    /// </summary>
    static class ApiRouter
    {
        const string WsPrefix = "/api/ws/", SysPrefix = "/api/sys/";

        /// <summary>Kérés a kapu nélkül (tesztek): cím, metódus, szerep, futtatás.</summary>
        public static ApiResponse Handle(WorkspaceRegistry registry, string path, NameValueCollection q, string method, string body, Role role = Role.Admin)
        {
            string id; int status;
            var route = Match(path, method, out id, out status);
            if (route == null) return NoRoute(status);
            return role < route.Role ? Forbidden() : Run(registry, route, id, q, body, role);
        }

        /// <summary>A címhez tartozó sor; <c>null</c>, ha nincs (404) vagy más metódust vár (405). Munkaterületi címnél az <paramref name="id"/> az azonosító.</summary>
        public static Route Match(string path, string method, out string id, out int status)
        {
            string rest;
            id = null; status = 404;
            if (path == null) return null;
            if (path.StartsWith(SysPrefix, StringComparison.Ordinal)) return RouteTable.Find("sys/" + path.Substring(SysPrefix.Length), method, out status);
            return SplitWs(path, out id, out rest) ? RouteTable.Find("ws/" + rest, method, out status) : null;
        }

        /// <summary>Az ellenőrzött kérés futtatása a saját munkaterületében (a rendszerszintűé az alapban).</summary>
        public static ApiResponse Run(WorkspaceRegistry registry, Route route, string id, NameValueCollection q, string body, Role role, string session = null, AuditLog audit = null)
        {
            WorkspaceLease lease;
            try
            {
                if (id != null)
                {
                    if (registry.Find(id) == null) return NoWorkspace();
                    registry.SetViewed(id);   // munkaterületi kérést csak a felület küld, mindig arra, amelyiket mutatja
                }
                lease = registry.Enter(id ?? WorkspaceRegistry.BaseId);
            }
            catch (KeyNotFoundException) { return NoWorkspace(); }   // a keresés és a belépés között törölték
            using (lease) return Run(route, new ApiCall { Registry = registry, Query = q, Method = route.Method, Body = body, Role = role, Session = session, Audit = audit });
        }

        /// <summary>A kezelő a már belépett környezetben; a kivételekből érthető hibaválasz lesz.</summary>
        public static ApiResponse Run(Route route, ApiCall c)
        {
            try
            {
                c.Data = AppState.Data;
                if (route.Has(RouteFlags.NeedsData) && c.Data == null) return ApiResponse.Json(Api.StatusJson(c), 503);
                return route.Run(c);
            }
            catch (ApiError e) { return Error(e.Status, e.Message); }
            // a nyilvántartás saját ellenőrzése (pl. két egyidejű, azonos nevű létrehozás); az üzenete nem kész mondat, ezért nem adjuk tovább
            catch (ArgumentException) when (route.Name.StartsWith("sys/", StringComparison.Ordinal)) { return Error(400, "Érvénytelen kérés."); }
            catch (Exception ex)
            {
                // a részlet (veremkivonat, útvonal) csak a hibanaplóba megy; a válaszban lévő azonosítóval kereshető meg
                string hibaId = Guid.NewGuid().ToString("N").Substring(0, 8);
                AppState.Log("[" + hibaId + "] " + route.Method + " " + route.Name + ": " + ex);
                string msg = ex is IOException || ex is UnauthorizedAccessException
                    ? "Egy fájl most nem írható vagy nem olvasható (másik program használja, vagy nincs hozzá jog). Próbáld újra."
                    : "Váratlan hiba történt. A részletek a hibanaplóban vannak.";
                return ApiResponse.Json(new JW().Obj().P("error", msg).P("id", hibaId).End().ToString(), 500);
            }
        }

        /// <summary>Módosít-e a kérés; ismeretlen címre <c>true</c> (a szigorúbb válasz).</summary>
        public static bool Modifies(string path, string method)
        {
            string id; int status;
            var r = Match(path, method, out id, out status);
            return r == null || r.Modifies;
        }

        /// <summary>„/api/ws/{id}/{rest}” felbontása; az id csak <c>[a-z0-9]{1,16}</c> lehet, a rest nem üres.</summary>
        internal static bool SplitWs(string path, out string id, out string rest)
        {
            id = rest = null;
            if (path == null || !path.StartsWith(WsPrefix, StringComparison.Ordinal)) return false;
            int slash = path.IndexOf('/', WsPrefix.Length);
            if (slash < 0 || slash == path.Length - 1) return false;
            string cand = path.Substring(WsPrefix.Length, slash - WsPrefix.Length);
            if (!WorkspaceRegistry.IsValidId(cand)) return false;
            id = cand;
            rest = path.Substring(slash + 1);
            return true;
        }

        internal static ApiResponse Error(int status, string message) { return ApiResponse.Json(new JW().Obj().P("error", message).End().ToString(), status); }
        internal static ApiResponse NoRoute(int status) { return Error(status, status == 405 ? "Ez a cím ezt a műveletet nem fogadja." : "ismeretlen"); }
        internal static ApiResponse Forbidden() { return Error(403, "Ehhez rendszergazdai belépés kell."); }
        static ApiResponse NoWorkspace() { return Error(404, "Nincs ilyen munkaterület."); }
    }
}
