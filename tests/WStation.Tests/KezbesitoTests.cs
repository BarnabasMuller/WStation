using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WStation.Core;
using WStation.Core.Common;
using WStation.Core.Download;
using Xunit;

namespace WStation.Tests
{
    /// <summary>5.5 (PLAN-3.0 8.5, 10.7): kimenő értesítések hamis kiszolgálóval, tiltott címek, csendes órák, „nem jön adat”.</summary>
    public class KezbesitoTests
    {
        /// <summary>Hamis kiszolgáló a saját gépen: minden kapcsolatot a megadott kezelőnek ad.</summary>
        sealed class Hamis : IDisposable
        {
            readonly TcpListener l = new(IPAddress.Loopback, 0);
            public readonly List<string> Kapott = new();
            public int Kapu => ((IPEndPoint)l.LocalEndpoint).Port;
            public Hamis(Action<Stream, List<string>> kezelo)
            {
                l.Start();
                Szal(() =>
                {
                    while (true)
                    {
                        TcpClient c; try { c = l.AcceptTcpClient(); } catch (Exception) { return; }
                        Szal(() => { using (c) { c.ReceiveTimeout = 20000; try { kezelo(c.GetStream(), Kapott); } catch (Exception) { } } });
                    }
                });
            }
            static void Szal(Action a) => new Thread(() => a()) { IsBackground = true }.Start();   // ne a közös szálkészletből
            public void Dispose() => l.Stop();
        }
        static string Sor(Stream s) { var b = new List<byte>(); int x; while ((x = s.ReadByte()) >= 0 && x != '\n') b.Add((byte)x); return Encoding.UTF8.GetString(b.ToArray()).TrimEnd('\r'); }
        static void Ir(Stream s, string t) { s.Write(Encoding.ASCII.GetBytes(t)); s.Flush(); }

