using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using WStation.Core;
using WStation.Core.Common;
using Xunit;

namespace WStation.Tests
{
    /// <summary>
    /// 2.3 – API-címek és felület (PLAN-3.0 6.5): az útvonalak, a hitelesítés minden új címen, a munkaterületek kezelése, és hogy két
    /// munkaterület írása nem keveredik. Minden adat és kulcs kitalált; minden mappa ideiglenes.
    /// </summary>
    public class ApiCimekTests
    {
        const string Kulcs = "TESZT-KULCS-0123456789abcdef";

        static WorkspaceRegistry Uj(string? otthon = null)
        {
            otthon ??= TesztKornyezet.UjMappa("cimek");
            Directory.CreateDirectory(otthon);
            Layout.For(otthon).Ensure();
            return new WorkspaceRegistry(otthon, true, w => w.Status = "ready");
        }

        static NameValueCollection Q(string s = "")
        {
            var q = new NameValueCollection();
            foreach (var p in s.Split('&', StringSplitOptions.RemoveEmptyEntries)) { int i = p.IndexOf('='); q.Add(p[..i], p[(i + 1)..]); }
            return q;
        }

        static ApiResponse Get(WorkspaceRegistry r, string path) => ApiRouter.Handle(r, path, Q(), "GET", null);
        static ApiResponse Post(WorkspaceRegistry r, string path, object? body) => ApiRouter.Handle(r, path, Q(), "POST", body as string ?? JsonSerializer.Serialize(body));
        static string Hiba(ApiResponse r) => JsonDocument.Parse(r.Text).RootElement.GetProperty("error").GetString()!;

        static string Letrehoz(WorkspaceRegistry r, string nev, string kulcs = Kulcs, string allomas = "ITESZT1")
        {
            var v = Post(r, "/api/sys/workspaces", new { name = nev, apiKey = kulcs, stationId = allomas });
            Assert.True(v.Status == 200, v.Text);
            return JsonDocument.Parse(v.Text).RootElement.GetProperty("created").GetString()!;
        }

        // ------------------------------------------------------------------ útvonalak

        [Theory]
        [InlineData("/api/status")]                 // a 2.x címei megszűntek
        [InlineData("/api/export.csv")]
        [InlineData("/api/backup/latest.zip")]
        [InlineData("/api/schedule")]
        [InlineData("/api/langs")]
        [InlineData("/api/ws/alap")]
        [InlineData("/api/ws/alap/")]
        [InlineData("/api/ws//status")]
        [InlineData("/api/ws/../status")]
        [InlineData("/api/ws/ALAP/status")]
        [InlineData("/api/ws/a-b/status")]
        [InlineData("/api/ws/a b/status")]
        [InlineData("/api/ws/%61lap/status")]
        [InlineData("/api/ws/abcdefghijklmnopq/status")]   // 17 karakter
        [InlineData("/api/ws/á/status")]
        [InlineData("/api/ws/nincs/status")]        // helyes alakú, de ismeretlen
        [InlineData("/api/ws/nincs/export.csv")]
        [InlineData("/api/sys/")]
        [InlineData("/api/sys/nincsilyen")]
        [InlineData("/api/WS/alap/status")]
        public void Rossz_ismeretlen_es_regi_cim_404(string cim)
        {
            var r = Uj();
            Assert.Equal(404, Get(r, cim).Status);
            // 4.1: a metódus vizsgálata a munkaterület keresése előtt van (a két „nincs” végpont csak GET-et fogad)
            Assert.Equal(cim.Contains("/nincs/") ? 405 : 404, Post(r, cim, "{}").Status);
        }

        [Theory]
        [InlineData("nincsilyen")]
        [InlineData("../sys/info")]
        [InlineData("schedule")]       // az ütemezés rendszerszintű: munkaterületről nem állítható
        [InlineData("update")]
        [InlineData("langs")]
        [InlineData("status/")]
        [InlineData("Status")]
        public void Munkaterulet_ismeretlen_vegpontja_404(string vegpont)
        {
            var r = Uj();   // 4.1: adat nélkül is 404 (a 2.x ilyenkor 503-at adott)
            Assert.Equal(404, Get(r, "/api/ws/alap/" + vegpont).Status);
            Assert.Equal(404, Post(r, "/api/ws/alap/" + vegpont, "{}").Status);
        }

