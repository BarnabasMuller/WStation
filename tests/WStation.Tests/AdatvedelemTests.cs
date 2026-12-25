using System;
using System.IO;
using System.Linq;
using System.Text;
using WStation.Core;
using WStation.Core.Common;
using WStation.Core.Download;
using Xunit;

namespace WStation.Tests
{
    /// <summary>A kézzel írt adatok nem veszhetnek el attól, hogy egy fájlt épp más program fog, vagy hogy megsérült.</summary>
    public class AdatvedelemTests
    {
        static WorkspaceContext Ws()
        {
            var l = Layout.For(TesztKornyezet.UjMappa("adatvedelem")); l.Ensure(); Directory.CreateDirectory(l.DlApp);
            return new WorkspaceContext(l) { backupChecked = true };
        }
        static string Ir(WorkspaceContext ws, string nev, string t) { string p = Path.Combine(ws.L.App, nev); File.WriteAllText(p, t); return p; }
        static FileStream Fog(string p) => new(p, FileMode.Open, FileAccess.Read, FileShare.None);
        const string Kalib = "{\"enabled\":true,\"mode\":\"global\",\"factor\":0,\"rows\":[{\"from\":\"2026-05-01\",\"to\":\"2026-05-02\",\"manual\":12.5,\"note\":\"\"}]}";
        const string Egy = "[{\"date\":\"2026-05-01\",\"text\":\"metszés\"}]";

        [Fact]
        public void Foglalt_fajl_nem_szamit_uresnek()
        {
            var ws = Ws(); int st;
            using (Ctx.Enter(ws))
            {
                using (Fog(Ir(ws, "naplo.json", Egy))) Assert.Throws<IOException>(() => JsonStore.Handle("naplo", "GET", null!, out st));
                Assert.Equal(Egy, JsonStore.Handle("naplo", "GET", null!, out st));
                using (Fog(Ir(ws, "felulet.json", "{\"theme\":\"dark\"}"))) Assert.Throws<IOException>(() => UiSettings.Handle("GET", null!, Role.Admin, out st));

                var c = DConfig.Defaults(); c.log.Add(new DIrrigation { date = "2026-05-01", amount = 12 }); DroughtStore.Save(c); ws.DroughtCached = null;
                string p = Path.Combine(ws.L.App, "szarazsag.json"), elott = File.ReadAllText(p);
                using (Fog(p)) Assert.Throws<IOException>(() => DroughtStore.Get());
                Assert.Equal(elott, File.ReadAllText(p)); Assert.Equal(12, Assert.Single(DroughtStore.Get().log).amount);

                ChangeLog.Add("a", "k", "1", "2", null!); string v = Path.Combine(ws.L.App, "valtozasnaplo.json");
                using (Fog(v)) ChangeLog.Add("a", "k2", "1", "2", null!);
                ChangeLog.Add("a", "k3", "1", "2", null!);
                Assert.Contains("\"k\"", File.ReadAllText(v));

                string kal = Ir(ws, "kalibracio.json", Kalib), uj = "{\"enabled\":true,\"mode\":\"global\",\"factor\":1.2,\"rows\":[]}";
                using (Fog(kal)) Assert.Throws<IOException>(() => Calib.Handle("POST", uj, out st));
                Assert.Equal(Kalib, File.ReadAllText(kal)); Assert.Equal(12.5, Assert.Single(Calib.Load().rows).manual);
            }
        }

        [Fact]
        public void Serult_fajlrol_minden_valtozat_masolata_megmarad()
        {
            var ws = Ws(); int st;
            string[] Masolat(string s) => Directory.GetFiles(ws.L.App, s).Select(File.ReadAllText).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            using (Ctx.Enter(ws))
            {
                foreach (var t in new[] { "[{\"a", "[{\"b" }) { Ir(ws, "naplo.json", t); for (int i = 0; i < 2; i++) Assert.Equal("[]", JsonStore.Handle("naplo", "GET", null!, out st)); }
                Assert.Equal(new[] { "[{\"a", "[{\"b" }, Masolat("naplo_serult*.json"));
                string hibas = "[{\"date\":\"2026-05-01\"},{\"date\":\"tegnap\",\"text\":\"kézzel írt\"}]";
                Ir(ws, "naplo.json", hibas); Assert.DoesNotContain("tegnap", JsonStore.Handle("naplo", "GET", null!, out st)); Assert.Contains(hibas, Masolat("naplo_serult*.json"));
                Ir(ws, "felulet.json", "{x"); Assert.Equal("{}", UiSettings.Handle("GET", null!, Role.Admin, out st)); Assert.Equal(new[] { "{x" }, Masolat("felulet_serult*.json"));
                Ir(ws, "kalibracio.json", "{y"); for (int i = 0; i < 2; i++) Assert.Empty(Calib.Load().rows); Assert.Equal(new[] { "{y" }, Masolat("kalibracio_serult*.json"));
                Ir(ws, "valtozasnaplo.json", "[x"); ChangeLog.Add("a", "k", "1", "2", null!); Assert.Equal(new[] { "[x" }, Masolat("valtozasnaplo_serult*.json"));
            }
        }

