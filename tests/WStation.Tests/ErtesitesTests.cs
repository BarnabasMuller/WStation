using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using WStation.Core;
using WStation.Core.Common;
using WStation.Core.Download;
using Xunit;

namespace WStation.Tests
{
    /// <summary>4.3 (PLAN-3.0 7.6, 8.5): értesítési lista és a felület hibáinak naplózása.</summary>
    public class ErtesitesTests
    {
        static WorkspaceRegistry Uj()
        {
            string d = TesztKornyezet.UjMappa("ertesites"); Layout.For(d).Ensure();
            return new WorkspaceRegistry(d, true, w => w.Status = "ready");
        }
        static ApiResponse Kuld(WorkspaceRegistry r, string cim, string? torzs = null, Role sz = Role.Admin, string munkamenet = "a")
        {
            var ut = ApiRouter.Match(cim, torzs == null ? "GET" : "POST", out var id, out _);
            return ApiRouter.Run(r, ut, id, new NameValueCollection(), torzs, sz, munkamenet);
        }
        static JsonElement Lista(WorkspaceRegistry r, Role sz = Role.Admin) => JsonDocument.Parse(Kuld(r, "/api/sys/notifications", null, sz).Text).RootElement;
        static Notification N(long t, string cim = "Erős szél") => new() { T = t, Key = "szel", Title = cim, Text = "Széllökés 80 km/h." };

        [Fact]
        public void A_lista_minden_munkateruletet_mutat_legfeljebb_200_at_ujak_elol()
        {
            var r = Uj(); string b = r.Create("Másik").Id;
            string A(string id) => Layout.For(r.Find(id).Folder).App;
            Assert.Empty(Lista(r).GetProperty("items").EnumerateArray());
            Assert.False(File.Exists(Path.Combine(A("alap"), NotificationCenter.FileName)));   // a megnézés nem ír

            for (int i = 1; i <= 205; i++) NotificationCenter.Add(A("alap"), N(i));
            NotificationCenter.Add(A(b), N(1000, "Fagyveszély"), N(3));
            var l = Lista(r).GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(200, l.Count);
            Assert.Equal((b, "Fagyveszély", 1000L), (l[0].GetProperty("ws").GetString(), l[0].GetProperty("title").GetString(), l[0].GetProperty("t").GetInt64()));
            Assert.Equal(205, l[1].GetProperty("t").GetInt64());
            Assert.Equal(200, JsonDocument.Parse(File.ReadAllText(Path.Combine(A("alap"), NotificationCenter.FileName))).RootElement.GetArrayLength());
        }

        [Fact]
        public void Az_olvasottsag_szerepenkent_kulon_es_nem_lep_vissza()
        {
            var r = Uj();
            const string cim = "/api/sys/notifications/read";
            Assert.Equal(200, Kuld(r, cim, "{\"t\":500}").Status);
            Assert.Equal(200, Kuld(r, cim, "{\"t\":400}").Status);
            Assert.Equal((500L, 0L), (Lista(r).GetProperty("seen").GetInt64(), Lista(r, Role.Nezo).GetProperty("seen").GetInt64()));
            Assert.Equal(200, Kuld(r, cim, "{\"t\":300}", Role.Nezo).Status);
            Assert.Equal((500L, 300L), (Lista(r).GetProperty("seen").GetInt64(), Lista(r, Role.Nezo).GetProperty("seen").GetInt64()));
            foreach (var rossz in new[] { "", "{}", "[]", "{\"t\":\"x\"}", "{\"t\":-1}", "{\"t\":null}" }) Assert.Equal(400, Kuld(r, cim, rossz).Status);
            // a távoli jövő nem némít el mindent
            Kuld(r, cim, "{\"t\":99999999999999}");
            Assert.InRange(Lista(r).GetProperty("seen").GetInt64(), 1, NotificationCenter.Now + 61000);
        }

        [Fact]
        public void Serult_lista_felre_kerul_es_uj_indul()
        {
            var r = Uj(); string app = Layout.For(r.Home).App, f = Path.Combine(app, NotificationCenter.FileName);
            File.WriteAllText(f, "{ez nem json");
            Assert.Equal(200, Kuld(r, "/api/sys/notifications").Status);
            NotificationCenter.Add(app, N(5));
            Assert.Single(Lista(r).GetProperty("items").EnumerateArray());
            Assert.Equal("{ez nem json", File.ReadAllText(f + ".serult"));
        }

        [Fact]
        public async Task Egyszerre_tobb_iro_egyik_ertesites_sem_vesz_el()
        {
            var r = Uj(); string app = Layout.For(r.Home).App;
            await Task.WhenAll(Enumerable.Range(1, 24).Select(i => Task.Run(() => NotificationCenter.Add(app, N(i)))));
            Assert.Equal(24, Lista(r).GetProperty("items").GetArrayLength());
        }

