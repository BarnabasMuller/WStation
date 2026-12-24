using System;
using System.Collections.Specialized;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using WStation.Core;
using WStation.Core.Common;
using WStation.Core.Download;
using Xunit;

namespace WStation.Tests
{
    /// <summary>3.6 (PLAN-3.0 10.5): mentés a zár alatt, kulcs nélküli másolat, visszaállítás a helyi titkok megtartásával.</summary>
    public class BackupServiceTests
    {
        const string Kulcs = "TITKOSKULCS000000000000000000001", Regi = "REGIKULCS00000000000000000000002", Szelep = "szelepvezerlo-helyi-kulcsa";

        static WorkspaceContext Ws(string kulcs = Kulcs, bool titkok = true)
        {
            var l = Layout.For(TesztKornyezet.UjMappa("mentes"));
            l.Ensure();
            Directory.CreateDirectory(l.DlApp);
            Directory.CreateDirectory(Path.Combine(l.App, "presetek"));
            File.WriteAllText(l.DlIni, "ApiKey=" + kulcs + "\r\nStationId=ITESZT1\r\nMegjegyzes=árvíztűrő\r\n;ApiKey = " + Regi + "\r\nMentesekSzama=3\r\n", new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(l.DlApp, "lekerdezes_allapot.json"), "{\"cim\":\"https://pelda.invalid/?apiKey=" + kulcs.ToLowerInvariant() + "&x=ű\"}");
            File.WriteAllText(l.Settings, "Szin=kék\n");
            if (titkok) File.WriteAllText(Path.Combine(l.App, "titkok.json"), "{\"szelep\":\"" + Szelep + "\"}");
            File.WriteAllText(Path.Combine(l.App, "presetek", "talaj__a.json"), "{\"nev\":\"homok\"}");
            File.WriteAllText(Path.Combine(l.Data, "idojaras_adatok.csv"), "epoch;temp\r\n1;2,5\r\n");
            return new WorkspaceContext(l) { backupChecked = true };
        }

        static string Ment(WorkspaceContext ws)
        {
            using (Ctx.Enter(ws)) { var r = UpdateJob.Backup(true); Assert.True(r.Code == 0, r.Message); return BackupService.Latest().FullName; }
        }
        static (string Nev, byte[] B)[] Olvas(byte[] zip)
        {
            using var z = new ZipArchive(new MemoryStream(zip));
            return z.Entries.Select(e => { using var s = e.Open(); using var m = new MemoryStream(); s.CopyTo(m); return (e.FullName, m.ToArray()); }).ToArray();
        }
        static bool Van(byte[] b, string s) => Encoding.Latin1.GetString(b).Contains(s, StringComparison.OrdinalIgnoreCase);
        static string Kulcsnelkul(WorkspaceContext ws)
        {
            string f = TesztKornyezet.UjMappa("masolat") + ".zip";
            File.WriteAllBytes(f, BackupService.CopyBytes(new FileInfo(Ment(ws)), false));
            return f;
        }

        [Fact]
        public void A_kulcs_nelkuli_masolat_egyik_bejegyzeseben_sincs_titok_es_mas_nem_valtozik()
        {
            var zip = new FileInfo(Ment(Ws()));
            var teljes = Olvas(BackupService.CopyBytes(zip, true));
            var masolat = Olvas(BackupService.CopyBytes(zip, false));
            Assert.Contains(teljes, e => Van(e.B, Kulcs));   // a próba valóban talál, ha van mit
            Assert.Contains(teljes, e => Van(e.B, Szelep));
            Assert.All(masolat, e => Assert.False(Van(e.B, Kulcs) || Van(e.B, Regi) || Van(e.B, Szelep), e.Nev));
            Assert.Equal(teljes.Select(e => e.Nev).Where(n => !n.EndsWith("titkok.json")), masolat.Select(e => e.Nev));
            foreach (var m in masolat)
            {
                string vart = Encoding.UTF8.GetString(teljes.Single(e => e.Nev == m.Nev).B).Replace(Kulcs, "").Replace(Regi, "").Replace(Kulcs.ToLowerInvariant(), "").Replace(";ApiKey = ", ";ApiKey =");
                Assert.Equal(vart, Encoding.UTF8.GetString(m.B));
            }
            Assert.StartsWith("masolat_", BackupService.CopyName(zip, false));
            Assert.Equal(zip.Name, BackupService.CopyName(zip, true));
        }

        [Fact]
        public void A_kulcs_az_elso_sorban_BOM_utan_is_kikerul_es_rovid_ertek_nem_torol_mast()
        {
            using var be = new MemoryStream(); using var ki = new MemoryStream();
            using (var z = new ZipArchive(be, ZipArchiveMode.Create, true))
            {
                void Uj(string n, string t) { using var s = z.CreateEntry(n).Open(); s.Write(Encoding.UTF8.GetPreamble()); s.Write(Encoding.UTF8.GetBytes(t)); }
                Uj("appdata_letöltő/beallitasok.ini", "apikey=a\nStationId=a\n");
                Uj("appdata_megjelenítő/felulet.json", "{\"a\":\"alma\"}");
            }
            be.Position = 0;
            BackupService.WithoutSecrets(be, ki);
            var e = Olvas(ki.ToArray());
            Assert.Equal("\uFEFFapikey=\nStationId=a\n", Encoding.UTF8.GetString(e[0].B));
            Assert.Equal("\uFEFF{\"a\":\"alma\"}", Encoding.UTF8.GetString(e[1].B));
        }