        [Theory, InlineData(""), InlineData("null"), InlineData("[]"), InlineData("5"), InlineData("{\"a\":")]
        public void Ures_vagy_hibas_keres_hibauzenetet_kap(string body)
        {
            using (Ctx.Enter(Ws()))
            {
                int st;
                AlertSettings.Handle("POST", body, out st); Assert.Equal(400, st);
                IniEdit.Handle("POST", body, false, out st); Assert.Equal(400, st);
                DlSettings.Handle("POST", body, out st); Assert.Equal(400, st);
            }
        }

        [Fact]
        public void Felbeszakadt_telepites_utan_az_utemezes_nem_marad_kikapcsolva()
        {
            string jel = Path.Combine(Directory.CreateDirectory(TesztKornyezet.UjMappa("szunet")).FullName, "utemezes_szunetel.txt");
            bool be = true, hibas = false;
            bool Kapcsol(bool szunet) { if (hibas) return false; if (szunet && !be) return false; be = !szunet; return true; }
            SchedulePause Uj() => new(jel, Kapcsol, _ => { });

            var p = Uj(); p.Begin(); Assert.False(be); Assert.True(p.End()); Assert.True(be); Assert.False(File.Exists(jel));
            Uj().Begin(); Assert.False(be);                                   // itt meghal a telepítő
            p = Uj(); p.Begin(); Assert.True(p.End()); Assert.True(be); Assert.False(File.Exists(jel));
            be = false; p = Uj(); p.Begin(); Assert.True(p.End()); Assert.False(be); Assert.False(File.Exists(jel));   // a felhasználó kapcsolta ki: marad
            be = true; p = Uj(); p.Begin(); hibas = true; Assert.False(p.End()); Assert.True(File.Exists(jel));
            hibas = false; p = Uj(); p.Begin(); Assert.True(p.End()); Assert.True(be);
        }

        [Fact]
        public void Foglalt_beallitasfajlnal_nem_a_mentesbeli_kulcs_marad()
        {
            var ws = Ws();
            string Ini(string kulcs) => "ApiKey=" + kulcs + "\r\nStationId=ITESZT1\r\n";
            File.WriteAllText(ws.L.DlIni, Ini("MOSTANI"));
            string mentes = Path.Combine(ws.L.DlApp, "mentesbol.ini"); File.WriteAllText(mentes, Ini("REGI"));
            using (Fog(ws.L.DlIni)) Assert.Throws<IOException>(() => BackupService.KeepSecrets(mentes, ws.L.DlIni));
            Assert.Equal(Ini("REGI"), File.ReadAllText(mentes));
            BackupService.KeepSecrets(mentes, ws.L.DlIni); Assert.Equal("MOSTANI", Settings.ReadIni(mentes)["ApiKey"]);
            File.Delete(ws.L.DlIni); File.WriteAllText(mentes, Ini("REGI"));
            BackupService.KeepSecrets(mentes, ws.L.DlIni); Assert.Equal("REGI", Settings.ReadIni(mentes)["ApiKey"]);   // nincs mostani: a mentésbeli marad
        }

        [Fact]
        public void A_visszaallitas_nem_torli_a_kivalasztott_mentest()
        {
            var ws = Ws();
            File.WriteAllText(ws.L.DlIni, "ApiKey=TITKOSKULCS000000000000000000001\r\nStationId=ITESZT1\r\nMentesekSzama=1\r\n", new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(ws.L.Data, "idojaras_adatok.csv"), "epoch;temp\r\n1;2,5\r\n");
            using (Ctx.Enter(ws))
            {
                Assert.Equal(0, UpdateJob.Backup(true).Code); string zip = BackupService.Latest().FullName;
                File.WriteAllText(Path.Combine(ws.L.Data, "idojaras_adatok.csv"), "epoch;temp\r\n9;9\r\n");
                Assert.Contains("restored", BackupService.RestoreFrom(zip));
                Assert.True(File.Exists(zip)); Assert.Equal(2, Directory.GetFiles(BackupService.Dir, "mentes_*.zip").Length);
            }
        }
    }
}
