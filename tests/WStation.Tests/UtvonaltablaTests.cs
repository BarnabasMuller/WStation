using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using WStation.Core;
using WStation.Core.Common;
using Xunit;

namespace WStation.Tests
{
    /// <summary>4.1 (PLAN-3.0 10.4, 14.4): az útvonaltábla, a kapu és a szerepek.</summary>
    public class UtvonaltablaTests
    {
        const string Kulcs = "TESZT-KULCS-utvonal-0123456789";

        sealed class ProbaAuth : IAuth
        {
            public Role Szerep = Role.Admin; public bool Nyilvanos = true, Friss = true;
            public Role Authenticate(ApiRequest r) => Szerep;
            public bool AllowsPublic => Nyilvanos;
            public bool Confirmed(ApiRequest r) => Friss;
            public string DeniedMessage => "Jelentkezz be.";
        }

        static WorkspaceRegistry Ures()
        {
            string d = TesztKornyezet.UjMappa("utvonal"); Directory.CreateDirectory(d); Layout.For(d).Ensure();
            return new WorkspaceRegistry(d, true, w => w.Status = "ready");
        }

        static ApiRequest Keres(string cim, string metodus = "GET", string? torzs = "{}") => new()
        {
            Path = cim, RawPath = cim, Method = metodus, Query = new NameValueCollection(), OwnHeader = "1", OwnOrigins = new[] { "http://localhost:1" }, Loopback = true,
            Body = torzs == null ? null : new MemoryStream(Encoding.UTF8.GetBytes(torzs)), ContentLength = torzs?.Length ?? -1
        };
        static string Cim(Route r) => "/api/" + (r.Name.StartsWith("ws/") ? "ws/alap/" + r.Name[3..] : r.Name);

        [Fact]
        public void A_tabla_rendben_van()
        {
            Assert.Equal(RouteTable.All.Count, RouteTable.All.Select(r => r.Method + " " + r.Name).Distinct().Count());
            foreach (var r in RouteTable.All)
            {
                Assert.True(r.Name.StartsWith("ws/") || r.Name.StartsWith("sys/"), r.Name);
                Assert.Contains(r.Method, new[] { "GET", "POST" });
                Assert.Equal(r.Method == "POST", r.MaxBody > 0);
                Assert.False(r.Has(RouteFlags.DesktopOnly) && r.Has(RouteFlags.ServerOnly), r.Name);
                if (r.Method == "GET") Assert.False(r.Has(RouteFlags.Audit | RouteFlags.ReadOnly), r.Name);
            }
            // amit néző módosíthat: csak a saját felülete (10.4) – ha ez a lista bővül, legyen szándékos
            Assert.Equal(new[] { "sys/clienterror", "sys/notifications/read", "sys/workspaces/select", "ws/ui" }, RouteTable.All.Where(r => r.Modifies && r.Role != Role.Admin).Select(r => r.Name).OrderBy(x => x, StringComparer.Ordinal));
            Assert.Equal(new[] { "sys/info", "sys/langs" }, RouteTable.All.Where(r => r.Role == Role.Nyilvanos).Select(r => r.Name));
        }

        [Fact]
        public void Nezokent_minden_admin_cim_403_munkamenet_nelkul_minden_401()
        {
            var reg = Ures(); var auth = new ProbaAuth { Szerep = Role.Nezo };
            var kapu = new ApiGate(reg, auth, false);
            var szerverKapu = new ApiGate(reg, auth, true);
            foreach (var r in RouteTable.All.Where(r => r.Role == Role.Admin)) Assert.True((r.Has(RouteFlags.ServerOnly) ? szerverKapu : kapu).Handle(Keres(Cim(r), r.Method)).Status == 403, r.Name);
            foreach (var r in RouteTable.All.Where(r => r.Role == Role.Nezo && r.Method == "GET")) Assert.True(kapu.Handle(Keres(Cim(r))).Status is 200 or 503, r.Name);
            Assert.Equal(200, kapu.Handle(Keres("/api/ws/alap/ui", "POST")).Status);

            auth.Szerep = Role.Nyilvanos;
            foreach (var r in RouteTable.All) Assert.True(kapu.Handle(Keres(Cim(r), r.Method)).Status == (r.Role == Role.Nyilvanos ? 200 : 401), r.Name);
            Assert.Equal(401, kapu.Handle(Keres("/api/nincs")).Status);            // nem árulja el, hogy nincs ilyen cím
            auth.Nyilvanos = false;
            Assert.Equal(401, kapu.Handle(Keres("/api/sys/info")).Status);
        }