        [Fact]
        public void Jo_cimek_valaszolnak_es_a_modositok_meg_vannak_jelolve()
        {
            var r = Uj();
            Assert.Equal(200, Get(r, "/api/ws/alap/status").Status);
            Assert.Equal(200, Get(r, "/api/ws/alap/ui").Status);
            Assert.Equal(200, Get(r, "/api/sys/info").Status);
            Assert.Equal(405, Get(r, "/api/sys/workspaces/delete").Status);
            Assert.False(ApiRouter.Modifies("/api/sys/workspaces", "GET"));
            Assert.True(ApiRouter.Modifies("/api/sys/workspaces", "POST"));
            foreach (var n in new[] { "schedule", "update", "workspaces/rename", "workspaces/delete", "workspaces/select" }) Assert.True(ApiRouter.Modifies("/api/sys/" + n, "POST"));
            Assert.False(ApiRouter.Modifies("/api/ws/alap/ui", "GET"));
            Assert.True(ApiRouter.Modifies("/api/ws/alap/ui", "POST"));
            Assert.False(ApiRouter.Modifies("/api/ws/alap/ini/preview", "POST"));
            Assert.True(ApiRouter.Modifies("/api/ismeretlen", "GET"));
        }

        // ------------------------------------------------------------------ hitelesítés (a valódi szerveren)

        [Fact]
        public async Task Minden_uj_cim_vedett()
        {
            var reg = Uj();
            string id = Letrehoz(reg, "Másik");
            var s = new Server { Registry = reg };
            s.Start(0);
            try
            {
                using var http = new HttpClient(new HttpClientHandler { UseCookies = false });
                async Task<int> Kuld(string cim, bool post, bool cookie = true, string? fej = "1", string? origin = null, string? host = null)
                {
                    using var m = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, s.Url.TrimEnd('/') + cim);
                    if (post) m.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                    if (cookie) m.Headers.Add("Cookie", "wst_" + s.Port + "=" + s.Token);
                    if (fej != null) m.Headers.Add("X-Idojaras", fej);
                    if (origin != null) m.Headers.Add("Origin", origin);
                    // Az idegen Host-ú kérés külön kapcsolaton megy: a kezelt (linuxos) HttpListener maga utasítja el és bontja a kapcsolatot,
                    // és ha a következő kérés ugyanarra a kapcsolatra kerülne, versenyhelyzet miatt hibás, 200-as státuszú válasz jöhetne.
                    if (host != null) { m.Headers.Host = host; m.Headers.ConnectionClose = true; }
                    using var v = await http.SendAsync(m);
                    return (int)v.StatusCode;
                }
                string[] olvas = { "/api/sys/info", "/api/sys/langs", "/api/sys/workspaces", "/api/sys/workspaces/known", "/api/ws/alap/status", "/api/ws/" + id + "/status", "/api/ws/" + id + "/ui" };
                string[] ir = { "/api/sys/schedule", "/api/sys/update", "/api/sys/workspaces", "/api/sys/workspaces/rename", "/api/sys/workspaces/delete", "/api/sys/workspaces/select", "/api/ws/" + id + "/ui", "/api/ws/alap/store/naplo" };
                foreach (var c in olvas)
                {
                    Assert.Equal(200, await Kuld(c, false));
                    Assert.Equal(401, await Kuld(c, false, cookie: false));
                    Assert.NotEqual(200, await Kuld(c, false, host: "pelda.hu"));
                }
                foreach (var c in ir.Concat(new[] { "/api/ws/" + id + "/export.csv", "/api/ws/" + id + "/backup/latest.zip" }))
                {
                    Assert.Equal(401, await Kuld(c, true, cookie: false));
                    Assert.Equal(403, await Kuld(c, true, fej: null));
                    Assert.Equal(403, await Kuld(c, true, origin: "http://pelda.hu"));
                    Assert.NotEqual(200, await Kuld(c, true, host: "pelda.hu"));
                }
                // a hitelesítés a cím vizsgálata előtt van: ismeretlen címről sem árul el semmit
                Assert.Equal(401, await Kuld("/api/ws/nincs/status", false, cookie: false));
                Assert.Equal(404, await Kuld("/api/ws/nincs/status", false));
                Assert.Equal(404, await Kuld("/api/status", false));

                // „..” és kódolt alakok nyersen küldve (a HttpClient már a küldés előtt átírná)
                Assert.Equal(200, await Nyers(s, "/api/ws/alap/status"));   // a nyers kérés eljut a kiszolgálóig, nem a figyelő utasítja el
                foreach (var c in new[] { "/api/ws/alap/../alap/status", "/api/ws/x/../alap/status", "/api/ws/%2e%2e/alap/status", "/api/ws/%61lap/status", "/api//ws/alap/status", "/api/ws/alap/%2e%2e/%2e%2e/sys/info" })
                {
                    int st = await Nyers(s, c);
                    Assert.True(st == 404 || st == 400, c + " → " + st);
                }
            }
            finally { s.Stop(); }
        }

