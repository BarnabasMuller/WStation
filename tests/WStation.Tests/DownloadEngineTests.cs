using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WStation.Core;
using WStation.Core.Common;
using WStation.Core.Download;
using Xunit;

namespace WStation.Tests
{
    /// <summary>3.2 (PLAN-3.0 8.1): a letöltő motor könyvtárként – megszakítás, kulcs kitakarása, közös napi keret, sérült nap pótlása, párhuzamos munkaterületek.</summary>
    public class DownloadEngineTests
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const string Kulcs = "TESZTKULCS0000000000000000000001";

        /// <summary>Hamis WU a hálózat helyett: minden napra <c>Naponta</c> mérés.</summary>
        internal sealed class HamisWu : HttpMessageHandler
        {
            public readonly List<string> Keresek = new();
            public Func<string, HttpResponseMessage?>? Kulon;   // eltérő válasz egy kérésre; null: a szokásos
            public int Naponta = 4;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage k, CancellationToken ct) => Task.FromResult(Send(k, ct));
            protected override HttpResponseMessage Send(HttpRequestMessage k, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                string u = k.RequestUri!.PathAndQuery;
                lock (Keresek) Keresek.Add(u);
                var r = Kulon?.Invoke(u);
                if (r != null) return r;
                string st = u.Split("stationId=")[1].Split('&')[0];
                if (u.Contains("dailysummary")) return Valasz("{\"summaries\":[]}");
                DateTime nap = u.Contains("&date=") ? DateTime.ParseExact(u.Split("&date=")[1].Substring(0, 8), "yyyyMMdd", Inv) : DateTime.UtcNow.Date;
                return Valasz("{\"observations\":[" + string.Join(",", Enumerable.Range(0, Naponta).Select(i => Meres(st, nap.AddMinutes(i * 5)))) + "]}");
            }
            public static HttpResponseMessage Valasz(string s, HttpStatusCode kod = HttpStatusCode.OK) => new(kod) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
            static string Meres(string st, DateTime u) => "{\"stationID\":\"" + st + "\",\"tz\":\"UTC\",\"obsTimeUtc\":\"" + u.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv) + "\",\"obsTimeLocal\":\"" + u.ToString("yyyy-MM-dd HH:mm:ss", Inv)
                + "\",\"epoch\":" + new DateTimeOffset(u, TimeSpan.Zero).ToUnixTimeSeconds().ToString(Inv) + ",\"metric\":{\"tempAvg\":12.5}}";
        }

        internal static string Mappa(string dir, string allomas = "ITESZT1", string kulcs = Kulcs, params string[] tovabbi)
        {
            _ = TesztKornyezet.Gyoker;
            var l = Layout.For(dir);
            Directory.CreateDirectory(l.DlApp);
            File.WriteAllLines(l.DlIni, new[] { "ApiKey=" + kulcs, "StationId=" + allomas, "BackfillDays=5", "CallDelayMs=0", "MentesNaponta=0", "SaveCurrent=false" }.Concat(tovabbi), new UTF8Encoding(true));
            return dir;
        }

        static string Naplo(string dir) => File.ReadAllText(Path.Combine(Layout.For(dir).DlApp, "lekerdezes_naplo.log"));
        static string[] Sorok(string dir) => File.ReadAllLines(Path.Combine(Layout.For(dir).Data, "idojaras_adatok.csv"));
        static DownloadResult Fut(string dir, HttpMessageHandler h, string? home = null, CancellationToken ct = default, Action<DlLevel, string, string>? p = null)
            => new DownloadEngine(Layout.For(dir), home, new DownloadOptions { Handler = h, Progress = p }, ct).Run();

        [Fact]
        public void A_kulcs_se_a_naploba_se_a_haladasba_se_az_eredmenybe_nem_kerul()
        {
            string d = Mappa(TesztKornyezet.UjMappa("motor"));
            var ki = new StringBuilder();
            using var wu = new HamisWu { Kulon = u => u.Contains("/history/") ? HamisWu.Valasz("hibás kérés: " + u, HttpStatusCode.BadRequest) : null };
            var r = Fut(d, wu, p: (_, m, s) => ki.AppendLine(m).AppendLine(s));
            Assert.Equal(0, r.Code);
            Assert.Contains("apiKey=<kulcs>", Naplo(d));
            foreach (var s in new[] { Naplo(d), ki.ToString(), r.Message, File.ReadAllText(Path.Combine(Layout.For(d).DlApp, "lekerdezes_allapot.json")) }) Assert.DoesNotContain(Kulcs, s);
        }

        [Fact]
        public void Megszakitas_a_letoltott_napokat_megtartja_a_kovetkezo_futas_befejezi()
        {
            string d = Mappa(TesztKornyezet.UjMappa("motor"));
            using var cts = new CancellationTokenSource();
            int elozmeny = 0;
            using var wu = new HamisWu { Kulon = u => { if (u.Contains("/history/") && ++elozmeny == 3) cts.Cancel(); return null; } };
            var r = Fut(d, wu, ct: cts.Token);
            Assert.True(r.Cancelled);
            Assert.Equal(0, r.Code);
            int most = Sorok(d).Length;
            Assert.InRange(most, 1 + 3 * 4, 1 + 4 * 4);
            Assert.DoesNotContain("Kész.", Naplo(d));

            using var wu2 = new HamisWu();
            r = Fut(d, wu2);
            Assert.False(r.Cancelled);
            Assert.InRange(wu2.Keresek.Count(x => x.Contains("/history/")), 2, 3);   // csak a hiányzó napok
            Assert.Equal(1 + 6 * 4, Sorok(d).Length);
        }

        [Fact]
        public void Megszakitas_varakozas_kozben_azonnal_visszater()
        {
            string d = Mappa(TesztKornyezet.UjMappa("motor"));
            using var cts = new CancellationTokenSource();
            using var wu = new HamisWu { Kulon = _ => { cts.CancelAfter(200); return HamisWu.Valasz("", HttpStatusCode.TooManyRequests); } };   // 65 s várakozás jönne
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.True(Fut(d, wu, ct: cts.Token).Cancelled);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), sw.Elapsed.ToString());

            // a másik letöltésre várva is
            using var zar = WorkspaceLock.Acquire(Layout.For(d).DlApp, TimeSpan.Zero);
            using var cts2 = new CancellationTokenSource(200);
            sw.Restart();
            Assert.True(Fut(d, wu, ct: cts2.Token).Cancelled);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), sw.Elapsed.ToString());
        }

        [Fact]
        public void Azonos_kulcsu_munkateruletek_napi_kerete_kozos()
        {
            string home = Mappa(TesztKornyezet.UjMappa("motor-otthon"), "ITESZT1", Kulcs, "DailyCallLimit=20");
            var reg = new WorkspaceRegistry(home, loader: _ => { });
            string b = Mappa(reg.Create("Második").Folder, "ITESZT2"), c = Mappa(reg.Create("Harmadik").Folder, "ITESZT3", "MASIKKULCS0000000000000000000002");
            string ma = DateTime.UtcNow.ToString("yyyy-MM-dd", Inv);
            void Hivas(string dir, string nap, int n) => File.WriteAllText(Path.Combine(Layout.For(dir).DlApp, "lekerdezes_allapot.json"), "{\"apiCallDay\":\"" + nap + "\",\"apiCallCount\":" + n + ",\"stations\":{},\"runs\":[]}");
            Hivas(b, ma, 18); Hivas(c, ma, 500);   // a másik kulcs hívásai nem számítanak
            Assert.Equal(home, SharedQuota.HomeOf(b));
            Assert.Equal(home, SharedQuota.HomeOf(home));

            using var wu = new HamisWu();
            Assert.Equal(0, Fut(home, wu, home).Code);
            Assert.Equal(2, wu.Keresek.Count);
            Assert.Contains("18 az azonos kulcsú többi munkaterületé", Naplo(home));

            Hivas(b, "2020-01-01", 18);   // régi nap: nem számít
            using var wu2 = new HamisWu();
            Fut(home, wu2, home);
            Assert.True(wu2.Keresek.Count > 2);
        }

        [Fact]
        public void Felbeszakadt_iras_utan_a_serult_napot_ujrakeri_a_letoltesi_idoszakon_kivul_is()
        {
            string d = Mappa(TesztKornyezet.UjMappa("motor"), "ITESZT1", Kulcs, "BackfillDays=9");
            using var wu = new HamisWu { Naponta = 288 };
            Assert.Equal(0, Fut(d, wu).Code);
            string csv = Path.Combine(Layout.For(d).Data, "idojaras_adatok.csv");
            var elotte = File.ReadAllBytes(csv);
            var b = (byte[])elotte.Clone();
            Array.Clear(b, b.Length / 10, 40);   // egy régi nap közepén
            File.WriteAllBytes(csv, b);
            Mappa(d);   // közben a letöltési időszak rövidebb lett (5 nap)

            using var wu2 = new HamisWu { Naponta = 288 };
            Assert.Equal(0, Fut(d, wu2).Code);
            Assert.Contains(wu2.Keresek, x => x.Contains("/history/"));
            Assert.Equal(elotte, File.ReadAllBytes(csv));

            using var wu3 = new HamisWu { Naponta = 288 };
            Fut(d, wu3);
            Assert.DoesNotContain(wu3.Keresek, x => x.Contains("/history/"));   // egyszer kéri csak
        }

        [Fact]
        public async Task Ket_munkaterulet_egyszerre_nem_keveredik()
        {
            var m = Enumerable.Range(1, 4).Select(i => Mappa(TesztKornyezet.UjMappa("motor"), "ITESZT" + i, Kulcs, i % 2 == 0 ? "DecimalSeparator=." : "DecimalSeparator=,")).ToArray();
            using var wu = new HamisWu { Naponta = 100 };
            var r = await Task.WhenAll(m.Select(d => Task.Run(() => Fut(d, wu))));
            for (int i = 0; i < m.Length; i++)
            {
                Assert.Equal(0, r[i].Code);
                var s = Sorok(m[i]);
                Assert.Equal(601, s.Length);
                Assert.All(s.Skip(1), x => { Assert.StartsWith("ITESZT" + (i + 1) + ";", x); Assert.Contains(i % 2 == 0 ? ";12,5;" : ";12.5;", x); });
                Assert.DoesNotContain("ITESZT" + ((i + 1) % 4 + 1), Naplo(m[i]));
            }
        }

        [Fact]
        public void Hibakodok()
        {
            string d = Mappa(TesztKornyezet.UjMappa("motor"), kulcs: "");
            using var wu = new HamisWu();
            var r = Fut(d, wu);
            Assert.Equal((1, 0), (r.Code, wu.Keresek.Count));
            Assert.Contains("Hiányzik az ApiKey", r.Message);
            Mappa(d);
            using var wu401 = new HamisWu { Kulon = _ => HamisWu.Valasz("{}", HttpStatusCode.Unauthorized) };
            Assert.Equal(2, Fut(d, wu401).Code);
        }
    }
}