        [Fact]
        public void Bongeszos_letolteskor_is_alapbol_kulcs_nelkuli()
        {
            string home = Ws().L.Base;
            var reg = new WorkspaceRegistry(home, loader: _ => { });
            Ment(reg.Open("alap"));
            ApiResponse Ker(NameValueCollection q) => ApiRouter.Handle(reg, "/api/ws/alap/backup/latest.zip", q, "GET", null);
            Assert.All(Olvas(Ker(new NameValueCollection()).Body), e => Assert.False(Van(e.B, Kulcs), e.Nev));
            Assert.Contains(Olvas(Ker(new NameValueCollection { { "full", "1" } }).Body), e => Van(e.B, Kulcs));
        }

        [Fact]
        public void Visszaallitas_a_helyi_titkok_megtartasaval()
        {
            string zip = Kulcsnelkul(Ws());
            var ws = Ws("HELYIKULCS0000000000000000000003");
            File.WriteAllText(Path.Combine(ws.L.App, "titkok.json"), "helyi");
            File.WriteAllText(Path.Combine(ws.L.Data, "idojaras_adatok.csv"), "elrontva");
            using (Ctx.Enter(ws))
            {
                string j = BackupService.RestoreFrom(zip);
                Assert.Contains("\"restored\":", j); Assert.Contains("\"noKey\":false", j);
                Assert.Equal("HELYIKULCS0000000000000000000003", Settings.ReadIni(ws.L.DlIni)["ApiKey"]);
                // a mostani állapotról előtte mentés készült
                Assert.Contains(Olvas(File.ReadAllBytes(BackupService.Latest().FullName)), e => Van(e.B, "elrontva"));
            }
            Assert.Equal("helyi", File.ReadAllText(Path.Combine(ws.L.App, "titkok.json")));
            Assert.StartsWith("epoch;temp", File.ReadAllText(Path.Combine(ws.L.Data, "idojaras_adatok.csv")));
            Assert.Empty(Directory.GetFiles(ws.L.Base, "*visszaallit*", SearchOption.AllDirectories));
        }

        [Fact]
        public void Helyi_kulcs_nelkul_a_visszaallitas_jelzi_a_teljes_mentes_viszont_visszahozza()
        {
            var forras = Ws();
            foreach (bool teljes in new[] { false, true })
            {
                var ws = Ws("", titkok: false);
                using (Ctx.Enter(ws)) Assert.Contains("\"noKey\":" + (teljes ? "false" : "true"), BackupService.RestoreFrom(teljes ? Ment(forras) : Kulcsnelkul(forras)));
                Assert.Equal(teljes, File.Exists(Path.Combine(ws.L.App, "titkok.json")));
            }
        }

        [Fact]
        public void Letoltes_kozben_nem_indul_mentes_es_visszaallitas()
        {
            var ws = Ws(); string zip = Ment(ws);
            string csv = Path.Combine(ws.L.Data, "idojaras_adatok.csv");
            File.WriteAllText(csv, "uj");
            using (WorkspaceLock.Acquire(ws.L.DlApp, TimeSpan.Zero))
            using (Ctx.Enter(ws))
            {
                Assert.Contains("Épp fut egy letöltés", BackupService.RestoreFrom(zip));
                Assert.Contains("Épp fut egy letöltés", Api.Handle("backup", new NameValueCollection(), "POST", null, out _));
            }
            Assert.Equal("uj", File.ReadAllText(csv));
            Assert.Single(Directory.GetFiles(BackupMappa(ws), "*.zip"));
        }

        [Fact]
        public void Hibas_zip_semmit_nem_valtoztat()
        {
            var ws = Ws(); string f = TesztKornyezet.UjMappa("rossz") + ".zip";
            File.WriteAllText(f, "ez nem zip");
            using (Ctx.Enter(ws)) Assert.Contains("A visszaállítás nem sikerült", BackupService.RestoreFrom(f));
            Assert.StartsWith("epoch;temp", File.ReadAllText(Path.Combine(ws.L.Data, "idojaras_adatok.csv")));
            using (var l = WorkspaceLock.Acquire(ws.L.DlApp, TimeSpan.Zero)) Assert.NotNull(l);   // a zár felszabadult
        }

        static string BackupMappa(WorkspaceContext ws) => Path.Combine(ws.L.DlApp, "mentesek");

        [Fact]
        public void Forgatas_azonos_masodpercben_is_es_a_felbemaradt_mentes_eltunik()
        {
            var ws = Ws(); string dir = BackupMappa(ws);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "mentes_2026-01-01_000000.zip.tmp"), "csonka");
            File.WriteAllText(Path.Combine(dir, "sajat.zip"), "a felhasználóé");
            using (Clock.Freeze(new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc))) for (int i = 0; i < 5; i++) Ment(ws);
            Assert.Equal(3, Directory.GetFiles(dir, "mentes_*.zip").Length);   // MentesekSzama=3
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            Assert.True(File.Exists(Path.Combine(dir, "sajat.zip")));
        }
    }
}
