using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WStation.Core;
using WStation.Core.Common;
using Xunit;

namespace WStation.Tests
{
    /// <summary>3.3 (PLAN-3.0 7.4): fájlzár, munkaterület-zár, újrapróbáló atomi csere – két valódi folyamattal is, Windowson és Linuxon.</summary>
    public class ZarTests
    {
        static readonly Encoding Utf8 = new UTF8Encoding(false);

        static string Mappa()
        {
            string d = TesztKornyezet.UjMappa("zar");
            Directory.CreateDirectory(d);
            return d;
        }

        /// <summary>Egy másik folyamat, amely kizárólagosan nyitva tartja a fájlt, amíg le nem zárjuk (vagy ki nem lőjük).</summary>
        sealed class MasikFolyamat : IDisposable
        {
            readonly Process p;
            public MasikFolyamat(string fajl)
            {
                var psi = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
                if (OperatingSystem.IsWindows())
                {
                    psi.FileName = "powershell.exe";
                    psi.Environment["ZAR_FAJL"] = fajl;
                    foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command",
                        "$f=[IO.File]::Open($env:ZAR_FAJL,'OpenOrCreate','ReadWrite','None');[Console]::Out.WriteLine('kesz');[void][Console]::In.ReadLine();$f.Close()" })
                        psi.ArgumentList.Add(a);
                }
                else
                {
                    psi.FileName = "flock";   // util-linux; a .NET FileShare.None ugyanezt a zárat használja
                    foreach (var a in new[] { "-x", fajl, "-c", "echo kesz; read x" }) psi.ArgumentList.Add(a);
                }
                p = Process.Start(psi)!;
                Assert.Equal("kesz", p.StandardOutput.ReadLine());
            }
            public void Kilo() { p.Kill(true); p.WaitForExit(); }
            public void Dispose()
            {
                try { if (!p.HasExited) Kilo(); } catch (InvalidOperationException) { }   // már kilépett
                p.Dispose();
            }
        }

        [Fact]
        public async Task Masik_folyamat_zarjat_kivarja_es_a_kilovese_utan_megkapja()
        {
            string d = Mappa();
            using var masik = new MasikFolyamat(Path.Combine(d, WorkspaceLock.FileName));
            Assert.Null(WorkspaceLock.Acquire(d, TimeSpan.FromMilliseconds(300)));
            int vart = 0;
            var t = Task.Run(() => WorkspaceLock.Acquire(d, TimeSpan.FromSeconds(60), default, () => Interlocked.Increment(ref vart)));
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref vart) == 1, 30_000));
            Assert.False(t.IsCompleted);
            masik.Kilo();   // áramszünet / kilövés: nem marad árva zár
            using var z = await t;
            Assert.NotNull(z);
            Assert.Equal(1, vart);
        }

        [Fact]
        public void A_munkaterulet_zar_folyamaton_belul_is_kizar_es_elengedes_utan_ujra_megkaphato()
        {
            string d = Mappa();
            var a = WorkspaceLock.Acquire(d, TimeSpan.Zero);
            Assert.NotNull(a);
            Assert.Null(WorkspaceLock.Acquire(d, TimeSpan.Zero));
            using (var masik = WorkspaceLock.Acquire(Mappa(), TimeSpan.Zero)) Assert.NotNull(masik);   // másik munkaterület független
            a!.Dispose();
            a.Dispose();   // kétszer is lezárható
            Assert.StartsWith("pid=" + Environment.ProcessId + " ", File.ReadAllText(Path.Combine(d, WorkspaceLock.FileName)));
            using var b = WorkspaceLock.Acquire(d, TimeSpan.Zero);   // az ottmaradt (árva) zárfájl nem akadály
            Assert.NotNull(b);
        }

        [Fact]
        public void A_varakozas_megszakithato()
        {
            string d = Mappa();
            using var a = WorkspaceLock.Acquire(d, TimeSpan.Zero);
            using var cts = new CancellationTokenSource(200);
            var sw = Stopwatch.StartNew();
            Assert.ThrowsAny<OperationCanceledException>(() => WorkspaceLock.Acquire(d, TimeSpan.FromMinutes(5), cts.Token));
            Assert.True(sw.Elapsed.TotalSeconds < 30);
        }

        [Fact]
        public void Idotullepeskor_a_fajlzar_hibat_ad_es_nem_fut_zar_nelkul()
        {
            string f = Path.Combine(Mappa(), "a.ini");
            using var masik = new MasikFolyamat(f + ".zar");
            bool futott = false;
            var ex = Assert.Throws<IOException>(() => Guard.Locked(f, TimeSpan.FromMilliseconds(300), () => futott = true));
            Assert.False(futott);
            Assert.StartsWith("A fájlt épp egy másik WStation-program írja", ex.Message);
        }

        [Fact]
        public void Egymasba_agyazott_zar_azonnali_hiba_mas_fajlra_szabad()
        {
            string d = Mappa(), a = Path.Combine(d, "a.ini"), b = Path.Combine(d, "b.ini");
            var sw = Stopwatch.StartNew();
            Assert.Throws<InvalidOperationException>(() => Guard.Locked(a, () => Guard.Locked(a, () => { })));
            Assert.True(sw.Elapsed.TotalSeconds < 5);
            int n = 0;
            Guard.Locked(a, () => Guard.Locked(b, () => { n++; }));
            Guard.Locked(a, () => { n++; });   // a kivétel után is felszabadult
            Assert.Equal(2, n);
        }

        [Fact]
        public void Parhuzamos_olvasas_iras_egyetlen_modositast_sem_veszit()
        {
            string f = Path.Combine(Mappa(), "szamlalo.ini");
            File.WriteAllText(f, "n=0\n");
            Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
            {
                for (int i = 0; i < 25; i++)
                    Guard.Locked(f, TimeSpan.FromSeconds(60), () =>
                    {
                        int n = int.Parse(File.ReadAllLines(f)[0].Substring(2));
                        Guard.WriteAllLinesAtomic(f, new[] { "n=" + (n + 1) }, Utf8);
                        return 0;
                    });
            });
            Assert.Equal("n=200", File.ReadAllLines(f)[0]);
        }

        // Linuxon a megnyitott fájl is cserélhető, ezért ott a zárolt cél nem akadály – az újrapróbálás csak Windowson mérhető
        [LetoltoFact]
        public async Task Pillanatnyilag_zarolt_celfajlnal_a_csere_ujraprobal()
        {
            string f = Path.Combine(Mappa(), "a.json");
            File.WriteAllText(f, "régi");
            var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None);
            var t = Task.Run(() => Guard.WriteAllTextAtomic(f, "új", Utf8));
            await Task.Delay(600);
            Assert.False(t.IsCompleted);
            fs.Dispose();
            await t;
            Assert.Equal("új", File.ReadAllText(f));
            Assert.False(File.Exists(f + ".tmp"));
        }

        [LetoltoFact]
        public void Vegig_zarolt_celfajlnal_hiba_es_a_regi_tartalom_marad()
        {
            string f = Path.Combine(Mappa(), "a.json");
            File.WriteAllText(f, "régi");
            using (new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.ThrowsAny<IOException>(() => Guard.WriteAllTextAtomic(f, "új", Utf8));
            Assert.Equal("régi", File.ReadAllText(f));
            Assert.Equal("új", File.ReadAllText(f + ".tmp"));   // az új tartalom nem vész el
        }

        [Fact]
        public void Csere_regi_peldannyal_es_nem_letezo_celra()
        {
            string d = Mappa(), f = Path.Combine(d, "a.csv");
            File.WriteAllText(f + ".uj", "1");
            Guard.ReplaceRetry(f + ".uj", f);
            Assert.Equal("1", File.ReadAllText(f));
            File.WriteAllText(f + ".uj", "2");
            Guard.ReplaceRetry(f + ".uj", f, f + ".regi");
            Assert.Equal("2", File.ReadAllText(f));
            Assert.Equal("1", File.ReadAllText(f + ".regi"));
            var sw = Stopwatch.StartNew();
            Assert.Throws<FileNotFoundException>(() => Guard.ReplaceRetry(f + ".nincs", f));
            Assert.True(sw.Elapsed.TotalSeconds < 5);   // hiányzó forrásnál nincs mit újrapróbálni
            Assert.Throws<UnauthorizedAccessException>(() => Guard.ReplaceRetry(f, Path.Combine(Path.GetTempPath(), "kint.csv")));   // az őr itt is véd
        }

        [Fact]
        public void A_beallitasfajl_bovitese_csak_hianyzo_kulcsnal_ir_es_zarol()
        {
            string f = Path.Combine(Mappa(), "a.ini");
            File.WriteAllText(f, "A=5\r\n", new UTF8Encoding(true));
            Assert.Empty(IniMerge.Merge(f, "A=1\n"));
            Assert.False(File.Exists(f + ".zar"));
            Assert.Equal(new List<string> { "B" }, IniMerge.Merge(f, "A=1\n# új\nB=2\n"));
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(f).Take(3));
            var sorok = File.ReadAllLines(f);
            Assert.Equal("A=5", sorok[0]);
            Assert.Equal("B=2", sorok[^1]);
            Assert.False(File.Exists(f + ".tmp"));
        }

        [Fact]
        public void Visszaallitaskor_csak_a_munkateruleten_belulre_kerulhet_fajl()
        {
            var L = Layout.For(Mappa());
            using (Ctx.Enter(new WorkspaceContext(L)))
            {
                foreach (var rossz in new[] { "../x.csv", "data/../../x.csv", "data/..\\x.csv", "/data/x.csv", "C:/data/x.csv", "data/C:x.csv", "masik/x.csv", "data/x.exe",
                    Layout.DlAppName + "/../../x.ini", Layout.AppName + "/presetek/../../../x.json" })
                    Assert.Null(BackupTools.Target(rossz));
                Assert.Equal(Path.GetFullPath(Path.Combine(L.Data, "a.csv")), BackupTools.Target("data/a.csv"));
                Assert.Equal(Path.GetFullPath(L.DlIni), BackupTools.Target(Layout.DlAppName + "/beallitasok.ini"));   // ezen múlik, hogy a helyi kulcs marad
            }
        }

        [Fact]
        public void A_magban_es_a_letoltoben_nincs_kozvetlen_csere()
        {
            // minden „ideiglenes fájl → cél” csere a ReplaceRetry-n megy át (a mérések CSV-je külön, 30 másodperces próbálkozással: 3.1-ig)
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "WStation.sln"))) d = d.Parent;
            var talalat = new[] { "WStation.Core", "WStation.Downloader", "WStation.Desktop" }
                .SelectMany(p => Directory.GetFiles(Path.Combine(d!.FullName, "src", p), "*.cs", SearchOption.AllDirectories))
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && Path.GetFileName(f) != "Guard.cs")
                .SelectMany(f => File.ReadLines(f).Where(l => l.Contains("Guard.Replace(") || l.Contains("File.Replace(")).Select(l => Path.GetFileName(f) + ": " + l.Trim()))
                .ToList();
            Assert.Equal("Letolto.cs: if (File.Exists(FilePath)) Guard.Replace(tmp, FilePath, null);", Assert.Single(talalat));
        }
    }
}