        static async Task<int> Nyers(Server s, string cim)
        {
            using var c = new TcpClient();
            await c.ConnectAsync("localhost", s.Port);   // névvel: Linuxon a HttpListener a localhost-nak csak az egyik címén (::1 vagy 127.0.0.1) figyel
            using var st = c.GetStream();
            await st.WriteAsync(Encoding.ASCII.GetBytes("GET " + cim + " HTTP/1.1\r\nHost: localhost:" + s.Port + "\r\nCookie: wst_" + s.Port + "=" + s.Token + "\r\nConnection: close\r\n\r\n"));
            using var rd = new StreamReader(st, Encoding.ASCII);
            return int.Parse((await rd.ReadLineAsync())!.Split(' ')[1]);
        }

        // ------------------------------------------------------------------ munkaterületek kezelése

        [Fact]
        public void Letrehozas_az_alap_nyelvet_egysegeit_temajat_viszi_at_a_kulcsot_nem()
        {
            var r = Uj();
            const string alapKulcs = "ALAP-KULCS-0000000000";
            Directory.CreateDirectory(Path.GetDirectoryName(Layout.For(r.Home).DlIni)!);
            File.WriteAllText(Layout.For(r.Home).DlIni, "ApiKey=" + alapKulcs + "\r\nStationId=IALAP1\r\n", new UTF8Encoding(true));
            Assert.Equal(200, Post(r, "/api/ws/alap/ui", new { lang = "de", theme = "dark", minFont = 16, units = new { temp = "F", rain = "in" }, tab = "eso", formulas = new[] { new { name = "titkos" } } }).Status);
            string id = Letrehoz(r, "Nyaraló");

            using var ui = JsonDocument.Parse(Get(r, "/api/ws/" + id + "/ui").Text);
            Assert.Equal(new[] { "lang", "minFont", "theme", "units" }, ui.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(x => x, StringComparer.Ordinal));
            Assert.Equal("de", ui.RootElement.GetProperty("lang").GetString());
            Assert.Equal(16, ui.RootElement.GetProperty("minFont").GetInt32());
            Assert.Equal("F", ui.RootElement.GetProperty("units").GetProperty("temp").GetString());

            string ini = File.ReadAllText(Layout.For(r.Find(id).Folder).DlIni);
            Assert.Contains("ApiKey=" + Kulcs, ini);
            Assert.Contains("StationId=ITESZT1", ini);
            Assert.Contains("Nyelv=de", ini);
            Assert.DoesNotContain(alapKulcs, ini);
            Assert.DoesNotContain("IALAP1", ini);
            // az alap beállításfájlja érintetlen
            Assert.DoesNotContain(Kulcs, File.ReadAllText(Layout.For(r.Home).DlIni));
        }

        [Fact]
        public void A_kulcs_csak_a_beallitasfajlba_kerul()
        {
            var r = Uj();
            var jo = Post(r, "/api/sys/workspaces", new { name = "Kulcsos", apiKey = Kulcs, stationId = "ITESZT1" });
            Assert.Equal(200, jo.Status);
            string id = JsonDocument.Parse(jo.Text).RootElement.GetProperty("created").GetString()!;
            const string rossz = "ROSSZ KULCS <TITOK-77>";
            var valaszok = new List<string>
            {
                jo.Text,
                Post(r, "/api/sys/workspaces", new { name = "B", apiKey = rossz, stationId = "ITESZT1" }).Text,
                Post(r, "/api/sys/workspaces", new { name = "C", apiKey = Kulcs, stationId = "!!" }).Text,
                Post(r, "/api/sys/workspaces", "{\"name\":\"D\",\"apiKey\":\"" + Kulcs + "\",").Text,   // csonka JSON
                Post(r, "/api/sys/workspaces", new { name = "Kulcsos", apiKey = Kulcs, stationId = "ITESZT1" }).Text,
                Get(r, "/api/sys/workspaces").Text, Get(r, "/api/sys/info").Text,
            };
            foreach (var v in new[] { "status", "ui", "ini", "dlsettings", "changelog", "alerts" }) valaszok.Add(Get(r, "/api/ws/" + id + "/" + v).Text);
            Assert.All(valaszok, v => { Assert.DoesNotContain(Kulcs, v); Assert.DoesNotContain("TITOK-77", v); });

            string iniUt = Layout.For(r.Find(id).Folder).DlIni;
            var hol = Directory.GetFiles(r.Home, "*", SearchOption.AllDirectories).Where(f => { string t = File.ReadAllText(f); return t.Contains(Kulcs) || t.Contains("TITOK-77"); });
            Assert.Equal(new[] { Path.GetFullPath(iniUt) }, hol.Select(Path.GetFullPath));
            Assert.Equal(2, r.List().Count);   // a hibás kérések nem hoztak létre semmit
        }