        [Fact]
        public void Metodus_fejlec_eredet_meret_es_jelzok()
        {
            var reg = Ures(); var auth = new ProbaAuth();
            var kapu = new ApiGate(reg, auth, false); var szerver = new ApiGate(reg, auth, true);
            foreach (var r in RouteTable.All.GroupBy(r => r.Name))
                foreach (var m in new[] { "GET", "POST", "PUT", "DELETE" }.Except(r.Select(x => x.Method))) Assert.True(kapu.Handle(Keres(Cim(r.First()), m)).Status == 405, m + " " + r.Key);

            int Post(Action<ApiRequest> a, string cim = "/api/ws/alap/ui", ApiGate? k = null) { var q = Keres(cim, "POST"); a(q); return (k ?? kapu).Handle(q).Status; }
            Assert.Equal(200, Post(q => q.Origin = "http://localhost:1"));
            Assert.Equal(403, Post(q => q.Origin = "http://pelda.hu"));
            Assert.Equal(403, Post(q => q.OwnHeader = null));
            Assert.Equal(404, Post(q => q.RawPath = "/api/ws/x/../alap/ui"));
            // túl nagy törzs, bejelentett és be nem jelentett hosszal is
            string nagy = "{\"a\":\"" + new string('x', 1024 * 1024) + "\"}";
            Assert.Equal(413, Post(q => { q.Body = new MemoryStream(Encoding.UTF8.GetBytes(nagy)); q.ContentLength = -1; }));
            Assert.Equal(413, Post(q => q.ContentLength = nagy.Length));

            // a csak asztali címek a szerveren nincsenek
            foreach (var r in RouteTable.All.Where(r => r.Has(RouteFlags.DesktopOnly))) Assert.True(szerver.Handle(Keres(Cim(r), r.Method)).Status == 404, r.Name);
            Assert.Equal(200, szerver.Handle(Keres("/api/ws/alap/status")).Status);
            // kényes művelet friss jelszó nélkül
            auth.Friss = false;
            foreach (var r in RouteTable.All.Where(r => r.Has(RouteFlags.Sudo))) Assert.True((r.Has(RouteFlags.ServerOnly) ? szerver : kapu).Handle(Keres(Cim(r), r.Method)).Status == 403, r.Name);
        }

        [Fact]
        public void A_nezo_nem_lat_utvonalat_es_sajat_felulet_beallitasa_van()
        {
            var reg = Ures(); string home = reg.Home;
            ApiResponse Kuld(Role sz, string cim, string? torzs = null) => ApiRouter.Handle(reg, cim, new NameValueCollection(), torzs == null ? "GET" : "POST", torzs, sz);
            Assert.Contains("\"dir\"", Kuld(Role.Admin, "/api/ws/alap/status").Text);
            Assert.DoesNotContain("\"dir\"", Kuld(Role.Nezo, "/api/ws/alap/status").Text);
            var ws = reg.Open("alap"); ws.Status = "error"; ws.Message = "Hiba: " + home;
            Assert.DoesNotContain(Path.GetFileName(home), Kuld(Role.Nezo, "/api/ws/alap/status").Text);

            Assert.Equal(200, Kuld(Role.Admin, "/api/ws/alap/ui", "{\"theme\":\"admin\"}").Status);
            Assert.Equal("{}", Kuld(Role.Nezo, "/api/ws/alap/ui").Text);
            Assert.Equal(200, Kuld(Role.Nezo, "/api/ws/alap/ui", "{\"theme\":\"nezo\"}").Status);
            Assert.Contains("admin", Kuld(Role.Admin, "/api/ws/alap/ui").Text);
            Assert.Contains("nezo", Kuld(Role.Nezo, "/api/ws/alap/ui").Text);

            string b = reg.Create("Másik").Id;
            Assert.Equal(200, Kuld(Role.Nezo, "/api/sys/workspaces/select", "{\"id\":\"" + b + "\"}").Status);
            string Valasztott(Role sz) => JsonDocument.Parse(Kuld(sz, "/api/sys/workspaces").Text).RootElement.GetProperty("selected").GetString()!;
            Assert.Equal((b, "alap"), (Valasztott(Role.Nezo), Valasztott(Role.Admin)));
        }

