#nullable disable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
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
    /// Az API címei (PLAN-3.0 6.5): <c>/api/ws/{id}/…</c> egy munkaterület végpontjai, <c>/api/sys/…</c> a rendszerszintűek (<see cref="SysApi"/>).
    /// Minden más – a 2.x <c>/api/…</c> címei is – 404. A munkaterületi kérés teljes ideje alatt él a <c>registry.Enter(id)</c> bérlete, így a
    /// munkaterület közben nem ürülhet ki, és a kód a saját környezetében fut. A hitelesítés és a kérés ellenőrzése (cookie, Host, Origin,
    /// X-Idojaras, törzsméret) ELŐBB, a szerverben történik (<see cref="Server"/>), minden címre egyformán.
    /// </summary>
    static class ApiRouter
    {
        const string WsPrefix = "/api/ws/", SysPrefix = "/api/sys/";

        /// <summary>Munkaterületi végpontok, amelyek POST-ot várnak, de semmit nem módosítanak (a kérés törzse csak bemenet).</summary>
        static readonly HashSet<string> WsReadOnlyPosts = new HashSet<string>(StringComparer.Ordinal) { "ini/preview" };

        public static ApiResponse Handle(WorkspaceRegistry registry, string path, NameValueCollection q, string method, string body)
        {
            string id, rest;
            if (path.StartsWith(SysPrefix, StringComparison.Ordinal))
                return SysApi.Handle(registry, path.Substring(SysPrefix.Length), q, method, body);
            if (!SplitWs(path, out id, out rest)) return NotFound();
            WorkspaceLease lease;
            try
            {
                if (registry.Find(id) == null) return NoWorkspace();
                registry.SetViewed(id);   // munkaterületi kérést csak a felület küld, mindig arra, amelyiket mutatja
                lease = registry.Enter(id);
            }
            catch (KeyNotFoundException) { return NoWorkspace(); }   // a keresés és a belépés között törölték
            using (lease) return Workspace(rest, q, method, body);
        }

        /// <summary>Módosít-e a kérés (az S4 szerepellenőrzése erre épül): a rendszerszintűeknél a <see cref="SysApi"/> táblája, a munkaterületieknél minden
        /// nem GET kérés, a <see cref="WsReadOnlyPosts"/> kivételével. Ismeretlen címre <c>true</c> (a szigorúbb válasz).</summary>
        public static bool Modifies(string path, string method)
        {
            string id, rest;
            if (path.StartsWith(SysPrefix, StringComparison.Ordinal)) return SysApi.Modifies(path.Substring(SysPrefix.Length), method);
            if (!SplitWs(path, out id, out rest)) return true;
            return method != "GET" && !WsReadOnlyPosts.Contains(rest);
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

        static ApiResponse Workspace(string rest, NameValueCollection q, string method, string body)
        {
            var latestZip = rest == "backup/latest.zip" ? BackupService.Latest() : null;
            if (latestZip != null)   // böngészős módban a legutóbbi mentés letöltésként
                return new ApiResponse { Body = BackupService.CopyBytes(latestZip, q["full"] == "1"), Type = "application/zip", FileName = BackupService.CopyName(latestZip, q["full"] == "1") };
            if (rest == "export.csv")   // böngészős módban letöltésként adjuk
                return new ApiResponse
                {
                    Body = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Export.DailyCsv(AppState.Data, q["raw"] == "1"))).ToArray(),
                    Type = "text/csv; charset=utf-8", FileName = Export.FileName()
                };
            int status;
            string json = Api.Handle(rest, q, method, body, out status);
            return ApiResponse.Json(json, status);
        }

        internal static ApiResponse NotFound() { return ApiResponse.Json("{\"error\":\"ismeretlen\"}", 404); }
        static ApiResponse NoWorkspace() { return ApiResponse.Json("{\"error\":\"Nincs ilyen munkaterület.\"}", 404); }
    }
}