        [Theory]
        [InlineData("", Kulcs, "ITESZT1")]
        [InlineData("   ", Kulcs, "ITESZT1")]
        [InlineData("alap", Kulcs, "ITESZT1")]                 // foglalt név, kis-nagybetűtől függetlenül
        [InlineData("a\u0001b", Kulcs, "ITESZT1")]
        [InlineData("N", "", "ITESZT1")]
        [InlineData("N", "rovid", "ITESZT1")]
        [InlineData("N", "ABCDEFGH\r\nStationId=X", "ITESZT1")]   // sortöréssel új beállítássort csempészne be
        [InlineData("N", Kulcs, "")]
        [InlineData("N", Kulcs, "I=1")]
        [InlineData("N", Kulcs, "..\\..")]
        public void Hibas_adattal_nem_jon_letre(string nev, string kulcs, string allomas)
        {
            var r = Uj();
            var v = Post(r, "/api/sys/workspaces", new { name = nev, apiKey = kulcs, stationId = allomas });
            Assert.Equal(400, v.Status);
            Assert.EndsWith(".", Hiba(v));
            Assert.Single(r.List());
            string mt = Path.Combine(r.Home, WorkspaceRegistry.WorkspacesDirName);
            Assert.True(!Directory.Exists(mt) || Directory.GetFileSystemEntries(mt).Length == 0);
        }

        [Fact]
        public void Atnevezes_torles_es_valasztas()
        {
            var r = Uj();
            string id = Letrehoz(r, "Első");
            JsonElement Lista() => JsonDocument.Parse(Get(r, "/api/sys/workspaces").Text).RootElement;
            Assert.Equal("alap", Lista().GetProperty("selected").GetString());

            Assert.Equal(200, Post(r, "/api/sys/workspaces/select", new { id }).Status);
            Assert.Equal(id, Lista().GetProperty("selected").GetString());
            Assert.Contains(id, File.ReadAllText(Path.Combine(r.Home, Layout.AppName, "felulet.json")));   // az alap felületi beállításai között
            Assert.Equal(404, Post(r, "/api/sys/workspaces/select", new { id = "nincs" }).Status);

            Assert.Equal(200, Post(r, "/api/sys/workspaces/rename", new { id, name = "Új név" }).Status);
            Assert.Equal("Új név", r.Find(id).Name);
            Assert.Equal(400, Post(r, "/api/sys/workspaces/rename", new { id, name = "Alap" }).Status);
            Assert.Equal(404, Post(r, "/api/sys/workspaces/rename", new { id = "../x", name = "Z" }).Status);

            string mappa = r.Find(id).Folder;
            Assert.Equal(400, Post(r, "/api/sys/workspaces/delete", new { id = "alap" }).Status);
            Assert.Equal(200, Post(r, "/api/sys/workspaces/delete", new { id }).Status);
            Assert.False(Directory.Exists(mappa));
            var maradt = Assert.Single(Directory.GetDirectories(Path.Combine(r.Home, WorkspaceRegistry.WorkspacesDirName)));
            Assert.StartsWith(WorkspaceRegistry.DeletedPrefix, Path.GetFileName(maradt));
            Assert.Contains("ApiKey=" + Kulcs, File.ReadAllText(Layout.For(maradt).DlIni));   // az adatok megvannak
            Assert.Equal("alap", Lista().GetProperty("selected").GetString());   // a mentett munkaterület már nincs meg: az alap nyílik
            Assert.Equal(404, Get(r, "/api/ws/" + id + "/ui").Status);
        }

        [Fact]
        public void Mappautvonal_nincs_a_rendszervalaszokban_es_a_serult_lista_jelzodik()
        {
            var r0 = Uj();
            string home = r0.Home;
            File.WriteAllText(r0.FilePath, "{ez nem json");
            var r = Uj(home);
            foreach (var c in new[] { "/api/sys/info", "/api/sys/workspaces" })
            {
                string t = Get(r, c).Text.Replace("\\\\", "\\");
                Assert.DoesNotContain(Path.GetFileName(home), t);
                Assert.DoesNotContain(":\\", t);
            }
            string nev = JsonDocument.Parse(Get(r, "/api/sys/workspaces").Text).RootElement.GetProperty("corruptCopy").GetString()!;
            Assert.Equal(Path.GetFileName(r.CorruptCopy), nev);
        }

        // ------------------------------------------------------------------ korábbi kulcsok és állomások (2.4)

        const string Kulcs2 = "MASODIK-KULCS-9876543210zyxw";

