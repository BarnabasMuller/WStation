using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using WStation.Core;
using WStation.Core.Common;
using WStation.Core.Download;
using Xunit;

namespace WStation.Tests
{
    /// <summary>3.5 (PLAN-3.0 8.1, 9.2): a Frissítés gomb letöltése a program saját folyamatában, és a Letöltő.exe munkaterület-sorrendje.</summary>
    public class UpdateJobTests
    {
        const string Kulcs = "TESZTKULCS0000000000000000000001";

        static WorkspaceContext Ws(DownloadEngineTests.HamisWu wu, params string[] tovabbi)
        {
            var ws = new WorkspaceContext(Layout.For(DownloadEngineTests.Mappa(TesztKornyezet.UjMappa("frissites"), "ITESZT1", Kulcs, tovabbi))) { Http = wu };
            ws.L.Ensure();
            return ws;
        }
        static string Naplo(WorkspaceContext ws)
        {
            string f = System.IO.Path.Combine(ws.L.DlApp, "lekerdezes_naplo.log");
            return System.IO.File.Exists(f) ? string.Join("\n", System.IO.File.ReadAllLines(f).TakeLast(12)) : "(nincs napló)";
        }
        static void Var(Func<bool> mi, string uzenet) => Var(mi, () => uzenet);
        static void Var(Func<bool> mi, Func<string> uzenet)
        {
            var sw = Stopwatch.StartNew();   // beragadás ellen, nem sebességmérés: terhelt gépen egy fájlművelet is másodpercekig tarthat
            while (!mi()) { if (sw.Elapsed > TimeSpan.FromMinutes(3)) Assert.Fail(uzenet()); Thread.Sleep(10); }
        }
        static void Frissit(WorkspaceContext ws)
        {
            using (Ctx.Enter(ws)) AppState.RefreshAsync(true);
            Assert.Equal("downloading", ws.Status == "downloading" || ws.DownloadSerial > 0 ? "downloading" : ws.Status);
            Var(() => ws.DownloadSerial > 0 && Volatile.Read(ref ws.busy) == 0, () => "nem fejeződött be: " + ws.Status + " | " + ws.Progress + " | " + ws.DownloadSerial + " | " + ws.DownloadMessage + "\n" + Naplo(ws));
        }

        [Fact]
        public void Frissites_letolt_es_betolti_az_adatot_Letolto_exe_nelkul()
        {
            using var wu = new DownloadEngineTests.HamisWu();
            var ws = Ws(wu);
            Assert.Null(ws.L.FindDownloader());
            Frissit(ws);
            Assert.Equal((true, "Letöltés kész.", "ready", 1L), (ws.DownloadOk, ws.DownloadMessage, ws.Status, ws.DownloadSerial));
            Assert.Equal(24, ws.Data.N);
            Assert.Null(ws.Update);
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized, "Az API kulcs érvénytelen")]
        [InlineData(null, "hiányzik az API kulcs")]
        public void Hiba_eseten_a_felhasznalonak_szolo_uzenet(HttpStatusCode? kod, string uzenet)
        {
            using var wu = new DownloadEngineTests.HamisWu { Kulon = _ => kod == null ? null : DownloadEngineTests.HamisWu.Valasz("{}", kod.Value) };
            var ws = Ws(wu, kod == null ? new[] { "ApiKey=" } : Array.Empty<string>());
            Frissit(ws);
            Assert.False(ws.DownloadOk);
            Assert.Contains(uzenet, ws.DownloadMessage);
        }