        static Hamis Http(Func<int, string> valasz)
        {
            int n = 0;
            return new Hamis((s, k) =>
            {
                var fej = new StringBuilder(); string sor; int hossz = 0;
                while ((sor = Sor(s)).Length > 0) { fej.Append(sor).Append('\n'); if (sor.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) hossz = int.Parse(sor[15..]); }
                var b = new byte[hossz]; s.ReadExactly(b);
                lock (k) k.Add(fej + "\n" + Encoding.UTF8.GetString(b));
                Ir(s, "HTTP/1.1 " + valasz(Interlocked.Increment(ref n)) + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            });
        }
        static readonly OutboundPolicy Sajat = new() { AllowInternalHttp = true, TestAllow = IPAddress.IsLoopback };

        static (WorkspaceRegistry R, NotifyTargets T) Uj(params TimeSpan[] ismetles)
        {
            string d = DownloadEngineTests.Mappa(TesztKornyezet.UjMappa("kezbesito")); Layout.For(d).Ensure();
            var r = new WorkspaceRegistry(d, true, w => w.Status = "ready");
            return (r, r.Notify = new NotifyTargets(Layout.For(d), Sajat, ismetles));
        }
        static void Var(Func<bool> f) { var sw = Stopwatch.StartNew(); while (!f()) { Assert.True(sw.Elapsed.TotalSeconds < 30, "nem történt meg"); Thread.Sleep(10); } }

        [Fact]
        public void Tiltott_cimek()
        {
            var alap = new OutboundPolicy(); var belso = new OutboundPolicy { AllowInternalHttp = true };
            foreach (var u in new[] { null, "", "ntfy.sh/x", "ftp://a/b", "file:///etc/passwd", "http://pelda.hu/x", "http://192.168.1.5/x", "https://nev:jelszo@pelda.hu/", "https://127.0.0.1/", "https://169.254.169.254/latest", "https://[::1]/", "https://0.0.0.0/", "https://224.0.0.1/",
                "https://[::ffff:127.0.0.1]/", "https://[64:ff9b::7f00:1]/", "https://[fe80::1]/", "https://[2002:7f00:1::]/", "https://2130706433/", "https://0x7f.1/" })
                Assert.Throws<ArgumentException>(() => alap.CheckUrl(u!));
            foreach (var u in new[] { "https://ntfy.sh/x", "https://192.168.1.5/x", "https://8.8.8.8/" }) alap.CheckUrl(u);
            foreach (var u in new[] { "http://192.168.1.5/x", "http://10.1.1.1/", "http://172.31.0.1/", "http://nas.local/x" }) belso.CheckUrl(u);
            foreach (var u in new[] { "http://8.8.8.8/", "http://172.32.0.1/", "http://127.0.0.1/", "http://169.254.169.254/" }) Assert.Throws<ArgumentException>(() => belso.CheckUrl(u));
            // a név csak kapcsolódáskor derül ki: a saját gépre mutató név sem jó
            using var h = Http(_ => "200 OK");
            Assert.Contains("nem küldhet", Assert.Throws<IOException>(() => new WebhookChannel("http://localhost:" + h.Kapu + "/", belso).Send("a", "b", default)).Message);
            Assert.Empty(h.Kapott);
        }

        [Fact]
        public void Ntfy_es_webhook_kuldese_atiranyitas_nelkul()
        {
            using var h = Http(_ => "200 OK");
            new NtfyChannel("http://127.0.0.1:" + h.Kapu + "/tema", "tk_123", Sajat).Send("Erős szél\r\nX-Hamis: 1", "Széllökés 80 km/h", default);
            Assert.StartsWith("POST /tema ", h.Kapott[0]); Assert.Contains("Authorization: Bearer tk_123", h.Kapott[0]); Assert.EndsWith("\nSzéllökés 80 km/h", h.Kapott[0]);
            Assert.DoesNotContain("X-Hamis", h.Kapott[0]); Assert.Contains("=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes("Erős szél  X-Hamis: 1")) + "?=", h.Kapott[0]);
            new WebhookChannel("http://127.0.0.1:" + h.Kapu + "/w?k=1", Sajat).Send("Cím \"x\"", "a\nb", default);
            var j = JsonDocument.Parse(h.Kapott[1].Split("\n\n", 2)[1]).RootElement;
            Assert.Equal(("Cím \"x\"", "a\nb"), (j.GetProperty("title").GetString(), j.GetProperty("text").GetString()));

            using var masik = Http(_ => "200 OK"); using var at = Http(_ => "302 Found\r\nLocation: http://127.0.0.1:" + masik.Kapu + "/");
            Assert.Contains("(302)", Assert.Throws<IOException>(() => new WebhookChannel("http://127.0.0.1:" + at.Kapu + "/titkos-ut", Sajat).Send("a", "b", default)).Message);
            Assert.Empty(masik.Kapott);
            int zart; using (var z = Http(_ => "")) zart = z.Kapu;
            var ex = Assert.Throws<IOException>(() => new WebhookChannel("http://127.0.0.1:" + zart + "/titkos-ut", Sajat).Send("a", "b", default));
            Assert.Equal("A kiszolgáló nem érhető el.", ex.Message); Assert.DoesNotContain("titkos-ut", ex.ToString());
        }

        // ------------------------------------------------------------------ e-mail

        static X509Certificate2 Tanusitvany()
        {
            using var k = RSA.Create(2048);
            using var c = new CertificateRequest("CN=localhost", k, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pfx), null);
        }
        static Hamis Smtp(X509Certificate2 cert, bool tls = true, string auth = "235 ok") => new((alap, k) =>
        {
            Stream s = alap; Ir(s, "220 hamis\r\n"); bool titkos = false, adat = false;
            while (true)
            {
                string sor = Sor(s); lock (k) k.Add((titkos ? "T " : "N ") + sor);
                if (adat) { if (sor == ".") { adat = false; Ir(s, "250 ok\r\n"); } continue; }
                if (sor.Length == 0) return;
                if (sor.StartsWith("EHLO")) Ir(s, tls && !titkos ? "250-hamis\r\n250 STARTTLS\r\n" : "250-hamis\r\n250 AUTH PLAIN\r\n");
                else if (sor == "STARTTLS") { Ir(s, "220 ok\r\n"); var t = new SslStream(s); t.AuthenticateAsServer(cert); s = t; titkos = true; }
                else if (sor.StartsWith("AUTH")) Ir(s, auth + "\r\n");
                else if (sor == "DATA") { adat = true; Ir(s, "354 johet\r\n"); }
                else if (sor == "QUIT") { Ir(s, "221 viszlat\r\n"); return; }
                else Ir(s, "250 ok\r\n");
            }
        });
        static SmtpChannel Level(int kapu, bool elfogad = true) => new(new SmtpChannel.Config { Host = "localhost", Port = kapu, User = "en", Password = "Jelsz-9", From = "wstation@pelda.hu", To = "te@pelda.hu" }, Sajat)
            { Limit = TimeSpan.FromMinutes(3), TestCertificate = elfogad ? (_, _, _, _) => true : null };

        [Fact]
        public void Email_csak_titkositva_megy_el()
        {
            using var cert = Tanusitvany();
            using (var h = Smtp(cert))
            {
                Level(h.Kapu).Send("Fagyveszély – " + new string('ő', 60), "Első sor\n.\nHőmérséklet −3 °C", default);
                Assert.Equal(new[] { "N EHLO wstation", "N STARTTLS" }, h.Kapott.Where(x => x[0] == 'N'));
                Assert.Contains("T AUTH PLAIN " + Convert.ToBase64String(Encoding.UTF8.GetBytes("\0en\0Jelsz-9")), h.Kapott);
                Assert.Contains("T MAIL FROM:<wstation@pelda.hu>", h.Kapott); Assert.Contains("T RCPT TO:<te@pelda.hu>", h.Kapott);
                Assert.All(h.Kapott, x => Assert.True(x.Length < 100, x));
                int ures = h.Kapott.IndexOf("T "), veg = h.Kapott.IndexOf("T .");
                Assert.Equal("Első sor\r\n.\r\nHőmérséklet −3 °C", Encoding.UTF8.GetString(Convert.FromBase64String(string.Concat(h.Kapott.Skip(ures + 1).Take(veg - ures - 1).Select(x => x[2..])))));
                string targy = string.Concat(h.Kapott.SkipWhile(x => !x.StartsWith("T Subject")).TakeWhile(x => x.Contains("=?UTF-8")).Select(x => Encoding.UTF8.GetString(Convert.FromBase64String(x.Split("?B?")[1].Split("?=")[0]))));
                Assert.Equal("Fagyveszély – " + new string('ő', 60), targy);
            }
            using (var h = Smtp(cert, tls: false))
            {
                Assert.Contains("nem kínál titkosítást", Assert.Throws<IOException>(() => Level(h.Kapu).Send("a", "b", default)).Message);
                Assert.DoesNotContain(h.Kapott, x => x.Contains("AUTH"));
            }
            using (var h = Smtp(cert)) Assert.Contains("tanúsítványa nem megbízható", Assert.Throws<IOException>(() => Level(h.Kapu, false).Send("a", "b", default)).Message);
            using (var h = Smtp(cert, auth: "535 nem")) { var ex = Assert.Throws<IOException>(() => Level(h.Kapu).Send("a", "b", default)); Assert.Contains("elutasította a belépést", ex.Message); Assert.DoesNotContain("Jelsz-9", ex.ToString()); }
            foreach (var c in new[] { "", "a", "a@", "@b", "a@b>c", "a b@c", "a@b\r\nDATA", "a@b@c", "é@b.hu" }) Assert.False(SmtpChannel.ValidAddress(c), c);
        }

        // ------------------------------------------------------------------ beállítás, kézbesítés

        static ApiResponse Api(WorkspaceRegistry r, string cim, string? torzs = null, Role sz = Role.Admin)
            => ApiRouter.Run(r, ApiRouter.Match(cim, torzs == null ? "GET" : "POST", out var id, out _), id, new(), torzs, sz);

        [Fact]
        public void Beallitas_a_titkok_soha_nem_jonnek_vissza()
        {
            var (r, _) = Uj(); var l = Layout.For(r.Home); const string cim = "/api/sys/notify/targets";
            var v = Api(r, cim, "{\"ntfy\":{\"be\":true,\"cim\":\"https://ntfy.sh/titkos-tema-1\",\"token\":\"tk_titkos1\"},\"smtp\":{\"be\":true,\"kiszolgalo\":\"smtp.pelda.hu\",\"kapu\":465,\"felhasznalo\":\"en\",\"felado\":\"a@pelda.hu\",\"cimzett\":\"b@pelda.hu\",\"jelszo\":\"JelszoXY1\"}}");
            Assert.True(v.Status == 200, v.Text);
            string t = Api(r, cim).Text;
            Assert.Equal(v.Text, t); foreach (var x in new[] { "titkos", "JelszoXY1" }) Assert.DoesNotContain(x, t);
            Assert.Contains("\"gep\":\"ntfy.sh\"", t); Assert.Contains("\"kapu\":465", t);
            string fajl = File.ReadAllText(Path.Combine(l.App, NotifyTargets.FileName)); foreach (var x in new[] { "titkos", "JelszoXY1" }) Assert.DoesNotContain(x, fajl);
            Assert.Equal(200, Api(r, cim, "{\"ntfy\":{\"cim\":\"\",\"token\":\"\"}}").Status);   // üres: marad
            Assert.Equal(("https://ntfy.sh/titkos-tema-1", "tk_titkos1"), (SecretStore.Get(l, "ntfy.cim"), SecretStore.Get(l, "ntfy.token")));
            string elott = File.ReadAllText(Path.Combine(l.App, SecretStore.FileName)) + Api(r, cim).Text;
            foreach (var rossz in new[] { "", "[]", "{\"ntfy\":5}", "{\"ntfy\":{\"cim\":\"http://ntfy.sh/x\"}}", "{\"ntfy\":{\"cim\":\"https://127.0.0.2.x y\"}}", "{\"webhook\":{\"be\":true}}", "{\"smtp\":{\"cimzett\":\"rossz\"}}", "{\"smtp\":{\"kapu\":0}}",
                "{\"smtp\":{\"kiszolgalo\":\"a b\"}}", "{\"smtp\":{\"kiszolgalo\":\"\"}}", "{\"webhook\":{\"cim\":\"https://jo.hu/x\"},\"smtp\":{\"kapu\":\"x\"}}" })
                Assert.True(Api(r, cim, rossz).Status == 400, rossz);
            Assert.Equal(elott, File.ReadAllText(Path.Combine(l.App, SecretStore.FileName)) + Api(r, cim).Text);   // hibás kérés semmit nem írt
            r.Notify = null; Assert.Equal(404, Api(r, cim).Status);
        }

        [Fact]
        public void Kezbesites_ismetlessel_es_proba()
        {
            using var h = Http(n => n <= 2 ? "500 hiba" : "200 OK"); using var rossz = Http(_ => "403 nem");
            var (r, t) = Uj(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50));
            Assert.Equal(400, Api(r, "/api/sys/notify/test", "{\"id\":\"ntfy\"}").Status);
            Assert.Equal(200, Api(r, "/api/sys/notify/targets", "{\"belsoHttp\":true,\"ntfy\":{\"be\":true,\"cim\":\"http://localhost:" + h.Kapu + "/t\"},\"webhook\":{\"be\":true,\"cim\":\"http://localhost:" + rossz.Kapu + "/titkos-ut\"}}").Status);
            t.Notify("Cím", "Szöveg"); Var(() => t.Idle);
            Assert.Equal((3, 3), (h.Kapott.Count, rossz.Kapott.Count));
            var j = JsonDocument.Parse(Api(r, "/api/sys/notify/targets").Text).RootElement;
            Assert.Equal("", j.GetProperty("ntfy").GetProperty("hiba").GetString()); Assert.Contains("(403)", j.GetProperty("webhook").GetProperty("hiba").GetString());
            string naplo = File.ReadAllText(Layout.For(r.Home).ErrorLog); Assert.Contains("(webhook) nem ment el", naplo); Assert.DoesNotContain("titkos-ut", naplo);
            Assert.Equal(200, Api(r, "/api/sys/notify/test", "{\"id\":\"ntfy\"}").Status); Assert.Equal(502, Api(r, "/api/sys/notify/test", "{\"id\":\"webhook\"}").Status);
        }

