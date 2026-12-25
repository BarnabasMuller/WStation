using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.IO.Compression;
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
    /// <summary>5.6 (PLAN-3.0 7.6, 10.5, 10.8): titkok tárolása, kitakarás a naplókban, ellenőrzési napló.</summary>
    public class TitokTests
    {
        const string Kulcs = "TITOKTESZTKULCS00000000000000001", UjKulcs = "TITOKTESZTKULCS00000000000000002", Jelszo = "Tit+ok/Jelszó é 77";

        static WorkspaceRegistry Uj()
        {
            string d = DownloadEngineTests.Mappa(TesztKornyezet.UjMappa("titok"), "ITESZT1", Kulcs); Layout.For(d).Ensure();
            return new WorkspaceRegistry(d, true, w => w.Status = "ready");
        }
        sealed class Auth : IAuth
        {
            public Role Szerep = Role.Admin; public bool Friss = true;
            public Role Authenticate(ApiRequest r) => Szerep;
            public bool AllowsPublic => true;
            public bool Confirmed(ApiRequest r) => Friss;
            public string DeniedMessage => "Jelentkezz be.";
        }
        const string Munkamenet = "abcdef0123456789munkamenet";
        static ApiRequest Keres(string cim, string metodus = "GET", string torzs = "{}", bool titkos = true) => new()
        {
            Path = cim, RawPath = cim, Method = metodus, Query = new NameValueCollection(), OwnHeader = "1", OwnOrigins = Array.Empty<string>(), Encrypted = titkos, Remote = "192.168.1.20", Cookie = Munkamenet,
            Body = new MemoryStream(Encoding.UTF8.GetBytes(torzs)), ContentLength = Encoding.UTF8.GetByteCount(torzs)
        };

        [Fact]
        public void Titok_beallitasa_az_ures_ertek_marad_es_csak_a_tulajdonos_olvashatja()
        {
            var l = Layout.For(Uj().Home); string f = Path.Combine(l.App, SecretStore.FileName);
            Assert.Null(SecretStore.Get(l, "smtp.jelszo")); Assert.False(File.Exists(f));
            Assert.True(SecretStore.Set(l, "smtp.jelszo", Jelszo)); Assert.True(SecretStore.Set(l, "ntfy.token", "token-123456"));
            Assert.False(SecretStore.Set(l, "smtp.jelszo", "")); Assert.False(SecretStore.Set(l, "smtp.jelszo", Jelszo));
            Assert.Equal((Jelszo, "token-123456"), (SecretStore.Get(l, "smtp.jelszo"), SecretStore.Get(l, "ntfy.token")));
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(f));
            Assert.True(SecretStore.Remove(l, "ntfy.token")); Assert.False(SecretStore.Has(l, "ntfy.token")); Assert.True(SecretStore.Has(l, "smtp.jelszo"));
            foreach (var n in new[] { "", "A", "../x", "a b", null }) Assert.Throws<ArgumentException>(() => SecretStore.Set(l, n!, "x"));
            Assert.Throws<ArgumentException>(() => SecretStore.Set(l, "a", "két\nsor"));
            // a sérült fájlt nem írja felül, és a hibaüzenet nem idézi a tartalmát
            File.WriteAllText(f, "{\"a\":\"FELBE-TITOK");
            Assert.DoesNotContain("FELBE", Assert.Throws<IOException>(() => SecretStore.Set(l, "a", "érték-1")).ToString());
            Assert.Contains("FELBE", File.ReadAllText(f));
        }

        [Fact]
        public void Az_ismert_titok_egyik_naploba_sem_kerul()
        {
            var r = Uj(); var l = Layout.For(r.Home);
            SecretStore.Set(l, "smtp.jelszo", Jelszo);
            Settings.ReadIni(l.DlIni);
            string szoveg = "hiba: " + Jelszo + " | https://x/?k=" + Uri.EscapeDataString(Jelszo) + " | " + Kulcs.ToLowerInvariant();
            using (r.Enter("alap")) AppState.Log(szoveg);
            new DlLog(Path.Combine(l.DlApp, "proba.log"), null).Info(szoveg);
            new AuditLog(r.Home).Write(Role.Admin, Munkamenet, "::1", "proba", szoveg, "200");
            foreach (var f in new[] { l.ErrorLog, Path.Combine(l.DlApp, "proba.log"), Path.Combine(r.Home, "rendszer", "naplo", "audit.log") })
            {
                string t = File.ReadAllText(f);
                Assert.Contains("hiba: ", t);
                foreach (var x in new[] { Jelszo, Uri.EscapeDataString(Jelszo), Kulcs, "77" }) Assert.DoesNotContain(x, t, StringComparison.OrdinalIgnoreCase);
            }
            SecretMask.Register("megszunt-titok"); Assert.Equal("<kulcs>", SecretMask.Apply("megszunt-titok"));
            SecretMask.Forget("megszunt-titok"); Assert.Equal("megszunt-titok", SecretMask.Apply("megszunt-titok"));
        }

        [Fact]
        public void A_kulcs_csereje_csak_titkositva_es_a_kulcs_sehol_nem_jelenik_meg()
        {
            var r = Uj(); var l = Layout.For(r.Home); var auth = new Auth(); var kapu = new ApiGate(r, auth, true, new AuditLog(r.Home));
            const string cim = "/api/ws/alap/dlsettings/apikey"; string torzs = "{\"apiKey\":\"" + UjKulcs + "\"}";
            Assert.Equal(403, kapu.Handle(Keres(cim, "POST", torzs, false)).Status);
            Assert.Equal(Kulcs, Settings.ReadIni(l.DlIni)["ApiKey"]);
            var v = kapu.Handle(Keres(cim, "POST", torzs));
            Assert.Equal((200, "{\"beallitva\":true}"), (v.Status, v.Text));
            Assert.Equal((UjKulcs, "ITESZT1"), (Settings.ReadIni(l.DlIni)["ApiKey"], Settings.ReadIni(l.DlIni)["StationId"]));
            foreach (var rossz in new[] { "", "{}", "{\"apiKey\":\"\"}", "{\"apiKey\":\"rövid\"}", "{\"apiKey\":\"ABCDEFGH\\nStationId=X\"}", "{\"apiKey\":5}" }) Assert.Equal(400, kapu.Handle(Keres(cim, "POST", rossz)).Status);
            auth.Szerep = Role.Nezo; Assert.Equal(403, kapu.Handle(Keres(cim, "POST", torzs)).Status);
            var hol = Directory.GetFiles(r.Home, "*", SearchOption.AllDirectories).Where(f => File.ReadAllText(f).Contains(UjKulcs));
            Assert.Equal(new[] { Path.GetFullPath(l.DlIni) }, hol.Select(Path.GetFullPath));
        }

        [Fact]
        public void A_titkok_a_teljes_mentesben_igen_a_masolatban_nem()
        {
            var r = Uj(); var l = Layout.For(r.Home); SecretStore.Set(l, "ntfy.token", "token-mentes-123");
            File.WriteAllText(Path.Combine(l.Data, "idojaras_adatok.csv"), "a;b\n");
            using (r.Enter("alap"))
            {
                Assert.Equal(0, new DownloadEngine(l, r.Home, new DownloadOptions(), default).BackupOnly(true).Code);
                bool Van(bool teljes)
                {
                    using var z = new ZipArchive(new MemoryStream(BackupService.CopyBytes(BackupService.Latest(), teljes)));
                    return z.Entries.Any(e => { using var s = new StreamReader(e.Open()); string t = s.ReadToEnd(); return t.Contains("token-mentes-123") || t.Contains(Kulcs); });
                }
                Assert.True(Van(true)); Assert.False(Van(false));
            }
        }

        [Fact]
        public void Ellenorzesi_naplo_a_jelzos_cimekrol_az_elutasitottrol_is()
        {
            var r = Uj(); var auth = new Auth(); var naplo = new AuditLog(r.Home); var kapu = new ApiGate(r, auth, true, naplo);
            kapu.Handle(Keres("/api/ws/alap/status")); kapu.Handle(Keres("/api/ws/alap/ui", "POST"));       // nem jelzős: nincs nyoma
            Assert.Equal("{\"items\":[]}", kapu.Handle(Keres("/api/sys/audit")).Text);
            kapu.Handle(Keres("/api/ws/alap/alerts", "POST"));
            auth.Friss = false; kapu.Handle(Keres("/api/sys/workspaces/delete", "POST", "{\"id\":\"x\"}"));
            auth.Szerep = Role.Nezo; kapu.Handle(Keres("/api/ws/alap/ini", "POST", "{\"HelyNev\":\"BIZALMAS\"}")); Assert.Equal(403, kapu.Handle(Keres("/api/sys/audit")).Status);
            auth.Szerep = Role.Admin;
            string t = kapu.Handle(Keres("/api/sys/audit")).Text;
            var s = JsonDocument.Parse(t).RootElement.GetProperty("items").EnumerateArray().Select(e => string.Join("|", new[] { "szerep", "ip", "muvelet", "cel", "eredmeny" }.Select(k => e.GetProperty(k).GetString()))).ToArray();
            Assert.Equal(new[] { "nezo|192.168.1.20|POST ws/ini|alap|403", "admin|192.168.1.20|POST sys/workspaces/delete||403", "admin|192.168.1.20|POST ws/alerts|alap|200" }, s);
            Assert.DoesNotContain("BIZALMAS", t); Assert.DoesNotContain("abcdef", t); Assert.Contains(AuditLog.SessionTag(Munkamenet), t);
            Assert.Equal(404, new ApiGate(r, auth, false).Handle(Keres("/api/sys/audit")).Status);   // helyben nincs
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(r.Home, "rendszer", "naplo", "audit.log")));
        }

        [Fact]
        public async Task Ellenorzesi_naplo_forgatasa_parhuzamos_irassal_es_hamis_sorral()
        {
            var r = Uj(); var n = new AuditLog(r.Home, 2000);
            await Task.WhenAll(Enumerable.Range(0, 300).Select(i => Task.Run(() => n.Write(Role.Admin, null, "ip", "m" + i + "\n{\"hamis\":1}", null, "ok"))));
            var f = Directory.GetFiles(Path.Combine(r.Home, "rendszer", "naplo"));
            Assert.Equal(AuditLog.Files, f.Length);
            Assert.All(f, x => { Assert.InRange(new FileInfo(x).Length, 1, 2000); Assert.All(File.ReadAllLines(x), s => Assert.True(JsonDocument.Parse(s).RootElement.TryGetProperty("muvelet", out _))); });
            File.AppendAllText(Path.Combine(r.Home, "rendszer", "naplo", "audit.log"), "{\"félbe");
            Assert.InRange(JsonDocument.Parse(n.ListJson(50)).RootElement.GetProperty("items").GetArrayLength(), 49, 50);
        }
    }
}