        [Fact]
        public void A_letoltes_riasztasa_a_listaba_kerul_es_nem_ismetlodik()
        {
            string d = DownloadEngineTests.Mappa(TesztKornyezet.UjMappa("riasztas"), "ITESZT1", "TESZTKULCS0000000000000000000001", "RiasztasFagy=true", "FagyHatar=0", "CsendesTol=0", "CsendesIg=0");
            string Meres(DateTime u) => "{\"stationID\":\"ITESZT1\",\"tz\":\"UTC\",\"obsTimeUtc\":\"" + u.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) + "\",\"obsTimeLocal\":\"" + u.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                + "\",\"epoch\":" + new DateTimeOffset(u, TimeSpan.Zero).ToUnixTimeSeconds() + ",\"metric\":{\"tempAvg\":-4,\"tempLow\":-5,\"tempHigh\":-3}}";
            var most = DateTime.UtcNow;
            var kuldott = new List<string>();
            for (int i = 0; i < 2; i++)
            {
                using var wu = new DownloadEngineTests.HamisWu { Kulon = u => u.Contains("dailysummary") ? null : DownloadEngineTests.HamisWu.Valasz("{\"observations\":[" + Meres(most.AddMinutes(-10)) + "," + Meres(most.AddMinutes(-5)) + "]}") };
                Assert.Equal(0, new DownloadEngine(Layout.For(d), null, new DownloadOptions { Handler = wu, Notify = (c, s) => kuldott.Add(c) }, default).Run().Code);
            }
            Assert.Single(kuldott);
            var l = JsonDocument.Parse(File.ReadAllText(Path.Combine(Layout.For(d).App, NotificationCenter.FileName))).RootElement;
            Assert.Equal(1, l.GetArrayLength());
            Assert.Equal(("fagy", "Fagyveszély"), (l[0].GetProperty("kulcs").GetString(), l[0].GetProperty("cim").GetString()));
            Assert.Contains("-5,0 °C", l[0].GetProperty("szoveg").GetString()!.Replace('−', '-'));
        }

        [Fact]
        public async Task Egyszerre_erkezo_naplosorok_kozul_egy_sem_vesz_el()
        {
            var r = Uj();
            await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => { using (r.Enter("alap")) AppState.Log("párhuzamos " + i); })));
            Assert.Equal(200, File.ReadAllLines(Layout.For(r.Home).ErrorLog).Count(s => s.Contains("párhuzamos ")));
        }

        [Fact]
        public void A_felulet_hibaja_a_naploba_kerul_orankent_20_sorral_munkamenetenkent()
        {
            var r = Uj(); string naplo = Layout.For(r.Home).ErrorLog;
            string[] Sorok() => File.Exists(naplo) ? File.ReadAllLines(naplo).Where(s => s.Contains("Felület (")).ToArray() : Array.Empty<string>();
            string Hiba(string uzenet) => JsonSerializer.Serialize(new { message = uzenet, where = "app.js:1:2", stack = "Error\n  at x\r\n  at y" });
            using (Clock.Freeze(new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc)))
            {
                for (int i = 0; i < 30; i++) Assert.Equal(i < 20 ? "{\"ok\":true,\"logged\":true}" : "{\"ok\":true,\"logged\":false}", Kuld(r, "/api/sys/clienterror", Hiba("hiba " + i), Role.Nezo).Text);
                Assert.Equal(20, Sorok().Length);
                Assert.Contains("Felület (néző): hiba 0 @ app.js:1:2 | Error   at x   at y", Sorok()[0]);
                Assert.Contains("nem kerülnek a naplóba", Sorok()[19]);
                Kuld(r, "/api/sys/clienterror", Hiba("másik munkamenet"), Role.Admin, "b");
                Assert.Equal(21, Sorok().Length);
                Clock.Advance(TimeSpan.FromMinutes(59)); Kuld(r, "/api/sys/clienterror", Hiba("még nem"));
                Assert.Equal(21, Sorok().Length);
                Clock.Advance(TimeSpan.FromMinutes(2));
                // hamis naplósor sortöréssel, túl hosszú szöveg: egy sor marad, levágva
                Kuld(r, "/api/sys/clienterror", Hiba("új óra\n2026-01-01 00:00:00 hamis sor\u2028x" + new string('z', 9000)));
                Assert.Equal(22, Sorok().Length);
                Assert.InRange(Sorok()[21].Length, 1500, 1800);
                Assert.DoesNotContain(File.ReadAllLines(naplo), s => s.StartsWith("2026-01-01"));
            }
            foreach (var rossz in new[] { "", "{}", "[1]", "{\"message\":5}" }) Assert.Equal(400, Kuld(r, "/api/sys/clienterror", rossz).Status);
            Assert.DoesNotContain("munkamenet=a", File.ReadAllText(naplo));
        }
    }
}