        // ------------------------------------------------------------------ szabályok

        static List<string> Ellenoriz(DateTime most, DateTime utolso, string tovabb, bool halozat = true, string zona = "Europe/Budapest")
        {
            string d = DownloadEngineTests.Mappa(TesztKornyezet.UjMappa("nincsadat"), "ITESZT1", "TESZTKULCS0000000000000000000001", tovabb.Split(';')); var l = Layout.For(d); l.Ensure();
            File.WriteAllText(l.Settings, "Idozona=" + zona + "\n");
            var ki = new List<string>();
            using (Clock.Freeze(most))
                for (int i = 0; i < 2; i++)
                {
                    using var wu = new DownloadEngineTests.HamisWu { Kulon = u => u.Contains("dailysummary") ? null : !halozat && u.Contains("/current") | u.Contains("all/1day") ? DownloadEngineTests.HamisWu.Valasz("{}", HttpStatusCode.NotFound)
                        : DownloadEngineTests.HamisWu.Valasz("{\"observations\":[{\"stationID\":\"ITESZT1\",\"tz\":\"UTC\",\"obsTimeUtc\":\"" + utolso.ToString("yyyy-MM-ddTHH:mm:ssZ") + "\",\"obsTimeLocal\":\"" + utolso.ToString("yyyy-MM-dd HH:mm:ss") + "\",\"epoch\":" + new DateTimeOffset(utolso, TimeSpan.Zero).ToUnixTimeSeconds() + ",\"metric\":{\"tempAvg\":-4,\"tempLow\":-5,\"tempHigh\":-3}}]}") };
                    new DownloadEngine(l, null, new DownloadOptions { Handler = wu, Notify = (c, s) => ki.Add(c + "|" + s) }, default).Run();
                }
            return ki;
        }