        [Fact]
        public void Megszakitas_a_gombbal_es_kilepeskor()
        {
            foreach (bool kilepes in new[] { false, true })
            {
                string home = TesztKornyezet.UjMappa("frissites-otthon");
                DownloadEngineTests.Mappa(home);
                var reg = new WorkspaceRegistry(home, loader: _ => { });
                var ws = reg.Open(WorkspaceRegistry.BaseId);
                ws.L.Ensure();
                using var varakozik = new ManualResetEventSlim();
                int n = 0;
                using var wu = new DownloadEngineTests.HamisWu
                {
                    Kulon = u =>
                    {
                        if (!u.Contains("/history/") || ++n < 3) return null;
                        varakozik.Set();
                        return DownloadEngineTests.HamisWu.Valasz("", HttpStatusCode.TooManyRequests);   // 65 másodperces várakozás következik
                    }
                };
                ws.Http = wu;
                using (Ctx.Enter(ws)) AppState.RefreshAsync(true);
                Assert.True(varakozik.Wait(30000));
                var sw = Stopwatch.StartNew();
                if (kilepes) { reg.StopDownloads(TimeSpan.FromSeconds(5)); Assert.True(ws.DownloadSerial > 0 || sw.Elapsed.TotalSeconds >= 5); }
                else using (Ctx.Enter(ws)) Assert.True(AppState.CancelDownload());
                Var(() => ws.DownloadSerial > 0 && Volatile.Read(ref ws.busy) == 0, "nem szakadt meg");
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(25), sw.Elapsed.ToString());
                Assert.False(ws.DownloadOk);
                Assert.StartsWith("A letöltés megszakítva.", ws.DownloadMessage);
                Assert.InRange(ws.Data.N, 8, 12);   // a már letöltött napok megvannak
                using (Ctx.Enter(ws)) Assert.False(AppState.CancelDownload());
                reg.StopDownloads(TimeSpan.FromSeconds(5));   // nincs mit leállítani
            }
        }

        [Fact]
        public void Mentes_es_ertesites_programinditas_nelkul()
        {
            using var wu = new DownloadEngineTests.HamisWu();
            var ws = Ws(wu);
            ws.backupChecked = true;
            Frissit(ws);
            using (Ctx.Enter(ws))
            {
                string j = Api.Handle("backup", new System.Collections.Specialized.NameValueCollection(), "POST", null, out int st);
                Assert.Equal(200, st);
                Assert.Contains("\"count\":1", j);
            }
        }

        // ------------------------------------------------------------------ a Letöltő.exe munkaterületei

        static (string Home, string B, string C, WorkspaceRegistry Reg) Harom()
        {
            string home = DownloadEngineTests.Mappa(TesztKornyezet.UjMappa("batch"));
            var reg = new WorkspaceRegistry(home, loader: _ => { });
            string b = reg.Create("Második").Id;
            string csatolt = TesztKornyezet.UjMappa("batch-csatolt"); DownloadEngineTests.Mappa(csatolt, "ITESZT3");
            string c = reg.Attach("Harmadik", csatolt).Id;
            DownloadEngineTests.Mappa(reg.Find(b).Folder, "ITESZT2");
            return (home, b, c, reg);
        }

        [Fact]
        public void Mindegyik_munkaterulet_az_alappal_kezdve_a_kilepesi_kod_szabalyaval()
        {
            var (home, b, c, reg) = Harom();
            string ures = reg.Create("Csak megnyitott CSV-k").Id;
            var sorrend = new List<string>(); var uzenet = new List<string>();
            int Fut(string? csak, params int[] kodok) { sorrend.Clear(); int i = 0; return DownloadBatch.Run(home, csak, (l, alap) => { sorrend.Add(Path.GetFileName(l.Base)); Assert.Equal(sorrend.Count == 1 && csak == null, alap); return kodok[i++]; }, (_, m) => uzenet.Add(m)); }
            var mind = new[] { home, reg.Find(b).Folder, reg.Find(c).Folder }.Select(Path.GetFileName).ToArray();
            Assert.Equal(0, Fut(null, 0, 0, 0));
            Assert.Equal(mind, sorrend);   // a beállítatlan kimarad
            Assert.Equal(6, Fut(null, 0, 6, 2));
            Assert.Equal(3, Fut(null, 3, 6, 2));
            Assert.Equal(3, sorrend.Count);   // a hiba nem állítja meg a többit
            Assert.Equal(2, Fut(b, 2));
            Assert.Equal(1, Fut("nincs"));
            Assert.Contains("Nincs ilyen munkaterület: nincs", uzenet);
            Directory.Move(reg.Find(c).Folder, reg.Find(c).Folder + "-x");
            Assert.Equal(5, Fut(null, 0, 0));
            Assert.False(Directory.Exists(reg.Find(c).Folder));   // az elérhetetlen mappát nem hozza létre

            string f = reg.FilePath, eredeti = File.ReadAllText(f);
            File.WriteAllText(f, "{ sérült");
            Assert.Equal(0, Fut(null, 0));   // csak az alap; a fájlhoz nem nyúl
            Assert.Equal("{ sérült", File.ReadAllText(f));
            File.WriteAllText(f, eredeti);
        }

        [Fact]
        public void Nyilvantartas_nelkul_csak_az_alap_es_nem_jon_letre_semmi()
        {
            string home = DownloadEngineTests.Mappa(TesztKornyezet.UjMappa("batch"));
            int n = 0;
            Assert.Equal(0, DownloadBatch.Run(home, null, (l, alap) => { n++; Assert.True(alap); return 0; }, (_, m) => Assert.Fail(m)));
            Assert.Equal(1, n);
            Assert.False(Directory.Exists(Path.Combine(home, "rendszer")));
        }

        [LetoltoFact]
        public void A_program_kapcsoloi_mind_es_munkaterulet()
        {
            var (home, b, c, reg) = Harom();
            string Csv(string d) => Path.Combine(d, "data", "idojaras_adatok.csv");
            var (kod, ki) = Letolto.Fut(home, "ok", new[] { "--munkaterulet", b });
            Assert.True(kod == 0, ki);
            Assert.False(File.Exists(Csv(home)));
            Assert.True(File.Exists(Csv(reg.Find(b).Folder)));

            (kod, ki) = Letolto.Fut(home, "ok", new[] { "--mind" });
            Assert.True(kod == 0, ki);
            Assert.True(File.Exists(Csv(home)));
            Assert.True(File.Exists(Csv(reg.Find(c).Folder)));
            Assert.Contains("Munkaterület: Harmadik", ki);
            Assert.True(ki.IndexOf("Munkaterület: Alap", StringComparison.Ordinal) < ki.IndexOf("Munkaterület: Második", StringComparison.Ordinal), ki);
        }
    }
}