        static JsonElement Ismert(WorkspaceRegistry r)
        {
            var v = Get(r, "/api/sys/workspaces/known");
            Assert.Equal(200, v.Status);
            foreach (var k in new[] { Kulcs, Kulcs2 }) { Assert.DoesNotContain(k, v.Text); Assert.DoesNotContain(k[..8], v.Text); Assert.DoesNotContain(k[^5..], v.Text); }
            return JsonDocument.Parse(v.Text).RootElement;
        }
        static string[] Azonositok(JsonElement e) => e.GetProperty("ids").EnumerateArray().Select(x => x.GetString()!).ToArray();
        static void AlapIni(WorkspaceRegistry r, string tartalom)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Layout.For(r.Home).DlIni)!);
            File.WriteAllText(Layout.For(r.Home).DlIni, tartalom, new UTF8Encoding(true));
        }

        [Fact]
        public void Korabbi_kulcsok_es_allomasok_osszevonva_a_kulcs_nelkul()
        {
            var r = Uj();
            Assert.Equal(0, Ismert(r).GetProperty("keys").GetArrayLength());   // friss telepítés: nincs mit felajánlani
            string a = Letrehoz(r, "A", Kulcs2, "ITESZT2");
            AlapIni(r, "ApiKey=" + Kulcs + "\r\nStationId=iteszt1\r\n");
            string b = Letrehoz(r, "B", Kulcs, "ITESZT2");
            File.WriteAllText(Layout.For(r.Home).Settings, "HelyNev=Tesztfalu\r\n");
            Directory.CreateDirectory(Layout.For(r.Find(b).Folder).Data);
            File.WriteAllText(Path.Combine(Layout.For(r.Find(b).Folder).Data, "pillanatnyi_allapot.csv"), "stationID;neighborhood;epoch\r\nMASALLOMAS;Rossz hely;1\r\nITESZT2;Tópart;2\r\n");

            var e = Ismert(r);
            var kulcsok = e.GetProperty("keys").EnumerateArray().ToList();
            Assert.Equal(2, kulcsok.Count);
            Assert.Equal(new[] { "alap", b }, Azonositok(kulcsok[0]));   // az alapé elöl, az azonos kulcs egyszer
            Assert.Equal("alap", kulcsok[0].GetProperty("from").GetString());
            Assert.Equal(Kulcs[^4..], kulcsok[0].GetProperty("tail").GetString());
            Assert.Equal(new[] { a }, Azonositok(kulcsok[1]));

            var allomasok = e.GetProperty("stations").EnumerateArray().ToList();
            Assert.Equal(new[] { "ITESZT1", "ITESZT2" }, allomasok.Select(x => x.GetProperty("id").GetString()));
            Assert.Equal(new[] { "Tesztfalu", "Tópart" }, allomasok.Select(x => x.GetProperty("place").GetString()));
            Assert.Equal(new[] { a, b }.OrderBy(x => x), Azonositok(allomasok[1]).OrderBy(x => x));
        }

        [Theory]
        [InlineData("")]
        [InlineData("ApiKey=\r\nStationId=\r\n")]
        [InlineData("ApiKey=rovid\r\nStationId=I\r\n")]
        [InlineData("ApiKey=ROSSZ KULCS <TITOK-77>\r\nStationId=I=1\r\n")]
        [InlineData("\u0000\u0001 nem ini")]
        public void Hibas_beallitasfajl_kimarad_a_tobbi_megmarad(string ini)
        {
            var r = Uj();
            string id = Letrehoz(r, "Jó");
            AlapIni(r, ini);
            var e = Ismert(r);
            Assert.Equal(new[] { id }, Azonositok(Assert.Single(e.GetProperty("keys").EnumerateArray())));
            Assert.Equal(new[] { id }, Azonositok(Assert.Single(e.GetProperty("stations").EnumerateArray())));
            Assert.DoesNotContain("TITOK-77", Get(r, "/api/sys/workspaces/known").Text);
        }

        [Fact]
        public void Rovid_kulcsbol_csak_ket_karakter_latszik()
        {
            var r = Uj();
            Letrehoz(r, "Rövid", "ABCDEFGH");
            Assert.Equal("GH", Ismert(r).GetProperty("keys")[0].GetProperty("tail").GetString());
        }

        [Fact]
        public void Kulcs_masik_munkateruletbol_a_forras_valtozatlan()
        {
            var r = Uj();
            string a = Letrehoz(r, "Forrás", Kulcs2);
            byte[] elotte = File.ReadAllBytes(Layout.For(r.Find(a).Folder).DlIni);
            var v = Post(r, "/api/sys/workspaces", new { name = "Cél", apiKeyFrom = a, stationId = "ITESZT9" });
            Assert.True(v.Status == 200, v.Text);
            Assert.DoesNotContain(Kulcs2, v.Text);
            string id = JsonDocument.Parse(v.Text).RootElement.GetProperty("created").GetString()!;
            var ini = File.ReadAllLines(Layout.For(r.Find(id).Folder).DlIni);
            Assert.Contains("ApiKey=" + Kulcs2, ini);
            Assert.Contains("StationId=ITESZT9", ini);
            Assert.Equal(elotte, File.ReadAllBytes(Layout.For(r.Find(a).Folder).DlIni));
            // a kulcs csak a két beállításfájlban van (naplóban, változásnaplóban nincs)
            var hol = Directory.GetFiles(r.Home, "*", SearchOption.AllDirectories).Where(f => File.ReadAllText(f).Contains(Kulcs2)).Select(Path.GetFullPath).OrderBy(x => x);
            Assert.Equal(new[] { a, id }.Select(x => Path.GetFullPath(Layout.For(r.Find(x).Folder).DlIni)).OrderBy(x => x), hol);
        }

        [Fact]
        public void Kulcs_hibas_forrasbol_nem_hoz_letre_semmit()
        {
            var r = Uj();
            string a = Letrehoz(r, "Jó");
            AlapIni(r, "ApiKey=ROSSZ KULCS <TITOK-77>\r\nStationId=ITESZT1\r\n");
            string mt = Path.Combine(r.Home, WorkspaceRegistry.WorkspacesDirName);
            foreach (object body in new object[]
            {
                new { name = "N", apiKeyFrom = "alap", stationId = "ITESZT3" },              // a forrásnak nincs használható kulcsa
                new { name = "N", apiKeyFrom = "nincs", stationId = "ITESZT3" },
                new { name = "N", apiKeyFrom = "../" + a, stationId = "ITESZT3" },
                new { name = "N", apiKeyFrom = a, apiKey = Kulcs, stationId = "ITESZT3" },   // mindkettő
                new { name = "N", stationId = "ITESZT3" },                                   // egyik sem
                new { name = "N", apiKeyFrom = a, stationId = "!!" },
                new { name = "jó", apiKeyFrom = a, stationId = "ITESZT3" },
            })
            {
                var v = Post(r, "/api/sys/workspaces", body);
                Assert.Equal(400, v.Status);
                Assert.EndsWith(".", Hiba(v));
                Assert.DoesNotContain("TITOK-77", v.Text);
                Assert.DoesNotContain(Kulcs, v.Text);
            }
            Assert.Equal(2, r.List().Count);
            Assert.Single(Directory.GetFileSystemEntries(mt));
        }

        [Fact]
        public void A_felajanlas_nem_tolt_be_munkateruletet_es_nem_valtoztat_a_latotton()
        {
            var r0 = Uj();
            string a = Letrehoz(r0, "A"), b = Letrehoz(r0, "B", Kulcs2);
            var r = Uj(r0.Home);
            var t = new DateTime(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);
            using (Clock.Freeze(t)) Get(r, "/api/ws/" + a + "/status");
            using (Clock.Freeze(t.AddHours(5)))
            {
                Assert.Equal(2, Ismert(r).GetProperty("keys").GetArrayLength());
                Assert.False(r.IsLoaded(b));
                Assert.Empty(r.EvictIdle());
                Assert.True(r.IsLoaded(a));
            }
        }

        // ------------------------------------------------------------------ a látott munkaterület nem ürül ki

        [Theory]
        [InlineData(31)]
        [InlineData(9 * 60)]
        public void Tetlenul_a_latott_munkaterulet_betoltve_marad_a_nem_latott_kiurul(int perc)
        {
            var r = Uj();
            string a = Letrehoz(r, "A"), b = Letrehoz(r, "B");
            var t = new DateTime(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);
            using (Clock.Freeze(t))
            {
                Get(r, "/api/ws/" + b + "/status");
                Get(r, "/api/ws/" + a + "/status");   // a felület ezt mutatja
            }
            t = t.AddMinutes(perc);
            using (Clock.Freeze(t))
            {
                Assert.Equal(new[] { b }, r.EvictIdle());   // ébredés után az időzítő fut le előbb, még kérés előtt
                Assert.True(r.IsLoaded(a));
                Assert.False(r.IsKeepLoaded(a));            // nem az ütemezett feladatok jelölése
                // váltás b-re: a régi nem azonnal, hanem a váltás után 30 perccel ürül ki
                Assert.Equal(200, Post(r, "/api/sys/workspaces/select", new { id = b }).Status);
                Get(r, "/api/ws/" + b + "/status");
                Assert.True(r.IsLoaded(a));
            }
            t = t.AddMinutes(31);
            using (Clock.Freeze(t))
            {
                Assert.Equal(new[] { a }, r.EvictIdle());
                Assert.True(r.IsLoaded(b));
                // törlés: a látott jelölés nem akadályozza (a felület előbb az alapra vált, de a nyilvántartás ettől nem függ)
                Assert.Equal(200, Post(r, "/api/sys/workspaces/delete", new { id = b }).Status);
                Assert.False(r.IsLoaded(b));
                Assert.Equal(200, Get(r, "/api/ws/alap/status").Status);
                Assert.Equal(200, Post(r, "/api/sys/workspaces/delete", new { id = a }).Status);
                Assert.Single(r.List());
            }
        }

        [Fact]
        public void Rendszerkeres_nem_valtoztatja_meg_a_latott_munkateruletet()
        {
            var r = Uj();
            string a = Letrehoz(r, "A");
            var t = new DateTime(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);
            using (Clock.Freeze(t)) Get(r, "/api/ws/" + a + "/status");
            using (Clock.Freeze(t.AddHours(5)))
            {
                Get(r, "/api/sys/workspaces");
                Get(r, "/api/sys/info");
                Assert.Equal(404, Get(r, "/api/ws/nincs/status").Status);
                Assert.Empty(r.EvictIdle());
                Assert.True(r.IsLoaded(a));
            }
        }

        // ------------------------------------------------------------------ két munkaterület írása nem keveredik

        [Fact]
        public async Task Parhuzamos_irasok_a_sajat_munkateruletukbe_mennek()
        {
            var reg = Uj();
            string id = Letrehoz(reg, "Másik");
            var s = new Server { Registry = reg };
            s.Start(0);
            try
            {
                using var http = new HttpClient(new HttpClientHandler { UseCookies = false });
                async Task Ir(string ws, string vegpont, object body)
                {
                    using var m = new HttpRequestMessage(HttpMethod.Post, s.Url + "api/ws/" + ws + "/" + vegpont) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
                    m.Headers.Add("Cookie", "wst_" + s.Port + "=" + s.Token);
                    m.Headers.Add("X-Idojaras", "1");
                    using var v = await http.SendAsync(m);
                    Assert.True(v.IsSuccessStatusCode, await v.Content.ReadAsStringAsync());
                }
                await Task.WhenAll(Enumerable.Range(0, 200).Select(i =>
                {
                    string ws = i % 2 == 0 ? "alap" : id, jel = i % 2 == 0 ? "ALAPJEL" : "MASIKJEL";
                    return (i / 2 % 3) switch
                    {
                        0 => Ir(ws, "ui", new { jel, i }),
                        1 => Ir(ws, "store/naplo", new[] { new { date = "2026-05-01", tag = "egyéb", text = jel + i } }),
                        _ => Ir(ws, "store/futas", new[] { new { id = i + 1, t = 1792000000000L, who = jel, intensity = 5 } }),
                    };
                }));
            }
            finally { s.Stop(); }
            string masik = reg.Find(id).Folder;
            var fajlok = Directory.GetFiles(reg.Home, "*", SearchOption.AllDirectories).Select(f => (f, t: File.ReadAllText(f))).ToList();
            bool Masiké(string f) => f.StartsWith(masik + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            Assert.True(fajlok.Count(x => Masiké(x.f) && x.t.Contains("MASIKJEL")) >= 3, string.Join("\n", fajlok.Select(x => x.f + " " + x.t.Length)));
            Assert.True(fajlok.Count(x => !Masiké(x.f) && x.t.Contains("ALAPJEL")) >= 3);
            Assert.DoesNotContain(fajlok, x => Masiké(x.f) && x.t.Contains("ALAPJEL"));
            Assert.DoesNotContain(fajlok, x => !Masiké(x.f) && x.t.Contains("MASIKJEL"));
        }

        // ------------------------------------------------------------------ a Letöltő indítása

        [Fact]
        public void A_letolto_az_otthonmappaban_van()
        {
            var r = Uj();
            string id = Letrehoz(r, "Szóköz és ékezet");
            using (r.Enter(id))
                // a munkaterület mappájában lévő program nem számít: csak az otthonmappáé
                Assert.Equal(Ctx.Current.Home.FindDownloader(), DownloaderProgram.Find());
        }

        [Fact]
        public void Letolto_inditas_csak_a_kozos_helyen_keszul()
        {
            string core = Path.Combine(Gyoker(), "src", "WStation.Core");
            var talalat = Directory.GetFiles(core, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith("DownloaderProgram.cs") && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
                .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\.L\.FindDownloader\(|AppState\.L\.FindDownloader\(")).Select(Path.GetFileName);
            Assert.Empty(talalat);
        }

        // ------------------------------------------------------------------ a felület szerkezete

        static string Gyoker()
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent) if (File.Exists(Path.Combine(d.FullName, "WStation.sln"))) return d.FullName;
            throw new DirectoryNotFoundException();
        }
        static IEnumerable<(string Nev, string Szoveg)> Modulok() => Directory.GetFiles(Path.Combine(Gyoker(), "web"), "*.js").Where(f => !f.EndsWith(".min.js")).Select(f => (Path.GetFileName(f), File.ReadAllText(f)));

        // Modulszintű változók, amelyek szándékosan NEM ürülnek munkaterület-váltáskor (név → miért)
        static readonly Dictionary<string, string> NemUrul = new()
        {
            ["WS"] = "maga a munkaterület", ["wsEpoch"] = "a váltás számlálója", ["wsReads"] = "a wsLeave nullázza", ["wsWrites"] = "a wsLeave nullázza", ["wsAbort"] = "a wsLeave cseréli",
            ["F"] = "a TZ-ből épül (buildFormatters)", ["toastTimer"] = "a kiürítés leállítja", ["uiTimer"] = "a kiürítés leállítja", ["currentTab"] = "ugyanaz a fül marad nyitva",
            ["SERIES_INFO"] = "a grafikon építésekor töltődik újra", ["I18N"] = "a nyelv szótára", ["I18N_LANGS"] = "a program nyelvei", ["I18N_MO"] = "fordító figyelő", ["I18N_ARR"] = "a szótárból épül", ["VAR_LOOKUP"] = "a képletnyelv szavai",
            ["WORKSPACES"] = "a munkaterületek listája", ["WS_SWITCHING"] = "a váltás állapota", ["WS_WANT"] = "a váltás állapota", ["WS_BROKEN"] = "a nyilvántartás jelzése",
            ["NOTIF"] = "a program egészéé (4.3)", ["ROLE"] = "a bejelentkezésé, nem a munkaterületé (4.2)", ["CAPS"] = "a gazda képességei", ["MODAL_OPENER"] = "a closeModal üríti", ["MODAL_DIRTY"] = "a closeModal üríti", ["MODAL_VALIDATE"] = "a closeModal üríti",
        };

        [Fact]
        public void Minden_modulszintu_valtozo_urul_valtaskor_vagy_indokolt()
        {
            var hiba = new List<string>();
            foreach (var (nev, szoveg) in Modulok())
            {
                string urit = string.Concat(Regex.Matches(szoveg, @"^onWsReset\(\(\) => \{.*?\}\);\r?$", RegexOptions.Multiline | RegexOptions.Singleline).Select(m => m.Value));
                foreach (Match sor in Regex.Matches(szoveg, @"^let (.+)$", RegexOptions.Multiline))
                    foreach (Match v in Regex.Matches(Regex.Replace(sor.Groups[1].Value, @"//.*|'[^']*'|\{[^}]*\}|\[[^\]]*\]|\([^)]*\)", ""), @"(?:^|,)\s*([A-Za-z_$][\w$]*)"))
                    {
                        string n = v.Groups[1].Value;
                        if (!NemUrul.ContainsKey(n) && !Regex.IsMatch(urit, @"(?<![\w$.])" + Regex.Escape(n) + @"(?![\w$])")) hiba.Add(nev + ": " + n);
                    }
            }
            Assert.True(hiba.Count == 0, "Váltáskor nem ürül (onWsReset) és nincs indokolva: " + string.Join(", ", hiba));
        }

        [Fact]
        public void A_felulet_nezoi_kivetelei_egyeznek_az_utvonaltablaval()
        {
            var js = Modulok().Single(m => m.Item1 == "app.js").Item2;
            var lista = Regex.Matches(Regex.Match(js, @"const NEZO_POST = \[(.*?)\]").Groups[1].Value, "'/api/(.*?)'").Select(m => m.Groups[1].Value);
            var tabla = RouteTable.All.Where(r => r.Method == "POST" && r.Role != Role.Admin).Select(r => r.Name.StartsWith("ws/") ? r.Name[3..] : r.Name);
            Assert.Equal(tabla.OrderBy(x => x, StringComparer.Ordinal), lista.OrderBy(x => x, StringComparer.Ordinal));
            // minden képességjel olyan, amit a sys/info adhat
            var html = File.ReadAllText(Path.Combine(Gyoker(), "web", "index.html"));
            foreach (Match m in Regex.Matches(html, "data-kepesseg=\"(.*?)\"")) Assert.Contains(m.Groups[1].Value, new[] { "fajlablak", "mappanyitas", "feladatutemezo", "ertesites.windows", "frissites.helyi" });
        }

        [Fact]
        public void Az_info_a_szerepet_is_megadja()
        {
            var reg = Uj();
            foreach (var (sz, nev) in new[] { (Role.Admin, "admin"), (Role.Nezo, "nezo"), (Role.Nyilvanos, "") })
                Assert.Contains("\"szerep\":\"" + nev + "\"", ApiRouter.Handle(reg, "/api/sys/info", new System.Collections.Specialized.NameValueCollection(), "GET", null, sz).Text);
        }

        [Fact]
        public void A_felulet_csak_az_api_es_post_fuggvenyen_at_kuld()
        {
            foreach (var (nev, szoveg) in Modulok())
            {
                int fetchek = Regex.Matches(szoveg, @"\bfetch\(").Count;
                Assert.True(fetchek == (nev == "app.js" ? 2 : nev == "workspaces.js" || nev == "i18n.js" /* a szótárfájl */ ? 1 : 0), nev + ": " + fetchek + " fetch");
                Assert.DoesNotContain("location.href = '/api", szoveg);
            }
        }
    }
}