        [Fact]
        public void Nem_jon_adat_az_allomasrol()
        {
            var most = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);
            Assert.Empty(Ellenoriz(most, most.AddHours(-5), "RiasztasFagy=false"));                                  // alapból ki
            var k = Assert.Single(Ellenoriz(most, most.AddHours(-5), "RiasztasFagy=false;RiasztasNincsAdat=true"));   // kétszer futott, egyszer szól
            Assert.Contains("Nem jön adat az állomásról", k); Assert.Contains("kora: 5 óra.", k);
            string en = Langs.T(k.Split('|')[1], "en"); Assert.Equal("Age of the last reading: 5 hours. Check the station's power and internet connection.", en);
            Assert.Empty(Ellenoriz(most, most.AddHours(-5), "RiasztasFagy=false;RiasztasNincsAdat=true;NincsAdatOra=6"));
            Assert.Empty(Ellenoriz(most, most.AddHours(-1), "RiasztasFagy=false;RiasztasNincsAdat=true"));
            // a hívási keret miatt félbemaradt letöltés nem az állomás hibája
            Assert.Empty(Ellenoriz(most, most.AddHours(-5), "RiasztasFagy=false;RiasztasNincsAdat=true;MaxCallsPerRun=2"));
        }

        [Fact]
        public void A_csendes_orak_a_munkaterulet_ideje_szerint()
        {
            var most = new DateTime(2026, 1, 10, 6, 30, 0, DateTimeKind.Utc);   // Budapest 07:30, London 06:30
            Assert.Single(Ellenoriz(most, most.AddMinutes(-5), "CsendesTol=22;CsendesIg=7"));
            Assert.Empty(Ellenoriz(most, most.AddMinutes(-5), "CsendesTol=22;CsendesIg=7", zona: "Europe/London"));
            Assert.Empty(Ellenoriz(most, most.AddMinutes(-5), "CsendesTol=22;CsendesIg=8"));
        }
    }
}