        [Fact]
        public void A_nem_vart_hiba_reszlete_csak_a_naploba_kerul()
        {
            var ws = Ures().Open("alap");
            using (Ctx.Enter(ws))
                foreach (var (ex, vart) in new (Exception, string)[] { (new InvalidOperationException(@"C:\titkos\hely"), "Váratlan hiba"), (new IOException(@"C:\titkos\hely"), "Egy fájl most nem") })
                {
                    var v = ApiRouter.Run(new Route { Name = "ws/x", Method = "GET", Run = _ => throw ex }, new ApiCall());
                    Assert.Equal(500, v.Status);
                    var j = JsonDocument.Parse(v.Text).RootElement;
                    Assert.StartsWith(vart, j.GetProperty("error").GetString());
                    Assert.DoesNotContain("titkos", v.Text); Assert.DoesNotContain("Exception", v.Text);
                    string naplo = File.ReadAllText(ws.L.ErrorLog);
                    Assert.Contains("[" + j.GetProperty("id").GetString() + "] GET ws/x", naplo); Assert.Contains("titkos", naplo);
                }
        }

        // ------------------------------------------------------------------ betöltött adattal, mindegyik GET

        static Dictionary<string, string> Lenyomat(string dir) => Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(dir, f), f => { using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return Convert.ToHexString(SHA256.HashData(s)); });

        [Fact]
        public void Egy_GET_sem_modosit_fajlt_es_egyik_valaszban_sincs_titok()
        {
            string dir = TesztKornyezet.UjMappa("getek");
            var l = Layout.For(dir); l.Ensure(); Directory.CreateDirectory(l.DlApp);
            File.WriteAllText(l.DlIni, "ApiKey=" + Kulcs + "\r\nStationId=ITESZT1\r\nMentesNaponta=0\r\n", new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(l.App, "titkok.json"), "{\"a\":\"SZELEP-TITOK\"}");
            var sb = new StringBuilder(BetoltesTests.Fejlec + "\r\n");
            for (int i = 0; i < 2000; i++) sb.Append(BetoltesTests.Sor(1767222000L + i * 300));
            File.WriteAllText(Path.Combine(l.Data, "idojaras_adatok.csv"), sb.ToString(), new UTF8Encoding(true));
            var reg = new WorkspaceRegistry(dir, loader: _ => { });
            reg.Notify = new NotifyTargets(l);   // mint a szerveren: a csak szerveres címek is válaszoljanak
            var ws = reg.Open("alap"); ws.backupChecked = true;
            using (Ctx.Enter(ws)) { AppState.RefreshAsync(false); for (int i = 0; i < 600 && (ws.Status == "loading" || Volatile.Read(ref ws.busy) != 0); i++) Thread.Sleep(50); }
            Assert.True(ws.Status == "ready", ws.Message);

            var elott = Lenyomat(dir);
            foreach (var r in RouteTable.All.Where(r => r.Method == "GET"))
                foreach (var sz in new[] { Role.Admin, Role.Nezo })
                {
                    var v = ApiRouter.Handle(reg, Cim(r), new NameValueCollection(), "GET", null, sz);
                    int vart = sz < r.Role ? 403 : r.Name == "ws/backup/latest.zip" ? 404 : 200;
                    Assert.True(v.Status == vart, r.Name + ": " + v.Status + " " + v.Text);
                    Assert.False(v.Text.Contains(Kulcs) || v.Text.Contains("SZELEP-TITOK"), r.Name);
                    if (sz == Role.Nezo) Assert.False(v.Text.Contains(Path.GetFileName(dir)), r.Name + ": útvonal a néző válaszában");
                }
            var utana = Lenyomat(dir);
            Assert.Equal(elott.OrderBy(x => x.Key, StringComparer.Ordinal), utana.OrderBy(x => x.Key, StringComparer.Ordinal));
        }
    }
}
